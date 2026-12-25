using System.Xml.Linq;
using Mutato.Cli.Infra;

namespace Mutato.Cli.Setup;

// Zero-config first-run UX: when the user runs `mutato` in a repo with no --project /
// --tests / --test-project and no config, find the obvious (target, test) csproj pair.
//
// Heuristics, cheapest-signal-first:
//   * a project is a TEST project if it sets <IsTestProject>true</IsTestProject>, or
//     references a known test framework package, or its name ends in Test/Tests. One only named
//     so, whose build brings in no test framework, is offered as neither suite nor target.
//   * the target is the test project's single non-test ProjectReference (unless a test
//     project is named exactly for a target and that one isn't); failing that,
//     the single non-test project in the tree. A suite named exactly for a target it reaches
//     only through that reference ("Foo.Tests" -> Foo.DI -> Foo) is paired with the named
//     target instead.
//   * a benchmark, sample or test-helper project (Foo.Benchmarks, Samples, Foo.Testing, any project
//     under a samples/, playground/, docs/, fixtures/, scripts/ or testdata/ folder of the repo, or
//     one the root solution leaves out) is never auto-picked as the suite, and any pair
//     with one on either side ranks last. A pair whose suite references no project (it takes
//     the target as a package) ranks after every pair whose suite does, and is never a default.
//   * a tie between targets a suite references alike goes to the one the rest of the repo builds on most, then to the
//     one with the most source; a sole reference settles no pair when a suite with more source references that
//     target too.
// Anything ambiguous → no auto-selection. Discover() prints the candidates and gives up (a run takes what `mutato init
// --yes` would set up instead, ProjectPicker.ForRun);
// Analyze() hands back a ranked shortlist so `mutato init` can offer them (see ProjectPicker).
internal static class ProjectDiscovery
{
    public sealed record Pair(string Project, string TestsProject);

    /// <summary>A plausible pair that auto-selection did NOT commit to, with the signals that
    /// make it plausible ("sole reference · name match") and a score to rank it by. Produced by
    /// <see cref="Analyze"/> so an interactive caller can offer a choice instead of a dead end.
    /// <see cref="NoReference"/>: the suite references no project, so its build compiles nothing to mutate; offered,
    /// for a reference discovery can't read, but never taken by default.</summary>
    public sealed record Candidate(Pair Pair, string Reason, int Score, bool NoReference = false);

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

    // Packages under a framework's name that run no test: its assertion library or its analyzers, each with any
    // ".something" below it (xunit.v3.assert.source). A project referencing only these is no suite.
    static readonly string[] NonFrameworkPackages =
        [
            "xunit.assert",
            "xunit.v3.assert",
            "xunit.analyzers",
            "TUnit.Assertions",
            "NUnit.Analyzers",
            "MSTest.Analyzers"
        ];

    // A package (or SDK) that brings a test framework or its runner in: of a literal list ("xunit.assert;xunit.v3"), any
    // one of them, as MSBuild splits an Include on ';'.
    static bool IsFrameworkPackage(string? include) =>
        include?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(n =>
            TestPackagePrefixes.Any(p => n.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            && !NonFrameworkPackages.Any(x => n.Equals(x, StringComparison.OrdinalIgnoreCase)
                || n.StartsWith(x + ".", StringComparison.OrdinalIgnoreCase))) == true;

    // Test-project name suffixes, longest-first: stripping one off a test project's name should
    // leave the target's name ("Foo.Core.Tests" -> "Foo.Core").
    static readonly string[] TestNameSuffixes =
        [".UnitTests", ".IntegrationTests", ".AcceptanceTests", ".FunctionalTests", ".Specs", ".Tests", ".Test",
         "UnitTests", "IntegrationTests", "AcceptanceTests", "FunctionalTests", "Specs", "Tests", "Test"];

    // Name segments that mark a project as something other than a library or its suite: a benchmark
    // or sample app references the library, and may reference xunit too, so neither the reference
    // nor the test-framework check tells it apart.
    static readonly string[] HarnessNameEndings =
        ["Benchmark", "Benchmarks", "Sample", "Samples", "Example", "Examples", "Demo", "Demos"];

    // Below any score the other signals can add up to, so such a pair always ranks after the rest.
    const int HarnessPenalty = 1000;

    // Above what a pair can gain with no reference (hooks package and name match, 90) less the least a referenced
    // pair scores (18); below HarnessPenalty, so a harness pair still ranks after a package-consuming one.
    const int NoReferencePenalty = 100;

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
            "could not auto-select a project/test pair — specify --project and --test-project (or a config). Candidates:");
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
    /// Why no pair of <paramref name="candidates"/> is a default, when no suite of theirs reaches a project: each
    /// likely takes what it tests as a package, so its build compiles nothing to mutate. Null when one reaches
    /// a project, or there are none.
    /// </summary>
    public static string? NoReferenceReason(IReadOnlyList<Candidate> candidates) =>
        candidates.Count == 0 || candidates.Any(c => !c.NoReference)
            ? null
            : PackageSuitesReason(candidates.Select(c => c.Pair.TestsProject));

    /// <summary>
    /// As <see cref="NoReferenceReason(IReadOnlyList{Candidate})"/> for a whole analysis: also when there is no pair to
    /// offer at all (a suite named for none of more targets than the name-blind fallback lists), if every suite it
    /// found references no project.
    /// </summary>
    public static string? NoReferenceReason(Analysis analysis) =>
        analysis.Candidates.Count > 0
            ? NoReferenceReason(analysis.Candidates)
            : analysis.Tests.Count > 0 && !analysis.Tests.Any(ReachesAProject)
                ? PackageSuitesReason(analysis.Tests)
                : null;

    // What discovery saw, a suite with no project reference it can read, and the likely cause; not a verdict, as a
    // reference from an import discovery doesn't read looks the same.
    static string PackageSuitesReason(IEnumerable<string> testsProjects)
    {
        var suites = testsProjects.Select(Path.GetFileNameWithoutExtension).OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var (who, cause) = suites is [var one]
            ? (one, "it may take what it tests as a package, and then its build compiles")
            : ($"{string.Join(", ", suites[..^1])} or {suites[^1]}",
                "they may take what they test as packages, and then their builds compile");
        return $"found no project reference from {who} to a target project here: {cause} nothing to mutate. Pass "
            + "--project and --test-project for a test project that references the target";
    }

    // Whether a suite reaches any project not named like a suite through references that take its output, as a suite
    // can reach its library through a framework-free Shared.Tests: one that reaches none takes what it
    // tests as a package, as far as discovery can tell. A build-order edge (ReferenceOutputAssembly="false") is no
    // reach.
    static bool ReachesAProject(string testsProject) =>
        ReferenceClosure(ProjectRefs(testsProject)).Any(p => !IsTestProject(p));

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
        // Keyed by path as the platform compares paths: on Linux two test projects that differ only in case are two.
        var isTestCache = new Dictionary<string, bool>(PathCanon.Comparer);

        bool IsTest(string p) => isTestCache.TryGetValue(p, out var v) ? v : isTestCache[p] = IsTestProject(p);

        // A project only named like a suite is neither: it deploys no test runner, and its name says it isn't the
        // library.
        var tests = projects.Where(p => IsTest(p) && HasTestFramework(p)).ToList();
        var targets = projects.Where(p => !IsTest(p)).ToList();
        if (tests.Count == 0)
        {
            return new Analysis(null, [], [], targets, $"no test project found under {root}");
        }

        var refsByTest = tests.ToDictionary(
            t => t,
            t => ProjectRefs(t).Where(r => !IsTest(r)).Distinct(PathCanon.Comparer).ToList(),
            PathCanon.Comparer);
        var harness = new Harnesses(root);

        // Prefer a test project that references exactly one non-test project, or the target its
        // name points at through that reference. A benchmark or sample app with xunit in it is no suite to
        // auto-pick; it still reaches the shortlist, last. Nor is a pair whose target is a harness
        // (Foo.Testing.Acceptance, whose sole reference is the Foo.Testing helper).
        var pairs = tests
            .Where(t => refsByTest[t].Count == 1 && !harness.Contains(t))
            .Select(t => new Pair(NamedTargetBehind(t, refsByTest[t][0], targets) ?? refsByTest[t][0], t))
            .Where(p => !harness.Contains(p.Project))
            .ToList();
        // ...unless some test project is named exactly for a target and this pair isn't: then the
        // sole reference is as likely a harness (a console stress app called Foo.StressTests beside
        // Foo.Tests), or a sibling of the target the suite is named for, and the ranked shortlist beats a
        // silent wrong pick. Nor when a suite with more source references the target too: then the sole
        // reference says nothing over the other suite's.
        if (pairs is [var sole]
            && (ExactNameMatch(sole.TestsProject, sole.Project)
                || (!tests.Any(t => targets.Any(g => ExactNameMatch(t, g)))
                    && !tests.Any(t => !PathCanon.Comparer.Equals(t, sole.TestsProject) && !harness.Contains(t)
                        && refsByTest[t].Contains(sole.Project, PathCanon.Comparer)
                        && SourceSize(t) > SourceSize(sole.TestsProject)))))
        {
            return new Analysis(sole, [], tests, targets, null);
        }

        // Several candidates: a test project that opted into the hooks package
        // (Mutato.Testing) is the strongest signal the user means THAT one.
        if (pairs.Count > 1 && pairs.Where(p => HasHooksPackage(p.TestsProject)).ToList() is [var opted])
        {
            return new Analysis(opted, [], tests, targets, null);
        }

        // Otherwise the single-test / single-target shape, where the suite references a project: one that references
        // none takes the target as a package, and its build compiles nothing to mutate.
        if (pairs.Count == 0 && tests.Count == 1 && targets.Count == 1 && !harness.Contains(tests[0])
            && !harness.Contains(targets[0]) && ReachesAProject(tests[0]))
        {
            return new Analysis(new Pair(targets[0], tests[0]), [], tests, targets, null);
        }

        return new Analysis(null, Rank(harness, tests, targets, refsByTest), tests, targets, null);
    }

    // Turn the ambiguous tree into a ranked shortlist of (target, tests) pairs. Every pair carries
    // the signals that put it there, so the list explains itself rather than asking the user to
    // re-derive the repo layout from two flat lists of paths.
    // <paramref name="builders"/>: the projects whose references count toward a tie (Dependents), when not
    // <paramref name="targets"/>: the whole repo's, for suites the user named, whose targets are only what they reach.
    static List<Candidate> Rank(
        Harnesses harness, List<string> tests, List<string> targets, Dictionary<string, List<string>> refsByTest,
        Func<IEnumerable<string>>? builders = null)
    {
        var candidates = new List<Candidate>();
        var sizes = new Dictionary<string, long>(PathCanon.Comparer);
        Dictionary<string, HashSet<string>>? builtOn = null;

        // How many of the repo's other projects build on the pair's target: those that reach it, less test and harness
        // projects and the suite's own references, as a layering inside what the suite references says which is the
        // lower layer (a provider over its bindings), not which library it tests.
        int Dependents(Candidate c) =>
            (builtOn ??= BuiltOn((builders?.Invoke() ?? targets).Where(t => !harness.Contains(t))))
                .TryGetValue(c.Pair.Project, out var on)
                ? on.Count(d => !refsByTest[c.Pair.TestsProject].Contains(d, PathCanon.Comparer))
                : 0;

        foreach (var test in tests)
        {
            var refs = refsByTest[test];
            var hooks = HasHooksPackage(test);
            var noReach = refs.Count == 0 && !ReachesAProject(test);

            // A test project with project references tells us its own answer, plus whatever target
            // its name points at (it may reach that one only through a sibling); one without
            // (it consumes the target as a package, or the reference is conditioned out) falls back
            // to the name, and only to the whole target list in a repo small enough for that to help.
            var pool = refs.Count > 0
                ? refs.Union(targets.Where(t => ExactNameMatch(test, t)), PathCanon.Comparer).ToList()
                : targets.Where(t => NameMatches(test, t)).ToList() is { Count: > 0 } named
                    ? named
                    : targets.Count <= FallbackTargetCeiling ? targets : [];
            var reach = pool.Count > refs.Count ? ReferenceClosure(refs) : null;

            foreach (var target in pool)
            {
                var why = new List<string>();
                var score = 0;
                var direct = refs.Contains(target, PathCanon.Comparer);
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
                // An exact name ("Foo.Tests" -> "Foo") outranks a sole reference plus a
                // prefix: a harness can reference one project too, but rarely carries the
                // target's own name.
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
                // A suite that references no project takes the target as a package: its build never compiles the
                // target, so a run of it finds nothing to mutate. After every pair whose suite references one,
                // as the only suite still offered.
                if (noReach)
                {
                    score -= NoReferencePenalty;
                    why.Add("no project reference");
                }
                // Still offered, so a repo whose only suite is a benchmark can pick it, but last.
                if (harness.Contains(test) || harness.Contains(target))
                {
                    score -= HarnessPenalty;
                    why.Add("benchmark/sample project");
                }

                candidates.Add(new Candidate(
                    new Pair(target, test),
                    why.Count > 0 ? string.Join(" · ", why) : "same repo",
                    score,
                    noReach));
            }
        }

        return candidates
            .OrderByDescending(c => c.Score)
            // A tie between targets goes to the one the rest of the repo builds on most, then to the one with the most
            // source, not the first by name: a suite can reference a vendored tool, or bindings, beside the library it
            // tests.
            .ThenByDescending(Dependents)
            .ThenByDescending(c => sizes.TryGetValue(c.Pair.Project, out var size)
                ? size
                : sizes[c.Pair.Project] = SourceSize(c.Pair.Project))
            .ThenBy(c => Path.GetFileNameWithoutExtension(c.Pair.Project), StringComparer.OrdinalIgnoreCase)
            // Among one target's suites the plainest name is the main one: Foo.Tests before
            // Foo.IntegrationTests.
            .ThenBy(c => Path.GetFileNameWithoutExtension(c.Pair.TestsProject).Length)
            .ThenBy(c => Path.GetFileNameWithoutExtension(c.Pair.TestsProject), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // Each project <paramref name="from"/> reaches through its references, with those of <paramref name="from"/> that
    // reach it. Each project file is read once.
    static Dictionary<string, HashSet<string>> BuiltOn(IEnumerable<string> from)
    {
        var refs = new Dictionary<string, List<string>>(PathCanon.Comparer);
        var on = new Dictionary<string, HashSet<string>>(PathCanon.Comparer);
        foreach (var project in from)
        {
            var seen = new HashSet<string>(PathCanon.Comparer) { project };
            var pending = new Stack<string>([project]);
            while (pending.TryPop(out var p))
            {
                if (!refs.TryGetValue(p, out var next))
                {
                    refs[p] = next = [.. ProjectRefs(p)];
                }
                foreach (var r in next.Where(seen.Add))
                {
                    pending.Push(r);
                    (on.TryGetValue(r, out var set) ? set : on[r] = new(PathCanon.Comparer)).Add(project);
                }
            }
        }
        return on;
    }

    // A test project's name without its test suffix: "Foo.IntegrationTests" -> "Foo".
    static string Stem(string testsProject)
    {
        var name = Path.GetFileNameWithoutExtension(testsProject);
        return TestNameSuffixes.FirstOrDefault(
            x => name.Length > x.Length && name.EndsWith(x, StringComparison.OrdinalIgnoreCase))
            is { } suffix ? name[..^suffix.Length] : name;
    }

    // A suite's stem that a target's name extends by a segment: "Foo.Tests" -> Foo.Core, as NameMatches has a
    // target's name that the suite's extends ("Foo.Bar.Core.Tests" -> Foo.Bar).
    static bool StemNames(string testsProject, string targetProject) =>
        Path.GetFileNameWithoutExtension(targetProject).StartsWith(
            Stem(testsProject) + ".",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The bytes of source (.cs, .fs, .vb) in <paramref name="project"/>'s folder and those below it, less build
    /// output, dot-folders and any folder with a project of its own, whose source is that project's: what a tie
    /// between two targets, or two suites, is broken by. A measure, not what the build compiles: it reads no item.
    /// </summary>
    internal static long SourceSize(string project)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
        var total = 0L;
        var pending = new Stack<string>();
        if (Path.GetDirectoryName(Path.GetFullPath(project)) is { } start && Directory.Exists(start))
        {
            pending.Push(start);
        }
        while (pending.TryPop(out var dir))
        {
            // A folder renamed or deleted since it was queued counts for nothing; its siblings still count.
            try
            {
                foreach (var file in new DirectoryInfo(dir).EnumerateFiles("*", options))
                {
                    if (file.Extension.ToLowerInvariant() is ".cs" or ".fs" or ".vb")
                    {
                        total += file.Length;
                    }
                }
                foreach (var sub in Directory.EnumerateDirectories(dir, "*", options))
                {
                    var name = Path.GetFileName(sub);
                    if (!name.StartsWith('.') && !SkippedDirs.Contains(name) && OwnsNoProject(sub))
                    {
                        pending.Push(sub);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return total;

        bool OwnsNoProject(string sub)
        {
            try
            {
                return new DirectoryInfo(sub).LinkTarget is null
                    && !Directory.EnumerateFiles(sub, "*.*proj", options).Any(f =>
                        f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                        || f.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
                        || f.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>The harness projects of the repo under one root: a benchmark, sample, scratch or test-helper project,
    /// by its name, by a folder it sits in below the root, or because the root's solutions
    /// leave it out while listing a test project. One per question, as the solutions are read once.</summary>
    sealed class Harnesses(string root)
    {
        readonly Lazy<HashSet<string>?> listed = new(() => RootSolutionProjects(root));

        public bool Contains(string project) =>
            IsHarnessNamed(project) || IsTestHelperNamed(project) || InHarnessFolder(root, project)
            || listed.Value?.Contains(Path.GetFullPath(project)) == false;
    }

    // "Foo.Testing": a library for writing tests, which suites reference beside what they
    // test. Only as the last segment: Foo.Testing.Acceptance is the suite.
    static bool IsTestHelperNamed(string project) =>
        Path.GetFileNameWithoutExtension(project).Split('.')[^1].Equals("Testing", StringComparison.OrdinalIgnoreCase);

    // Every project the .sln/.slnx files in the root list, or null when they list no suite (a test project with a test
    // framework: a console app only named SmokeTests is none), or there are none:
    // then they say nothing about which projects are the repo's own. A project they leave out is no build the repo's CI
    // makes.
    static HashSet<string>? RootSolutionProjects(string root)
    {
        var listed = new HashSet<string>(PathCanon.Comparer);
        foreach (var solution in Directory.EnumerateFiles(root, "*.sln*")
            .Where(f => f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var path in SolutionProjects(solution))
            {
                listed.Add(Path.GetFullPath(path.Replace('\\', Path.DirectorySeparatorChar), root));
            }
        }
        return listed.Any(p => File.Exists(p) && IsTestProject(p) && HasTestFramework(p)) ? listed : null;
    }

    // The project paths one solution lists, relative to it: <Project Path="..."/> in a .slnx, the second string of each
    // Project(...) = "Name", "path", "{guid}" line in a .sln. Unreadable, it lists nothing.
    static IEnumerable<string> SolutionProjects(string solution)
    {
        try
        {
            if (solution.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
            {
                return [.. XDocument.Load(solution).Descendants()
                        .Where(e => e.Name.LocalName == "Project")
                        .Select(e => (string?)e.Attribute("Path"))
                        .OfType<string>()];
            }
            return [.. File.ReadLines(solution)
                    .Where(l => l.StartsWith("Project(", StringComparison.Ordinal))
                    .Select(l => l.Split('"'))
                    .Where(parts => parts.Length > 5)
                    .Select(parts => parts[5])
                    .Where(p => p.EndsWith("proj", StringComparison.OrdinalIgnoreCase))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return [];
        }
    }

    // Folders a repo keeps sample apps, scratch apps, documentation, fixtures and scripts in, whatever their projects
    // are named; a test project under one is not the repo's suite.
    static readonly string[] HarnessFolders =
    [
        .. HarnessNameEndings, "Playground", "Playgrounds", "Docs", "Documentation", "Fixtures", "Scripts",
        "TestData"
    ];

    // Whether a folder between root and the project is one of HarnessFolders, in any case. Only below root: a repo
    // checked out under ~/docs keeps its suites.
    static bool InHarnessFolder(string root, string project)
    {
        var dir = Path.GetRelativePath(Path.GetFullPath(root), Path.GetDirectoryName(Path.GetFullPath(project))!);
        return !Path.IsPathRooted(dir)
            && dir.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) is var folders
            && folders[0] != ".."
            && folders.Any(f => HarnessFolders.Contains(f, StringComparer.OrdinalIgnoreCase));
    }

    // "Foo.Benchmarks", "samples", "ParserBenchmarks": a dotted segment of the name that is one
    // of HarnessNameEndings, in any case, or ends in one as a capitalized word ("Resample" doesn't).
    internal static bool IsHarnessNamed(string project) =>
        Path.GetFileNameWithoutExtension(project).Split('.').Any(segment => HarnessNameEndings.Any(e =>
            segment.Equals(e, StringComparison.OrdinalIgnoreCase) || segment.EndsWith(e, StringComparison.Ordinal)));

    // "Foo.Core.Tests" names "Foo.Core". Also accepts the looser prefix form so
    // "Foo.Core.Tests.Something" still points at "Foo.Core".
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

    internal static bool IsTestProject(string csproj)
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
            if (refs.Any(IsFrameworkPackage))
            {
                return true;
            }
        }
        catch { /* fall through to the name heuristic */ }
        var name = Path.GetFileNameWithoutExtension(csproj);
        return name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("Test", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether <paramref name="project"/>'s build brings in a test framework: <c>IsTestProject</c>, a test
    /// framework package or an SDK that is one, in its own file, a <c>Directory.Build.props</c>/<c>.targets</c> above
    /// it, a file one of those imports by a path that can be read without evaluating MSBuild, or any of those of a
    /// project it references. Lenient on purpose: it only has to tell a project that is merely named like a suite (a
    /// console app that AOT-publishes the library) from the suites, as such a project deploys no test runner and a run
    /// of it can only be refused.
    /// </summary>
    internal static bool HasTestFramework(string project)
    {
        var scan = new FrameworkScan();
        // Each project's build files are its own: a referenced helper can take its framework from the files above it.
        return ReferenceClosure([project]).Any(p =>
        {
            var projectDir = Path.GetDirectoryName(Path.GetFullPath(p))!;
            return BuildFilesAbove(p).Any(f => DeclaresFramework(f, projectDir, scan))
                || DeclaresFramework(p, projectDir, scan);
        });
    }

    // One HasTestFramework question's reads: each file is parsed once, and visited once per project directory, since a
    // shared import can name $(MSBuildProjectDirectory) and so lead somewhere else for each project that imports it.
    sealed class FrameworkScan
    {
        readonly Dictionary<string, XDocument?> parsed = new(PathCanon.Comparer);
        readonly HashSet<string> visited = new(PathCanon.Comparer);

        // Paths compared as the platform compares them; NUL appears in neither.
        public bool FirstVisit(string file, string projectDir) => visited.Add(file + '\0' + projectDir);

        public XDocument? Parse(string file)
        {
            if (!parsed.TryGetValue(file, out var doc))
            {
                try
                {
                    doc = XDocument.Load(file);
                }
                catch
                {
                    doc = null;
                }
                parsed[file] = doc;
            }
            return doc;
        }
    }

    // Every Directory.Build.props/.targets from the project's directory up to the filesystem root: MSBuild imports the
    // nearest, which may import the next one up, and reading them all only adds evidence.
    static IEnumerable<string> BuildFilesAbove(string project)
    {
        for (var dir = Path.GetDirectoryName(Path.GetFullPath(project)); dir is not null; dir = Path.GetDirectoryName(
            dir))
        {
            foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets" })
            {
                if (Path.Combine(dir, name) is var file && File.Exists(file))
                {
                    yield return file;
                }
            }
        }
    }

    /// <summary>
    /// The VSTest adapter that runs the tests out of process (<see cref="TestHostRegistry.OutOfProcessAdapters"/>)
    /// that <paramref name="project"/> references itself, or null, so such a suite is refused by name before anything
    /// builds. Only an unconditional <c>PackageReference</c> in the suite's own file counts: one in a build file above
    /// it, an import, a referenced project, under a <c>Condition</c> or in a <c>Choose</c> may not reach this suite's build, and is left to
    /// the host gate, which sees the adapter beside the built tests (<see cref="TestHostRegistry.OutOfProcessAdapterIn"/>).
    /// </summary>
    internal static string? OutOfProcessAdapter(string project)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Load(project);
        }
        catch
        {
            return null;
        }
        return doc.Descendants()
            .Where(e => e.Name.LocalName == "PackageReference"
                && e.AncestorsAndSelf().All(a => a.Attribute("Condition") is null && a.Name.LocalName != "Choose"))
            .Select(e => ((string?)e.Attribute("Include"))?.Trim())
            .FirstOrDefault(name => name is not null && TestHostRegistry.IsOutOfProcessAdapter(name));
    }

    // One MSBuild file, and those it imports, declare a test framework, as built for the project in
    // <paramref name="projectDir"/>, which $(MSBuildProjectDirectory) names in every file it imports.
    static bool DeclaresFramework(string file, string projectDir, FrameworkScan scan)
    {
        file = Path.GetFullPath(file);
        if (!scan.FirstVisit(file, projectDir) || scan.Parse(file) is not { } doc)
        {
            return false;
        }

        static bool Framework(string? name) => IsFrameworkPackage(name);

        var elements = doc.Descendants().ToList();
        if (elements.Any(e => e.Name.LocalName == "IsTestProject"
                && e.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
            || elements.Any(e => e.Name.LocalName is "PackageReference" or "Reference"
                && Framework((string?)e.Attribute("Include")))
            // <Project Sdk="MSTest.Sdk/3.6.1">, <Sdk Name="MSTest.Sdk" />, <Import Sdk="MSTest.Sdk" Project="..." />.
            || elements.Any(e => (e.Name.LocalName is "Project" or "Import"
                    ? (string?)e.Attribute("Sdk")
                    : e.Name.LocalName == "Sdk" ? (string?)e.Attribute("Name") : null)?.Split(';').Any(
                    Framework) == true))
        {
            return true;
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(file))!;
        foreach (var import in elements.Where(e => e.Name.LocalName == "Import"))
        {
            var path = ((string?)import.Attribute("Project"))?.Replace(
                "$(MSBuildThisFileDirectory)",
                dir + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase)
                .Replace("$(MSBuildProjectDirectory)", projectDir, StringComparison.OrdinalIgnoreCase)
                .Replace('\\', Path.DirectorySeparatorChar);
            if (path is null || path.Contains("$(", StringComparison.Ordinal))
            {
                continue;
            }
            string full;
            try
            {
                full = Path.GetFullPath(path, dir);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue; // a path no build could import is no evidence
            }
            if (File.Exists(full) && DeclaresFramework(full, projectDir, scan))
            {
                return true;
            }
        }
        return false;
    }

    // The target for a known test project: its single non-test ProjectReference, or the project
    // named for the suite behind it. (Used when only --test-project is given, e.g. by the
    // hooks package's /t:Mutate target, which runs from the test project's own directory.) A
    // generator the suite takes as an analyzer is no candidate beside another reference.
    public static string? TargetForTests(string testsProject)
    {
        var refs = ProjectRefs(testsProject).Where(r => !IsTestProject(r)).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (refs.Count > 1)
        {
            var analyzers = AnalyzerRefs(testsProject).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (refs.Where(r => !analyzers.Contains(r)).ToList() is { Count: > 0 } libraries)
            {
                refs = libraries;
            }
        }
        if (refs is not [var only])
        {
            return null;
        }
        var behind = ReferenceClosure([only]).Where(p => !IsTestProject(p)).ToList();
        return NamedTargetBehind(testsProject, only, behind) ?? only;
    }

    /// <summary>
    /// The suites a run given targets but no suites takes (ADR 0002): every test project under <paramref name="root"/>
    /// that reaches one of <paramref name="targets"/> and is named for one it reaches ("Foo.Tests" -> Foo) or
    /// references one directly. A benchmark or sample project is never taken, as discovery never picks one,
    /// unless one of the targets it reaches is a harness project too: a target the user named under fixtures/ or
    /// samples/ keeps the suites beside it (mutato's own engine fixtures, run from the repo root). In the order they sweep in: a suite named for a target that other targets of the run depend on first, then the
    /// rest named for one, then those that only reference one, each by path.
    /// </summary>
    public static IReadOnlyList<string> SuitesFor(IReadOnlyList<string> targets, string root)
    {
        var wanted = targets.Select(PathCanon.Full).ToHashSet(PathCanon.Comparer);
        var harness = new Harnesses(root);
        var found = new List<string>();
        foreach (var project in FindProjects(root))
        {
            if (!IsTestProject(project) || !HasTestFramework(project))
            {
                continue;
            }
            var direct = ProjectRefs(project).Select(PathCanon.Full).ToHashSet(PathCanon.Comparer);
            var suiteIsHarness = harness.Contains(project);
            // A target it is named for or references directly, and, for a harness suite, one that is a harness too.
            if (ReferenceClosure([project]).Select(PathCanon.Full).Where(wanted.Contains).Any(t =>
                (ExactNameMatch(project, t) || direct.Contains(t)) && (!suiteIsHarness || harness.Contains(t))))
            {
                found.Add(PathCanon.Full(project));
            }
        }
        return SweepOrder(targets, [.. found.Distinct(PathCanon.Comparer).Order(StringComparer.Ordinal)]);
    }

    /// <summary>A test project <c>mutato init</c> offers (ADR 0002): the non-test projects it <see cref="Reaches"/>
    /// through its <c>ProjectReference</c> closure, those of them it is <see cref="Named"/> for ("Foo.Tests" -> Foo) and
    /// those it references <see cref="Direct"/>ly. <see cref="Harness"/>: a benchmark or sample project, listed but
    /// never checked by default.</summary>
    public sealed record Suite(
        string Path,
        IReadOnlyList<string> Reaches,
        IReadOnlyList<string> Named,
        IReadOnlyList<string> Direct,
        bool Harness);

    /// <summary>
    /// <c>mutato init</c>'s two lists (ADR 0002). <see cref="Targets"/>: every non-test project at least one of
    /// <see cref="Suites"/> reaches, by name. <see cref="DefaultTargets"/>: those checked at first, the targets some suite
    /// is named for, else the top-ranked pair's target. <see cref="Suites"/>: every test project that reaches one, by
    /// name; <see cref="SuitesFor"/> narrows them to the chosen targets and <see cref="DefaultSuites"/> checks some.
    /// </summary>
    public sealed record Lists(
        IReadOnlyList<string> Targets,
        IReadOnlyList<Suite> Suites,
        IReadOnlyList<string> DefaultTargets)
    {
        /// <summary>The suites that reach one of <paramref name="targets"/>: init's second list.</summary>
        public IReadOnlyList<Suite> SuitesFor(IEnumerable<string> targets)
        {
            var chosen = targets.ToHashSet(PathCanon.Comparer);
            return [.. Suites.Where(s => s.Reaches.Any(chosen.Contains))];
        }

        /// <summary>
        /// The suites checked at first for <paramref name="targets"/>: those named for, or directly referencing, one of
        /// them; a suite that reaches them only indirectly stays unchecked, as does a benchmark or sample project.
        /// <paramref name="preferred"/> (a Stryker config's test-projects) replaces that rule wherever it names a suite
        /// of the list. Either way, a target none of the checked suites reaches gets the one suite that reaches it most
        /// plainly, so the defaults are always a run the CLI accepts. In sweep order (<see cref="SweepOrder"/>).
        /// </summary>
        public IReadOnlyList<string> DefaultSuites(
            IReadOnlyList<string> targets,
            IReadOnlyList<string>? preferred = null)
        {
            var chosen = targets.ToHashSet(PathCanon.Comparer);
            var offered = SuitesFor(targets);
            var picked = preferred?.ToHashSet(PathCanon.Comparer) is { } wanted
                && offered.Where(s => wanted.Contains(s.Path)).ToList() is { Count: > 0 } named
                ? named
                : [.. offered.Where(s => !s.Harness && (s.Named.Any(chosen.Contains) || s.Direct.Any(chosen.Contains)))];
            foreach (var target in targets)
            {
                if (!picked.Any(s => s.Reaches.Contains(target, PathCanon.Comparer))
                    && offered.Where(s => s.Reaches.Contains(target, PathCanon.Comparer))
                        .OrderBy(s => s.Harness)
                        .ThenBy(s => NameMatches(s.Path, target) ? 0 : 1)
                        .ThenBy(s => System.IO.Path.GetFileNameWithoutExtension(s.Path).Length)
                        .ThenBy(s => s.Path, StringComparer.Ordinal)
                        .FirstOrDefault() is { } plainest)
                {
                    picked.Add(plainest);
                }
            }
            return InSweepOrder(targets, [.. picked.Select(s => s.Path)]);
        }

        /// <summary><paramref name="suites"/> as init writes them: <see cref="SweepOrder"/>, and among suites it ranks
        /// alike by name, the plainest of one stem first (Foo.Tests before Foo.IntegrationTests), as the pair
        /// shortlist ranks.</summary>
        public static IReadOnlyList<string> InSweepOrder(IReadOnlyList<string> targets, IEnumerable<string> suites) =>
            SweepOrder(targets, [.. suites
                    .OrderBy(Stem, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(s => System.IO.Path.GetFileNameWithoutExtension(s).Length)
                    .ThenBy(s => s, StringComparer.Ordinal)]);
    }

    /// <summary>
    /// init's lists for the repo under <paramref name="root"/>, or for <paramref name="suites"/> alone when the user
    /// named the test projects (<c>--test-project</c>): then the targets are what those reach, and checked by default
    /// are those they are named for, else the ones they derive (<see cref="TargetForTests"/>). Empty when no test
    /// project reaches any other project (a suite that consumes its target as a package): the caller falls back to
    /// <see cref="Analyze"/>'s pairs.
    /// </summary>
    public static Lists InitLists(string root, IReadOnlyList<string>? suites = null)
    {
        var isTestCache = new Dictionary<string, bool>(PathCanon.Comparer);

        bool IsTest(string p) => isTestCache.TryGetValue(p, out var v) ? v : isTestCache[p] = IsTestProject(p);

        var harness = new Harnesses(root);
        var projects = suites is null
            ? FindProjects(root).Select(p => Path.GetFullPath(p)).ToList()
            : [];
        // The user's own suites are taken as named; found ones need a test framework.
        var pool = suites?.Select(s => Path.GetFullPath(s)).Distinct(PathCanon.Comparer).ToList()
            ?? projects.Where(p => IsTest(p) && HasTestFramework(p)).ToList();

        var found = new List<Suite>();
        foreach (var suite in pool)
        {
            var reaches = ReferenceClosure([suite])
                .Where(p => !PathCanon.Comparer.Equals(p, suite) && File.Exists(p) && !IsTest(p))
                .ToList();
            if (reaches.Count == 0)
            {
                continue;
            }
            var direct = ProjectRefs(suite).Where(r => !IsTest(r)).Distinct(PathCanon.Comparer).ToList();
            found.Add(new Suite(
                suite,
                ByName(reaches),
                ByName(reaches.Where(t => ExactNameMatch(suite, t))),
                direct,
                harness.Contains(suite)));
        }
        found = [.. found.OrderBy(s => Path.GetFileNameWithoutExtension(s.Path), StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Path, StringComparer.Ordinal)];
        var targets = ByName(found.SelectMany(s => s.Reaches));
        if (targets.Count == 0)
        {
            return new Lists([], [], []);
        }

        // Each suite brings the targets it is named for, else the one it derives or its top-ranked pair's (Brought): a
        // named test project so that none is left with nothing to test, a found one so that a library whose suite is
        // named for no project isn't silently left out (Foo.Core.Tests tests Foo). A
        // repo's leave out benchmark, sample and helper projects on either side.
        var defaults = ByName(found.Where(s => suites is not null || !s.Harness)
            .SelectMany(s => s.Named.Count > 0 ? s.Named : Brought(s) is { } brought ? [brought] : [])
            .Where(t => suites is not null || !harness.Contains(t)));
        if (defaults.Count == 0)
        {
            defaults = [TopTarget(found)];
        }
        return new Lists(targets, found, defaults);

        // What a suite named for no target brings: the target it derives, else its top-ranked pair's. For a suite the
        // user named, always; for a found one, only when the suite's name starts with that target's, or the target's
        // with the suite's stem (Foo.Tests -> Foo.Core): one with no name to go by (Web.Tests, an end-to-end
        // suite) says nothing about which of what it references it tests. A found suite's derived harness (the
        // Foo.Testing helper) gives way to the ranked target behind it.
        // A found suite whose derived or top target its name doesn't go by still brings the best-ranked of its direct
        // references that its name does (Foo.Tests beside a bigger reference it isn't named for).
        string? Brought(Suite s) =>
            (TargetForTests(s.Path) is { } derived
                && s.Reaches.Contains(Path.GetFullPath(derived), PathCanon.Comparer)
                && (suites is not null || !harness.Contains(derived))
                ? Path.GetFullPath(derived)
                : TopTarget([s])) is var target
            && (suites is not null || Named(s, target))
                ? target
                : Ranked([s]).FirstOrDefault(t => !harness.Contains(t) && s.Direct.Contains(t, PathCanon.Comparer)
                    && Named(s, t));

        static bool Named(Suite s, string target) => NameMatches(s.Path, target) || StemNames(s.Path, target);

        // The targets of these suites' pairs that one of them reaches, best-ranked first.
        List<string> Ranked(IReadOnlyList<Suite> from)
        {
            var reached = from.SelectMany(s => s.Reaches).ToHashSet(PathCanon.Comparer);
            var nonTests = suites is null ? projects.Where(p => !IsTest(p)).ToList() : [.. reached];
            var refs = from.ToDictionary(s => s.Path, s => s.Direct.ToList(), PathCanon.Comparer);
            // Named suites' targets are only what they reach; a tie between them still counts the whole repo's projects.
            Func<IEnumerable<string>>? builders = suites is null
                ? null
                : () => FindProjects(root).Select(p => Path.GetFullPath(p)).Where(p => !IsTest(p));
            return [.. Rank(harness, [.. from.Select(s => s.Path)], nonTests, refs, builders)
                    .Where(c => reached.Contains(c.Pair.Project))
                    .Select(c => c.Pair.Project)
                    .Distinct(PathCanon.Comparer)];
        }

        // The target of the best-ranked pair among these suites that one of them reaches.
        string TopTarget(IReadOnlyList<Suite> from)
        {
            var ranked = Ranked(from);
            // A harness target only when the suites reach nothing else: Foo.Testing.Acceptance's sole reference is the
            // Foo.Testing helper, and it tests Foo behind it.
            return ranked.FirstOrDefault(t => !harness.Contains(t))
                ?? from.SelectMany(s => s.Reaches).FirstOrDefault(t => !harness.Contains(t))
                ?? ranked.FirstOrDefault()
                ?? from[0].Reaches[0];
        }

        static List<string> ByName(IEnumerable<string> paths) => [.. paths.Distinct(PathCanon.Comparer)
                .OrderBy(p => Path.GetFileNameWithoutExtension(p), StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p, StringComparer.Ordinal)];
    }

    /// <summary>
    /// <paramref name="suites"/> in the order a run sweeps them, as init writes them (ADR 0002): a suite named for a
    /// target that other targets of the run depend on first, then the rest named for one, then those that only reach
    /// one, each group in the order given.
    /// </summary>
    public static IReadOnlyList<string> SweepOrder(IReadOnlyList<string> targets, IReadOnlyList<string> suites)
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
        return [.. suites
                .Select((s, i) => (Suite: s, Index: i, Named: Reach(s).Where(t => ExactNameMatch(s, t)).ToList()))
                .OrderBy(f => f.Named.Count > 0 ? 0 : 1)
                .ThenByDescending(f => f.Named.Count > 0 ? f.Named.Max(t => dependents[t]) : 0)
                .ThenBy(f => f.Index)
                .Select(f => f.Suite)];
    }

    // The one target among <paramref name="targets"/> that <paramref name="testsProject"/> is named
    // exactly for and reaches only through <paramref name="soleRef"/> ("Foo.Tests" ->
    // Foo.DependencyInjection -> Foo), or null. A suite named for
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
    // included. Test projects are walked like any other: the callers filter by role. A reference with
    // ReferenceOutputAssembly="false" is a build-order edge, not reach: the referencing project never
    // loads that project's output, so a suite can't test it through one. <paramref name="built"/> walks
    // those too, for the projects a build of the roots builds.
    internal static HashSet<string> ReferenceClosure(IEnumerable<string> roots, bool built = false)
    {
        // As the platform compares paths: on Linux two references that differ in case are two projects.
        var seen = new HashSet<string>(PathCanon.Comparer);
        var pending = new Stack<string>(roots);
        while (pending.TryPop(out var p))
        {
            if (seen.Add(p))
            {
                foreach (var r in ProjectRefs(p, built))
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
    // "TargetFramework=<tfm>". Return that pinned TFM for the reference to <targetProject>, or null.
    // mutato honours it over the library's max so the instrumented obj path matches what the test
    // actually builds — else it derives a phantom obj/<max>/ path, leaves the real (pinned) assembly
    // up-to-date, and the target's Csc is skipped -> "no mutant catalog".
    public static string? PinnedTargetTf(string testsProject, string targetProject)
    {
        var wanted = Path.GetFullPath(targetProject);
        foreach (var (e, refPath) in ProjectReferenceItems(testsProject))
        {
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

    // The projects <paramref name="csproj"/> references as analyzers (OutputItemType="Analyzer"): a source generator,
    // whatever else the reference takes.
    static IEnumerable<string> AnalyzerRefs(string csproj) =>
        ProjectReferenceItems(csproj)
            .Where(r => ((string?)r.Item.Attribute("OutputItemType")
                    ?? (string?)r.Item.Elements().FirstOrDefault(c => c.Name.LocalName == "OutputItemType"))?.Trim()
                    .Equals("Analyzer", StringComparison.OrdinalIgnoreCase) == true)
            .Select(r => r.Path);

    // The projects <paramref name="csproj"/> references, less those whose output it doesn't take
    // (ReferenceOutputAssembly="false", as an attribute or a metadata element) unless <paramref name="all"/>.
    internal static IEnumerable<string> ProjectRefs(string csproj, bool all = false) =>
        ProjectReferenceItems(csproj).Where(r => all || TakesOutput(r.Item)).Select(r => r.Path);

    /// <summary>What to say beside "not found" of a project file that isn't there: the <c>ProjectReference</c> it was
    /// read from, when it came from one rather than from the user, and a file whose path differs only in case. Nothing
    /// is opened under the other name: MSBuild wouldn't find the project there either.</summary>
    /// <param name="missing">The project that isn't there.</param>
    /// <param name="readFrom">The test projects whose references named it; null when a flag or the config did.</param>
    /// <param name="shown">How the caller prints a path.</param>
    internal static IReadOnlyList<string> WhyMissing(string missing, IEnumerable<string>? readFrom,
        Func<string, string> shown)
    {
        var referrer = readFrom is null
            ? null
            : ReferenceClosure(readFrom.Where(File.Exists)).Order(StringComparer.Ordinal).FirstOrDefault(p =>
                ProjectRefs(p, all: true).Select(PathCanon.Full).Contains(PathCanon.Full(missing), PathCanon.Comparer));
        var actual = SpelledOnDisk(missing);
        var lines = new List<string>();
        if (referrer is not null)
        {
            lines.Add($"the path comes from a ProjectReference in {shown(referrer)}");
        }
        if (actual is not null)
        {
            lines.Add($"{shown(actual)} exists and differs only in case, which matters on this file system: correct the "
                + (referrer is null ? "path" : "ProjectReference"));
        }
        else if (referrer is not null)
        {
            lines.Add("correct the ProjectReference, or name the project to mutate with --project");
        }
        return lines;
    }

    /// <summary>The one existing file whose path is <paramref name="path"/> but for its case; null when there is none, or
    /// several.</summary>
    static string? SpelledOnDisk(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        List<string> found = [root];
        foreach (var part in full[root.Length..].Split(
            Path.DirectorySeparatorChar,
            StringSplitOptions.RemoveEmptyEntries))
        {
            found = [.. found.SelectMany(folder => Named(folder, part))];
        }
        return found.Where(File.Exists).ToList() is [var only] ? only : null;

        static IEnumerable<string> Named(string folder, string name)
        {
            try
            {
                return Directory.Exists(folder)
                    ? [.. Directory.EnumerateFileSystemEntries(folder)
                            .Where(e => Path.GetFileName(e).Equals(name, StringComparison.OrdinalIgnoreCase))]
                    : [];
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A folder above the checkout that can be entered but not listed.
                return [Path.Combine(folder, name)];
            }
        }
    }

    static bool TakesOutput(XElement reference) =>
        ((string?)reference.Attribute("ReferenceOutputAssembly")
            ?? (string?)reference.Elements().FirstOrDefault(c => c.Name.LocalName == "ReferenceOutputAssembly"))?.Trim()
            .Equals("false", StringComparison.OrdinalIgnoreCase) != true;

    /// <summary>Each project a <c>ProjectReference</c> item of <paramref name="csproj"/> names, with the item: an
    /// <c>Include</c> lists paths with <c>;</c>, a wildcard in one is expanded against the disk, and <c>Exclude</c> takes
    /// paths out, as MSBuild does. Read from the project file alone: an import, a condition or an <c>Update</c> isn't
    /// seen.</summary>
    static IEnumerable<(XElement Item, string Path)> ProjectReferenceItems(string csproj)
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
            if ((string?)e.Attribute("Include") is { } include)
            {
                foreach (var path in ItemPaths(dir, include, (string?)e.Attribute("Exclude")))
                {
                    yield return (e, path);
                }
            }
        }
    }

    /// <summary>The files an item's <paramref name="include"/> names, relative to <paramref name="dir"/>, less those
    /// <paramref name="exclude"/> names: both are <c>;</c>-separated lists of paths, in which <c>*</c> matches within a
    /// folder, <c>**</c> any number of folders and <c>?</c> one character. A path without a wildcard is taken as it is,
    /// whether or not the file exists; one with a wildcard matches only files that do, in path order.</summary>
    internal static IEnumerable<string> ItemPaths(string dir, string include, string? exclude = null)
    {
        var excluded = Specs(exclude).Select(x => Pattern(dir, x)).ToList();
        foreach (var spec in Specs(include))
        {
            var full = Path.GetFullPath(Path.Combine(dir, spec));
            var matches = HasWildcard(spec) ? Expand(full) : [full];
            foreach (var path in matches.Where(m => !excluded.Any(x => x.IsMatch(m.Replace('\\', '/')))))
            {
                yield return path;
            }
        }

        static IEnumerable<string> Specs(string? list) =>
            (list ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => s.Replace('\\', Path.DirectorySeparatorChar));

        static bool HasWildcard(string spec) => spec.IndexOfAny(['*', '?']) >= 0;

        // Every file under the pattern's fixed folders that the pattern matches: only as deep as its folders go, unless
        // a ** lets it go further.
        static IEnumerable<string> Expand(string full)
        {
            var parts = full.Replace('\\', '/').Split('/');
            var fixedParts = parts.TakeWhile(p => !HasWildcard(p)).Count();
            var root = string.Join('/', parts.Take(fixedParts));
            if (root.Length == 0 || fixedParts == parts.Length || !Directory.Exists(root))
            {
                return [];
            }
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                MaxRecursionDepth = full.Contains("**", StringComparison.Ordinal)
                    ? int.MaxValue
                    : parts.Length - fixedParts - 1,
            };
            var pattern = new System.Text.RegularExpressions.Regex(Glob(full));
            return Directory.EnumerateFiles(root, "*", options)
                .Where(f => pattern.IsMatch(f.Replace('\\', '/')))
                .Order(StringComparer.Ordinal);
        }

        static System.Text.RegularExpressions.Regex Pattern(string dir, string spec) =>
            new(Glob(Path.GetFullPath(Path.Combine(dir, spec))));

        // The whole path as a regex over '/'-separated paths: "**/" matches no folder too, as MSBuild's does.
        static string Glob(string full) =>
            (PathCanon.Comparer == StringComparer.OrdinalIgnoreCase ? "(?i)" : "") + "^"
            + System.Text.RegularExpressions.Regex.Escape(full.Replace('\\', '/'))
                .Replace(@"\*\*/", "(?:.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]")
            + "$";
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
