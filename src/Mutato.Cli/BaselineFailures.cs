using System.Text.RegularExpressions;

namespace Mutato.Cli;

/// <summary>
/// What a red baseline's failures have in common, said under the first few (#828). SageFs's integration tests start the
/// SageFs host from its conventional output path, bin/Debug/net11.0/SageFs; mutato builds every project into
/// bin/mutato-Debug/, so on a fresh clone 501 tests failed, and the report named 7 of them with no word on why. Two
/// lines would have pointed at the cause: that the failures name a bin/&lt;config&gt;/ path mutato built elsewhere, and
/// that nearly all of them are [Integration] tests.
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

        if (isolated && ReadLines(covFile + ".fail") is { Count: > 0 } failures
            && OutputRedirectHint(failures, configuration, relativeTo, testsProject, workingDirectory) is { } hint)
        {
            lines.Add(hint);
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
