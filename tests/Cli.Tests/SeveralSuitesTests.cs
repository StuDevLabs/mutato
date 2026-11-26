using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// One target, several suites in one run (ADR 0002, #631), the config, plan, verdict and history side. <c>tests-project</c>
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

    private string Project(string relPath, params string[] references) => Write(relPath,
        "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>"
        + string.Concat(references.Select(r => $"<ProjectReference Include=\"{r}\" />"))
        + "</ItemGroup></Project>");

    // ---- config ------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Tests_project_takes_an_array_and_resolves_each_path_in_order()
    {
        Write(
            ".mutato/config.json",
            """{ "tests-project": ["test/B.Tests/B.Tests.csproj", "test/A.Tests/A.Tests.csproj"] }""");

        var cfg = MutationConfig.Load(null, _root, out _);

        // Config order, not path order: the suites sweep in it.
        await Assert.That(cfg.TestsProject!.SequenceEqual(
            [
                Path.Combine(_root, "test", "B.Tests", "B.Tests.csproj"),
                Path.Combine(_root, "test", "A.Tests", "A.Tests.csproj"),
            ])).IsTrue();
    }

    [Test]
    public async Task One_suite_writes_back_as_a_string_and_several_as_an_array()
    {
        var one = new MutationConfig { TestsProject = ["test/A.Tests.csproj"] }.ToJson();
        var two = new MutationConfig { TestsProject = ["test/A.Tests.csproj", "test/B.Tests.csproj"] }.ToJson();

        await Assert.That(one).Contains("\"tests-project\": \"test/A.Tests.csproj\"");
        await Assert.That(two.Replace(" ", "").Replace("\n", "").Replace("\r", ""))
            .Contains("\"tests-project\":[\"test/A.Tests.csproj\",\"test/B.Tests.csproj\"]");
    }

    [Test]
    public async Task A_tests_project_that_is_neither_string_nor_array_is_a_config_error()
    {
        // Through the raw reader: Load exits the process on a malformed config.
        var bad = Write("mutation-config.json", """{ "testsProject": 3 }""");
        var mixed = Write("mixed/mutation-config.json", """{ "testsProject": ["a.csproj", true] }""");
        var good = Write("good/mutation-config.json", """{ "testsProject": ["a.csproj", "b.csproj"] }""");

        await Assert.That(MutationConfig.TryLoadLegacyRaw(bad)).IsNull();
        await Assert.That(MutationConfig.TryLoadLegacyRaw(mixed)).IsNull();
        await Assert.That(MutationConfig.TryLoadLegacyRaw(good)!.TestsProject).IsEquivalentTo(["a.csproj", "b.csproj"]);
    }

    // ---- the plan ----------------------------------------------------------------------------------------------------

    [Test]
    public async Task Several_suites_must_each_reach_the_one_target()
    {
        var core = Project("Core/Core.csproj");
        var other = Project("Other/Other.csproj");
        var unit = Project("Unit/Unit.Tests.csproj", "../Core/Core.csproj");
        // Through a helper project: reached all the same.
        var helper = Project("Helper/Helper.csproj", "../Core/Core.csproj");
        var integration = Project("Integration/Integration.Tests.csproj", "../Helper/Helper.csproj");
        var stray = Project("Stray/Stray.Tests.csproj", "../Other/Other.csproj");

        await Assert.That(Orchestrator.SeveralSuitesProblem([core], [unit, integration], null, null)).IsNull();
        await Assert.That(Orchestrator.SeveralSuitesProblem([core], [unit, stray], null, null))
            .Contains("Stray.Tests.csproj doesn't reference Core.csproj");
        await Assert.That(Orchestrator.SeveralSuitesProblem([core], [unit, Path.Combine(_root, "Gone.csproj")], null,
            null)).Contains("tests project not found");
    }

    [Test]
    public async Task Several_suites_take_neither_several_targets_nor_a_prebuilt_assembly()
    {
        var core = Project("Core/Core.csproj");
        var other = Project("Other/Other.csproj");
        var a = Project("A/A.Tests.csproj", "../Core/Core.csproj", "../Other/Other.csproj");
        var b = Project("B/B.Tests.csproj", "../Core/Core.csproj", "../Other/Other.csproj");

        await Assert.That(Orchestrator.SeveralSuitesProblem([core, other], [a, b], null, null)).Contains("#632");
        await Assert.That(Orchestrator.SeveralSuitesProblem([core], [a, b], "tests.dll", null)).Contains("--tests");
        await Assert.That(Orchestrator.SeveralSuitesProblem([core], [a, b], null, "Core.dll")).Contains("--target");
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
        uint suite = 1) => new(covering, route, suite, setup, "tunit-runner");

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
        new("", RunHistory.EngineVersion, "tunit-runner", 1, 10, setup);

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
            h.CanReuse(aOnly, 7, HistoryRoute.Warm, "tunit-runner", 1, 10, "tests=A", "tests=A")).IsTrue();
        await Assert.That(
            h.CanReuse(aOnly, 7, HistoryRoute.Warm, "tunit-runner", 1, 10, "tests=A", ab.Setups)).IsFalse();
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
            recheck: new RecheckObservation(
                11,
                RunHistory.EngineVersion,
                "tunit-runner",
                "tests=A",
                RecheckAnswer.Clean,
                []),
            memory: new MemoryRecord("tests=A", "", 1, 1, 100),
            otherSuites: [
                (new RecheckObservation(
                    22,
                    RunHistory.EngineVersion,
                    "tunit-runner",
                    "tests=B",
                    RecheckAnswer.Clean,
                    []),
                    new MemoryRecord("tests=B", "", 2, 2, 100)),
            ]);

        // The kill is its killing suite's; the plain observation takes the run's source.
        await Assert.That(next.Entries[1].Source).IsEqualTo(b);
        await Assert.That(next.Entries[2].Source).IsEqualTo(a);
        await Assert.That(next.Rechecks.Select(r => r.Setup).Order().ToList()).IsEquivalentTo(["tests=A", "tests=B"]);
        await Assert.That(next.Memory.Select(r => r.Setup).Order().ToList()).IsEquivalentTo(["tests=A", "tests=B"]);
    }
}
