using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Engine.Tests;

/// <summary>
/// Guard gating + coverage-recording overhead. Guards exist to kill runaway MUTANTS;
/// on the baseline (no active mutant) they must be inert and close to free — Brighter
/// paid 49 baseline failures (guards firing) and a ~48-test timing-window cascade
/// (Hit() lock convoy) before both were fixed.
/// </summary>
public class DeepCallChainTests
{
    [Fact]
    public void Deep_recursion_and_multi_million_iteration_loops_pass_the_baseline()
    {
        // 200 recursion frames + 3M loop iterations with guards woven in: any guard
        // firing with ActiveId == 0 turns the baseline red and fails this parity run.
        Parity.Check("DeepCallChain",
            "DeepCallChain/DeepCallChain.csproj",
            "DeepCallChain.Tests/DeepCallChain.Tests.csproj",
            baselineOnly: true);
    }
}

public class HotLoopCoverageTests
{
    [Fact]
    public void Coverage_recording_stays_near_pristine_speed()
    {
        Harness.CleanFixture("HotLoopCoverage");
        var fx = Harness.Fixture("HotLoopCoverage");
        var scratch = Harness.ScratchDir("hot-loop");
        var testsProj = Path.Combine(fx, "HotLoopCoverage.Tests", "HotLoopCoverage.Tests.csproj");

        // Pristine truth + wall-clock (dotnet exec startup included on both sides of
        // the comparison, so it cancels out of the ratio's spirit if not its letter).
        var build = Harness.DotNet(fx, "build", testsProj);
        Assert.True(build.ExitCode == 0, "pristine build failed:\n" + build.Merged);
        var testsDll = Path.Combine(fx, "HotLoopCoverage.Tests", "bin", "Debug", "net10.0", "HotLoopCoverage.Tests.dll");
        var sw = Stopwatch.StartNew();
        var pristine = Parity.StandaloneOutcomes(testsDll, Path.Combine(scratch, "pristine.xml"));
        sw.Stop();
        var pristineSec = sw.Elapsed.TotalSeconds;
        Assert.All(pristine, kv => Assert.True(kv.Value == "Pass", $"{kv.Key} must pass pristine"));

        // Full run: the COVER pass runs the suite with recording ON — ~8M hits on one
        // mutation point across two threads. The phases line isolates that segment.
        var report = Path.Combine(scratch, "report.json");
        var r = Harness.Mutate("HotLoopCoverage",
            "--project", Path.Combine(fx, "HotLoopCoverage", "HotLoopCoverage.csproj"),
            "--tests-project", testsProj,
            "--json", report, "--workers", "2");
        Assert.False(r.TimedOut, "mutate timed out:\n" + r.Merged);
        Assert.True(r.ExitCode is 0 or 2, $"full run exited {r.ExitCode}:\n" + r.Merged);
        Assert.Contains("baseline green", r.StdOut);

        // Instrumented-but-inactive parity while we're here.
        var instrumented = Parity.StandaloneOutcomes(testsDll, Path.Combine(scratch, "instrumented.xml"));
        Parity.AssertSameOutcomes(pristine, instrumented);

        var m = Regex.Match(r.StdOut, @"phases\s*:.*?coverage ([\d.]+)s");
        Assert.True(m.Success, "no coverage phase timing in:\n" + r.StdOut);
        var coverageSec = double.Parse(m.Groups[1].Value);

        // Budget: ~1.5x the pristine suite + fixed slack for the warm-host spawn that
        // the coverage phase alone pays. Soft (logged) on CI hardware, hard locally.
        var allowedSec = 1.5 * pristineSec + 4.0;
        var verdict = $"coverage phase {coverageSec:F1}s vs pristine suite {pristineSec:F1}s (allowed {allowedSec:F1}s)";
        if (coverageSec > allowedSec)
        {
            if (Environment.GetEnvironmentVariable("CI") is { Length: > 0 })
            {
                Console.WriteLine($"[HotLoopCoverage] SOFT-FAIL on CI: {verdict} — Hit() recording may be convoying the hot loop");
            }
            else
            {
                Assert.Fail($"coverage recording convoying the hot loop? {verdict}");
            }
        }
    }
}
