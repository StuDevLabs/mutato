using System.Text.Json;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Several suites in one run (ADR 0002, #631, #632), the config, plan, verdict and history side. <c>test-project</c>
/// takes a string or an array; each suite must reach the run's one target; the run's verdict is a pure merge of the
/// suites' own (Killed &gt; Pending &gt; Survived &gt; NoCoverage); and a survivor several suites ran is recorded under
/// every one of their setups, so it is reused only under the same set.
/// </summary>
public class SeveralSuitesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mutato-suites-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    private string Write(string relPath, string content)
    {
        var p = Path.Combine(_root, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
        return p;
    }

    // A project named like a suite gets a test framework, as discovery finds no suite without one (#765).
    private string Project(string relPath, params string[] references) => Write(relPath,
        "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>"
        + string.Concat(references.Select(r => $"<ProjectReference Include=\"{r}\" />"))
        + (relPath.EndsWith("Tests.csproj", StringComparison.Ordinal) ? "<PackageReference Include=\"xunit\" />" : "")
        + "</ItemGroup></Project>");

    // ---- config ------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Test_project_takes_an_array_and_resolves_each_path_in_order()
    {
        Write(
            ".mutato/config.json",
            """{ "test-projects": ["test/B.Tests/B.Tests.csproj", "test/A.Tests/A.Tests.csproj"] }""");

        var cfg = MutationConfig.Load(null, _root, out _);

        // Config order, not path order: the suites sweep in it.
        await Assert.That(cfg.TestProjects!.SequenceEqual(
            [
                Path.Combine(_root, "test", "B.Tests", "B.Tests.csproj"),
                Path.Combine(_root, "test", "A.Tests", "A.Tests.csproj"),
            ])).IsTrue();
    }

    [Test]
    public async Task One_suite_writes_back_as_an_array()
    {
        var one = new MutationConfig { TestProjects = ["test/A.Tests.csproj"] }.ToJson();

        await Assert.That(one.Replace(" ", "").Replace("\n", "").Replace("\r", ""))
            .Contains("\"test-projects\":[\"test/A.Tests.csproj\"]");
    }

    [Test]
    public async Task A_test_project_that_is_not_an_array_of_strings_is_a_config_error()
    {
        // Through the deserializer: Load exits the process on a malformed config. A JsonException is what it reports as
        // "invalid config"; anything else would escape as a crash.
        foreach (var bad in new[]
        {
            """{ "test-projects": 3 }""",
            """{ "test-projects": "a.csproj" }""",
            """{ "test-projects": ["a.csproj", true] }"""
        })
        {
            await Assert.That(() => JsonSerializer.Deserialize(bad, ConfigJsonContext.Default.MutationConfig))
                .Throws<JsonException>().Because(bad);
        }
        await Assert.That(JsonSerializer.Deserialize("""{ "test-projects": ["a.csproj", "b.csproj"] }""",
            ConfigJsonContext.Default.MutationConfig)!.TestProjects).IsEquivalentTo(["a.csproj", "b.csproj"]);
    }

    // ---- the plan ----------------------------------------------------------------------------------------------------

    private static string? ReachProblem(IReadOnlyList<string> targets, params string[] suites) =>
        Orchestrator.ReachProblem(targets, suites, Orchestrator.Reach(targets, suites));

    [Test]
    public async Task Several_suites_must_each_reach_the_one_target()
    {
        var core = Project("Core/Core.csproj");
        Project("Other/Other.csproj");
        var unit = Project("Unit/Unit.Tests.csproj", "../Core/Core.csproj");
        // Through a helper project: reached all the same.
        Project("Helper/Helper.csproj", "../Core/Core.csproj");
        var integration = Project("Integration/Integration.Tests.csproj", "../Helper/Helper.csproj");
        var stray = Project("Stray/Stray.Tests.csproj", "../Other/Other.csproj");

        await Assert.That(ReachProblem([core], unit, integration)).IsNull();
        await Assert.That(ReachProblem([core], unit, stray)).Contains(
            "Stray.Tests.csproj doesn't reference Core.csproj");
        await Assert.That(ReachProblem([core], unit, Path.Combine(_root, "Gone.csproj")))
            .Contains("tests project not found");
    }

    [Test]
    public async Task Several_suites_take_no_prebuilt_assembly()
    {
        await Assert.That(Orchestrator.SeveralSuitesProblem(null)).IsNull();
        await Assert.That(Orchestrator.SeveralSuitesProblem("tests.dll")).Contains("--test-assembly");
    }

    // ---- several targets and several suites (#632) -------------------------------------------------------------------

    /// <summary>A suite tests the targets it reaches, through any number of projects, and only those: one reaching both
    /// targets tests both, one reaching one tests that one.</summary>
    [Test]
    public async Task Each_suite_tests_the_targets_it_reaches()
    {
        var core = Project("src/Core/Core.csproj");
        var extras = Project("src/Extras/Extras.csproj", "../Core/Core.csproj");
        var coreTests = Project("test/Core.Tests/Core.Tests.csproj", "../../src/Core/Core.csproj");
        var allTests = Project("test/All.Tests/All.Tests.csproj", "../../src/Extras/Extras.csproj");

        var reach = Orchestrator.Reach([core, extras], [coreTests, allTests]);

        await Assert.That(reach[0].SequenceEqual([core])).IsTrue();
        // In the run's order, not the order the references are found in.
        await Assert.That(reach[1].SequenceEqual([core, extras])).IsTrue();
        await Assert.That(Orchestrator.ReachProblem([core, extras], [coreTests, allTests], reach)).IsNull();
    }

    [Test]
    public async Task A_target_no_suite_reaches_or_a_suite_that_reaches_no_target_is_refused()
    {
        var core = Project("src/Core/Core.csproj");
        var extras = Project("src/Extras/Extras.csproj");
        var stray = Project("src/Stray/Stray.csproj");
        var coreTests = Project("test/Core.Tests/Core.Tests.csproj", "../../src/Core/Core.csproj");
        var extrasTests = Project("test/Extras.Tests/Extras.Tests.csproj", "../../src/Extras/Extras.csproj");
        var idle = Project("test/Idle.Tests/Idle.Tests.csproj", "../../src/Stray/Stray.csproj");

        await Assert.That(ReachProblem([core, extras, stray], coreTests, extrasTests))
            .Contains("none of Core.Tests.csproj, Extras.Tests.csproj references Stray.csproj");
        await Assert.That(ReachProblem([core, extras], coreTests, extrasTests, idle))
            .Contains("Idle.Tests.csproj doesn't reference any of Core.csproj, Extras.csproj");
    }

    /// <summary>A found suite that doesn't build, or that no host can run, is left out of a run of several (#765): the
    /// others are kept, and a target only it reaches goes with it when discovery found the targets too. A target the
    /// user named and no suite left reaches stops the run, as does a run with no suite left.</summary>
    [Test]
    public async Task Leaving_out_a_found_suite_keeps_the_rest_and_the_targets_they_reach()
    {
        var core = Project("src/Core/Core.csproj");
        var extras = Project("src/Extras/Extras.csproj", "../Core/Core.csproj");
        var coreTests = Project("test/Core.Tests/Core.Tests.csproj", "../../src/Core/Core.csproj");
        var allTests = Project("test/All.Tests/All.Tests.csproj", "../../src/Extras/Extras.csproj");
        var aot = Project("test/Core.AotTests/Core.AotTests.csproj", "../../src/Core/Core.csproj");
        IReadOnlyList<string> targets = [core, extras];
        IReadOnlyList<string> suites = [coreTests, allTests, aot];
        var reach = Orchestrator.Reach(targets, suites);

        var one = Orchestrator.Remaining(
            targets,
            suites,
            reach,
            new HashSet<int> { 2 },
            targetsFound: false,
            out var p1);
        await Assert.That(p1).IsNull();
        await Assert.That(one!.Value.Suites.SequenceEqual([0, 1])).IsTrue();
        await Assert.That(one.Value.Targets.SequenceEqual([0, 1])).IsTrue();

        // Extras goes with All.Tests when discovery found it...
        var found = Orchestrator.Remaining(
            targets,
            suites,
            reach,
            new HashSet<int> { 1 },
            targetsFound: true,
            out var p2);
        await Assert.That(p2).IsNull();
        await Assert.That(found!.Value.Suites.SequenceEqual([0, 2])).IsTrue();
        await Assert.That(found.Value.Targets.SequenceEqual([0])).IsTrue();

        // ...and stops the run when the user named it.
        await Assert.That(Orchestrator.Remaining(targets, suites, reach, new HashSet<int> { 1 }, targetsFound: false,
            out var p3)).IsNull();
        await Assert.That(p3).Contains("Extras.csproj has no test project left to run");

        await Assert.That(Orchestrator.Remaining(targets, suites, reach, new HashSet<int> { 0, 1, 2 }, targetsFound: true,
            out var p4)).IsNull();
        await Assert.That(p4).Contains("no test project is left to run");
    }

    /// <summary>A suite left out by its host gate was built: one that built into a kept suite's output directory stops
    /// the run, as two kept suites sharing one does (#765). One whose build failed has no directory to compare.</summary>
    [Test]
    public async Task A_left_out_suite_that_built_into_a_kept_suites_directory_stops_the_run()
    {
        IReadOnlyList<string> suites = ["/r/a/A.Tests.csproj", "/r/a/A.Aot.Tests.csproj", "/r/b/B.Tests.csproj"];
        var dirs = new Dictionary<int, string> { [0] = "/r/a/bin", [1] = "/r/a/bin", [2] = "/r/b/bin" };

        await Assert.That(Orchestrator.LeftOutOverlap(suites, dirs, new HashSet<int> { 1 }))
            .Contains("A.Aot.Tests.csproj and A.Tests.csproj both build into /r/a/bin");
        await Assert.That(Orchestrator.LeftOutOverlap(suites, dirs, new HashSet<int> { 2 })).IsNull();
        // Both sharers left out: no kept suite loads what either built.
        await Assert.That(Orchestrator.LeftOutOverlap(suites, dirs, new HashSet<int> { 0, 1 })).IsNull();
    }

    /// <summary>A found suite left out for its build says why in one line: MSBuild's first error, as Mapster's read
    /// (#765), without the node and project MSBuild wraps it in.</summary>
    [Test]
    public async Task A_left_out_build_is_said_by_its_first_error()
    {
        const string errors = """
            1>CSC : error CS7027: Error signing output with public key from file '/Mapster/Mapster.snk' -- Could not find a part of the path '/Mapster/Mapster.snk'. [/src/Mapster.Async.Tests/Mapster.Async.Tests.csproj::TargetFramework=net10.0]
                 1>CSC : error CS8102: Public signing was specified and requires a public key. [/src/Mapster.Async.Tests/Mapster.Async.Tests.csproj::TargetFramework=net10.0]
            """;

        await Assert.That(BuildTooling.FirstError(errors)).IsEqualTo(
            "CSC : error CS7027: Error signing output with public key from file '/Mapster/Mapster.snk' -- Could not find a "
            + "part of the path '/Mapster/Mapster.snk'.");
        await Assert.That(BuildTooling.FirstError("Foo.cs(3,5): error CS0029: no [x]")).IsEqualTo(
            "Foo.cs(3,5): error CS0029: no");
    }

    /// <summary>A run that leaves out several failed builds keeps each one's full log: two suites with the same file
    /// name in different directories don't share one, so each left-out line points at its own build's output.</summary>
    [Test]
    public async Task Failed_builds_of_same_named_suites_keep_their_own_logs()
    {
        var a = BuildTooling.FullLogPath("/r/a/Lib.Tests.csproj");
        var b = BuildTooling.FullLogPath("/r/b/Lib.Tests.csproj");

        await Assert.That(a).IsNotEqualTo(b);
        await Assert.That(Path.GetFileName(a)).StartsWith("mutato-build-Lib.Tests-");
        await Assert.That(BuildTooling.FullLogPath("/r/a/Lib.Tests.csproj")).IsEqualTo(a);
    }

    /// <summary>Given targets and no suites, a run takes every suite that reaches one of them and is named for one or
    /// references one directly (ADR 0002): not one that only reaches a target through another project and is named for
    /// none, nor a benchmark. One named for a target the others depend on sweeps first.</summary>
    [Test]
    public async Task Targets_without_suites_take_the_suites_named_for_or_referencing_them()
    {
        var core = Project("src/Core/Core.csproj");
        var extras = Project("src/Extras/Extras.csproj", "../Core/Core.csproj");
        Project("src/Helper/Helper.csproj", "../Core/Core.csproj");
        Project("src/Other/Other.csproj");
        var allTests = Project("test/All.Tests/All.Tests.csproj", "../../src/Extras/Extras.csproj");
        var extrasTests = Project("test/Extras.Tests/Extras.Tests.csproj", "../../src/Extras/Extras.csproj");
        var coreTests = Project("test/Core.Tests/Core.Tests.csproj", "../../src/Core/Core.csproj");
        // Reaches Core only through Helper, and isn't named for it.
        Project("test/Helper.Tests/Helper.Tests.csproj", "../../src/Helper/Helper.csproj");
        // Named for nothing here and reaching no target.
        Project("test/Other.Tests/Other.Tests.csproj", "../../src/Other/Other.csproj");
        // A benchmark with a direct reference is no suite.
        Write("bench/Core.Benchmarks/Core.Benchmarks.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" />"
            + "<ProjectReference Include=\"../../src/Core/Core.csproj\" /></ItemGroup></Project>");

        var suites = ProjectDiscovery.SuitesFor([core, extras], _root);

        // Core.Tests first: Extras depends on Core. Then the other named one, then the one that only references one.
        await Assert.That(string.Join(", ", suites.Select(Path.GetFileName)))
            .IsEqualTo("Core.Tests.csproj, Extras.Tests.csproj, All.Tests.csproj");
        await Assert.That(suites[0]).IsEqualTo(PathCanon.Full(coreTests));
        await Assert.That(suites[1]).IsEqualTo(PathCanon.Full(extrasTests));
        await Assert.That(suites[2]).IsEqualTo(PathCanon.Full(allTests));
        // A single target takes its own suites the same way.
        await Assert.That(string.Join(", ", ProjectDiscovery.SuitesFor([extras], _root).Select(Path.GetFileName)))
            .IsEqualTo("Extras.Tests.csproj, All.Tests.csproj");
    }

    [Test]
    public async Task A_suite_gets_the_id_bases_of_the_targets_it_loads_unchanged()
    {
        var bases = IdBases.Assign([("Core", 12), ("Extras", 5), ("Third", 3)]);

        var only = bases.Only(["Extras", "third"]);

        await Assert.That(only.Variable).IsEqualTo("Extras:12|Third:17");
        await Assert.That(bases.Only(["Core"]).Variable).IsEqualTo("Core:0");
    }

    [Test]
    public async Task Suites_are_named_by_project_and_by_path_where_two_share_a_name()
    {
        var names = SuiteVerdicts.Names([
            Path.Combine(_root, "a", "Lib.Tests.csproj"),
            Path.Combine(_root, "b", "Lib.Tests.csproj"),
            Path.Combine(_root, "c", "Other.Tests.csproj"),
        ]);

        await Assert.That(names[2]).IsEqualTo("Other.Tests");
        await Assert.That(names[0]).IsNotEqualTo(names[1]);
        await Assert.That(names[0]).EndsWith("Lib.Tests.csproj");
    }

    // ---- the merge ---------------------------------------------------------------------------------------------------

    private static (string, Verdict) Said(string suite, MutantStatus status, string? killedBy = null) =>
        (suite, new Verdict(status, 0, null, killedBy));

    [Test]
    public async Task A_kill_in_any_suite_is_the_runs_and_names_its_suite()
    {
        var v = SuiteVerdicts.Merge(
            [Said("A", MutantStatus.Survived), Said("B", MutantStatus.Killed, "T.Pins")],
            named: true);

        await Assert.That(v.Status).IsEqualTo(MutantStatus.Killed);
        await Assert.That(v.KilledBy).IsEqualTo("B: T.Pins");
        // One suite names its tests as they are.
        await Assert.That(SuiteVerdicts.Merge([Said("B", MutantStatus.Killed, "T.Pins")], named: false).KilledBy)
            .IsEqualTo("T.Pins");
    }

    [Test]
    public async Task A_timeout_counts_as_the_kill_it_scores()
    {
        var v = SuiteVerdicts.Merge([Said("A", MutantStatus.Pending), Said("B", MutantStatus.Timeout)], named: true);

        await Assert.That(v.Status).IsEqualTo(MutantStatus.Timeout);
    }

    [Test]
    public async Task Pending_beats_a_survivor_and_a_survivor_beats_no_coverage()
    {
        // A survivor in one suite with no answer from another is not a proven survivor.
        await Assert.That(SuiteVerdicts.Merge([Said("A", MutantStatus.Survived), Said("B", MutantStatus.Pending)], true)
            .Status).IsEqualTo(MutantStatus.Pending);
        // A later suite's NoCoverage never writes over an earlier suite's survivor.
        await Assert.That(SuiteVerdicts.Merge(
                [Said("A", MutantStatus.Survived), Said("B", MutantStatus.NoCoverage)],
                true)
                .Status).IsEqualTo(MutantStatus.Survived);
        await Assert.That(SuiteVerdicts.Merge(
                [Said("A", MutantStatus.NoCoverage), Said("B", MutantStatus.Survived)],
                true)
                .Status).IsEqualTo(MutantStatus.Survived);
        await Assert.That(SuiteVerdicts.Merge(
                [Said("A", MutantStatus.NoCoverage), Said("B", MutantStatus.NoCoverage)],
                true)
                .Status).IsEqualTo(MutantStatus.NoCoverage);
        // No suite had a say: no answer.
        await Assert.That(SuiteVerdicts.Merge([], true).Status).IsEqualTo(MutantStatus.Pending);
    }

    // ---- the history ------------------------------------------------------------------------------------------------

    private static SuiteDecision Decision(string setup, uint covering = 7, HistoryRoute route = HistoryRoute.Warm,
        uint suite = 1) => new(covering, route, suite, setup, "tunit");

    [Test]
    public async Task One_suites_decision_is_itself_and_several_combine_order_free()
    {
        var a = Decision("tests=A");
        var b = Decision("tests=B", covering: 9);

        await Assert.That(RunHistory.Decided([a])).IsEqualTo(a);
        await Assert.That(RunHistory.Decided([a]).Setups).IsEqualTo("tests=A");

        var ab = RunHistory.Decided([a, b]);
        await Assert.That(RunHistory.Decided([b, a])).IsEqualTo(ab);
        // The first suite by setup is the one an old reader sees; the covering key is both suites'.
        await Assert.That(ab.Setup).IsEqualTo("tests=A");
        await Assert.That(ab.Covering).IsNotEqualTo(a.Covering);
        await Assert.That(ab.Setups).IsEqualTo(RunHistory.SetupsKey(["tests=B", "tests=A"]));
        // Any suite's covering tests moving moves the whole.
        await Assert.That(RunHistory.Decided([a, Decision("tests=B", covering: 10)]).Covering).IsNotEqualTo(
            ab.Covering);
        // A warm route's suite fingerprint doesn't key it; a cold one's does.
        await Assert.That(RunHistory.Decided([a, Decision("tests=B", covering: 9, suite: 2)]).Covering)
            .IsEqualTo(ab.Covering);
        await Assert.That(RunHistory.Decided([a, Decision("tests=B", 9, HistoryRoute.Cold, 2)]).Covering)
            .IsNotEqualTo(RunHistory.Decided([a, Decision("tests=B", 9, HistoryRoute.Cold, 3)]).Covering);
    }

    private static HistorySource Source(string setup) =>
        new("", VerdictEpoch.Engine, "tunit", 1, 10, setup);

    [Test]
    public async Task A_survivor_of_several_suites_is_reused_only_under_the_same_set_of_setups()
    {
        var ab = RunHistory.Decided([Decision("tests=A"), Decision("tests=B", covering: 9)]);
        var entry = new HistoryEntry(HistoryVerdict.Survived, Route: ab.Route, Covering: ab.Covering,
            Source: Source("tests=A"), Sources: [Source("tests=A"), Source("tests=B")]);
        var h = new RunHistory();

        await Assert.That(
            h.CanReuse(entry, ab.Covering, ab.Route, ab.Host, ab.Suite, 10, ab.Setup, ab.Setups)).IsTrue();
        // A run of suite A alone decides it under A only: not reused, whatever else matches.
        await Assert.That(h.CanReuse(entry, ab.Covering, ab.Route, ab.Host, ab.Suite, 10, "tests=A", "tests=A"))
            .IsFalse();

        // And one suite's survivor isn't reused by a run where a second suite also runs it.
        var aOnly = new HistoryEntry(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 7,
            Source: Source("tests=A"));
        await Assert.That(
            h.CanReuse(aOnly, 7, HistoryRoute.Warm, "tunit", 1, 10, "tests=A", "tests=A")).IsTrue();
        await Assert.That(
            h.CanReuse(aOnly, 7, HistoryRoute.Warm, "tunit", 1, 10, "tests=A", ab.Setups)).IsFalse();
    }

    [Test]
    public async Task Every_source_of_an_entry_round_trips_and_the_first_still_reads_alone()
    {
        var path = Path.Combine(_root, "history.bin");
        var a = Source("tests=A");
        var b = Source("tests=B");
        var history = new RunHistory();
        history.Entries[1] = new HistoryEntry(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 5, Source: a,
            Sources: [a, b]);
        history.Entries[2] = new HistoryEntry(HistoryVerdict.Killed, Killer: 3, Route: HistoryRoute.Warm, Covering: 6,
            Source: b);
        history.Write(path);

        var back = RunHistory.Load(path, TextWriter.Null);

        await Assert.That(back.Entries[1].Source).IsEqualTo(a);
        await Assert.That(back.Entries[1].Sources!.ToList()).IsEquivalentTo([a, b]);
        await Assert.That(RunHistory.SetupsOf(back.Entries[1])).IsEqualTo(RunHistory.SetupsKey(["tests=A", "tests=B"]));
        // A kill names only its killing suite.
        await Assert.That(back.Entries[2].Source).IsEqualTo(b);
        await Assert.That(back.Entries[2].Sources).IsNull();
        await Assert.That(RunHistory.SetupsOf(back.Entries[2])).IsEqualTo("tests=B");
    }

    [Test]
    public async Task An_observation_keeps_its_own_suite_and_each_suites_records_fold_in_under_its_setup()
    {
        var a = Source("tests=A");
        var b = Source("tests=B");
        var observed = new Dictionary<ulong, HistoryEntry>
        {
            [1] = new(HistoryVerdict.Killed, Killer: 3, Route: HistoryRoute.Warm, Covering: 6, Source: b),
            [2] = new(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 7),
        };

        var next = new RunHistory().Next(observed, a, 100,
        [
            new SuiteObservation(
                new RecheckObservation(11, VerdictEpoch.Engine, "tunit", "tests=A", RecheckAnswer.Clean, []),
                new MemoryRecord("tests=A", "", 1, 1, 100)),
            new SuiteObservation(
                new RecheckObservation(22, VerdictEpoch.Engine, "tunit", "tests=B", RecheckAnswer.Clean, []),
                new MemoryRecord("tests=B", "", 2, 2, 100)),
        ]);

        // The kill is its killing suite's; the plain observation takes the run's source.
        await Assert.That(next.Entries[1].Source).IsEqualTo(b);
        await Assert.That(next.Entries[2].Source).IsEqualTo(a);
        await Assert.That(next.Rechecks.Select(r => r.Setup).Order().ToList()).IsEquivalentTo(["tests=A", "tests=B"]);
        await Assert.That(next.Memory.Select(r => r.Setup).Order().ToList()).IsEquivalentTo(["tests=A", "tests=B"]);
    }

    // ---- first touch left warm (#682) --------------------------------------------------------------------------------

    [Test]
    public async Task A_survivor_one_suite_left_warm_and_another_verified_cold_counts_as_verified()
    {
        // Suite A left #1, #2 and #3 warm. Suite B verified #1's survival cold, left #2 warm too, and killed #3.
        // #4 only suite B left warm. Only a survivor no suite verified stays unverified; a kill stays marked.
        IReadOnlySet<int> aWarm = new HashSet<int> { 1, 2, 3 }, aSurvived = new HashSet<int> { 1, 2, 3 };
        IReadOnlySet<int> bWarm = new HashSet<int> { 2, 4 }, bSurvived = new HashSet<int> { 1, 2, 4 };
        IReadOnlySet<int> none = new HashSet<int>();

        var left = SuiteVerdicts.LeftWarm([(aWarm, aSurvived, none), (bWarm, bSurvived, none)]);

        await Assert.That(left.Order()).IsEquivalentTo([2, 3, 4]);

        var catalog = Enumerable.Range(1, 4).Select(id => new Mutant
        {
            Id = id,
            DeclaringType = "T",
            MethodName = "M",
            Operator = "Op",
            Symbol = "a -> b",
        }).ToList();
        var verdicts = new Dictionary<int, Verdict>
        {
            [1] = new(MutantStatus.Survived, 0, null),
            [2] = new(MutantStatus.Survived, 0, null),
            [3] = new(MutantStatus.Killed, 0, null),
            [4] = new(MutantStatus.Survived, 0, null),
        };
        var o = RunOutcome.From(catalog, verdicts, left);
        await Assert.That((o.Killed, o.Survived, o.Unverified)).IsEqualTo((1, 1, 2));
        await Assert.That(o.Survivors.Select(m => m.Id)).IsEquivalentTo([1]);
    }

    [Test]
    public async Task A_warm_kill_keeps_its_first_touch_mark_when_another_suite_verified_a_survival_cold()
    {
        // CodeRabbit: suite A verified #1's survival cold; suite B left #1 warm and killed it there. The run's verdict is
        // B's warm kill, so its first-touch mark (and the report's trust note) stays.
        IReadOnlySet<int> aWarm = new HashSet<int>(), aSurvived = new HashSet<int> { 1 };
        IReadOnlySet<int> bWarm = new HashSet<int> { 1 }, bSurvived = new HashSet<int>(), bKilled = new HashSet<int>
        {
            1
        };

        await Assert.That(SuiteVerdicts.LeftWarm([(aWarm, aSurvived, new HashSet<int>()), (bWarm, bSurvived, bKilled)])
            .Order()).IsEquivalentTo([1]);

        // CodeRabbit: anything else suite B read warm (no coverage, never scored) is no kill, so A's cold verification
        // stands and #1 is not marked.
        await Assert.That(SuiteVerdicts.LeftWarm([(aWarm, aSurvived, new HashSet<int>()),
            (bWarm, bSurvived, new HashSet<int>())])).IsEmpty();
    }
}
