namespace Mutato.Cli.Scope;

/// <summary>The checkout holding a directory: its root (the directory with the <c>.git</c>), its own git directory
/// (where HEAD is) and the clone's common one (where refs and objects are). A <c>.git</c> file is a linked worktree or
/// a submodule; a worktree's git directory names the common one in its <c>commondir</c> file.</summary>
internal sealed record GitDirs(string Root, string GitDir, string CommonDir)
{
    /// <summary>The checkout holding <paramref name="dir"/>, or null outside one or when its <c>.git</c> file names no
    /// git directory.</summary>
    public static GitDirs? Find(string dir) =>
        FindRoot(dir) is { } root && GitDirOf(root) is { } gitDir
            ? new GitDirs(root, gitDir, CommonDirOf(gitDir))
            : null;

    /// <summary>The nearest of <paramref name="dir"/> and its parents holding a <c>.git</c>, directory or file.</summary>
    public static string? FindRoot(string dir)
    {
        for (var d = dir; d is not null; d = Path.GetDirectoryName(d))
        {
            var dotGit = Path.Combine(d, ".git");
            if (Directory.Exists(dotGit) || File.Exists(dotGit))
            {
                return d;
            }
        }
        return null;
    }

    /// <summary>The git directory of the checkout at <paramref name="root"/>: <c>.git</c> itself, or where a
    /// <c>.git</c> file's <c>gitdir:</c> line points; null when the file has none.</summary>
    public static string? GitDirOf(string root)
    {
        var dotGit = Path.Combine(root, ".git");
        if (Directory.Exists(dotGit))
        {
            return dotGit;
        }
        if (!File.Exists(dotGit))
        {
            return null;
        }

        var line = File.ReadAllText(dotGit).Trim();
        return line.StartsWith("gitdir:", StringComparison.Ordinal)
            ? Path.GetFullPath(line["gitdir:".Length..].Trim(), root)
            : null;
    }

    /// <summary>The git directory holding <paramref name="gitDir"/>'s shared state: what its <c>commondir</c> names,
    /// else itself.</summary>
    public static string CommonDirOf(string gitDir)
    {
        var commonFile = Path.Combine(gitDir, "commondir");
        return File.Exists(commonFile) ? Path.GetFullPath(File.ReadAllText(commonFile).Trim(), gitDir) : gitDir;
    }
}
