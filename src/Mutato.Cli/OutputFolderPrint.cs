namespace Mutato.Cli;

/// <summary>
/// What a folder holds, to tell whether a suite writes into its own output folder (#880): each file's size and
/// last-write time, each link's target, and each directory's last-write time. A directory's time moves when an entry
/// is added to it or removed, so a file the suite makes and deletes again still shows. Taken before the coverage pass
/// and again after it, in the copy that pass runs in.
/// </summary>
internal sealed class OutputFolderPrint
{
    // Written by a test platform, not by the tests, in every suite it runs: the NUnit VSTest adapter's seed file and
    // the MTP host's TestResults/ (which RecheckMemory leaves out of the folder's hash for the same reason).
    static readonly string[] PlatformFiles = ["nunit_random_seed.tmp"];
    const string PlatformDir = "TestResults/";

    readonly Dictionary<string, string> entries = new(StringComparer.Ordinal);

    OutputFolderPrint()
    {
    }

    public static OutputFolderPrint Take(string root)
    {
        var print = new OutputFolderPrint();
        print.Walk(root, root);
        return print;
    }

    void Walk(string root, string dir)
    {
        var info = new DirectoryInfo(dir);
        entries[Rel(root, dir) + "/"] = $"d {info.LastWriteTimeUtc.Ticks}";
        List<FileSystemInfo> children;
        try
        {
            children = info.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 }).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }
        foreach (var child in children)
        {
            var rel = Rel(root, child.FullName);
            if (child.LinkTarget is { } target)
            {
                entries[rel] = $"l {target}";
            }
            else if (child is DirectoryInfo)
            {
                Walk(root, child.FullName);
            }
            else if (child is FileInfo file)
            {
                entries[rel] = $"f {file.Length} {file.LastWriteTimeUtc.Ticks}";
            }
        }
    }

    static string Rel(string root, string path) =>
        Path.GetRelativePath(root, path) is var rel && rel == "." ? "." : rel.Replace('\\', '/');

    /// <summary>What changed between <paramref name="before"/> and <paramref name="after"/>, the test platforms' own
    /// files left out. Null when nothing else did.</summary>
    public static OutputFolderWrites? Diff(OutputFolderPrint before, OutputFolderPrint after)
    {
        var added = after.entries.Keys.Where(k => !before.entries.ContainsKey(k)).ToList();
        var removed = before.entries.Keys.Where(k => !after.entries.ContainsKey(k)).ToList();
        var changed = before.entries
            .Where(kv => after.entries.TryGetValue(kv.Key, out var now) && now != kv.Value)
            .Select(kv => kv.Key)
            .ToList();
        // A platform file added or removed at the top moves the top folder's time too, which then says nothing more.
        // One added deeper (TestResults/run/log.txt) leaves the top folder's entries as they were, so its time
        // still counts.
        var platformAtTop = added.Concat(removed).Any(p => IsPlatform(p) && AtTop(p));

        bool Counts(string path) => !IsPlatform(path) && !(path == "./" && platformAtTop);

        var files = added.Where(Counts).Select(p => ('+', p))
            .Concat(removed.Where(Counts).Select(p => ('-', p)))
            .Concat(changed.Where(Counts).Select(p => (p.EndsWith('/') ? 'd' : '~', p)))
            .OrderBy(c => c.p, StringComparer.Ordinal)
            .ToList();
        return files.Count == 0 ? null : new OutputFolderWrites(files);
    }

    static bool AtTop(string path) => path.TrimEnd('/').IndexOf('/') < 0;

    static bool IsPlatform(string path) =>
        PlatformFiles.Contains(path, StringComparer.Ordinal)
        || path.StartsWith(PlatformDir, StringComparison.OrdinalIgnoreCase)
        || path.Equals("TestResults", StringComparison.OrdinalIgnoreCase);
}

/// <summary>What a suite's coverage pass did to its output folder: each path with how it changed (<c>+</c> added,
/// <c>-</c> removed, <c>~</c> a file rewritten, <c>d</c> a directory whose entries came and went).</summary>
internal sealed record OutputFolderWrites(IReadOnlyList<(char Change, string Path)> Changes)
{
    /// <summary>"10 added, 1 rewritten: TestDocuments/Out.docx, libcustom.a, a.h, +8 more", or, when every file it
    /// made it removed again, "files made and removed again in the top folder".</summary>
    public string Describe(int names = 3)
    {
        var files = Changes.Where(x => x.Change != 'd').Select(x => x.Path).ToList();
        if (files.Count == 0)
        {
            var dirs = Changes.Select(x => x.Path == "./" ? "the top folder" : x.Path.TrimEnd('/')).ToList();
            return $"files made and removed again in {string.Join(", ", dirs.Take(names))}"
                + (dirs.Count > names ? $", +{dirs.Count - names} more" : "");
        }
        var counts = new[] { ('+', "added"), ('-', "removed"), ('~', "rewritten") }
            .Select(c => (N: Changes.Count(x => x.Change == c.Item1), Word: c.Item2))
            .Where(c => c.N > 0)
            .Select(c => $"{c.N} {c.Word}");
        var more = files.Count > names ? $", +{files.Count - names} more" : "";
        return $"{string.Join(", ", counts)}: {string.Join(", ", files.Take(names))}{more}";
    }
}
