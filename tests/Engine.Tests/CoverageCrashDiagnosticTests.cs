namespace Engine.Tests;

/// <summary>
/// When the baseline coverage pass aborts the worker process (an uncatchable crash — e.g.
/// FastEndpoints' Debug build stack-overflows in recursive request validation; Release is
/// green), mutato surfaces the dead worker's stderr so the cause is actionable. The runtime's
/// crash banner ("Stack overflow." / "Unhandled exception. …") lands in the MIDDLE of a large
/// stderr — after the suite's own logging — so a fixed head/tail window elides the one line
/// that names the failure. The fix (WorkerPool.StderrDigest) anchors on the banner and keeps
/// the frames beneath it. This fixture buries a real StackOverflow's banner ~9 KB deep; the
/// banner + the overflowing method's frames must reach mutato's crash report. Revert the digest
/// to a fixed head/tail window and these assertions fail.
/// </summary>
[NotInParallel("fixture:CoverageCrash")]
public class CoverageCrashDiagnosticTests
{
    [Test]
    public async Task Worker_crash_report_surfaces_the_runtime_banner_buried_in_the_stderr()
    {
        Harness.CleanFixture("CoverageCrash");
        var fx = Harness.Fixture("CoverageCrash");

        var r = Harness.Mutate("CoverageCrash",
            "--project", Path.Combine(fx, "CoverageCrash", "CoverageCrash.csproj"),
            "--tests-project", Path.Combine(fx, "CoverageCrash.Tests", "CoverageCrash.Tests.csproj"),
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        // The worker died in the coverage pass -> mutato aborts with exit 1 and prints the crash.
        await Assert.That(r.ExitCode).IsEqualTo(1);
        await Assert.That(r.Merged).Contains("coverage pass crashed");
        // THE guard: the runtime banner is ~9 KB from both ends of stderr. A fixed head/tail
        // window elides it; the banner-anchored digest surfaces it plus the overflowing frames.
        await Assert.That(r.Merged).Contains("Stack overflow");
        await Assert.That(r.Merged).Contains("RecurseForeverMarker");
    }
}
