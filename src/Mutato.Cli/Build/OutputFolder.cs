using System.Collections.Concurrent;
using System.Diagnostics;

namespace Mutato.Cli.Build;

/// <summary>
/// The tests' output folder, and the copies of it the run's test processes start in.
/// <para>
/// Every test process runs from its own folder, so a file one of them writes there can't fail another. A process that
/// decides a verdict alone gets a copy no other process has run in: the coverage pass, each cold one-shot, and each
/// fresh worker. Warm lane workers share one copy, unless the coverage pass saw the suite write into its folder
/// (<see cref="Writes"/>); then each of them gets its own too. No test process starts in the build output itself, so
/// what one run's tests leave there can't break the next run's baseline.
/// </para>
/// <para>
/// A copy sits beside the folder, at the same depth (<c>bin/mutato-Debug/net8.0~mutato1234.5</c>), so a test that
/// walks up from its own folder to find a fixture finds the same one. Files are copied with <see cref="File.Copy(string,
/// string)"/>, which clones them on file systems that can (xfs, btrfs, APFS): there a copy takes milliseconds and no
/// space. A copy goes when its process has exited, the rest when the run ends, and the copies of a run that didn't
/// get to remove them when the next run starts.
/// </para>
/// </summary>
internal sealed class OutputFolder : IDisposable
{
    const string Mark = "~mutato";

    readonly string fileName;
    readonly ConcurrentDictionary<string, byte> live = new(StringComparer.Ordinal);
    readonly object sharedGate = new();
    OutputFolderCopy? shared;
    // Process-wide: two suites of a run can share one output folder, and their copies must not share a name.
    static int next;
    int failureSaid;
    int writesPending;

    /// <param name="tests">The tests' assembly, in the folder to copy.</param>
    /// <param name="copies">False: every process starts in the build output itself (a host whose
    /// uids depend on the folder, <see cref="TestHostInfo.StartsInCopies"/>).</param>
    public OutputFolder(string tests, bool copies = true)
    {
        var full = Path.GetFullPath(tests);
        Dir = Path.GetDirectoryName(full)!;
        fileName = Path.GetFileName(full);
        Copies = copies;
        RemoveStale();
    }

    /// <summary>Whether processes start in copies at all.</summary>
    public bool Copies
    {
        get;
    }

    /// <summary>The build output the copies are made from.</summary>
    public string Dir
    {
        get;
    }

    /// <summary>What the coverage pass saw the suite write into its folder; null when it wrote nothing there (or the
    /// pass hasn't run). Set, every warm worker gets a copy of its own.</summary>
    public OutputFolderWrites? Writes
    {
        get; set;
    }

    /// <summary>Whether an overlapped second unmutated pass is still checking for writes into the folder: while true,
    /// lane workers take private copies so a second-invocation write cannot pollute the shared copy.</summary>
    public bool WritesPending
    {
        get => Volatile.Read(ref writesPending) != 0;
        set => Volatile.Write(ref writesPending, value ? 1 : 0);
    }

    /// <summary>Why a copy couldn't be made, the first time one couldn't: that process ran in the build output itself.
    /// Null while every copy has been made.</summary>
    public string? CopyFailure
    {
        get; private set;
    }

    /// <summary>The build output itself, as a process's folder: where every process starts when there are no copies.
    /// </summary>
    public OutputFolderCopy Original => new(Dir, fileName, owner: null);

    /// <summary>A copy for one process. Lane workers on a suite known not to write share one (<see cref="Shared"/>);
    /// everything else gets a fresh one.</summary>
    public OutputFolderCopy For(bool lane) => lane && !WritesPending && Writes is null ? Shared() : Fresh();

    /// <summary>A copy no process has run in, removed when it is disposed.</summary>
    public OutputFolderCopy Fresh()
    {
        if (!Copies)
        {
            return Original;
        }
        var path = Path.Combine(Path.GetDirectoryName(Dir)!,
            $"{Path.GetFileName(Dir)}{Mark}{Environment.ProcessId}.{Interlocked.Increment(ref next)}");
        try
        {
            live[path] = 0;
            CopyTree(Dir, path);
            return new OutputFolderCopy(path, fileName, this);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Remove(path);
            if (Interlocked.Exchange(ref failureSaid, 1) == 0)
            {
                CopyFailure = e.Message;
            }
            return Original;
        }
    }

    /// <summary>The copy the lane workers share while the suite doesn't write into its folder. It stays until the
    /// run ends, so disposing the handle does nothing.</summary>
    OutputFolderCopy Shared()
    {
        lock (sharedGate)
        {
            shared ??= Fresh();
            return new OutputFolderCopy(shared.Dir, fileName, owner: null);
        }
    }

    internal void Remove(string path)
    {
        if (!live.TryRemove(path, out _))
        {
            return;
        }
        if (!DeleteTree(path))
        {
            // Still in use (Windows holds a running process's files): the run's end or the next run tries again.
            live[path] = 0;
        }
    }

    public void Dispose()
    {
        foreach (var path in live.Keys.ToList())
        {
            Remove(path);
        }
    }

    // Copies left by runs that ended without removing them: their process is gone. Another run on the same folder
    // keeps its own.
    void RemoveStale()
    {
        var parent = Path.GetDirectoryName(Dir);
        if (parent is null || !Directory.Exists(parent))
        {
            return;
        }
        var prefix = Path.GetFileName(Dir) + Mark;
        try
        {
            foreach (var d in Directory.EnumerateDirectories(parent, prefix + "*"))
            {
                var rest = Path.GetFileName(d)[prefix.Length..];
                var dot = rest.IndexOf('.');
                if (dot <= 0 || !int.TryParse(rest[..dot], out var pid) || pid == Environment.ProcessId || Running(pid))
                {
                    continue;
                }
                DeleteTree(d);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Deletes a copy, false when it couldn't be. A read-only file (copied with its attributes from a
    /// fixture) stops <see cref="Directory.Delete(string, bool)"/> on Windows, so a first failure clears read-only on
    /// everything in the copy, not entering links, and tries again.</summary>
    internal static bool DeleteTree(string path)
    {
        for (var tries = 0; ; tries++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return true;
            }
            catch (DirectoryNotFoundException)
            {
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (tries > 0)
                {
                    return false;
                }
                ClearReadOnly(new DirectoryInfo(path));
            }
        }
    }

    static void ClearReadOnly(DirectoryInfo dir)
    {
        try
        {
            foreach (var e in dir.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 }))
            {
                if (e.Attributes.HasFlag(FileAttributes.ReadOnly))
                {
                    e.Attributes &= ~FileAttributes.ReadOnly;
                }
                if (e is DirectoryInfo sub && e.LinkTarget is null)
                {
                    ClearReadOnly(sub);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static bool Running(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Copies <paramref name="from"/> into a new <paramref name="to"/>. A link is copied as a link, to the
    /// same target, and a linked folder isn't entered.</summary>
    internal static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var e in new DirectoryInfo(from).EnumerateFileSystemInfos())
        {
            var dest = Path.Combine(to, e.Name);
            if (e.LinkTarget is { } target)
            {
                if (e is DirectoryInfo)
                {
                    Directory.CreateSymbolicLink(dest, target);
                }
                else
                {
                    File.CreateSymbolicLink(dest, target);
                }
            }
            else if (e is DirectoryInfo)
            {
                CopyTree(e.FullName, dest);
            }
            else
            {
                File.Copy(e.FullName, dest);
            }
        }
    }
}

/// <summary>One process's folder (<see cref="OutputFolder"/>). Disposing it removes the copy, once its process has
/// exited; a shared copy, or the build output itself when no copy could be made, stays.</summary>
internal sealed class OutputFolderCopy(string dir, string fileName, OutputFolder? owner) : IDisposable
{
    int disposed;

    public string Dir
    {
        get;
    } = dir;

    /// <summary>The tests' assembly in this folder.</summary>
    public string Tests => Path.Combine(Dir, fileName);

    public void Dispose()
    {
        if (owner is not null && Interlocked.Exchange(ref disposed, 1) == 0)
        {
            owner.Remove(Dir);
        }
    }
}
