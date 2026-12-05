using System.Runtime.InteropServices;

namespace Mutato.Cli;

/// <summary>
/// The run's own directory under the system temp dir (#806), and the one owner of every temp file a run makes: the
/// coverage pass's file and its sidecars, the second pass's, the per-run catalog, and what the test hosts write per
/// test run (MSTest's <c>Deploy_*</c> directory, one per run that had a failing test, which MSTest then keeps).
/// <see cref="End"/> deletes it when the run ends, whichever way it ends; a run that died without ending (killed, or
/// a second Ctrl-C) leaves a directory whose lock nobody holds, and the next run deletes it.
/// </summary>
/// <remarks>The lock is a file beside the directory, <c>mutato-run-&lt;pid&gt;-&lt;random&gt;.lock</c>, held for the
/// run's life: a directory with a file open inside can't be renamed or deleted on Windows, and the sweep looks for
/// lock files only, so a directory being made, before its lock exists, is never a candidate.</remarks>
internal sealed class RunTemp : IDisposable
{
    internal const string Prefix = "mutato-run-";
    private const string LockSuffix = ".lock";

    private static readonly Lock Gate = new();
    private static RunTemp? current;
    private static bool exitHooked;

    private readonly FileStream? held;
    private readonly string? lockPath;
    private readonly bool owned;
    private int files;

    private RunTemp(string dir, FileStream? held, string? lockPath, bool owned)
    {
        Dir = dir;
        this.held = held;
        this.lockPath = lockPath;
        this.owned = owned;
    }

    /// <summary>The directory. Exists until <see cref="Dispose"/>.</summary>
    public string Dir
    {
        get;
    }

    /// <summary>This process's run directory, made on first use under <see cref="Path.GetTempPath"/>.</summary>
    public static RunTemp Current
    {
        get
        {
            lock (Gate)
            {
                if (current is null)
                {
                    current = Create(Path.GetTempPath());
                    if (!exitHooked)
                    {
                        // Environment.Exit (a failed build, the window's second abort) never unwinds to End.
                        exitHooked = true;
                        AppDomain.CurrentDomain.ProcessExit += (_, _) => End();
                    }
                }
                return current;
            }
        }
    }

    /// <summary>Deletes this process's run directory, if it made one. Idempotent; the next <see cref="Current"/> makes
    /// a new one.</summary>
    public static void End()
    {
        RunTemp? ending;
        lock (Gate)
        {
            ending = current;
            current = null;
        }
        ending?.Dispose();
    }

    /// <summary>A new empty file in the directory, named <paramref name="name"/> and a number: the stem its sidecars
    /// are named after.</summary>
    public string NewFile(string name)
    {
        if (!owned)
        {
            // The shared temp dir, where names can collide: take a unique one, as before #806.
            return Path.GetTempFileName();
        }
        var path = Path.Combine(Dir, $"{name}-{Interlocked.Increment(ref files)}.tmp");
        File.Create(path).Dispose();
        return path;
    }

    /// <summary>Makes a run directory under <paramref name="root"/>, after deleting the ones dead runs left there. Where
    /// none can be made, the run uses <paramref name="root"/> itself and deletes nothing.</summary>
    internal static RunTemp Create(string root)
    {
        try
        {
            Directory.CreateDirectory(root);
            var locks = Sweep(root);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var name = $"{Prefix}{Environment.ProcessId}-{Path.GetRandomFileName().Replace(".", "")}";
                var lockPath = Path.Combine(root, name + LockSuffix);
                var dir = Path.Combine(root, name);
                FileStream? held = null;
                if (locks)
                {
                    try
                    {
                        // Null: another process holds it, which a fresh random name makes a race with a sweep.
                        held = FileLock.TryAcquire(lockPath, TimeSpan.Zero, TimeSpan.Zero);
                        if (held is null)
                        {
                            continue;
                        }
                    }
                    catch (NotSupportedException)
                    {
                        // Without file locks no sweep can tell a live run from a dead one, and none deletes anything.
                    }
                }
                try
                {
                    // A name already taken isn't ours to adopt, even if someone made it first in a shared temp root.
                    if (!TryCreatePrivate(dir))
                    {
                        held?.Dispose();
                        continue;
                    }
                }
                catch
                {
                    // Not handed to a RunTemp, so release it here; the sweep removes the unheld lock file.
                    held?.Dispose();
                    throw;
                }
                return new RunTemp(dir, held, held is null ? null : lockPath, owned: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return new RunTemp(root, null, null, owned: false);
    }

    /// <summary>Deletes the run directories under <paramref name="root"/> whose lock nobody holds: their runs died
    /// before they could delete them. False when the filesystem has no file locks, so nothing can be told apart.
    /// </summary>
    internal static bool Sweep(string root)
    {
        IEnumerable<string> lockFiles;
        try
        {
            lockFiles = Directory.EnumerateFiles(root, Prefix + "*" + LockSuffix).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }
        foreach (var lockFile in lockFiles)
        {
            FileStream? probe;
            try
            {
                probe = FileLock.TryAcquire(lockFile, TimeSpan.Zero, TimeSpan.Zero);
            }
            catch (NotSupportedException)
            {
                return false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if (probe is null)
            {
                continue; // a live run's
            }
            bool gone;
            using (probe)
            {
                var dir = lockFile[..^LockSuffix.Length];
                // Only a directory shaped like one a run makes: never a symlink, and on Unix owner-only (0700). A
                // matching name alone is no proof the directory is ours in a temp root other users can write to.
                gone = IsRunDirectory(dir) ? TryDelete(dir) : !Directory.Exists(dir) && !File.Exists(dir);
            }
            if (gone)
            {
                TryDeleteFile(lockFile);
            }
        }
        return true;
    }

    public void Dispose()
    {
        if (!owned)
        {
            return;
        }
        var gone = TryDelete(Dir);
        held?.Dispose();
        // A directory that outlived the delete keeps its lock file, now unheld, so the next run's sweep takes it.
        if (gone && lockPath is not null)
        {
            TryDeleteFile(lockPath);
        }
    }

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Makes <paramref name="dir"/> exclusively: false if the name exists already, whoever made it. On Unix
    /// the directory is owner-only (0700), the privacy GetTempFileName gave the files it now holds, so build
    /// diagnostics and the catalog stay private under a 022 umask.</summary>
    private static bool TryCreatePrivate(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            // %TEMP% is per user on Windows, so no other account can make the name first.
            if (Directory.Exists(dir))
            {
                return false;
            }
            Directory.CreateDirectory(dir);
            return true;
        }
        // mkdir(2), not Directory.CreateDirectory: that succeeds on an existing directory, leaving a window between
        // an existence check and the create in which another user's directory (or symlink) could be adopted.
        if (Posix.mkdir(dir, (uint)OwnerOnly) == 0)
        {
            return true;
        }
        var errno = Marshal.GetLastPInvokeError();
        return errno == Posix.EEXIST ? false : throw new IOException($"mkdir {dir} failed (errno {errno})");
    }

    private static bool IsRunDirectory(string dir)
    {
        try
        {
            var info = new DirectoryInfo(dir);
            if (!info.Exists || info.LinkTarget is not null)
            {
                return false;
            }
            return OperatingSystem.IsWindows() || (info.UnixFileMode & ~OwnerOnly) == 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Whether <paramref name="dir"/> is gone: a file a still-running process holds open (Windows) keeps it.
    /// </summary>
    private static bool TryDelete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return !Directory.Exists(dir);
        }
    }

    private static void TryDeleteFile(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
