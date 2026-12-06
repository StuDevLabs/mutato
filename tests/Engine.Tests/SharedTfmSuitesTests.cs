namespace Engine.Tests;

/// <summary>
/// A run with no flags takes the suites discovery finds (#823). Here Lib.Tests lists net8.0;net10.0 and
/// Lib.IntegrationTests net8.0 alone, so each one's newest would load another build of Lib: the run takes net8.0, the
/// TFM both list. Lib.Legacy.Tests targets only net472, so it is left out before any suite builds, and
/// samples/Demo.Tests is never taken by default.
///
/// Revert check: picking each suite's newest TFM refuses the run after both builds ("loads Lib.dll built for
/// .NETCoreApp,Version=v10.0, but …"); without the check before the build the run stops at Lib.Legacy.Tests' .NET
/// Framework refusal; without the folder rule Demo.Tests is taken.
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
        await Assert.That(r.StdOut).Contains("building Lib.Tests.csproj (net8.0)").Because(r.Merged);
        await Assert.That(r.Merged).DoesNotContain("building Lib.Legacy.Tests").Because(r.Merged);
        await Assert.That(r.Merged).DoesNotContain("Demo.Tests").Because(r.Merged);
        var mutants = Harness.ParseReport(report);
        await Assert.That(mutants.Count).IsGreaterThan(0).Because(r.Merged);
        await Assert.That(mutants.All(m => m.Status == "Killed")).IsTrue().Because(Harness.RenderRows(mutants));
    }
}
