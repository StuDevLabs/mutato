namespace Engine.Tests;

/// <summary>
/// Verify snapshot suites under warm lanes (SuiteQuirks). Verify refuses to run one snapshot test
/// twice in a process ("The prefix has already been used"), and a warm lane reruns covering tests
/// for mutant after mutant — so without help every mutant after a test's first rerun is falsely
/// Killed, including the equivalent ones. The fixture's <c>Shapes</c> has exactly three equivalent
/// mutants (the <c>&gt;</c> → <c>&gt;=</c> boundaries the tests never reach), so the right answer is
/// those three Survived and nothing else.
///
/// <para>One worker on purpose: every mutant shares one process, the worst case for a rerun leak,
/// so a single false kill shows.</para>
/// </summary>
public class VerifyRerunTests
{
    private static readonly string[] Equivalent = ["n >= 100", "n >= 10", "x >= 100"];

    private static (ProcResult Run, List<ReportMutant> Mutants) Mutate(string testsProject, string key,
        IReadOnlyDictionary<string, string>? env = null)
    {
        Harness.CleanFixture("VerifyRerun");
        var fx = Harness.Fixture("VerifyRerun");
        var report = Path.Combine(Harness.ScratchDir(key), "report.json");
        // The clean replay is off in every arm: a replay of a Verify test is itself a rerun, fails without the
        // quirk, and moves the mutant to a fresh worker, so it would hide a false kill the quirk exists to prevent. The
        // shared-failure check is off for the same reason: the prefix failure repeats word for word.
        var withEnv = new Dictionary<string, string>(env ?? new Dictionary<string, string>())
        {
            ["MUTATO_CLEAN_REPLAY"] = "0",
            ["MUTATO_SHARED_FAILURES"] = "0",
        };
        var r = Harness.Mutate("VerifyRerun", withEnv,
            "--project", Path.Combine(fx, "VerifyRerun", "VerifyRerun.csproj"),
            "--test-project", Path.Combine(fx, testsProject, testsProject + ".csproj"),
            "--json", report,
            "--workers", "1",
            // These pin what the quirk does on its own; the default second pass would mask it.
            "--no-recheck");
        return (r, File.Exists(report) ? Harness.ParseReport(report) : []);
    }

    [Test, NotInParallel("fixture:VerifyRerun")]
    [Arguments("VerifyRerun.XunitV3.Tests", "Verify.XunitV3")] // native xUnit v3 host, default ALC
    [Arguments("VerifyRerun.TUnit.Tests", "Verify.TUnit")] // isolated MTP host, private ALC
    [Arguments("VerifyRerun.XunitV2.Tests", "Verify.Xunit")] // in-process VSTest adapter host
    public async Task Verify_suites_score_only_the_equivalent_mutants_as_survivors(string testsProject,
        string verifyPackage)
    {
        var verify = Harness.PackageVersion("VerifyRerun", testsProject, verifyPackage);
        var (r, mutants) = Mutate(testsProject, "verify-rerun-" + testsProject);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(r.ExitCode == 0)
            .IsTrue()
            .Because($"expected exit 0 (completed; survivors are not a failure), got {r.ExitCode}:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains($"quirks    : Verify {verify}").Because(
            "the run must say it relaxed Verify's unique-prefix check:\n" + r.Merged);

        var survived = mutants.Where(m => m.Status == "Survived").Select(m => m.Replacement).Order().ToList();
        await Assert.That(survived).IsEquivalentTo(Equivalent).Because(
            "exactly the equivalent boundary mutants survive — a missing one was falsely Killed by a rerun:\n"
            + string.Join("\n", mutants.Select(m => m.ToString())) + "\n" + r.Merged);
    }

    // Verify 33.9+: every suite process starts with Verify_AssertOnly and Verify_FailFast
    // (TestHostEnv), so a kill reads the .verified. file and writes nothing beside the tests. With no .received. file
    // there is no collision to recheck and nothing left to tidy, and the run names the modes beside the version.
    [Test, NotInParallel("fixture:VerifyRerun")]
    public async Task Verify_33_9_runs_assert_only_and_writes_no_received_files()
    {
        var verify = Harness.PackageVersion("VerifyRerun", "VerifyRerun.AssertOnly.Tests", "Verify.XunitV3");
        var (r, mutants) = Mutate("VerifyRerun.AssertOnly.Tests", "verify-rerun-assert-only");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode == 0).IsTrue().Because($"expected exit 0, got {r.ExitCode}:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains($"quirks    : Verify {verify} (assert-only, fail-fast)").Because(
            "the run must say Verify ran read-only:\n" + r.Merged);
        await Assert.That(r.StdOut).DoesNotContain("snapshots : removed").Because(
            "an assert-only Verify writes no .received. file for the run to tidy:\n" + r.Merged);
        await Assert.That(mutants.Count(m => m.Status == "Killed")).IsGreaterThan(0).Because(
            "the fixture must kill something, or no failure was written:\n" + r.Merged);

        var survived = mutants.Where(m => m.Status == "Survived").Select(m => m.Replacement).Order().ToList();
        await Assert.That(survived).IsEquivalentTo(Equivalent).Because(
            "exactly the equivalent boundary mutants survive:\n"
            + string.Join("\n", mutants.Select(m => m.ToString())) + "\n" + r.Merged);
    }

    // The control that proves the fixture bites: with the quirk off, the same run falsely kills an
    // equivalent mutant. If this ever passes with all three surviving, the fixture no longer
    // exercises the rerun and the test above proves nothing.
    [Test, NotInParallel("fixture:VerifyRerun")]
    public async Task Without_the_quirk_a_rerun_falsely_kills_an_equivalent_mutant()
    {
        var (r, mutants) = Mutate("VerifyRerun.XunitV3.Tests", "verify-rerun-noquirks",
            new Dictionary<string, string> { ["MUTATO_NO_QUIRKS"] = "1" });

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).DoesNotContain("quirks    :");
        var falselyKilled = mutants.Where(m => Equivalent.Contains(m.Replacement) && m.Status == "Killed").ToList();
        await Assert.That(falselyKilled.Count).IsGreaterThan(0).Because(
            "with no quirk, Verify's prefix check must fail a rerun:\n"
            + string.Join("\n", mutants.Select(m => m.ToString())) + "\n" + r.Merged);
    }

    // A Verify with the check but no public switch (11–18; here a stand-in assembly named Verify):
    // the quirk cannot apply, so the run must measure in-process idempotence on its own and say the
    // warm verdicts are not reproducible — not score the fallout silently. Even with the second pass
    // switched off (`Mutate` passes --no-recheck): this is the one case that overrides the opt-out.
    [Test, NotInParallel("fixture:VerifyRerun")]
    public async Task A_Verify_without_the_switch_triggers_the_idempotence_check_unasked()
    {
        var (r, _) = Mutate("VerifyRerun.OldVerify.Tests", "verify-rerun-old");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("second unmutated pass (as --recheck)").Because(
            "an unapplied quirk must run the second pass without --recheck:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("has no public VerifierSettings.DisableRequireUniquePrefix()");
        // Either wording: confined to a class or two, or not.
        await Assert.That(
            r.StdOut.Contains("not idempotent in-process", StringComparison.OrdinalIgnoreCase)).IsTrue().Because(
            "the second pass must report the suite cannot run twice in-process:\n" + r.Merged);
    }

    // A suite whose tests accept a changed snapshot (AutoVerify), on a Verify without assert-only mode: accepting a
    // mutant's output would pass the test and overwrite the committed file. Run on a copy, which it could overwrite.
    //
    // Revert check: without SuiteQuirks' refusal, mutants of Describe and Greet read Survived and their files change;
    // with the global AutoVerify, those of all three do.
    [Test, NotInParallel("fixture:VerifyRerun")]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_suite_that_accepts_changed_snapshots_still_kills_and_keeps_its_files(bool global)
    {
        var root = Harness.CopyFixture("VerifyRerun", "verify-auto-" + global);
        var tests = Path.Combine(root, "VerifyRerun.AutoVerify.Tests");
        var before = Snapshots();
        var report = Path.Combine(Harness.ScratchDir("verify-auto-out-" + global), "report.json");
        var r = Harness.MutateIn(root, new Dictionary<string, string> { ["VERIFYRERUN_GLOBAL"] = global ? "1" : "0" },
            "--project", Path.Combine(root, "VerifyRerun", "VerifyRerun.csproj"),
            "--test-project", Path.Combine(tests, "VerifyRerun.AutoVerify.Tests.csproj"),
            "--json", report,
            "--workers", "1");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        var mutants = Harness.ParseReport(report);
        var survived = mutants.Where(m => m.Status == "Survived").Select(m => m.Replacement).Order().ToList();
        await Assert.That(survived).IsEquivalentTo(Equivalent).Because(
            string.Join("\n", mutants) + "\n" + r.Merged);
        await Assert.That(Snapshots()).IsEqualTo(before).Because(r.Merged);
        await Assert.That(r.StdOut).DoesNotContain("changed while the run was on").Because(r.Merged);

        string Snapshots() => string.Join("\n", Directory.GetFiles(tests, "*.verified.*").Order()
            .Select(f => $"{Path.GetFileName(f)}: {File.ReadAllText(f)}"));
    }
}
