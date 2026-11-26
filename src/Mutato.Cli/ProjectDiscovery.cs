using System.Xml.Linq;

namespace Mutato.Cli;

// Zero-config first-run UX: when the user runs `mutato` in a repo with no --project /
// --tests / --tests-project and no config, find the obvious (target, test) csproj pair.
//
// Heuristics, cheapest-signal-first:
//   * a project is a TEST project if it sets <IsTestProject>true</IsTestProject>, or
//     references a known test framework package, or its name ends in Test/Tests.
//   * the target is the test project's single non-test ProjectReference (unless a test
//     project is named exactly for a target and that one isn't); failing that,
//     the single non-test project in the tree. A suite named exactly for a target it reaches
//     only through that reference ("Foo.Tests" -> Foo.DI -> Foo) is paired with the named
//     target instead (#570).
//   * a benchmark or sample project (Foo.Benchmarks, Samples) is never auto-picked as the suite,
//     and any pair with one on either side ranks last (#614).
// Anything ambiguous → no auto-selection. Discover() prints the candidates and gives up;
// Analyze() hands back a ranked shortlist so `mutato init` can offer them (see ProjectPicker).
public static class ProjectDiscovery
{
    public sealed record Pair(string Project, string TestsProject);

    /// <summary>A plausible pair that auto-selection did NOT commit to, with the signals that
    /// make it plausible ("sole reference · name match") and a score to rank it by. Produced by
    /// <see cref="Analyze"/> so an interactive caller can offer a choice instead of a dead end.</summary>
    public sealed record Candidate(Pair Pair, string Reason, int Score);

    /// <summary>What discovery saw. Exactly one of <see cref="Auto"/> (an unambiguous pair) or
    /// <see cref="Error"/> (nothing to work with) is set; when both are null the tree is ambiguous
    /// and <see cref="Candidates"/> is the ranked shortlist to choose from.</summary>
    public sealed record Analysis(
        Pair? Auto,
        IReadOnlyList<Candidate> Candidates,
        IReadOnlyList<string> Tests,
        IReadOnlyList<string> Targets,
        string? Error);

    static readonly string[] TestPackagePrefixes =
        ["xunit", "TUnit", "MSTest", "NUnit", "Microsoft.NET.Test.Sdk", "Expecto", "YoloDev.Expecto"];

    // Test-project name suffixes, longest-first: stripping one off a test project's name should
    // leave the target's name ("Polly.Core.Tests" -> "Polly.Core").
    static readonly string[] TestNameSuffixes =
        [".UnitTests", ".IntegrationTests", ".AcceptanceTests", ".FunctionalTests", ".Specs", ".Tests", ".Test",
         "UnitTests", "IntegrationTests", "AcceptanceTests", "FunctionalTests", "Specs", "Tests", "Test"];

    // Name segments that mark a project as something other than a library or its suite: a benchmark
    // or sample app references the library, and may reference xunit too, so neither the reference
    // nor the test-framework check tells it apart (#614: Superpower.Benchmarks, YamlDotNet.Samples,
    // Parlot's Samples and Parlot.Benchmarks).
    static readonly string[] HarnessNameEndings =
        ["Benchmark", "Benchmarks", "Sample", "Samples", "Example", "Examples", "Demo", "Demos"];

    // Below any score the other signals can add up to, so such a pair always ranks after the rest.
    const int HarnessPenalty = 1000;

    // Cross-product ceiling for the name-blind fallback: below it, offering every target beats
    // offering none; above it the list stops being a shortlist and the user is better served by
    // picking the two sides separately.
    const int FallbackTargetCeiling = 8;

    public static Pair? Discover(string root, TextWriter err)
    {
        var analysis = Analyze(root);
        if (analysis.Error is { } error)
        {
            err.WriteLine(error);
            return null;
        }
        if (analysis.Auto is { } pair)
        {
            return pair;
        }

        err.WriteLine(
            "could not auto-select a project/test pair — specify --project and --tests-project (or a config). Candidates:");
        foreach (var t in analysis.Tests)
        {
            err.WriteLine($"    test  : {Rel(root, t)}");
        }

        foreach (var t in analysis.Targets)
        {
            err.WriteLine($"    target: {Rel(root, t)}");
        }

        return null;
    }

    /// <summary>
    /// The full picture behind <see cref="Discover"/>: the same auto-selection rules, plus — when
    /// they don't settle it — a ranked shortlist of pairs and the raw test/target lists. Split out
    /// so `mutato init` can offer the choice interactively rather than print a dead end.
    /// </summary>
    public static Analysis Analyze(string root)
    {
        // C# and F# projects participate identically — the XML heuristics below are
        // format-agnostic, and the pipeline instruments .fsproj targets via fsc-mutato.
        var projects = FindProjects(root).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        if (projects.Count == 0)
        {
            return new Analysis(null, [], [], [], $"no .csproj/.fsproj found under {root}");
        }

        // IsTestProject re-parses the XML each call and every project is classified several
        // times over (once per list, once per ProjectReference) — memoize for the whole analysis.
        var isTestCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        bool IsTest(string p) => isTestCache.TryGetValue(p, out var v) ? v : isTestCache[p] = IsTestProject(p);

        var tests = projects.Where(IsTest).ToList();
        var targets = projects.Where(p => !IsTest(p)).ToList();
        if (tests.Count == 0)
        {
            return new Analysis(null, [], [], targets, $"no test project found under {root}");
        }

        var refsByTest = tests.ToDictionary(
            t => t,
            t => ProjectRefs(t).Where(r => !IsTest(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            StringComparer.OrdinalIgnoreCase);

        // Prefer a test project that references exactly one non-test project, or the target its
        // name points at through that reference (#570: FluentValidation.Tests references only
        // FluentValidation.DependencyInjectionExtensions, which references FluentValidation).
        // A benchmark or sample app with xunit in it is no suite to auto-pick (#614: Superpower.Benchmarks
        // beside Superpower.Tests); it still reaches the shortlist, last.
        var pairs = tests
            .Where(t => refsByTest[t].Count == 1 && !IsHarnessNamed(t))
            .Select(t => new Pair(NamedTargetBehind(t, refsByTest[t][0], targets) ?? refsByTest[t][0], t))
            .ToList();
        // ...unless some test project is named exactly for a target and this pair isn't: then the
        // sole reference is as likely a harness (#390: a console stress app called
        // Kevlar.StressTests beside Kevlar.Tests), or a sibling of the target the suite is named
        // for (#570), and the ranked shortlist beats a silent wrong pick.
        if (pairs is [var sole]
            && (ExactNameMatch(sole.TestsProject, sole.Project)
                || !tests.Any(t => targets.Any(g => ExactNameMatch(t, g)))))
        {
            return new Analysis(sole, [], tests, targets, null);
        }

        // Several candidates: a test project that opted into the hooks package
        // (Mutato.Testing) is the strongest signal the user means THAT one.
        if (pairs.Count > 1 && pairs.Where(p => HasHooksPackage(p.TestsProject)).ToList() is [var opted])
        {
            return new Analysis(opted, [], tests, targets, null);
        }

        // Otherwise the single-test / single-target shape.
        if (pairs.Count == 0 && tests.Count == 1 && targets.Count == 1 && !IsHarnessNamed(tests[0]))
        {
            return new Analysis(new Pair(targets[0], tests[0]), [], tests, targets, null);
        }

        return new Analysis(null, Rank(tests, targets, refsByTest), tests, targets, null);
    }

    // Turn the ambiguous tree into a ranked shortlist of (target, tests) pairs. Every pair carries
    // the signals that put it there, so the list explains itself rather than asking the user to
    // re-derive the repo layout from two flat lists of paths.
    static List<Candidate> Rank(
        List<string> tests, List<string> targets, Dictionary<string, List<string>> refsByTest)
    {
        var candidates = new List<Candidate>();
        foreach (var test in tests)
        {
            var refs = refsByTest[test];
            var hooks = HasHooksPackage(test);

            // A test project with project references tells us its own answer, plus whatever target
            // its name points at (#570: it may reach that one only through a sibling); one without
            // (it consumes the target as a package, or the reference is conditioned out) falls back
            // to the name, and only to the whole target list in a repo small enough for that to help.
            var pool = refs.Count > 0
                ? refs.Union(targets.Where(t => ExactNameMatch(test, t)), StringComparer.OrdinalIgnoreCase).ToList()
                : targets.Where(t => NameMatches(test, t)).ToList() is { Count: > 0 } named
                    ? named
                    : targets.Count <= FallbackTargetCeiling ? targets : [];
            var reach = pool.Count > refs.Count ? ReferenceClosure(refs) : null;

            foreach (var target in pool)
            {
                var why = new List<string>();
                var score = 0;
                var direct = refs.Contains(target, StringComparer.OrdinalIgnoreCase);
                if (hooks)
                {
                    score += 40;
                    why.Add("hooks package");
                }
                if (direct && refs.Count == 1)
                {
                    score += 30;
                    why.Add("sole reference");
                }
                else if (direct)
                {
                    score += 18;
                    why.Add("referenced");
                }
                // An exact name ("Kevlar.Tests" -> "Kevlar") outranks a sole reference plus a
                // prefix, even with no reference at all (a suite consuming the target as a
                // package): a harness can reference one project too, but rarely carries the
                // target's own name (#390).
                if (ExactNameMatch(test, target))
                {
                    score += 50;
                    why.Add("name match");
                }
                else if (NameMatches(test, target))
                {
                    score += 15;
                    why.Add("name prefix");
                }
                // Built against it, just not named in the test project's own references.
                if (!direct && reach?.Contains(target) == true)
                {
                    score += 10;
                    why.Add("indirect reference");
                }
                // Still offered, so a repo whose only suite is a benchmark can pick it, but last.
                if (IsHarnessNamed(test) || IsHarnessNamed(target))
                {
                    score -= HarnessPenalty;
                    why.Add("benchmark/sample project");
                }

                candidates.Add(new Candidate(
                    new Pair(target, test),
                    why.Count > 0 ? string.Join(" · ", why) : "same repo",
                    score));
            }
        }

        return candidates
            .OrderByDescending(c => c.Score)
            .ThenBy(c => Path.GetFileNameWithoutExtension(c.Pair.Project), StringComparer.OrdinalIgnoreCase)
            // Among one target's suites the plainest name is the main one: Kevlar.Tests before
            // Kevlar.IntegrationTests.
            .ThenBy(c => Path.GetFileNameWithoutExtension(c.Pair.TestsProject).Length)
            .ThenBy(c => Path.GetFileNameWithoutExtension(c.Pair.TestsProject), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // "Superpower.Benchmarks", "samples", "ParserBenchmarks": a dotted segment of the name that is one
    // of HarnessNameEndings, in any case, or ends in one as a capitalized word ("Resample" doesn't).
    static bool IsHarnessNamed(string project) =>
        Path.GetFileNameWithoutExtension(project).Split('.').Any(segment => HarnessNameEndings.Any(e =>
            segment.Equals(e, StringComparison.OrdinalIgnoreCase) || segment.EndsWith(e, StringComparison.Ordinal)));

    // "Polly.Core.Tests" names "Polly.Core". Also accepts the looser prefix form so
    // "Polly.Core.Tests.Something" still points at "Polly.Core".
    static bool NameMatches(string testsProject, string targetProject)
    {
        var test = Path.GetFileNameWithoutExtension(testsProject);
        var target = Path.GetFileNameWithoutExtension(targetProject);
        return ExactNameMatch(testsProject, targetProject)
            || (test.Length > target.Length && test.StartsWith(target, StringComparison.OrdinalIgnoreCase));
    }

    // The strict form: stripping a test suffix leaves exactly the target's name.
    static bool ExactNameMatch(string testsProject, string targetProject)
    {
        var test = Path.GetFileNameWithoutExtension(testsProject);
        var target = Path.GetFileNameWithoutExtension(targetProject);
        foreach (var suffix in TestNameSuffixes)
        {
            if (test.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                && test[..^suffix.Length].Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    static bool IsTestProject(string csproj)
    {
        try
        {
            var doc = XDocument.Load(csproj);
            if (doc.Descendants().Any(e => e.Name.LocalName == "IsTestProject"
                    && e.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            var refs = doc.Descendants()
                .Where(e => e.Name.LocalName is "PackageReference")
                .Select(e => (string?)e.Attribute("Include") ?? "");
            if (refs.Any(r => TestPackagePrefixes.Any(p => r.StartsWith(p, StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }
        }
        catch { /* fall through to the name heuristic */ }
        var name = Path.GetFileNameWithoutExtension(csproj);
        return name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("Test", StringComparison.OrdinalIgnoreCase);
    }

    // The target for a known test project: its single non-test ProjectReference, or the project
    // named for the suite behind it (#570). (Used when only --tests-project is given, e.g. by the
    // hooks package's /t:Mutate target, which runs from the test project's own directory.)
    public static string? TargetForTests(string testsProject)
    {
        if (ProjectRefs(testsProject).Where(r => !IsTestProject(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            is not [var only])
        {
            return null;
        }
        var behind = ReferenceClosure([only]).Where(p => !IsTestProject(p)).ToList();
        return NamedTargetBehind(testsProject, only, behind) ?? only;
    }

    /// <summary>
    /// The suites a run given targets but no suites takes (ADR 0002): every test project under <paramref name="root"/>
    /// that reaches one of <paramref name="targets"/> and is named for one it reaches ("Foo.Tests" -> Foo) or
    /// references one directly. A benchmark or sample project is never taken, as discovery never picks one (#614).
    /// In the order they sweep in: a suite named for a target that other targets of the run depend on first, then the
    /// rest named for one, then those that only reference one, each by path.
    /// </summary>
    public static IReadOnlyList<string> SuitesFor(IReadOnlyList<string> targets, string root)
    {
        var wanted = targets.Select(PathCanon.Full).ToHashSet(PathCanon.Comparer);

        HashSet<string> Reach(string project) =>
            ReferenceClosure([project]).Select(PathCanon.Full).Where(wanted.Contains).ToHashSet(PathCanon.Comparer);

        // How many other targets of the run depend on each: the suite named for the most-depended-on sweeps first.
        var dependents = wanted.ToDictionary(t => t, _ => 0, PathCanon.Comparer);
        foreach (var t in wanted)
        {
            foreach (var dep in Reach(t).Where(d => !PathCanon.Comparer.Equals(d, t)))
            {
                dependents[dep]++;
            }
        }

        var found = new List<(string Suite, bool Named, int Dependents)>();
        foreach (var project in FindProjects(root))
        {
            if (!IsTestProject(project) || IsHarnessNamed(project))
            {
                continue;
            }
            var reach = Reach(project);
            if (reach.Count == 0)
            {
                continue;
            }
            var named = reach.Where(t => ExactNameMatch(project, t)).ToList();
            var direct = ProjectRefs(project).Select(PathCanon.Full).Any(wanted.Contains);
            if (named.Count > 0 || direct)
            {
                found.Add((PathCanon.Full(project), named.Count > 0,
                    named.Count > 0 ? named.Max(t => dependents[t]) : 0));
            }
        }
        return found
            .OrderBy(f => f.Named ? 0 : 1)
            .ThenByDescending(f => f.Dependents)
            .ThenBy(f => f.Suite, StringComparer.Ordinal)
            .Select(f => f.Suite)
            .Distinct(PathCanon.Comparer)
            .ToList();
    }

    // The one target among <paramref name="targets"/> that <paramref name="testsProject"/> is named
    // exactly for and reaches only through <paramref name="soleRef"/> ("FluentValidation.Tests" ->
    // FluentValidation.DependencyInjectionExtensions -> FluentValidation), or null. A suite named for
    // the project it builds against tests that project; the sibling in between is how it gets there.
    static string? NamedTargetBehind(string testsProject, string soleRef, IEnumerable<string> targets)
    {
        if (ExactNameMatch(testsProject, soleRef))
        {
            return null;
        }
        var named = targets.Where(t => ExactNameMatch(testsProject, t)).ToList();
        if (named.Count == 0)
        {
            return null;
        }
        var reach = ReferenceClosure([soleRef]);
        return named.Where(reach.Contains).ToList() is [var only] ? only : null;
    }

    // Every project reachable through ProjectReferences from <paramref name="roots"/>, roots
    // included. Test projects are walked like any other: the callers filter by role.
    internal static HashSet<string> ReferenceClosure(IEnumerable<string> roots)
    {
        // As the platform compares paths: on Linux two references that differ in case are two projects.
        var seen = new HashSet<string>(PathCanon.Comparer);
        var pending = new Stack<string>(roots);
        while (pending.TryPop(out var p))
        {
            if (seen.Add(p))
            {
                foreach (var r in ProjectRefs(p))
                {
                    pending.Push(r);
                }
            }
        }
        return seen;
    }

    // Opted into mutation testing: references the Mutato.Testing hooks package
    // (whose buildTransitive props set MutatoAttached=true; reading the
    // PackageReference from the XML avoids an MSBuild evaluation here).
    public static bool HasHooksPackage(string csproj)
    {
        try
        {
            return XDocument.Load(csproj).Descendants()
                .Where(e => e.Name.LocalName == "PackageReference")
                .Any(e => string.Equals((string?)e.Attribute("Include"), "Mutato.Testing",
                    StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    // A test project can pin which TFM of a multi-target ProjectReference it consumes, via
    // SetTargetFramework / AdditionalProperties / Properties metadata carrying
    // "TargetFramework=<tfm>" (e.g. AesExtra's UnitTests reference AdditionalProperties=
    // "TargetFramework=netstandard2.0" against a netstandard2.0;net8.0 lib). Return that
    // pinned TFM for the reference to <targetProject>, or null. mutato honours it over the
    // library's max so the instrumented obj path matches what the test actually builds — else
    // it derives a phantom obj/<max>/ path, leaves the real (pinned) assembly up-to-date, and
    // the target's Csc is skipped -> "no mutant catalog" (#78).
    public static string? PinnedTargetTf(string testsProject, string targetProject)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Load(testsProject);
        }
        catch
        {
            return null;
        }

        var dir = Path.GetDirectoryName(testsProject)!;
        var wanted = Path.GetFullPath(targetProject);
        foreach (var e in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
        {
            if ((string?)e.Attribute("Include") is not { } inc)
            {
                continue;
            }

            var refPath = Path.GetFullPath(Path.Combine(dir, inc.Replace('\\', Path.DirectorySeparatorChar)));
            if (!string.Equals(refPath, wanted, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // The TFM-carrying property can be an attribute or a child element.
            foreach (var meta in new[] { "SetTargetFramework", "AdditionalProperties", "Properties" })
            {
                var raw = (string?)e.Attribute(meta)
                    ?? (string?)e.Elements().FirstOrDefault(c => c.Name.LocalName == meta);
                if (TfmFromProps(raw) is { } tfm)
                {
                    return tfm;
                }
            }
        }

        return null;
    }

    // Pull "TargetFramework=<tfm>" out of a ';'-separated MSBuild property string.
    static string? TfmFromProps(string? props) =>
        props?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Split('=', 2))
            .Where(kv => kv.Length == 2 && kv[0].Trim().Equals("TargetFramework", StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv[1].Trim())
            .FirstOrDefault(t => t.Length > 0);

    static IEnumerable<string> ProjectRefs(string csproj)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Load(csproj);
        }
        catch
        {
            yield break;
        }
        var dir = Path.GetDirectoryName(csproj)!;
        foreach (var e in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
        {
            if ((string?)e.Attribute("Include") is { } inc)
            {
                yield return Path.GetFullPath(Path.Combine(dir, inc.Replace('\\', Path.DirectorySeparatorChar)));
            }
        }
    }

    // Build output (and npm's tree, which can be vast) never holds a project the user means.
    static readonly HashSet<string> SkippedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "obj",
        "node_modules"
    };

    /// <summary>
    /// Every .csproj/.fsproj in the repo rooted at <paramref name="root"/>, and only that repo: the walk
    /// doesn't descend into dot-directories (.git, .vs, .claude/worktrees, .worktrees) or into a
    /// directory that holds its own .git — a linked worktree, a submodule or a nested clone. A repo
    /// with a few worktrees checked out beneath it otherwise offers every project once per worktree.
    /// </summary>
    internal static IEnumerable<string> FindProjects(string root)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var dir))
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.*proj", options))
            {
                if (file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase))
                {
                    yield return file;
                }
            }

            foreach (var sub in Directory.EnumerateDirectories(dir, "*", options))
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith('.') || SkippedDirs.Contains(name)
                    || new DirectoryInfo(sub).LinkTarget is not null
                    || Path.Exists(Path.Combine(sub, ".git")))
                {
                    continue;
                }

                pending.Push(sub);
            }
        }
    }

    static string Rel(string root, string p) => Path.GetRelativePath(root, p);
}
