using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The second unmutated pass's answer as the run history keeps it. A run takes it only for a byte-identical
/// build of the tests, after enough clean passes in a row, never once one has failed, and not when the pass is due
/// again; and what it takes reroutes the same first-touch mutants the pass would have.
/// </summary>
public class RecheckMemoryTests
{
    private const ulong Build = 0xB01D;
    private const string Host = "xunit";
    private const string Setup = "tests=T.csproj;tf=;configuration=Debug";
    private static readonly string Engine = VerdictEpoch.Engine;

    private static RecheckObservation Saw(RecheckAnswer answer, params ulong[] firstTouch) =>
        new(Build, Engine, Host, Setup, answer, firstTouch);

    /// <summary>The history after each answer in turn, one run apiece, on day <paramref name="today"/>.</summary>
    private static RunHistory After(int today, params RecheckAnswer?[] answers)
    {
        var h = new RunHistory();
        foreach (var a in answers)
        {
            h = h.Next(new Dictionary<ulong, HistoryEntry>(), new HistorySource("", Engine, Host, 0), today,
                [new SuiteObservation(a is { } answer ? Saw(answer, 7, 9) : null, null)]);
        }
        return h;
    }

    private static RecheckRecord? Skippable(RunHistory h, int today, ulong build = Build, string? engine = null,
        string host = Host, string setup = Setup) =>
        RecheckMemory.Skippable(h, build, engine ?? Engine, host, setup, today);

    [Test]
    public async Task The_answer_is_taken_only_after_two_clean_passes_in_a_row()
    {
        var today = RunHistory.Today(TimeProvider.System);
        await Assert.That(Skippable(After(today, RecheckAnswer.Clean), today)).IsNull();
        var twice = Skippable(After(today, RecheckAnswer.Clean, RecheckAnswer.Clean), today);
        await Assert.That(twice).IsNotNull();
        await Assert.That(twice!.CleanStreak).IsEqualTo(2);
        await Assert.That(twice.FirstTouch).IsEquivalentTo(new ulong[] { 7, 9 });
        // No answer (the worker died on the pass) restarts the streak.
        await Assert.That(
                Skippable(After(today, RecheckAnswer.Clean, RecheckAnswer.NoAnswer, RecheckAnswer.Clean), today))
            .IsNull();
    }

    [Test]
    public async Task A_failed_pass_marks_its_build_for_good()
    {
        var today = RunHistory.Today(TimeProvider.System);
        var h = After(today, RecheckAnswer.Failed, RecheckAnswer.Clean, RecheckAnswer.Clean, RecheckAnswer.Clean);
        await Assert.That(h.Rechecks.Single().Failed).IsTrue();
        await Assert.That(h.Rechecks.Single().CleanStreak).IsEqualTo(3);
        await Assert.That(Skippable(h, today)).IsNull();
    }

    [Test]
    public async Task The_answer_holds_only_for_the_same_build_engine_host_and_setup()
    {
        var today = RunHistory.Today(TimeProvider.System);
        var h = After(today, RecheckAnswer.Clean, RecheckAnswer.Clean);
        await Assert.That(Skippable(h, today)).IsNotNull();
        await Assert.That(Skippable(h, today, build: Build + 1)).IsNull();
        await Assert.That(Skippable(h, today, engine: Engine + "+other")).IsNull();
        await Assert.That(Skippable(h, today, host: "mtp")).IsNull();
        await Assert.That(Skippable(h, today, setup: Setup + "x")).IsNull();
    }

    /// <summary>A pass over some of the tests is remembered for the same mutants of the same build, whatever order they
    /// come in, and never as the whole suite's answer.</summary>
    [Test]
    public async Task A_partial_pass_is_remembered_apart_from_the_whole_suites()
    {
        var scoped = RecheckMemory.Scoped(Build, [3, 1, 2]);
        await Assert.That(RecheckMemory.Scoped(Build, [1, 2, 3])).IsEqualTo(scoped);
        await Assert.That(scoped).IsNotEqualTo(Build);
        await Assert.That(RecheckMemory.Scoped(Build, [1, 2])).IsNotEqualTo(scoped);
        await Assert.That(RecheckMemory.Scoped(Build, [12, 3])).IsNotEqualTo(RecheckMemory.Scoped(Build, [1, 23]));
        await Assert.That(RecheckMemory.Scoped(Build + 1, [1, 2, 3])).IsNotEqualTo(scoped);
    }

    /// <summary>A failed pass over some of the tests contradicts a clean one over all of them, so it stops every answer
    /// under its build, that scope's own and any other's too; a clean one adds to no answer but its own.</summary>
    [Test]
    public async Task A_failed_partial_pass_marks_the_whole_build()
    {
        var today = RunHistory.Today(TimeProvider.System);
        HashSet<int> some = [1, 2], others = [3];

        RunHistory Then(RunHistory h, IReadOnlySet<int>? mutants, RecheckAnswer answer) =>
            h.Next(new Dictionary<ulong, HistoryEntry>(), new HistorySource("", Engine, Host, 0), today,
                [
                    new SuiteObservation(
                        Saw(answer) with { Mutants = mutants },
                        null)
                ]);

        RecheckRecord? Taken(RunHistory h, IReadOnlySet<int>? mutants) =>
            RecheckMemory.Skippable(h, Build, Engine, Host, Setup, today, mutants);

        var scoped = Then(Then(new RunHistory(), some, RecheckAnswer.Clean), some, RecheckAnswer.Clean);
        await Assert.That(Taken(scoped, some)).IsNotNull();
        await Assert.That(Taken(scoped, others)).IsNull();
        await Assert.That(Taken(scoped, null)).IsNull();

        var whole = Then(Then(scoped, null, RecheckAnswer.Clean), null, RecheckAnswer.Clean);
        await Assert.That(Taken(whole, others)).IsNotNull();
        var failed = Then(whole, others, RecheckAnswer.Failed);
        await Assert.That(Taken(failed, null)).IsNull();
        await Assert.That(Taken(failed, some)).IsNull();
        await Assert.That(Taken(failed, others)).IsNull();

        // Clean passes over many other scopes don't push the failure out of the capped records.
        var churned = Enumerable.Range(10, RecheckMemory.MaxRecords + 1)
            .Aggregate(failed, (h, id) => Then(h, new HashSet<int> { id }, RecheckAnswer.Clean));
        var again = Then(Then(churned, some, RecheckAnswer.Clean), some, RecheckAnswer.Clean);
        await Assert.That(Taken(again, some)).IsNull();

        // A partial pass that never answered restarts the whole build's streak, and its own.
        var unanswered = Then(whole, some, RecheckAnswer.NoAnswer);
        await Assert.That(Taken(unanswered, null)).IsNull();
        await Assert.That(Taken(unanswered, some)).IsNull();
    }

    [Test]
    public async Task The_pass_runs_again_every_fifth_run_and_after_the_refresh_period()
    {
        var today = RunHistory.Today(TimeProvider.System);
        // Two clean passes, then runs that take the answer (and so record no pass of their own).
        var h = After(today, RecheckAnswer.Clean, RecheckAnswer.Clean);
        var taken = 0;
        while (Skippable(h, today) is not null)
        {
            taken++;
            h = h.Next(new Dictionary<ulong, HistoryEntry>(), new HistorySource("", Engine, Host, 0), today);
        }
        await Assert.That(taken).IsEqualTo(RecheckMemory.RunEvery - 1);

        var recent = After(today, RecheckAnswer.Clean, RecheckAnswer.Clean);
        await Assert.That(Skippable(recent, today + RunHistory.RefreshDays)).IsNotNull();
        await Assert.That(Skippable(recent, today + RunHistory.RefreshDays + 1)).IsNull();
    }

    [Test]
    public async Task Records_round_trip_age_out_and_are_capped()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "recheck-memory", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var today = RunHistory.Today(TimeProvider.System);
            var h = After(today, RecheckAnswer.Clean, RecheckAnswer.Failed);
            var path = Path.Combine(dir, "h.bin");
            h.Write(path);
            var back = RunHistory.Load(path, TextWriter.Null).Rechecks.Single();
            await Assert.That(back).IsEqualTo(h.Rechecks.Single() with { FirstTouch = back.FirstTouch });
            await Assert.That(back.FirstTouch).IsEmpty();

            var old = new RecheckRecord(1, Engine, Host, Setup, 2, false, 0, today - RunHistory.RetainDays - 1, []);
            await Assert.That(RecheckMemory.Fold([old], null, 5, today)).IsEmpty();

            var many = Enumerable.Range(0, RecheckMemory.MaxRecords + 3)
                .Select(i => new RecheckRecord((ulong)i, Engine, Host, Setup, 2, false, (uint)i, today, []));
            var kept = RecheckMemory.Fold(many, null, 50, today);
            await Assert.That(kept.Count).IsEqualTo(RecheckMemory.MaxRecords);
            await Assert.That(kept.Min(r => r.SeenRun)).IsEqualTo(3u);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Test]
    public async Task The_build_fingerprint_follows_every_file_but_test_results()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "build-fingerprint", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        try
        {
            File.WriteAllText(Path.Combine(dir, "Tests.dll"), "tests");
            File.WriteAllText(Path.Combine(dir, "sub", "data.json"), "{}");
            var first = RecheckMemory.BuildFingerprint(dir);
            await Assert.That(first).IsNotNull();
            await Assert.That(RecheckMemory.BuildFingerprint(dir)).IsEqualTo(first);

            // A platform's logs aren't part of the build.
            Directory.CreateDirectory(Path.Combine(dir, "TestResults"));
            File.WriteAllText(Path.Combine(dir, "TestResults", "log.txt"), DateTime.Now.ToString("O"));
            await Assert.That(RecheckMemory.BuildFingerprint(dir)).IsEqualTo(first);

            File.WriteAllText(Path.Combine(dir, "sub", "data.json"), "{ }");
            await Assert.That(RecheckMemory.BuildFingerprint(dir)).IsNotEqualTo(first);
            File.WriteAllText(Path.Combine(dir, "sub", "data.json"), "{}");
            await Assert.That(RecheckMemory.BuildFingerprint(dir)).IsEqualTo(first);

            File.Move(Path.Combine(dir, "sub", "data.json"), Path.Combine(dir, "data.json"));
            var moved = RecheckMemory.BuildFingerprint(dir);
            await Assert.That(moved).IsNotEqualTo(first);

            // However deep a file is, a change to it counts.
            var deep = Path.Combine([dir, .. Enumerable.Range(0, 24).Select(i => $"d{i}")]);
            Directory.CreateDirectory(deep);
            File.WriteAllText(Path.Combine(deep, "deep.txt"), "a");
            var withDeep = RecheckMemory.BuildFingerprint(dir);
            await Assert.That(withDeep).IsNotNull();
            await Assert.That(withDeep).IsNotEqualTo(moved);
            File.WriteAllText(Path.Combine(deep, "deep.txt"), "b");
            await Assert.That(RecheckMemory.BuildFingerprint(dir)).IsNotEqualTo(withDeep);

            // A linked directory (here a loop back up) gives no fingerprint, so nothing is taken from the history.
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(dir, "sub", "up"), dir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return; // Windows without the privilege to make links.
            }
            await Assert.That(RecheckMemory.BuildFingerprint(dir)).IsNull();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Test]
    public async Task A_remembered_answer_reroutes_its_first_touch_mutants_and_reports_nothing_back()
    {
        var remembered = new RecheckRecord(
            Build,
            Engine,
            Host,
            Setup,
            2,
            false,
            0,
            RunHistory.Today(TimeProvider.System),
            [70, 90]);
        // Mutant 1 is warm and first-touch; 2 is first-touch but already cold; 3 isn't first-touch.
        var scan = new FirstTouchScan(
            new BaselineOutcomeView(Passed: 10, Recheck: null, RecheckFile: null, remembered),
            pass1: new() { [1] = ["A"], [2] = ["A"], [3] = ["A"] },
            warm: [Mut(1), Mut(3)], cold: [Mut(2)], workers: 1, coldRunMs: 0,
            remembered: new HashSet<int> { 1, 2 });
        await Assert.That(scan.Ran).IsTrue();
        await Assert.That(scan.Idempotent).IsTrue();
        await Assert.That(scan.Found).IsEqualTo(1);
        await Assert.That(scan.AllFirstTouch).IsEquivalentTo(new[] { 1, 2 });
        // Nothing was observed, so the history isn't told anything.
        await Assert.That(scan.Answer).IsNull();

        // Apply never ran here, so the banner also says mutant 1 was left warm.
        var note = TrustNotes.For(null, scan).Single(n => n.Title == "Second unmutated pass skipped");
        await Assert.That(note.Facts.Single()).IsEqualTo(new TrustFact("Clean in", "the last 2 passes"));
    }

    [Test]
    public async Task A_pass_that_ran_reports_every_first_touch_mutant_whatever_its_route()
    {
        var pass2File = Path.GetTempFileName();
        File.WriteAllLines(pass2File, ["3\tA"]);
        try
        {
            var scan = new FirstTouchScan(
                new BaselineOutcomeView(Passed: 10, new RecheckResult(MutantsCovered: 1, Passed: 10, Failed: 0),
                    pass2File),
                pass1: new() { [1] = ["A"], [2] = ["A"], [3] = ["A"] },
                warm: [Mut(1), Mut(3)], cold: [Mut(2)], workers: 1, coldRunMs: 0);
            await Assert.That(scan.Found).IsEqualTo(1);
            // Mutant 2 is cold this run for another reason; a run that routes it warm needs to know.
            await Assert.That(scan.AllFirstTouch).IsEquivalentTo(new[] { 1, 2 });
            await Assert.That(scan.Answer).IsEqualTo(RecheckAnswer.Clean);

            var failed = new FirstTouchScan(
                new BaselineOutcomeView(Passed: 10, new RecheckResult(MutantsCovered: 1, Passed: 9, Failed: 1),
                    pass2File),
                pass1: new() { [1] = ["A"] }, warm: [Mut(1)], cold: [], workers: 1, coldRunMs: 0);
            await Assert.That(failed.Answer).IsEqualTo(RecheckAnswer.Failed);
            await Assert.That(failed.AllFirstTouch).IsEmpty();

            // Clean, but with no diff to read: it can't say which mutants are first-touch only.
            var unread = new FirstTouchScan(
                new BaselineOutcomeView(Passed: 10, new RecheckResult(MutantsCovered: 1, Passed: 10, Failed: 0),
                    RecheckFile: null),
                pass1: new() { [1] = ["A"] }, warm: [Mut(1)], cold: [], workers: 1, coldRunMs: 0);
            await Assert.That(unread.Answer).IsEqualTo(RecheckAnswer.NoAnswer);
        }
        finally
        {
            File.Delete(pass2File);
        }
    }

    private static Mutant Mut(int id) => new()
    {
        Id = id,
        DeclaringType = "T",
        MethodName = "M",
        Operator = "Arithmetic",
        Symbol = "+ -> -",
    };
}
