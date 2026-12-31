using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Several targets in one run, the config and plan side (ADR 0002). <c>project</c> takes a string or an array
/// and a one-target config writes back as the string it always was; a run's targets must all be reached by a suite,
/// each built in one pass, and told apart by file name; each keeps its own history file; and their histories read as
/// one, with the suite named alike for every target.
/// </summary>
public class SeveralTargetsTests : IDisposable
{
    private readonly string _root = PathCanon.Full(Directory.CreateTempSubdirectory("mutato-targets-").FullName);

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

    private static string? ReachProblem(IReadOnlyList<string> targets, params string[] suites) =>
        RunPlan.ReachProblem(targets, suites, RunPlan.Reach(targets, suites));

    private string Project(string relPath, params string[] references) => Write(relPath,
        "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>"
        + string.Concat(references.Select(r => $"<ProjectReference Include=\"{r}\" />"))
        + "</ItemGroup></Project>");

    [Test]
    public async Task Project_takes_an_array_and_resolves_each_path()
    {
        Write(".mutato/config.json", """{ "projects": ["src/A/A.csproj", "src/B/B.csproj"] }""");

        var cfg = MutationConfig.Load(null, _root, out _);

        await Assert.That(cfg.Projects).IsEquivalentTo(
            [Path.Combine(_root, "src", "A", "A.csproj"), Path.Combine(_root, "src", "B", "B.csproj")]);
    }

    [Test]
    public async Task One_target_writes_back_as_an_array()
    {
        var one = new MutationConfig { Projects = ["src/A/A.csproj"] }.ToJson();

        await Assert.That(one.Replace(" ", "").Replace("\n", "").Replace("\r", ""))
            .Contains("\"projects\":[\"src/A/A.csproj\"]");
    }

    [Test]
    public async Task A_project_that_is_not_an_array_of_strings_is_a_config_error()
    {
        // A malformed config stops the command with 1, naming the file; anything else would escape as a crash.
        foreach (var bad in new[]
        {
            """{ "projects": 3 }""",
            """{ "projects": "a.csproj" }""",
            """{ "projects": ["a.csproj", 3] }"""
        })
        {
            var path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, bad);
                var stop = await Assert.That(() => MutationConfig.Load(path, Path.GetTempPath(), out _))
                    .Throws<ExitException>().Because(bad);
                await Assert.That(stop!.ExitCode).IsEqualTo(1);
                await Assert.That(stop.Message).StartsWith($"invalid config {path}:");
            }
            finally
            {
                File.Delete(path);
            }
        }
    }

    [Test]
    public async Task Several_targets_need_one_suite_that_reaches_each_of_them()
    {
        var core = Project("Core/Core.csproj");
        var extras = Project("Extras/Extras.csproj", "../Core/Core.csproj");
        var stray = Project("Stray/Stray.csproj");
        var tests = Project("Tests/Tests.csproj", "../Extras/Extras.csproj");

        // Core only through Extras: reached all the same.
        await Assert.That(ReachProblem([core, extras], tests)).IsNull();
        await Assert.That(ReachProblem([core, stray], tests)).Contains("Tests.csproj doesn't reference Stray.csproj");
        await Assert.That(RunPlan.SeveralTargetsProblem(null, [tests])).IsNull();
        await Assert.That(RunPlan.SeveralTargetsProblem("tests.dll", null)).Contains("--test-project");
        await Assert.That(RunPlan.SeveralTargetsProblem("tests.dll", [tests])).Contains("--test-assembly");
    }

    /// <summary>A reference can name its projects with a wildcard, as MSBuild expands it: <c>**</c> reaches every
    /// folder below, <c>*</c> only its own, <c>;</c> lists several and <c>Exclude</c> takes some out.</summary>
    [Test]
    public async Task A_wildcard_reference_reaches_each_project_it_matches()
    {
        var alpha = Project("libs/Alpha/Alpha.csproj");
        var beta = Project("libs/Beta/Beta.csproj");
        var deep = Project("libs/nested/Deep/Deep.csproj");
        var stray = Project("Stray/Stray.csproj");
        var tests = Project("tests/Tests/Tests.csproj", @"..\..\libs\**\*.csproj");

        await Assert.That(ReachProblem([alpha, beta, deep], tests)).IsNull();
        await Assert.That(ReachProblem([alpha, stray], tests)).Contains("doesn't reference Stray.csproj");

        var oneLevel = Project("tests/One/One.csproj", "../../libs/*/*.csproj;../../Stray/Stray.csproj");
        await Assert.That(ReachProblem([alpha, beta, stray], oneLevel)).IsNull();
        await Assert.That(ReachProblem([deep], oneLevel)).Contains("doesn't reference Deep.csproj");

        var excluding = Write("tests/Ex/Ex.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>"
            + "<ProjectReference Include=\"../../libs/**/*.csproj\" Exclude=\"../../libs/Beta/**\" />"
            + "</ItemGroup></Project>");
        await Assert.That(ReachProblem([alpha, deep], excluding)).IsNull();
        await Assert.That(ReachProblem([beta], excluding)).Contains("doesn't reference Beta.csproj");
    }

    /// <summary>Two projects named alike can build assemblies named apart, so the name only matters where it names a
    /// file: an explicit --history, which each target's file is named after. Same-named outputs are refused once the build
    /// has evaluated them.</summary>
    [Test]
    public async Task Two_targets_with_one_project_name_share_only_an_explicit_history()
    {
        var a = Project("a/Lib/Lib.csproj");
        var b = Project("b/Lib/Lib.csproj");
        var tests = Project("Tests/Tests.csproj", "../a/Lib/Lib.csproj", "../b/Lib/Lib.csproj");

        await Assert.That(ReachProblem([a, b], tests)).IsNull();
        await Assert.That(RunPlan.SharedHistoryProblem([a, b], Path.Combine(_root, "h"))).Contains(
            "both named Lib");
        await Assert.That(RunPlan.SharedHistoryProblem([a, b], null)).IsNull();
    }

    [Test]
    public async Task A_joined_history_keeps_how_long_ago_each_files_entries_were_seen()
    {
        var first = new RunHistory { Runs = 3 };
        first.Entries[1] = new HistoryEntry(HistoryVerdict.Survived, SeenRun: 2);
        var later = new RunHistory { Runs = 50 };
        later.Entries[2] = new HistoryEntry(HistoryVerdict.Survived, SeenRun: 49);
        later.Entries[3] = new HistoryEntry(HistoryVerdict.Survived, SeenRun: 5);

        var union = RunHistory.Union([first, later]);

        // Each entry as many runs ago as its own file says: 1, 1 and 45. The last is past the two-rotation backstop, so
        // it is re-checked whatever its slice, as a run of its target alone would.
        await Assert.That(union.Runs).IsEqualTo(50u);
        await Assert.That(union.Runs - union.Entries[1].SeenRun).IsEqualTo(1u);
        await Assert.That(union.Runs - union.Entries[2].SeenRun).IsEqualTo(1u);
        await Assert.That(union.Runs - union.Entries[3].SeenRun).IsEqualTo(45u);
        await Assert.That(union.RecheckTurn(1, union.Entries[3])).IsTrue();
    }

    /// <summary>A failed second pass marks the build for good, whichever target's history holds it: the targets' files
    /// read as one take no remembered answer while any of them says the pass failed under this build.</summary>
    [Test]
    public async Task A_failed_recheck_in_any_targets_history_blocks_the_remembered_answer()
    {
        RecheckRecord Record(bool failed) => new(7, "engine", "host", "setup", CleanStreak: 3, Failed: failed,
            SeenRun: 4, SeenDay: RunHistory.Today(TimeProvider.System), FirstTouch: []);

        var clean = new RunHistory { Runs = 5, Rechecks = [Record(failed: false)] };
        var failed = new RunHistory { Runs = 5, Rechecks = [Record(failed: true)] };

        await Assert.That(
            RecheckMemory.Skippable(clean, 7, "engine", "host", "setup", RunHistory.Today(TimeProvider.System))).IsNotNull();
        await Assert.That(RecheckMemory.Skippable(RunHistory.Union([clean, failed]), 7, "engine", "host", "setup",
            RunHistory.Today(TimeProvider.System))).IsNull();
        await Assert.That(RecheckMemory.Skippable(RunHistory.Union([failed, clean]), 7, "engine", "host", "setup",
            RunHistory.Today(TimeProvider.System))).IsNull();
    }

    /// <summary>Nothing orders two files' records of one build (each counts its own runs), so a streak another target's
    /// file restarted (no answer) runs the pass however old the clean one looks; when both allow it, the answer is both
    /// first-touch sets.</summary>
    [Test]
    public async Task Every_targets_record_of_the_build_must_allow_taking_the_remembered_answer()
    {
        RecheckRecord Record(int streak, uint seenRun, params ulong[] firstTouch) => new(7, "engine", "host", "setup",
            CleanStreak: streak, Failed: false, SeenRun: seenRun, SeenDay: RunHistory.Today(TimeProvider.System), FirstTouch: firstTouch);

        var cleanOld = new RunHistory { Runs = 5, Rechecks = [Record(3, 4, 11)] };
        var restarted = new RunHistory { Runs = 50, Rechecks = [Record(0, 48)] };
        var cleanToo = new RunHistory { Runs = 50, Rechecks = [Record(2, 49, 22)] };

        await Assert.That(RecheckMemory.Skippable(RunHistory.Union([cleanOld, restarted]), 7, "engine", "host", "setup",
            RunHistory.Today(TimeProvider.System))).IsNull();
        var both = RecheckMemory.Skippable(RunHistory.Union([cleanOld, cleanToo]), 7, "engine", "host", "setup",
            RunHistory.Today(TimeProvider.System));
        await Assert.That(both!.FirstTouch.Order().ToList()).IsEquivalentTo(new List<ulong> { 11, 22 });
    }

    /// <summary>A mutant's entry is its own target's: another target's file can hold the same key (a linked file, left by
    /// another branch's catalog), and that entry is never read for it, even when its own file has none.</summary>
    [Test]
    public async Task A_mutants_entry_comes_only_from_its_own_targets_file()
    {
        var a = new RunHistory { Runs = 4 };
        a.Entries[5] = new HistoryEntry(HistoryVerdict.Killed, Killer: 1);
        a.Entries[6] = new HistoryEntry(HistoryVerdict.Survived);
        var b = new RunHistory { Runs = 4 };
        b.Entries[6] = new HistoryEntry(HistoryVerdict.Killed);

        // Key 5 is B's mutant now, and B has no entry for it; key 6 is B's too.
        var union = RunHistory.Union([a, b], new Dictionary<ulong, int> { [5] = 1, [6] = 1 });

        await Assert.That(union.Entries.ContainsKey(5)).IsFalse();
        await Assert.That(union.Entries[6].Verdict).IsEqualTo(HistoryVerdict.Killed);
    }

    [Test]
    public async Task Reference_paths_that_differ_in_case_are_two_projects_where_paths_are_case_sensitive()
    {
        var lower = Project("lib/lib.csproj");
        var upper = Project("Lib/Lib.csproj");
        var tests = Project("Tests/Tests.csproj", "../lib/lib.csproj", "../Lib/Lib.csproj");

        var closure = ProjectDiscovery.ReferenceClosure([tests]);

        await Assert.That(closure.Count).IsEqualTo(PathCanon.Comparer.Equals("a", "A") ? 2 : 3);
        if (!PathCanon.Comparer.Equals("a", "A"))
        {
            await Assert.That(ReachProblem([lower, upper], tests)).IsNull();
        }
    }

    /// <summary>A reference with ReferenceOutputAssembly="false" orders the build and loads nothing, so a suite reaches no
    /// target through it, as init's lists read it too; a build of the suite still builds it.</summary>
    [Test]
    public async Task A_reference_that_takes_no_output_is_not_reach()
    {
        var core = Project("src/Core/Core.csproj");
        var adapter = Write("src/Adapter/Adapter.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"../Core/Core.csproj\">"
            + "<ReferenceOutputAssembly>false</ReferenceOutputAssembly></ProjectReference></ItemGroup></Project>");
        var tests = Project("test/Core.Tests/Core.Tests.csproj", "../../src/Adapter/Adapter.csproj");

        await Assert.That(ProjectDiscovery.ReferenceClosure([tests]).Contains(core)).IsFalse();
        await Assert.That(ProjectDiscovery.ReferenceClosure([tests], built: true).Contains(core)).IsTrue();
        await Assert.That(ReachProblem([core, adapter], tests)).IsNotNull();
        await Assert.That(ReachProblem([adapter], tests)).IsNull();
    }

    [Test]
    public async Task Recovery_over_several_targets_is_kept_of_all_collected()
    {
        var a = new InstrumentationRecovery("ok", "", 100, 90, []);
        var b = new InstrumentationRecovery("ok", "", 100, 10, []);

        var both = InstrumentationRecovery.Combine([a, null, b])!;

        await Assert.That((both.Collected, both.Kept)).IsEqualTo((200, 100));
        await Assert.That(InstrumentationRecovery.Combine([null, a])).IsSameReferenceAs(a);
        await Assert.That(InstrumentationRecovery.Combine([null])).IsNull();
    }

    /// <summary>A linked file at the same depth in two targets gives their mutants one history key, and the entry under
    /// it can't say whose verdict it is: those mutants take no part in the history of a run with both.</summary>
    [Test]
    public async Task A_key_two_targets_share_is_left_out_of_the_history()
    {
        var shared = Write("shared/Shared.cs", "class S { int F() => 1 + 2; }\n");
        var own = Write("A/Own.cs", "class O { int G() => 3 - 4; }\n");

        Mutant At(int id, string file) => new()
        {
            Id = id,
            DeclaringType = "S",
            MethodName = "F",
            Operator = "Arithmetic",
            Symbol = "+ -> -",
            Replacement = "-",
            Source = new SourceInfo(file, 1, 1, 1, 10, File.ReadAllText(file)),
        };

        var catalog = new[] { At(1, shared), At(2, own), At(3, shared) };
        var targets = new List<BuiltTarget>
        {
            new(Path.Combine(_root, "A", "A.csproj"), "A.dll", 0, 2),
            new(Path.Combine(_root, "B", "B.csproj"), "B.dll", 2, 1),
        };

        var keys = HistoryReuse.KeysByTarget(catalog, targets);

        await Assert.That(keys.Keys.Order().ToList()).IsEquivalentTo(new List<int> { 2 });
        await Assert.That(HistoryReuse.KeysByTarget(catalog.Take(2).ToList(), targets[..1]).Count).IsEqualTo(2);
    }

    [Test]
    public async Task Each_target_keeps_its_own_history_file()
    {
        var core = Path.Combine(_root, "Core", "Core.csproj");
        var explicitPath = Path.Combine(_root, "h");

        await Assert.That(RunPlan.HistoryPathFor(core, 1, explicitPath)).IsEqualTo(explicitPath);
        await Assert.That(RunPlan.HistoryPathFor(core, 2, explicitPath)).IsEqualTo(explicitPath + ".Core.bin");
        await Assert.That(RunPlan.HistoryPathFor(core, 2, null)).IsEqualTo(HistoryStore.DefaultPath(core));
    }

    [Test]
    public async Task The_run_names_its_targets_by_the_first_and_how_many_more()
    {
        await Assert.That(SuiteBuild.DisplayName(["Core.dll"])).IsEqualTo("Core.dll");
        await Assert.That(SuiteBuild.DisplayName(["Core.dll", "Extras.dll", "More.dll"])).IsEqualTo("Core.dll + 2");
    }

    [Test]
    public async Task Histories_read_as_one_keep_every_entry_and_the_largest_run_count()
    {
        var a = new RunHistory { Runs = 7 };
        a.Entries[1] = new HistoryEntry(HistoryVerdict.Killed);
        a.Entries[2] = new HistoryEntry(HistoryVerdict.Survived);
        var b = new RunHistory { Runs = 3 };
        b.Entries[2] = new HistoryEntry(HistoryVerdict.Killed);
        b.Entries[3] = new HistoryEntry(HistoryVerdict.Survived);

        var union = RunHistory.Union([a, b]);

        await Assert.That(union.Runs).IsEqualTo(7u);
        await Assert.That(union.Entries.Keys.Order().ToList()).IsEquivalentTo(new List<ulong> { 1, 2, 3 });
        await Assert.That(union.Entries[2].Verdict).IsEqualTo(HistoryVerdict.Survived);
        await Assert.That(RunHistory.Union([a])).IsSameReferenceAs(a);
    }

    [Test]
    public async Task The_suite_is_named_within_the_checkout_whichever_target_asks()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        var tests = Project("test/Lib.Tests/Lib.Tests.csproj");

        await Assert.That(HistoryStore.SuiteId(tests)).IsEqualTo("test/Lib.Tests/Lib.Tests.csproj");
    }
}
