namespace Engine.Tests;

/// <summary>
/// #389 — --configuration. The configuration used to be hard-coded to Debug, so a suite only
/// green optimised could not be run at all (Kevlar's GC-lifetime test, Dekaf's zero-allocation
/// ValueTask assertion: both red in Debug, green in Release, both correct for their targets).
/// The ReleaseOnlyGreen fixture is that shape in one test. One sequence pins the whole feature:
///  - Debug, --no-optimize -> red baseline, and the abort names --configuration Release as a
///                        candidate cause (the one line that would have saved the Kevlar dig),
///  - Release          -> green; build and property reads follow it into bin/mutato-Release,
///                        and the Debug catalog is NOT reused for it (#393's shape),
///  - Debug again      -> a cache hit: the two configurations' catalogs coexist instead of
///                        clobbering each other on every switch,
///  - default (Debug, the code under test optimized) -> green: /optimize+ makes the async state
///                        machine a struct, as Release does, while the build stays Debug.
/// Runs on a scratch copy: it churns cache state across four runs.
/// </summary>
public class ReleaseOnlyGreenTests
{
    const string Reused = "reused instrumented";

    static ProcResult Run(string root, params string[] extra)
    {
        var args = new List<string>
        {
            "--project",
            Path.Combine(root, "ReleaseOnlyGreen", "ReleaseOnlyGreen.csproj"),
            "--tests-project",
            Path.Combine(root, "ReleaseOnlyGreen.Tests", "ReleaseOnlyGreen.Tests.csproj"),
            "--baseline-only",
            "--no-html",
        };
        args.AddRange(extra);
        return Harness.MutateIn(root, args.ToArray());
    }

    [Test]
    public async Task Release_greens_a_suite_Debug_cannot_and_both_catalogs_coexist()
    {
        var root = Harness.CopyFixture("ReleaseOnlyGreen", "release-only-green");

        var debug = Run(root, "--no-optimize");
        await Assert.That(debug.TimedOut).IsFalse().Because("mutato timed out:\n" + debug.Merged);
        await Assert.That(debug.ExitCode).IsEqualTo(1).Because("Debug must leave this suite red:\n" + debug.Merged);
        await Assert.That(debug.StdOut).Contains("baseline NOT green: 0 passed, 1 failed");
        await Assert.That(debug.StdOut).Contains("try --configuration Release");

        var release = Run(root, "--configuration", "Release");
        await Assert.That(release.TimedOut).IsFalse().Because("mutato timed out:\n" + release.Merged);
        await Assert.That(release.ExitCode).IsEqualTo(0).Because("Release must green this suite:\n" + release.Merged);
        await Assert.That(release.StdOut).Contains("configuration: Release");
        await Assert.That(release.StdOut).Contains("baseline green (1 tests)");
        await Assert.That(release.StdOut).DoesNotContain(Reused)
            .Because("a Release run must never reuse the Debug catalog:\n" + release.Merged);
        await Assert.That(release.StdOut).DoesNotContain("try --configuration Release");
        await Assert.That(
                File.Exists(
                Path.Combine(
                root,
                "ReleaseOnlyGreen.Tests",
                "bin",
                "mutato-Release",
                "net10.0",
                "ReleaseOnlyGreen.Tests.dll")))
            .IsTrue().Because("the build and the TargetPath read must both follow --configuration");

        var debugAgain = Run(root, "--no-optimize");
        await Assert.That(debugAgain.ExitCode).IsEqualTo(1).Because("Debug again:\n" + debugAgain.Merged);
        await Assert.That(debugAgain.StdOut).Contains(Reused)
            .Because("the Release run must not have clobbered the Debug catalog:\n" + debugAgain.Merged);

        var optimized = Run(root);
        await Assert.That(optimized.TimedOut).IsFalse().Because("mutato timed out:\n" + optimized.Merged);
        await Assert.That(optimized.ExitCode).IsEqualTo(0)
            .Because(
                "the default optimizes the code under test, which greens this suite in Debug:\n" + optimized.Merged);
        await Assert.That(optimized.StdOut).Contains("baseline green (1 tests)");
        await Assert.That(optimized.StdOut).DoesNotContain(Reused)
            .Because("an optimized build must never reuse the unoptimized catalog:\n" + optimized.Merged);
    }
}
