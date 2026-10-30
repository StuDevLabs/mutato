using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Engine.Tests;

/// <summary>
/// Guard gating + coverage-recording overhead. Guards exist to kill runaway MUTANTS;
/// on the baseline (no active mutant) they must be inert and close to free — Brighter
/// paid 49 baseline failures (guards firing) and a ~48-test timing-window cascade
/// (Hit() lock convoy) before both were fixed.
/// </summary>
// Pure correctness (guards inert at baseline — a parity run, no wall-clock assertion),
// so a fixture lane suffices; only HotLoopCoverage below measures time.
[NotInParallel("fixture:DeepCallChain")]
public class DeepCallChainTests
{
    [Test]
    public async Task Deep_recursion_and_multi_million_iteration_loops_pass_the_baseline()
    {
        // 200 recursion frames + 3M loop iterations with guards woven in: any guard
        // firing with ActiveId == 0 turns the baseline red and fails this parity run.
        await Parity.Check("DeepCallChain",
            "DeepCallChain/DeepCallChain.csproj",
            "DeepCallChain.Tests/DeepCallChain.Tests.csproj",
            baselineOnly: true);
    }
}

[NotInParallel] // timing: the coverage-overhead wall bound — runs exclusively
public class HotLoopCoverageTests
{
    [Test]
    public async Task Coverage_recording_stays_near_pristine_speed()
    {
        Harness.CleanFixture("HotLoopCoverage");
        var fx = Harness.Fixture("HotLoopCoverage");
        var scratch = Harness.ScratchDir("hot-loop");
        var testsProj = Path.Combine(fx, "HotLoopCoverage.Tests", "HotLoopCoverage.Tests.csproj");

        // Pristine truth + wall-clock (dotnet exec startup included on both sides of
        // the comparison, so it cancels out of the ratio's spirit if not its letter).
        var build = Harness.DotNet(fx, "build", testsProj);
        await Assert.That(build.ExitCode == 0).IsTrue().Because("pristine build failed:\n" + build.Merged);
        var testsDll = Path.Combine(
            fx,
            "HotLoopCoverage.Tests",
            "bin",
            "Debug",
            "net10.0",
            "HotLoopCoverage.Tests.dll");
        var sw = Stopwatch.StartNew();
        var pristine = await Parity.StandaloneOutcomes(testsDll, Path.Combine(scratch, "pristine.xml"));
        sw.Stop();
        var pristineSec = sw.Elapsed.TotalSeconds;
        foreach (var kv in pristine)
        {
            await Assert.That(kv.Value == "Pass").IsTrue().Because($"{kv.Key} must pass pristine");
        }

        // Full run: the COVER pass runs the suite with recording ON — ~8M hits on one
        // mutation point across two threads. The phases line isolates that segment.
        var report = Path.Combine(scratch, "report.json");
        var r = Harness.Mutate("HotLoopCoverage",
            "--project", Path.Combine(fx, "HotLoopCoverage", "HotLoopCoverage.csproj"),
            "--tests-project", testsProj,
            "--json", report, "--workers", "2");
        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because($"full run exited {r.ExitCode}:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green");

        // Instrumented-but-inactive parity while we're here.
        var instrumented = await Parity.StandaloneOutcomes(testsDll, Path.Combine(scratch, "instrumented.xml"));
        await Parity.AssertSameOutcomes(pristine, instrumented);

        // The summary ledger's phase row: `coverage     0.5s  ██▍   9%`.
        var m = Regex.Match(r.StdOut, @"^\s*coverage\s+([\d.]+)s", RegexOptions.Multiline);
        await Assert.That(m.Success).IsTrue().Because("no coverage phase timing in:\n" + r.StdOut);
        var coverageSec = double.Parse(m.Groups[1].Value);

        // Budget: ~1.5x the pristine suite + fixed slack for the warm-host spawn that
        // the coverage phase alone pays. Soft (logged) on CI hardware, hard locally.
        var allowedSec = 1.5 * pristineSec + 4.0;
        var verdict = $"coverage phase {coverageSec:F1}s vs pristine suite {pristineSec:F1}s (allowed {allowedSec:F1}s)";
        if (coverageSec > allowedSec)
        {
            if (Environment.GetEnvironmentVariable("CI") is { Length: > 0 })
            {
                Console.WriteLine(
                    $"[HotLoopCoverage] SOFT-FAIL on CI: {verdict} — Hit() recording may be convoying the hot loop");
            }
            else
            {
                Assert.Fail($"coverage recording convoying the hot loop? {verdict}");
            }
        }
    }
}
