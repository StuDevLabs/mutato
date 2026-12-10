namespace Engine.Tests;

/// <summary>
/// A run with no flags takes the suites discovery finds. Here Lib.Tests lists net8.0;net10.0 and
/// Lib.IntegrationTests net8.0 alone, so each one's newest would load another build of Lib: the run takes net8.0, the
/// TFM both list. Lib.Legacy.Tests targets only net472, so it is left out before any suite builds;
/// broken/Lib.Unreadable.Tests can't be evaluated, so it is left out when its build comes, and the run goes on;
/// samples/Demo.Tests is never taken by default.
///
/// Revert check: picking each suite's newest TFM refuses the run after both builds ("loads Lib.dll built for
/// .NETCoreApp,Version=v10.0, but …"); without the check before the build the run stops at Lib.Legacy.Tests' .NET
/// Framework refusal; with the TFM read ending the run on failure it stops at Lib.Unreadable.Tests; without the folder
/// rule Demo.Tests is taken.
/// </summary>
[NotInParallel("fixture:SharedTfmSuites")]
public class SharedTfmSuitesTests
{
    [Test]
    public async Task Found_suites_run_on_the_tfm_they_share_and_a_net_framework_one_is_left_out_before_the_build()
    {
        Harness.CleanFixture("SharedTfmSuites");
        var scratch = Harness.ScratchDir("shared-tfm-found");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("SharedTfmSuites", "--json", report, "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        await Assert.That(r.StdOut)
            .Contains("Lib.Legacy.Tests.csproj left out: it targets only .NET Framework (net472)")
            .Because(r.Merged);
        await Assert.That(r.StdOut)
            .Contains("Lib.Unreadable.Tests.csproj left out: its build failed — its TargetFramework could not be read")
            .Because(r.Merged);
        await Assert.That(r.StdOut).Contains("building Lib.Tests.csproj (net8.0)").Because(r.Merged);
        await Assert.That(r.Merged).DoesNotContain("building Lib.Legacy.Tests").Because(r.Merged);
        await Assert.That(r.Merged).DoesNotContain("Demo.Tests").Because(r.Merged);
        var mutants = Harness.ParseReport(report);
        await Assert.That(mutants.Count).IsGreaterThan(0).Because(r.Merged);
        await Assert.That(mutants.All(m => m.Status == "Killed")).IsTrue().Because(Harness.RenderRows(mutants));
    }

    [Test]
    public async Task An_explicit_tf_builds_a_multi_targeted_suite_for_it()
    {
        // Lib.Tests lists net8.0;net10.0. Its newest would load Lib's net10.0 build whatever --tf names; --tf net8.0
        // builds both for net8.0, so the tests load the build that was instrumented.
        //
        // Revert check: without --tf reaching the tests' framework, Lib.Tests builds for net10.0 and the run warns
        // that the tests load Lib.dll built for v10.0, not net8.0.
        Harness.CleanFixture("SharedTfmSuites");
        var fx = Harness.Fixture("SharedTfmSuites");

        var r = Harness.Mutate("SharedTfmSuites",
            "--project", Path.Combine(fx, "Lib", "Lib.csproj"),
            "--test-project", Path.Combine(fx, "Lib.Tests", "Lib.Tests.csproj"),
            "--tf", "net8.0",
            "--baseline-only");

        await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        await Assert.That(r.StdOut).Contains("building Lib.Tests.csproj (net8.0) + instrumented Lib.dll (net8.0)")
            .Because(r.Merged);
        await Assert.That(r.Merged).DoesNotContain("the tests load Lib.dll built for").Because(r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
    }
}
