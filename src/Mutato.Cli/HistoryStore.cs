using System.Security.Cryptography;
using System.Text;

namespace Mutato.Cli;

/// <summary>
/// Where the run history lives and how a run writes it back (#501). By default it is in the user's cache, not the
/// repo: it changes every run, so it has no place in commits, and a fresh worktree should start with what the
/// clone's other worktrees already learned. One file per project per clone, found from the git common directory
/// every worktree of a clone shares. CI keeps the cache directory between runs with its own cache step.
/// </summary>
internal static class HistoryStore
{
    /// <summary>Overrides where the cache is: the directory a CI cache step saves and restores.</summary>
    public const string CacheDirVariable = "MUTATO_CACHE_DIR";

    /// <summary>How long a writer waits for another run, in another worktree, to finish writing.</summary>
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(30);

    /// <summary>mutato's directory in the user's cache: <c>$MUTATO_CACHE_DIR</c>, else the platform's cache folder
    /// (<c>$XDG_CACHE_HOME</c> or <c>~/.cache</c>, <c>~/Library/Caches</c>, <c>%LOCALAPPDATA%</c>).</summary>
    public static string CacheRoot()
    {
        if (Environment.GetEnvironmentVariable(CacheDirVariable) is { Length: > 0 } dir)
        {
            return Path.GetFullPath(dir);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string root;
        if (OperatingSystem.IsWindows())
        {
            root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }
        else if (OperatingSystem.IsMacOS())
        {
            root = Path.Combine(home, "Library", "Caches");
        }
        else
        {
            // The XDG spec ignores a relative value.
            root = Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } xdg && Path.IsPathRooted(xdg)
                ? xdg
                : Path.Combine(home, ".cache");
        }
        return Path.Combine(root, "mutato");
    }

    /// <summary>The default history file for <paramref name="project"/>:
    /// <c>history/&lt;repo&gt;-&lt;hash&gt;/&lt;project&gt;-&lt;hash&gt;.bin</c> under <see cref="CacheRoot"/>. The repo part is
    /// the git common directory, so every worktree of one clone shares it; the project part is the project's path
    /// within the checkout, so two worktrees agree on it and two projects in one repo don't. Outside git, the
    /// project's full path names it.</summary>
    public static string DefaultPath(string project)
    {
        var full = PathCanon.Full(project);
        var name = Safe(Path.GetFileNameWithoutExtension(full));
        string repoDir, projectId;
        if (FindCheckout(Path.GetDirectoryName(full)!) is { } checkout)
        {
            repoDir = CloneKey(checkout);
            projectId = Path.GetRelativePath(checkout.Root, full).Replace('\\', '/');
        }
        else
        {
            repoDir = "no-git";
            projectId = full;
        }
        return Path.Combine(CacheRoot(), "history", repoDir, $"{name}-{ShortHash(projectId)}.bin");
    }

    /// <summary>A name for the clone holding <paramref name="dir"/> that every worktree of it shares (the
    /// <c>&lt;repo&gt;-&lt;hash&gt;</c> folder of <see cref="DefaultPath"/>), or one for the directory itself outside
    /// git. What the one-run-per-clone lock of a detached run is named by (#641).</summary>
    public static string CloneKey(string dir) =>
        FindCheckout(PathCanon.Full(dir)) is { } checkout
            ? CloneKey(checkout)
            : $"no-git-{ShortHash(PathCanon.Full(dir))}";

    private static string CloneKey(Checkout checkout)
    {
        var common = PathCanon.Full(checkout.CommonDir);
        // The main worktree's folder name: <clone>/.git → <clone>. A bare clone's own folder otherwise.
        var repoName = Path.GetFileName(common) == ".git"
            ? Path.GetFileName(Path.GetDirectoryName(common))
            : Path.GetFileName(common);
        return $"{Safe(repoName ?? "repo")}-{ShortHash(common)}";
    }

    /// <summary>How a run's setup names its test project (<see cref="RunHistory.SetupOf"/>): its path within the
    /// checkout, so every worktree agrees, and every target of a run names it alike (ADR 0002); its full path outside
    /// git, where there are no worktrees to agree.</summary>
    public static string SuiteId(string testsProject)
    {
        var full = PathCanon.Full(testsProject);
        return FindCheckout(Path.GetDirectoryName(full)!) is { } checkout
            ? Path.GetRelativePath(checkout.Root, full).Replace('\\', '/')
            : full.Replace('\\', '/');
    }

    /// <summary>The git common directory of the clone holding <paramref name="dir"/>, which every worktree of the clone
    /// shares; null outside git.</summary>
    public static string? CommonDir(string dir) => FindCheckout(PathCanon.Full(dir))?.CommonDir is { } c
        ? PathCanon.Full(c)
        : null;

    /// <summary>The root of the git checkout holding <paramref name="dir"/> (the directory with its <c>.git</c>), or
    /// null outside one.</summary>
    public static string? CheckoutRoot(string dir) => FindCheckout(dir)?.Root;

    /// <summary>HEAD's commit hash for the checkout holding <paramref name="dir"/>, or empty: outside git, on an unborn
    /// branch, or when HEAD can't be read. Read straight from the git directory, as cheap as reading two small files.
    /// </summary>
    public static string HeadCommit(string dir)
    {
        try
        {
            if (FindCheckout(PathCanon.Full(dir)) is not { } c)
            {
                return "";
            }

            var head = File.ReadAllText(Path.Combine(c.GitDir, "HEAD")).Trim();
            if (!head.StartsWith("ref:", StringComparison.Ordinal))
            {
                return IsHash(head) ? head : "";
            }

            // Branch refs are the clone's, not the worktree's: loose under the common dir, else in packed-refs.
            var refName = head[4..].Trim();
            var loose = Path.Combine(c.CommonDir, refName.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(loose))
            {
                var hash = File.ReadAllText(loose).Trim();
                return IsHash(hash) ? hash : "";
            }

            var packed = Path.Combine(c.CommonDir, "packed-refs");
            if (File.Exists(packed))
            {
                foreach (var line in File.ReadLines(packed))
                {
                    var space = line.IndexOf(' ');
                    if (space > 0 && line[(space + 1)..] == refName && IsHash(line[..space]))
                    {
                        return line[..space];
                    }
                }
            }
            return "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>The clone's default branch as a ref <see cref="GitScope"/> resolves (<c>origin/main</c>), for a detached
    /// run given no scope (#641): what <c>origin/HEAD</c> names, else the first of <c>origin/main</c>,
    /// <c>origin/master</c>, <c>main</c> and <c>master</c> the clone has. Null outside git or when none exists.</summary>
    public static string? DefaultBranch(string dir)
    {
        try
        {
            if (FindCheckout(PathCanon.Full(dir)) is not { } c)
            {
                return null;
            }

            var originHead = Path.Combine(c.CommonDir, "refs", "remotes", "origin", "HEAD");
            if (File.Exists(originHead)
                && File.ReadAllText(originHead).Trim() is var target
                && target.StartsWith("ref: refs/remotes/", StringComparison.Ordinal))
            {
                return target["ref: refs/remotes/".Length..];
            }

            string[] candidates = [
                "refs/remotes/origin/main",
                "refs/remotes/origin/master",
                "refs/heads/main",
                "refs/heads/master"
            ];
            var packedPath = Path.Combine(c.CommonDir, "packed-refs");
            var packed = File.Exists(packedPath)
                ? File
                    .ReadLines(packedPath)
                    .Select(l => l.IndexOf(' ') is > 0 and var i ? l[(i + 1)..] : "")
                    .ToHashSet()
                : [];
            foreach (var r in candidates)
            {
                if (File.Exists(
                        Path.Combine(c.CommonDir, r.Replace('/', Path.DirectorySeparatorChar))) || packed.Contains(r))
                {
                    return r.StartsWith("refs/remotes/", StringComparison.Ordinal)
                        ? r["refs/remotes/".Length..]
                        : r["refs/heads/".Length..];
                }
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Folds <paramref name="observed"/> into the history at <paramref name="path"/> as it is on disk NOW,
    /// not as this run read it at the start: another worktree's run may have written since. The read-merge-write
    /// happens under a lock file beside the history, so two runs finishing together both land. Null after saying why
    /// on <paramref name="diag"/> when another run held the lock too long; the history is a cache, so a run that
    /// can't write it just doesn't.</summary>
    public static RunHistory? Save(string path, IReadOnlyDictionary<ulong, HistoryEntry> observed, HistorySource source,
        TextWriter diag, RecheckObservation? recheck = null, IReadOnlyDictionary<ulong, uint>? firstTouchKeys = null,
        IReadOnlyDictionary<ulong, uint>? reusedMarks = null, MemoryRecord? memory = null,
        IReadOnlyList<(RecheckObservation? Recheck, MemoryRecord? Memory)>? otherSuites = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var held = Lock(path + ".lock");
        if (held is null)
        {
            diag.WriteLine($"  ! history not written: another run held {path}.lock for {LockWait.TotalSeconds:F0}s");
            return null;
        }

        var next = RunHistory.Load(path, diag).Next(
            observed,
            source,
            RunHistory.Today,
            recheck,
            firstTouchKeys,
            reusedMarks,
            memory,
            otherSuites);
        next.Write(path);
        return next;
    }

    /// <summary>The history path as a person reads it: relative under the working directory, <c>~</c> for home.
    /// </summary>
    public static string Display(string path)
    {
        var cwd = Directory.GetCurrentDirectory();
        var rel = Path.GetRelativePath(cwd, path);
        if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel))
        {
            return rel;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length > 0 && path.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? "~" + path[home.Length..]
            : path;
    }

    /// <summary>An exclusive lock on <paramref name="lockFile"/>, or null after <see cref="LockWait"/>. .NET takes
    /// FileShare.None as an OS lock on every platform, which the OS drops if the process dies. The file is left in
    /// place: deleting it would let a waiter lock a file a newcomer has already replaced.</summary>
    private static FileStream? Lock(string lockFile)
    {
        var deadline = DateTime.UtcNow + LockWait;
        while (true)
        {
            try
            {
                return new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(100);
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    private sealed record Checkout(string Root, string GitDir, string CommonDir);

    /// <summary>The checkout holding <paramref name="dir"/>: its root, its own git directory (where HEAD is) and the
    /// clone's common one (where refs are). A <c>.git</c> file is a linked worktree or a submodule; a worktree's git
    /// directory names the common one in its <c>commondir</c> file.</summary>
    private static Checkout? FindCheckout(string dir)
    {
        for (var d = dir; d is not null; d = Path.GetDirectoryName(d))
        {
            var dotGit = Path.Combine(d, ".git");
            if (Directory.Exists(dotGit))
            {
                return new Checkout(d, dotGit, dotGit);
            }
            if (!File.Exists(dotGit))
            {
                continue;
            }

            var line = File.ReadAllText(dotGit).Trim();
            if (!line.StartsWith("gitdir:", StringComparison.Ordinal))
            {
                return null;
            }

            var gitDir = Path.GetFullPath(line["gitdir:".Length..].Trim(), d);
            var commonFile = Path.Combine(gitDir, "commondir");
            var common = File.Exists(commonFile)
                ? Path.GetFullPath(File.ReadAllText(commonFile).Trim(), gitDir)
                : gitDir;
            return new Checkout(d, gitDir, common);
        }
        return null;
    }

    private static bool IsHash(string s) => s.Length is 40 or 64 && s.All(char.IsAsciiHexDigit);

    private static string ShortHash(string s) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)), 0, 6);

    private static string Safe(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        }
        return sb.Length > 0 ? sb.ToString() : "_";
    }
}
