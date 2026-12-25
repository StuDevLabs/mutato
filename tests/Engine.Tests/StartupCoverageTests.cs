namespace Engine.Tests;

/// <summary>
/// Sentinel-covered mutants run cold, not guessed. Code that executes
/// only during fixture construction / app startup records coverage under the "*" process
/// sentinel (no ambient test case — the exact shape of WebApplicationFactory/TestServer
/// suites, where Swagger registration and middleware code runs at host boot). "*" is not a
/// test uid: a warm host matches nothing, runs zero tests, and the passed-count gate can
/// only guess. The engine
/// must reroute "*"-covered mutants to the cold phase (full suite, fresh process), where
/// startup re-executes and the verdict is observed: an asserted startup value kills its
/// mutant, an unpinned one is an HONEST survivor. Revert the reroute and the survivor
/// flips to Killed (a gate guess) behind the test-id-drift note.
/// </summary>
[NotInParallel("fixture:StartupCoverage")]
public class StartupCoverageTests
{
    [Test]
    public async Task Sentinel_covered_mutants_run_cold_and_score_honestly()
    {
        Harness.CleanFixture("StartupCoverage");
        var fx = Harness.Fixture("StartupCoverage");
        var scratch = Harness.ScratchDir("startup-coverage");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("StartupCoverage",
            "--project", Path.Combine(fx, "StartupCoverage", "StartupCoverage.csproj"),
            "--test-project", Path.Combine(fx, "StartupCoverage.Tests", "StartupCoverage.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(File.Exists(report))
            .IsTrue()
            .Because("mutato produced no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green");

        // The reroute is surfaced (both mutants ran cold) ...
        await Assert.That(r.StdOut).Contains("covered outside any test context");
        // ... and the passed-count gate had nothing left to guess about.
        await Assert.That(r.StdOut).DoesNotContain("under-ran");

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) =>
            rows.Single(m => m.File == "Startup.cs" && m.Replacement == replacement).Status;

        // Asserted startup value: the cold full-suite run fails -> observed kill.
        await Assert.That(StatusOf("a - b")).IsEqualTo("Killed");
        // Unpinned startup value: the cold run stays green -> an honest survivor. Pre-fix
        // this was scored Killed on no evidence — the assertion that reverts the reroute.
        await Assert.That(StatusOf("n - 1")).IsEqualTo("Survived");

        // Also hit by a named test: tried warm first, and a cold run only for a survivor.
        var nodes = Harness.ReportMutantNodes(report);

        string ReasonOf(string replacement) =>
            nodes.Single(m => m["replacement"]!.GetValue<string>() == replacement)["statusReason"]!.GetValue<string>();

        // A named test fails on it in a warm lane (clean-replayed) or fresh worker: a kill that needed no cold run.
        await Assert.That(StatusOf("x / 2")).IsEqualTo("Killed");
        var reason = ReasonOf("x / 2");
        await Assert.That(reason.StartsWith("warm lane:", StringComparison.Ordinal)
            || reason.StartsWith("fresh worker, a warm-first kill", StringComparison.Ordinal)).IsTrue().Because(reason);
        // The named test passes and only the startup value is pinned. Keeping the warm reading
        // would make this a false survivor, so it has to reach the cold run.
        await Assert.That(StatusOf("x - 10")).IsEqualTo("Killed");
        await Assert.That(ReasonOf("x - 10")).StartsWith("cold one-shot (covered outside any test context)");
        // Pinned nowhere: green warm, green cold, an honest survivor decided by the cold run.
        await Assert.That(StatusOf("x - 5")).IsEqualTo("Survived");
        await Assert.That(ReasonOf("x - 5")).StartsWith("cold one-shot (covered outside any test context)");
        await Assert.That(r.StdOut).Contains(
            "6 mutant(s) also hit outside any test ran warm first: 2 killed there, 4 went on to a cold");

        // A survivor exists; with no break threshold the run still exits 0.
        await Assert.That(r.ExitCode).IsEqualTo(0);
    }

    /// <summary>A warm-first kill has to repeat in a fresh worker. The named test here fails
    /// from its second run in any process, the shape of state a lane's earlier mutant left behind,
    /// so one worker fails it for the mutant that follows and a fresh one doesn't. Keep the first
    /// reading and the warm-first mutant is falsely Killed.</summary>
    [Test]
    public async Task Warm_first_kill_caused_by_a_lanes_leftovers_does_not_stand()
    {
        Harness.CleanFixture("WarmFirstLeftovers");
        var fx = Harness.Fixture("WarmFirstLeftovers");
        var report = Path.Combine(Harness.ScratchDir("warm-first-leftovers"), "report.json");

        var r = Harness.Mutate("WarmFirstLeftovers",
            "--project", Path.Combine(fx, "WarmFirstLeftovers", "WarmFirstLeftovers.csproj"),
            "--test-project", Path.Combine(fx, "WarmFirstLeftovers.Tests", "WarmFirstLeftovers.Tests.csproj"),
            "--json", report,
            "--no-recheck",
            "--workers", "1");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(File.Exists(report)).IsTrue().Because("no JSON report:\n" + r.Merged);

        var warmFirst = Harness.ReportMutantNodes(report)
            .Single(m => m["replacement"]!.GetValue<string>() == "x - 5");
        await Assert.That(r.StdOut).Contains("replay    :").Because(r.Merged);
        await Assert.That(warmFirst["status"]!.GetValue<string>()).IsEqualTo("Survived").Because(r.Merged);
        await Assert.That(warmFirst["statusReason"]!.GetValue<string>())
            .StartsWith("cold one-shot (covered outside any test context)");
    }

    /// <summary>An earlier mutant leaves one-shot static state that the killer test reads and
    /// clears: the warm run fails, clean replay passes because the state is gone, and only
    /// reproducing the failure with the mutant active again (or in a fresh worker) proves the
    /// mutant caused it. The warm-first mutant must still fall through to fresh confirmation
    /// and then the cold run, surviving honestly.</summary>
    [Test]
    public async Task Warm_first_kill_from_one_shot_leftover_state_does_not_stand()
    {
        var root = Harness.CopyFixture("WarmFirstLeftovers", "warm-first-oneshot-leftovers");
        var testFile = Path.Combine(root, "WarmFirstLeftovers.Tests", "LeftoverTests.cs");
        File.WriteAllText(testFile, """
            using WarmFirstLeftovers;

            [assembly: AssemblyFixture(typeof(WarmFirstLeftovers.Tests.AppFixture))]

            namespace WarmFirstLeftovers.Tests;

            public sealed class AppFixture
            {
                public int Value { get; } = Target.WarmFirst(1);
            }

            public class LeftoverTests
            {
                private static bool _poisoned;

                public LeftoverTests(AppFixture app) => _ = app;

                [Fact]
                public void Fails_once_on_leftover_state_and_clears_it()
                {
                    var earlier = Target.Earlier(1);
                    _ = Target.WarmFirst(1);
                    if (earlier != 3)
                    {
                        _poisoned = true;
                        return;
                    }

                    if (_poisoned)
                    {
                        _poisoned = false;
                        Assert.Fail("one-shot leftover from earlier mutant");
                    }
                }
            }
            """);

        var report = Path.Combine(Harness.ScratchDir("warm-first-oneshot-leftovers-out"), "report.json");
        var r = Harness.MutateIn(root,
            "--project", Path.Combine(root, "WarmFirstLeftovers", "WarmFirstLeftovers.csproj"),
            "--test-project", Path.Combine(root, "WarmFirstLeftovers.Tests", "WarmFirstLeftovers.Tests.csproj"),
            "--json", report,
            "--no-recheck",
            "--workers", "1");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(File.Exists(report)).IsTrue().Because("no JSON report:\n" + r.Merged);

        var warmFirst = Harness.ReportMutantNodes(report)
            .Single(m => m["replacement"]!.GetValue<string>() == "x - 5");
        await Assert.That(r.StdOut).Contains("replay    :").Because(r.Merged);
        await Assert.That(warmFirst["status"]!.GetValue<string>()).IsEqualTo("Survived").Because(r.Merged);
        await Assert.That(warmFirst["statusReason"]!.GetValue<string>())
            .StartsWith("cold one-shot (covered outside any test context)");
    }
}
