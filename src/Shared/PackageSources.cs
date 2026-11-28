using System.Text.RegularExpressions;

namespace Mutato;

/// <summary>A compile input that came out of a NuGet package: <paramref name="File"/> sits inside the extracted
/// package <paramref name="PackageId"/> (the id as its nuspec spells it).</summary>
internal sealed record PackageSource(string File, string PackageId);

/// <summary>
/// Source files that belong to a NuGet package rather than to the repository (#645). A source-only package ships
/// <c>contentFiles/cs/&lt;tfm&gt;/*.cs</c> (or a <c>build/</c> props file that adds <c>Compile</c> items), and NuGet
/// compiles them into the consuming project straight from its package folder: Handlebars.Net got 86 mutants in
/// <c>~/.nuget/packages/expressionshortcuts/…</c>, 52 of them NoCoverage, all scored. Nobody in the repo can act on
/// them, so csc-mutato compiles them but does not mutate them.
///
/// <para>The compiler only sees paths, never the <c>NuGetPackageId</c> metadata MSBuild had on the item, so a file is
/// recognised by where it lives: inside an extracted package, whose folder NuGet marks with <c>.nupkg.metadata</c>
/// (the global packages folder, wherever a NuGet.config or NUGET_PACKAGES puts it) or with
/// <c>&lt;id&gt;.&lt;version&gt;.nupkg.sha512</c> (an older layout, and fallback folders), beside the package's
/// nuspec in a folder named for its version. That holds for every
/// package folder at once and needs nothing from the CLI. A file linked in from elsewhere in the repo, or from
/// outside it, has no such marker above it and is mutated as before.</para>
///
/// Source-linked into Mutato.Cli and Mutato.CscWrapper, like <see cref="TargetCompiles"/>.
/// </summary>
internal static class PackageSources
{
    /// <summary>Beside the catalog: one <c>id\tpath</c> line per package file the compile left unmutated.</summary>
    public static string PathFor(string catalogPath) => catalogPath + ".packages";

    /// <summary>The package <paramref name="file"/> belongs to, or null when it lives in no extracted package.
    /// <paramref name="seen"/> memoizes the answer per directory: a target's sources share most of their
    /// ancestors.</summary>
    public static string? PackageOf(string file, Dictionary<string, string?> seen)
    {
        var walked = new List<string>();
        string? id = null;
        for (var dir = Path.GetDirectoryName(Path.GetFullPath(file)); !string.IsNullOrEmpty(
            dir); dir = Path.GetDirectoryName(dir))
        {
            if (seen.TryGetValue(dir, out id))
            {
                break;
            }

            walked.Add(dir);
            if (IsPackageFolder(dir))
            {
                id = IdOf(dir);
                break;
            }
        }

        foreach (var dir in walked)
        {
            seen[dir] = id;
        }

        return id;
    }

    /// <summary>The files among <paramref name="files"/> that live in a NuGet package.</summary>
    public static IReadOnlyList<PackageSource> Find(IEnumerable<string> files)
    {
        var seen = new Dictionary<string, string?>(StringComparer.Ordinal);
        return files.Select(f => PackageOf(f, seen) is { } id ? new PackageSource(f, id) : null)
            .OfType<PackageSource>()
            .ToList();
    }

    /// <summary>An extracted package's version folder: NuGet's marker, beside the package's nuspec, in a folder named
    /// for a version (<c>&lt;id&gt;/1.0.4.39/</c>). All three, so a stray marker in some ancestor of the repo can't
    /// take the repo's own sources out of the run.</summary>
    static bool IsPackageFolder(string dir)
    {
        try
        {
            return Path.GetFileName(dir) is [>= '0' and <= '9', ..]
                   && (File.Exists(Path.Combine(dir, ".nupkg.metadata"))
                       || Directory.EnumerateFiles(dir, "*.nupkg.sha512").Any())
                   && Directory.EnumerateFiles(dir, "*.nuspec").Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The id the package's nuspec declares (the global folder lowercases its directory names); the
    /// directory above the version folder when the nuspec names none.</summary>
    static string IdOf(string packageDir)
    {
        try
        {
            foreach (var nuspec in Directory.EnumerateFiles(packageDir, "*.nuspec"))
            {
                if (NuspecId.Match(File.ReadAllText(nuspec)) is { Success: true } m)
                {
                    return m.Groups[1].Value;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var folder = new string((Path.GetFileName(Path.GetDirectoryName(packageDir)) ?? "").Where(IdChar).ToArray());
        return folder.Length > 0 ? folder : "unknown package";
    }

    /// <summary>A package id is letters, digits, '.', '_' and '-' (NuGet refuses anything else), and only that is read
    /// back: the id goes into the run's output, so nothing on disk can put control characters there.</summary>
    static readonly Regex NuspecId = new(@"<id>\s*([A-Za-z0-9_.\-]+)\s*</id>", RegexOptions.CultureInvariant);

    static bool IdChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-';

    /// <summary>Record what a compile skipped; with nothing skipped, clear what an earlier compile recorded. Like the
    /// other sidecars it persists beside the cross-run catalog, so a run that reuses the build still reports it, and
    /// a failed write never fails the compile.</summary>
    public static void Write(string catalogPath, IReadOnlyList<PackageSource> skipped)
    {
        try
        {
            if (skipped.Count == 0)
            {
                File.Delete(PathFor(catalogPath));
                return;
            }

            File.WriteAllLines(PathFor(catalogPath), skipped.Select(s => $"{s.PackageId}\t{s.File}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static IReadOnlyList<PackageSource> Read(string catalogPath)
    {
        try
        {
            return File.ReadAllLines(PathFor(catalogPath))
                .Select(l => l.Split('\t', 2))
                .Where(f => f.Length == 2)
                .Select(f => new PackageSource(f[1], f[0]))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The run-summary line for what a compile skipped; null when it skipped nothing.</summary>
    public static string? Summary(IReadOnlyList<PackageSource> skipped)
    {
        if (skipped.Count == 0)
        {
            return null;
        }

        var ids = skipped.Select(s => new string(s.PackageId.Where(IdChar).ToArray()))
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase);
        var files = skipped.Count == 1 ? "1 file" : $"{skipped.Count} files";
        return $"skipped {files} from NuGet packages ({string.Join(", ", ids)}): compiled, not mutated";
    }
}
