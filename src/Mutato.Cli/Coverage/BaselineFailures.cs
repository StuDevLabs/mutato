using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Mutato.Cli.Build;
using Mutato.Cli.Infra;
using Mutato.Cli.Setup;
using Mutato.Cli.Sweep;

namespace Mutato.Cli.Coverage;

/// <summary>
/// What a red baseline's failures have in common, said under the first few: that they name a bin/&lt;config&gt;/
/// path mutato built elsewhere (it builds into bin/mutato-&lt;config&gt;/), or that nearly all of them share a tag or
/// class. A list of the first few names alone says nothing about why hundreds failed.
/// </summary>
internal static class BaselineFailures
{
    /// <summary>A failed baseline test: its display name, and its class where its host gave one.</summary>
    internal sealed record FailedTest(string Name, string? Class);

    /// <summary>The lines to print under a red baseline's first failures: a group most of them share, then the
    /// redirect hint, each when there is one.</summary>
    /// <param name="covFile">The coverage pass's file; its <c>.fail</c>, <c>.failed</c> and <c>.names</c> sidecars are
    /// read.</param>
    /// <param name="failedCount">How many tests failed.</param>
    /// <param name="named">How many failures the report lists by name.</param>
    /// <param name="testsProject">The test project mutato built, whose plain build writes every referenced project's
    /// output.</param>
    /// <param name="isolated">Whether mutato built into bin/mutato-&lt;config&gt;/; under <c>--shared-output</c> it built
    /// bin/&lt;config&gt;/ itself, and a stale bin/mutato-&lt;config&gt;/ from an earlier run explains nothing.</param>
    /// <param name="workingDirectory">The test process's working directory, which a relative path a failure names
    /// resolves against.</param>
    internal static List<string> Explain(string covFile, int failedCount, int named, string configuration,
        string relativeTo, string? testsProject, bool isolated, string? workingDirectory = null)
    {
        var lines = new List<string>();
        if (SharedGroup(ReadFailed(covFile), failedCount, named) is { } group)
        {
            lines.Add(group);
        }

        var failures = ReadLines(covFile + ".fail");
        if (isolated && failures is { Count: > 0 }
            && OutputRedirectHint(failures, configuration, relativeTo, testsProject, workingDirectory) is { } hint)
        {
            lines.Add(hint);
        }

        if (failures is { Count: > 0 } && workingDirectory is not null
            && NativeLibraryHint(failures, workingDirectory, relativeTo, testsProject) is { } native)
        {
            lines.Add(native);
        }

        return lines;
    }

    /// <summary>Failures that name a project's bin/&lt;config&gt;/ output that isn't there, while mutato built it
    /// under bin/mutato-&lt;config&gt;/: which project, the path the tests looked for, where mutato built it, and what
    /// to do. Null when no failure names such a path.</summary>
    /// <param name="workingDirectory">The test process's working directory: a process a test starts by a relative path
    /// is named as given.</param>
    internal static string? OutputRedirectHint(IEnumerable<string> failures, string configuration, string relativeTo,
        string? testsProject, string? workingDirectory = null, bool? ignoreCase = null)
    {
        var missing = BuildTooling.MissingRedirectedOutput(failures, configuration, ignoreCase, workingDirectory);
        if (missing.Count == 0)
        {
            return null;
        }

        var (builds, _) = BuildTooling.PlainBuilds(missing.Select(x => x.Owner), configuration, relativeTo,
            testsProject);
        return string.Join(Environment.NewLine,
        [
            $"  hint: the failing tests look for a project's output under bin/{configuration}/, which isn't there:",
            .. missing.SelectMany(x => new[]
            {
                "    " + Path.GetRelativePath(relativeTo, x.Path),
                $"      ({(BuildTooling.ProjectIn(x.Owner) is { } project ? Path.GetRelativePath(relativeTo, project) + ", " : "")}"
                + $"which mutato built to {Path.GetRelativePath(relativeTo, x.Ours)})",
            }),
            $"  mutato builds every project into {BuildTooling.IsolatedOutput(configuration)} instead, so mutants never reach your real build",
            "  output, and a test that finds a project's build by its usual path can't follow it. Either build normally once:",
            .. builds.Select(b => "    " + b),
            "  and rerun mutato (those tests then use your own, unmutated build: no mutant reaches what they run from it),",
            "  or leave them out with --exclude-test-class and rerun.",
        ]);
    }

    /// <summary>Failures that couldn't load a native library: which library, whether the test output holds a
    /// copy of it, and else where in the test project's reference closure one is. A test build that downloads the
    /// library in a target and copies it with a wildcard item MSBuild reads before that target runs copies nothing on
    /// the first build of a fresh clone. Null when no failure is a native load.</summary>
    /// <param name="testOutput">The folder the test assembly runs from.</param>
    /// <param name="testsProject">The test project mutato built, whose project folders (and those of every project
    /// it references) are searched for a copy the build didn't deploy.</param>
    /// <param name="paths">How folder names compare; <see cref="PathCanon.Comparer"/> unless a test reads another
    /// platform's file system.</param>
    /// <param name="who">What couldn't load it, as the hint names it.</param>
    internal static string? NativeLibraryHint(IEnumerable<string> failures, string testOutput, string relativeTo,
        string? testsProject, StringComparer? paths = null, string who = "the failing tests")
    {
        var names = failures.SelectMany(f => NativeLoadFailure.Matches(f))
            .Select(m => (Imported: m.Groups["name"].Value, Name: LibraryName(m.Groups["name"].Value),
                Kind: m.Groups["kind"].Value))
            .Where(n => n.Name.Length > 0)
            .DistinctBy(n => n.Name, StringComparer.Ordinal)
            .Take(3)
            .ToList();
        if (names.Count == 0)
        {
            return null;
        }

        var lines = new List<string>();
        var output = Path.GetRelativePath(relativeTo, testOutput);
        foreach (var (imported, name, kind) in names)
        {
            bool Loads(string file) => IsLoadable(file, imported, kind);

            if (CopiesOf(name, testOutput, Loads).FirstOrDefault() is { } deployed)
            {
                lines.Add($"  hint: {who} couldn't load the native library '{name}', though the test output has "
                    + Path.GetRelativePath(testOutput, deployed) + ":");
                lines.Add("  it, or a library it needs, didn't load from where the runtime looked. If `dotnet test` loads it,"
                    + " that's worth a bug report.");
                continue;
            }

            lines.Add($"  hint: {who} couldn't load the native library '{name}', and the test output ({output})"
                + " holds no copy of it.");
            if (CopiesOf(name, testOutput, _ => true).FirstOrDefault() is { } foreign)
            {
                lines.Add($"  it has one for another platform ({Path.GetRelativePath(testOutput, foreign)}): this platform's"
                    + " may be in a package the test project doesn't reference.");
                lines.Add("  check that `dotnet test` loads it.");
                continue;
            }
            if (testsProject is not null && FetchedCopy(
                    name,
                    Loads,
                    testsProject,
                    testOutput,
                    paths ?? PathCanon.Comparer) is var (fetched, inBin))
            {
                var at = Path.GetRelativePath(relativeTo, fetched);
                if (inBin)
                {
                    // A build output's copy shows no fetch step racing a wildcard, and nothing says a build deploys it.
                    lines.Add($"  a copy is at {at}, but the test build doesn't deploy it; check that `dotnet test` loads"
                        + " it.");
                    continue;
                }

                lines.Add($"  a copy is at {at}. If a build step fetches it there and a wildcard item copies it into the"
                    + " output, the two");
                lines.Add("  miss each other on the first build of a fresh clone (MSBuild reads the wildcard before the step"
                    + " runs; `dotnet test` fails the same way):");
                lines.Add("  rerun mutato, and the next build may copy it.");
            }
            else
            {
                lines.Add("  if the build fetches or unpacks it, the first build of a fresh clone may not copy it yet"
                    + " (`dotnet test` fails the same way): rerun mutato.");
                lines.Add("  if it should come from the system or a package, check that `dotnet test` loads it.");
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>What a coverage pass that took its worker down says: the worker's stderr, then the native library it
    /// couldn't load when that is what the stderr names. A type whose initializer failed on one can end the process
    /// from its finalizer, with no failed test to read the cause from.</summary>
    /// <param name="stderr">The end of the worker's stderr; null when none was captured.</param>
    internal static string CrashMessage(string? stderr, string testOutput, string relativeTo, string? testsProject)
    {
        var said = "coverage pass crashed — the warm host died running the suite. Worker stderr:"
            + Environment.NewLine + (stderr ?? "  (no stderr captured)");
        return stderr is not null
            && NativeLibraryHint([stderr], testOutput, relativeTo, testsProject, who: "the test process") is { } hint
            ? said + Environment.NewLine + hint
            : said;
    }

    /// <summary>"Unable to load shared library 'duckdb'" (Linux, macOS), "Unable to load DLL 'duckdb'" (Windows).
    /// </summary>
    static readonly Regex NativeLoadFailure = new(@"Unable to load (?<kind>shared library|DLL) '(?<name>[^']+)'");

    /// <summary>Whether the platform a load failed on could load <paramref name="file"/> for a <c>DllImport</c> of
    /// <paramref name="imported"/>: Windows' runtime says "DLL", and the others' "shared library". Those try the name as
    /// it is written too, so an import of "foo.dll" loads a foo.dll that isn't a Windows one.</summary>
    static bool IsLoadable(string file, string imported, string kind)
    {
        var isDll = HasExtension(file, ".dll");
        return kind == "DLL"
            ? isDll
            : isDll
                ? HasExtension(imported, ".dll") && !IsWindowsImage(file)
                : OperatingSystem.IsMacOS() || !HasExtension(file, ".dylib");

        static bool HasExtension(string path, string extension) =>
            path.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether a file starts as every Windows executable image does.</summary>
    static bool IsWindowsImage(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            return stream.ReadByte() == 'M' && stream.ReadByte() == 'Z';
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The library a <c>DllImport</c> names, without a folder or a native extension: "duckdb" of
    /// "runtimes/linux-x64/native/libduckdb.so" and of "libduckdb.so.1".</summary>
    static string LibraryName(string imported)
    {
        var file = VersionedSo.Replace(Path.GetFileName(imported.Replace('\\', '/')), ".so");
        foreach (var ext in NativeExtensions)
        {
            if (file.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                file = file[..^ext.Length];
                break;
            }
        }

        return file.StartsWith("lib", StringComparison.Ordinal) && file.Length > 3 ? file[3..] : file;
    }

    static readonly string[] NativeExtensions = [".so", ".dll", ".dylib"];

    /// <summary>A versioned shared object's suffix: ".so.1", ".so.1.2.3".</summary>
    static readonly Regex VersionedSo = new(@"\.so(?:\.\d+)+$", RegexOptions.IgnoreCase);

    /// <summary>Whether <paramref name="file"/> is a build of the native library <paramref name="name"/> for any
    /// platform: duckdb.dll, libduckdb.so, libduckdb.so.1, libduckdb.dylib.</summary>
    static bool IsLibrary(string file, string name)
    {
        foreach (var stem in new[] { name, "lib" + name })
        {
            if (file.StartsWith(stem, StringComparison.OrdinalIgnoreCase) && file.Length > stem.Length)
            {
                var rest = file[stem.Length..];
                if (NativeExtensions.Any(e => rest.Equals(e, StringComparison.OrdinalIgnoreCase))
                    || rest.StartsWith(".so.", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Whether a file is a .NET assembly: SkiaSharp.dll is the managed half of a package whose native library
    /// is libSkiaSharp.</summary>
    static bool IsManaged(string file)
    {
        if (!file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            using var pe = new PEReader(File.OpenRead(file));
            return pe.HasMetadata;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return false;
        }
    }

    /// <summary>The copies of a native library under <paramref name="folder"/> that <paramref name="wanted"/> takes, its
    /// runtimes/ included; none when it can't be read.</summary>
    static IEnumerable<string> CopiesOf(string name, string folder, Func<string, bool> wanted)
    {
        if (!Directory.Exists(folder))
        {
            return [];
        }

        try
        {
            return Directory.EnumerateFiles(folder, "*", NativeSearch)
                .Where(f => IsLibrary(Path.GetFileName(f), name) && !IsManaged(f) && wanted(f))
                .Order(StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    static readonly EnumerationOptions NativeSearch = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        MaxRecursionDepth = 8,
    };

    /// <summary>A copy of the library in the folder of the test project or of a project it references, outside the
    /// test output: what a build step fetched or unpacked there.</summary>
    /// <remarks>A copy under an obj/ or other folder comes before one in a bin/ folder: the build step's own copy
    /// names the cause, where a plain build's output only shows that a second build deployed it. Then the copy for the
    /// running RID (runtimes/linux-x64/) before those for others. Whether a copy is in a bin/ folder is read below its
    /// project's folder: a checkout at ~/bin/repo puts "bin" in every path. Where paths ignore case, a Bin/ folder is
    /// the same bin/ folder.</remarks>
    static (string Path, bool InBin)? FetchedCopy(string name, Func<string, bool> wanted, string testsProject,
        string testOutput, StringComparer paths)
    {
        var output = Path.GetFullPath(testOutput);
        return ProjectDiscovery.ReferenceClosure([Path.GetFullPath(testsProject)], built: true)
            .Select(p => Path.GetDirectoryName(Path.GetFullPath(p))!)
            .Distinct(PathCanon.Comparer)
            .SelectMany(folder => CopiesOf(name, folder, wanted)
                .Select(f => (Path: f, Below: Segments(Path.GetRelativePath(folder, f)))))
            .Where(f => !Under(f.Path, output))
            .Select(f => (f.Path, InBin: f.Below.Contains("bin", paths),
                ForRid: f.Below.Contains(RuntimeInformation.RuntimeIdentifier, StringComparer.OrdinalIgnoreCase)))
            .OrderBy(f => f.InBin)
            .ThenBy(f => !f.ForRid)
            .Select(f => ((string Path, bool InBin)?)(f.Path, f.InBin))
            .FirstOrDefault();

        static bool Under(string path, string folder) =>
            Path.GetRelativePath(folder, path) is var rel && !Path.IsPathRooted(rel) && rel != ".."
            && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    static string[] Segments(string path) => path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>"  499 of 501 failures are [Integration] tests": a leading [tag] or a class that at least four in five
    /// of the listed failures share. Null when none does, or when the report already names every failure.</summary>
    /// <param name="failed">The failed tests the worker listed (the first <see cref="RunSink.MaxFailedUids"/>).</param>
    internal static string? SharedGroup(IReadOnlyList<FailedTest> failed, int failedCount, int named)
    {
        if (failedCount <= named || failed.Count == 0)
        {
            return null;
        }

        var groups = failed.Where(f => f.Class is { Length: > 0 })
            .GroupBy(f => f.Class!, StringComparer.Ordinal)
            .Select(g => (Key: g.Key, Tests: g.Count(), IsClass: true))
            .Concat(failed.Select(f => Tag(f.Name))
                .OfType<string>()
                .GroupBy(t => t, StringComparer.Ordinal)
                .Select(g => (Key: g.Key, Tests: g.Count(), IsClass: false)))
            // The class first on a tie: it is what --exclude-test-class takes.
            .OrderByDescending(g => g.Tests)
            .ThenByDescending(g => g.IsClass)
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
        if (groups is not [var top, ..] || top.Tests * 5 < failed.Count * 4)
        {
            return null;
        }

        var share = failed.Count == failedCount
            ? top.Tests == failedCount ? $"all {failedCount} failures" : $"{top.Tests} of {failedCount} failures"
            : top.Tests == failed.Count
                ? $"all of the first {failed.Count} of {failedCount} failures"
                : $"{top.Tests} of the first {failed.Count} of {failedCount} failures";
        return top.IsClass
            ? $"  {share} are in {top.Key} (--exclude-test-class {ProjectPicker.Quote(top.Key)})"
            : $"  {share} are {top.Key} tests";
    }

    /// <summary>A display name's leading "[Integration]", the tag a suite names a kind of test by.</summary>
    static string? Tag(string name) => LeadingTag.Match(name) is { Success: true } m ? m.Value : null;

    static readonly Regex LeadingTag = new(@"^\[[^\[\]]{1,40}\]");

    /// <summary>The coverage pass's failed tests (<c>.failed</c>), each with its display name and class; none when the
    /// worker wrote no list or it can't be read.</summary>
    internal static List<FailedTest> ReadFailed(string covFile)
    {
        try
        {
            if (!File.Exists(covFile + ".failed"))
            {
                return [];
            }

            var rows = File.ReadLines(covFile + ".failed")
                .Where(l => l.Length > 0)
                .Select(l => l.Split('\t', 2))
                .ToList();
            var coverage = CoverageMap.Load(covFile);
            return
            [
                .. rows.Select(row =>
                {
                    var name = coverage.Names.NameOf(row[0]);
                    return new FailedTest(name, ClassOf(row[0], row.Length > 1 ? row[1] : "", name, coverage));
                }),
            ];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            return [];
        }
    }

    /// <summary>The class its host gave a failed test, else one read off a qualified name. Not off a tagged one:
    /// "[Integration] Server.start" is no class, and an exclusion of "[Integration] Server" matches nothing.</summary>
    static string? ClassOf(string uid, string listed, string name, CoverageData coverage)
    {
        if ((listed.Length > 0 ? listed : coverage.Classes.GetValueOrDefault(uid)) is { Length: > 0 } given)
        {
            return TestSelection.Normalize(given);
        }

        if (Tag(name) is null)
        {
            return WarmTimeShare.ClassOf(uid, coverage);
        }

        return Tag(uid) is null && TestSelection.ClassOfQualifiedName(uid) is { } cls
            ? TestSelection.Normalize(cls)
            : null;
    }

    static List<string>? ReadLines(string file)
    {
        try
        {
            return File.Exists(file) ? [.. File.ReadLines(file)] : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
