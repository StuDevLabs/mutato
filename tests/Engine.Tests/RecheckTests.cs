using System.Text.RegularExpressions;

namespace Engine.Tests;

/// <summary>
/// The second unmutated pass (`--recheck`). Two signals fall out of running the suite twice
/// at baseline and diffing, and the first two fixtures are each engineered to produce exactly one of them:
///
/// <list type="bullet">
/// <item><b>FirstTouchCache</b> — an idempotent suite over a library with a static memo and a
/// <c>Lazy&lt;T&gt;</c>. The mutants inside those first-touch regions execute in pass 1 and not in
/// pass 2, so they must be found and rerouted cold; the deliberately-uncached control mutant must
/// NOT be, which is what catches a blanket false positive.</item>
/// <item><b>NonIdempotentSuite</b> — a suite whose tests accumulate into static state, so a second
/// unmutated run fails. mutato must say so and must REFUSE to reroute, because a pass-2 failure
/// makes the coverage diff meaningless (a test that died early never reached the code whose absence
/// would otherwise read as "first touch only").</item>
/// <item><b>FirstTouchMemo</b> — first-touch mutants only a full suite run kills, and a second pass that can be held up,
/// for what a pass landing late does to them.</item>
/// </list>
///
/// Unlike the isolation audit (see <see cref="IsolationAuditTests"/>), both signals here are
/// deterministic, so the positive cases are directly testable.
/// </summary>
public class RecheckTests
{
    [Test, NotInParallel("fixture:FirstTouchCache")]
    public async Task First_touch_mutants_are_found_and_rerouted_cold()
    {
        Harness.CleanFixture("FirstTouchCache");
        var scratch = Harness.ScratchDir("recheck-firsttouch");
        var report = Path.Combine(scratch, "report.json");
        var fx = Harness.Fixture("FirstTouchCache");

        var r = Harness.Mutate("FirstTouchCache",
            "--project", Path.Combine(fx, "FirstTouchCache", "FirstTouchCache.csproj"),
            "--test-project", Path.Combine(fx, "FirstTouchCache.Tests", "FirstTouchCache.Tests.csproj"),
            "--json", report,
            "--workers", "2",
            "--recheck");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(File.Exists(report))
            .IsTrue()
            .Because("no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);

        // This fixture IS idempotent, so the scan must run rather than bail on an idempotence failure.
        await Assert.That(r.StdOut).DoesNotContain("NOT idempotent").Because(
            "FirstTouchCache holds no accumulating test state — it must pass the idempotence check:\n" + r.Merged);

        var found = Regex.Match(r.StdOut, @"--recheck: (\d+) mutant\(s\) only execute on first touch");
        await Assert.That(found.Success).IsTrue().Because(
            "the static memo / Lazy regions must be detected as first-touch-only:\n" + r.Merged);
        await Assert.That(int.Parse(found.Groups[1].Value)).IsGreaterThan(0);

        // Rerouted, not merely reported: the whole point is that they get evaluated somewhere they
        // can be trusted. The fixture is tiny, so nothing should hit the reroute budget.
        var rerouted = Regex.Match(r.StdOut, @"→ (\d+) rerouted to cold full-suite runs");
        await Assert.That(rerouted.Success).IsTrue().Because("no reroute happened:\n" + r.Merged);
        await Assert.That(rerouted.Groups[1].Value).IsEqualTo(found.Groups[1].Value).Because(
            "a fixture this small must not trip the reroute budget — Found and Rerouted should match:\n" + r.Merged);

        // Every mutant still gets a real verdict. A first-touch mutant reported NoCoverage would mean
        // we had suppressed it (the retired lane-priming behaviour) rather than evaluated it.
        var mutants = Harness.ParseReport(report);
        await Assert.That(mutants.Count).IsGreaterThan(0);
        await Assert.That(mutants.Any(m => m.Status == "NoCoverage")).IsFalse().Because(
            "rerouting must PRESERVE these mutants in the score, not drop them to NoCoverage:\n" +
            string.Join("\n", mutants.Select(m => m.ToString())) + "\n" + r.Merged);
    }

    /// <summary>
    /// The pass's answer kept in the run history, on a scratch copy of FirstTouchCache. Two clean passes in a row
    /// let the third run take the answer, rerouting the same first-touch mutants to the same verdicts; --recheck still
    /// runs the pass, and a comment edit to the code under test changes the build, so the pass runs again.
    ///
    /// Revert check: without the history's first-touch set the third run reroutes nothing and its first-touch
    /// mutants read Survived in the warm lanes.
    /// </summary>
    [Test]
    public async Task A_clean_recheck_is_taken_from_the_history_while_the_build_is_unchanged()
    {
        var root = Harness.CopyFixture("FirstTouchCache", "recheck-remembered");
        var scratch = Harness.ScratchDir("recheck-remembered-out");
        var history = Path.Combine(scratch, "history.bin");

        ProcResult Run(string report, params string[] extra) => Harness.MutateIn(root,
        [
            "--project", Path.Combine(root, "FirstTouchCache", "FirstTouchCache.csproj"),
            "--test-project", Path.Combine(root, "FirstTouchCache.Tests", "FirstTouchCache.Tests.csproj"),
            "--json", report,
            "--workers", "2",
            "--history", history,
            .. extra,
        ]);

        const string ran = "second unmutated pass (recheck";
        const string taken = "recheck   : not run";

        string Rerouted(ProcResult r) => Regex
            .Match(r.StdOut, @"(\d+) mutant\(s\) only execute on first touch")
            .Groups[1]
            .Value;

        string Verdicts(string report) => string.Join(",", Harness.ParseReport(report).Select(m => m.Status));

        var first = Path.Combine(scratch, "first.json");
        var r1 = Run(first);
        await Assert.That(r1.TimedOut).IsFalse().Because(r1.Merged);
        await Assert.That(r1.StdOut).Contains(ran).Because(r1.Merged);
        await Assert.That(Rerouted(r1)).IsNotEqualTo("").Because(r1.Merged);

        var r2 = Run(Path.Combine(scratch, "second.json"));
        await Assert.That(r2.StdOut).Contains(ran).Because("one clean pass isn't enough:\n" + r2.Merged);

        var third = Path.Combine(scratch, "third.json");
        var r3 = Run(third);
        await Assert.That(r3.TimedOut).IsFalse().Because(r3.Merged);
        await Assert.That(r3.StdOut).DoesNotContain(ran).Because(r3.Merged);
        await Assert.That(r3.StdOut).Contains(taken).Because(r3.Merged);
        await Assert.That(Rerouted(r3)).IsEqualTo(Rerouted(r1)).Because(r3.Merged);
        await Assert.That(Verdicts(third)).IsEqualTo(Verdicts(first)).Because(r3.Merged);

        var r4 = Run(Path.Combine(scratch, "forced.json"), "--recheck");
        await Assert.That(r4.StdOut).Contains(ran).Because("--recheck asks for the pass itself:\n" + r4.Merged);

        var source = Path.Combine(root, "FirstTouchCache", "Classifier.cs");
        File.WriteAllText(source, "// edited\n" + File.ReadAllText(source));
        var r5 = Run(Path.Combine(scratch, "edited.json"));
        await Assert.That(r5.StdOut).Contains(ran).Because("an edit changes the build:\n" + r5.Merged);
        await Assert.That(r5.StdOut).DoesNotContain(taken).Because(r5.Merged);
    }

    /// <summary>
    /// The default second pass of a run scoped to some lines, on a scratch copy of FirstTouchCache whose suite also has a
    /// test that fails its second run and reaches none of those lines. Only the tests that reach the run's mutants run
    /// again, so the first-touch mutants are still found and the unrelated leak says nothing about this run. Two clean
    /// passes are remembered for that scope alone: other lines of the same build run a pass of their own. --recheck still
    /// checks the whole suite, and finds the leak.
    ///
    /// Revert check: with the whole suite re-run, the leak refuses the scan and no first-touch mutant is found.
    /// </summary>
    [Test]
    [Arguments("xunit")]
    [Arguments("mtp")]
    public async Task A_scoped_run_rechecks_only_the_tests_that_reach_its_mutants(string host)
    {
        var root = Harness.CopyFixture("FirstTouchCache", "recheck-scoped-" + host);
        var scratch = Harness.ScratchDir("recheck-scoped-out-" + host);
        var history = Path.Combine(scratch, "history.bin");
        var source = Path.Combine(root, "FirstTouchCache", "Classifier.cs");
        File.WriteAllText(source, File.ReadAllText(source).Replace(
            "public static int Bump(int n) => n + 1;",
            "public static int Bump(int n) => n + 1;\n    public static int Twice(int n) => n * 2;"));
        File.WriteAllText(Path.Combine(root, "FirstTouchCache.Tests", "LeakyTests.cs"),
            """
            namespace FirstTouchCache.Tests;

            public class LeakyTests
            {
                static int s_runs;

                [Fact]
                public void Passes_only_once_per_process()
                {
                    Assert.Equal(4, Classifier.Twice(2));
                    Assert.Equal(1, ++s_runs);
                }
            }
            """);
        var lines = File.ReadAllLines(source);

        int LineOf(string text) => Array.FindIndex(lines, l => l.Contains(text, StringComparison.Ordinal)) + 1;

        var region = $"Classifier.cs:{LineOf("var isLong")}-{LineOf("score = isTagged")}";

        ProcResult Run(string files, params string[] extra) => Harness.MutateIn(root,
        [
            "--project", Path.Combine(root, "FirstTouchCache", "FirstTouchCache.csproj"),
            "--test-project", Path.Combine(root, "FirstTouchCache.Tests", "FirstTouchCache.Tests.csproj"),
            "--workers", "2",
            "--host", host,
            "--history", history,
            "--files", files,
            .. extra,
        ]);

        // Five of the eight tests call Classify.
        const string narrowed = "re-running the 5 test(s) that reach this run's mutants";
        for (var run = 1; run <= 2; run++)
        {
            var r = Run(region);
            await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
            await Assert.That(r.StdOut).Contains(narrowed).Because(r.Merged);
            await Assert.That(r.StdOut).DoesNotContain("idempotent in-process").Because(r.Merged);
            await Assert.That(Regex.IsMatch(r.StdOut, @"--recheck: [1-9]\d* mutant\(s\) only execute on first touch"))
                .IsTrue().Because(r.Merged);
        }

        var remembered = Run(region);
        await Assert.That(remembered.StdOut).Contains("recheck   : not run").Because(remembered.Merged);
        await Assert.That(remembered.StdOut).Contains("first touch").Because(remembered.Merged);

        var elsewhere = Run($"Classifier.cs:{LineOf("int Bump")}");
        await Assert.That(elsewhere.StdOut).Contains("re-running the 1 test(s) that reach this run's mutants")
            .Because("another scope's answer isn't this one's:\n" + elsewhere.Merged);

        var whole = Run(region, "--recheck");
        await Assert.That(whole.StdOut).Contains("re-running the suite").Because(whole.Merged);
        await Assert.That(whole.StdOut).Contains("not idempotent in-process").Because(whole.Merged);
    }

    /// <summary>
    /// A first-touch set that changes between runs, on a scratch copy of FirstTouchOrder. Run 1's pass finds
    /// Compute's mutants first-touch only and kills them cold. Run 2 sets FIRST_TOUCH_ORDER_FRESH=1, so a test asks the
    /// cache for a new value on every pass and run 2's own pass doesn't find them, as when another test fills the cache
    /// first: the history's marks keep them first-touch, so they go
    /// cold again and keep their kills. Run 3 skips the pass (--no-recheck) and the history's verdicts (--no-reuse), so
    /// Compute's mutants run warm; one whose cache the lane filled first survives there, and as the history saw it
    /// killed under the same code and tests, it is read again in a fresh worker, where it is killed.
    ///
    /// Revert check: without the marks run 2 reroutes nothing ("no first-touch-only mutants"); without the fresh-worker
    /// read run 3 scores a Compute mutant Survived. The read's kill is checked by the clean-replay vet, which passes here;
    /// run 4 has the check refuse it, and a cold full-suite run decides instead.
    /// </summary>
    [Test]
    public async Task First_touch_verdicts_survive_a_run_whose_pass_misses_them()
    {
        var root = Harness.CopyFixture("FirstTouchOrder", "recheck-first-touch-order");
        var scratch = Harness.ScratchDir("recheck-first-touch-order-out");
        var history = Path.Combine(scratch, "history.bin");

        ProcResult Run(string report, Dictionary<string, string>? env, params string[] extra) => Harness.MutateIn(root,
            env,
        [
            "--project", Path.Combine(root, "FirstTouchOrder", "FirstTouchOrder.csproj"),
            "--test-project", Path.Combine(root, "FirstTouchOrder.Tests", "FirstTouchOrder.Tests.csproj"),
            "--json", report,
            "--workers", "1",
            "--history", history,
            .. extra,
        ]);

        string Verdicts(string report) =>
            string.Join("\n", Harness.ParseReport(report).Select(m => m.ToString()).Order(StringComparer.Ordinal));

        var first = Path.Combine(scratch, "first.json");
        var r1 = Run(first, null);
        await Assert.That(r1.TimedOut).IsFalse().Because(r1.Merged);
        var found = Regex.Match(r1.StdOut, @"--recheck: (\d+) mutant\(s\) only execute on first touch");
        await Assert.That(found.Success).IsTrue().Because(r1.Merged);
        var firstTouch = int.Parse(found.Groups[1].Value);
        await Assert.That(firstTouch).IsGreaterThan(0);
        var before = Verdicts(first);
        await Assert.That(before).DoesNotContain("Survived").Because(r1.Merged);

        var second = Path.Combine(scratch, "second.json");
        var r2 = Run(second, new Dictionary<string, string> { ["FIRST_TOUCH_ORDER_FRESH"] = "1" });
        await Assert.That(r2.TimedOut).IsFalse().Because(r2.Merged);
        await Assert.That(r2.StdOut).Contains($"--recheck: {firstTouch} mutant(s) only execute on first touch")
            .Because("the history's marks keep run 1's first-touch mutants:\n" + r2.Merged);
        await Assert.That(r2.StdOut).Contains($"{firstTouch} of them are not in this run's answer").Because(r2.Merged);
        await Assert.That(Verdicts(second)).IsEqualTo(before).Because(r2.Merged);

        var third = Path.Combine(scratch, "third.json");
        var r3 = Run(third, null, "--no-recheck", "--no-reuse");
        await Assert.That(r3.TimedOut).IsFalse().Because(r3.Merged);
        await Assert.That(Regex.IsMatch(r3.StdOut,
                @"(\d+) survivor\(s\) of last run's kills read again in a fresh worker; [1-9]\d* killed there"))
            .IsTrue().Because("a warm survivor the history saw killed is read again:\n" + r3.Merged);
        // The mutant built Compute's cache in the fresh worker, so the replay there fails; Two_units passes alone with no
        // mutant in a new worker, so the kill stands rather than going to a cold run.
        await Assert.That(r3.StdOut).DoesNotContain("also fails alone with no mutant active").Because(r3.Merged);
        await Assert.That(Verdicts(third)).IsEqualTo(before).Because(r3.Merged);

        // Run 4 takes no fresh read's kill on trust (MUTATO_KILL_RECHECK_CONTROL=fail, as for a test that fails alone
        // whatever runs): the read's mutant goes on to a cold full-suite run, which kills it with the cache unbuilt.
        var fourth = Path.Combine(scratch, "fourth.json");
        var r4 = Run(fourth, new Dictionary<string, string> { ["MUTATO_KILL_RECHECK_CONTROL"] = "fail" },
            "--no-recheck", "--no-reuse");
        await Assert.That(r4.TimedOut).IsFalse().Because(r4.Merged);
        await Assert.That(Regex.IsMatch(r4.StdOut,
                @"0 killed there, a survivor a cache in the warm worker hid; [1-9]\d* failed there with nothing to vouch "
                + "for the kill"))
            .IsTrue().Because(r4.Merged);
        await Assert.That(Verdicts(fourth)).IsEqualTo(before).Because(r4.Merged);
    }

    [Test, NotInParallel("fixture:NonIdempotentSuite")]
    public async Task Non_idempotent_suite_is_reported_and_blocks_rerouting()
    {
        Harness.CleanFixture("NonIdempotentSuite");
        var scratch = Harness.ScratchDir("recheck-nonidempotent");
        var report = Path.Combine(scratch, "report.json");
        var fx = Harness.Fixture("NonIdempotentSuite");

        var r = Harness.Mutate("NonIdempotentSuite",
            "--project", Path.Combine(fx, "NonIdempotentSuite", "NonIdempotentSuite.csproj"),
            "--test-project", Path.Combine(fx, "NonIdempotentSuite.Tests", "NonIdempotentSuite.Tests.csproj"),
            "--json", report,
            "--workers", "2",
            "--recheck");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);

        // The FIRST pass is green, so the run proceeds and scores normally — the idempotence failure
        // is a warning about trustworthiness, not a reason to refuse to run.
        await Assert.That(File.Exists(report)).IsTrue().Because(
            "a non-idempotent suite must still produce a report — the second pass is diagnostic:\n" + r.Merged);

        await Assert.That(r.StdOut).Contains("not idempotent in-process").Because(
            "the accumulating static state in this fixture's tests must be detected:\n" + r.Merged);
        // Its failures are all in one class, so the run names it and what it puts at risk instead of disowning every
        // verdict.
        await Assert.That(r.StdOut).Contains("--exclude-test-class NonIdempotentSuite.Tests.WrapPipelineTests").Because(
            r.Merged);
        await Assert.That(r.StdOut).DoesNotContain("NO verdict").Because(r.Merged);

        // And it must NOT reroute on that evidence: pass-2 failures make the coverage diff unsound,
        // so silently cold-routing whatever looked absent would be acting on noise.
        await Assert.That(r.StdOut).DoesNotContain("only execute on first touch").Because(
            "a failed second pass invalidates the coverage diff — no reroute may be attempted:\n" + r.Merged);
    }

    [Test, NotInParallel("fixture:NonIdempotentSuite")]
    public async Task Baseline_only_still_reports_the_idempotence_verdict()
    {
        Harness.CleanFixture("NonIdempotentSuite");
        var fx = Harness.Fixture("NonIdempotentSuite");

        // `--baseline-only --recheck` is the cheapest useful trust check there is: "is this suite even
        // fit for warm mutation testing?", answered without mutating anything, so the
        // second pass's answer must be reported even though --baseline-only returns before the sweep.
        var r = Harness.Mutate("NonIdempotentSuite",
            "--project", Path.Combine(fx, "NonIdempotentSuite", "NonIdempotentSuite.csproj"),
            "--test-project", Path.Combine(fx, "NonIdempotentSuite.Tests", "NonIdempotentSuite.Tests.csproj"),
            "--baseline-only",
            "--recheck");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("not idempotent in-process").Because(
            "--baseline-only must not pay for the second pass and then discard its verdict:\n" + r.Merged);
        // The first pass is green, so --baseline-only's own contract still says success.
        await Assert.That(r.ExitCode).IsEqualTo(0);
    }

    /// <summary>
    /// A warm survivor reused from an earlier <c>--no-recheck</c> run must not keep its stale warm verdict when a later
    /// run with <c>--recheck</c> finds it is first-touch only: the overlapped recheck withdraws the reuse and re-decides
    /// it in a cold full-suite run. FirstTouchMemo's survivors are ones only that run kills, and its slow second pass
    /// lands after the reuse, so the verdict shows both.
    /// </summary>
    [Test]
    public async Task A_reused_warm_survivor_found_first_touch_is_redecided_cold()
    {
        var scratch = Harness.ScratchDir("recheck-reused-firsttouch-out");
        var root = Harness.CopyFixture("FirstTouchMemo", "recheck-reused-firsttouch");
        var history = Path.Combine(scratch, "history.bin");

        var warmReport = Path.Combine(scratch, "warm.json");
        var first = MutateMemo(root, warmReport, history, [], "--no-recheck");
        await Assert.That(Load("Memo.cs", warmReport)).IsEquivalentTo(["Survived", "Survived"]).Because(first.Merged);

        var recheckReport = Path.Combine(scratch, "recheck.json");
        var second = MutateMemo(root, recheckReport, history, new() { ["SECOND_PASS_MS"] = SlowPassMs },
            "--recheck", "--reuse");
        await Assert.That(second.StdOut).Contains("2 survivor(s) and 0 hang(s) reused, not re-run")
            .Because("with nothing reused there is nothing to withdraw:\n" + second.Merged);
        await Assert.That(Load("Memo.cs", recheckReport)).IsEquivalentTo(["Killed", "Killed"]).Because(second.Merged);
    }

    /// <summary>
    /// A mutant that runs under a type initializer and is also first-touch only belongs to the first-touch scan. Past
    /// the reroute budget its survivor is unverified, whether the second pass lands before the mutants are routed or
    /// during the sweep. Routed on the late pass alone, it went on to a cold full-suite run and was scored.
    /// </summary>
    [Test]
    public async Task A_late_second_pass_leaves_a_type_init_mutant_with_the_verdict_an_early_one_gives()
    {
        var scratch = Harness.ScratchDir("recheck-late-typeinit-out");
        var root = Harness.CopyFixture("FirstTouchMemo", "recheck-late-typeinit");

        foreach (var passMs in new[] { "0", SlowPassMs })
        {
            var report = Path.Combine(scratch, $"pass-{passMs}.json");
            var r = MutateMemo(root, report, Path.Combine(scratch, $"pass-{passMs}.bin"),
                new() { ["SECOND_PASS_MS"] = passMs, ["MUTATO_FIRST_TOUCH_BUDGET_MS"] = "0" }, "--recheck");
            await Assert.That(r.StdOut).Contains("4 mutant(s) only execute on first touch").Because(r.Merged);
            await Assert.That(Load("Rates.cs", report)).IsEquivalentTo(["Ignored", "Ignored"])
                .Because($"with a second pass held up {passMs} ms:\n" + r.Merged);
        }
    }

    /// <summary>Long enough that FirstTouchMemo's second pass is still running when its mutants are routed.</summary>
    private const string SlowPassMs = "4000";

    private static ProcResult MutateMemo(string root, string report, string history, Dictionary<string, string> env,
        params string[] extra)
    {
        return Harness.MutateIn(root, env,
        [
            "--project", Path.Combine(root, "FirstTouchMemo", "FirstTouchMemo.csproj"),
            "--test-project", Path.Combine(root, "FirstTouchMemo.Tests", "FirstTouchMemo.Tests.csproj"),
            "--json", report,
            "--workers", "2",
            "--history", history,
            .. extra,
        ]);
    }

    /// <summary>The verdicts on the helper behind <paramref name="file"/>'s cached value.</summary>
    private static List<string> Load(string file, string report)
    {
        var line = file == "Memo.cs" ? 19 : 13;
        return Harness.ParseReport(report).Where(m => m.File == file && m.Line == line).Select(m => m.Status).ToList();
    }
}
