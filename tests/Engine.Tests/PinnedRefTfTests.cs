namespace Engine.Tests;

[NotInParallel("fixture:PinnedRefTf")]
public class PinnedRefTfTests
{
    [Test]
    public async Task Auto_tf_honours_the_tfm_the_tests_projectreference_pins()
    {
        // The lib multi-targets net8.0;net10.0; the test's ProjectReference pins the LOWER net8.0
        // (AdditionalProperties="TargetFramework=net8.0") — AesExtra's shape (#78). With NO --tf,
        // auto-detect must resolve to net8.0 (what the test actually consumes), not the lib's max
        // net10.0. Before the fix it picked the max, derived a phantom obj/Debug/net10.0/ path,
        // left the real net8.0 obj assembly up-to-date -> the target's Csc was skipped ->
        // "single-pass build produced no mutant catalog", so BuildAndInstrument returns null and
        // the run aborts (non-zero, no "baseline green"). With the fix the catalog is built off
        // the pinned TFM and the baseline runs green. --baseline-only (not a full sweep) is enough
        // to pin the regression: #78 fails during the build, before any mutant runs — and it keeps
        // the test cheap, since re-running a down-level target in the net10 warm host is markedly
        // slower on Linux CI than the host's own net10.0.
        Harness.CleanFixture("PinnedRefTf");
        var fx = Harness.Fixture("PinnedRefTf");
        var mutate = Harness.Mutate("PinnedRefTf",
            "--project", Path.Combine(fx, "PinnedRefTf", "PinnedRefTf.csproj"),
            "--tests-project", Path.Combine(fx, "PinnedRefTf.Tests", "PinnedRefTf.Tests.csproj"),
            "--baseline-only");

        await Assert.That(mutate.TimedOut).IsFalse().Because("mutato timed out:\n" + mutate.Merged);
        // A catalog was built off the pinned net8.0 TFM (no "no mutant catalog"), and mutato said
        // so — before the fix this run aborted with an empty catalog instead of reaching baseline.
        await Assert.That(mutate.ExitCode == 0).IsTrue().Because(
            $"--baseline-only exited {mutate.ExitCode} (0 = green); auto-TF picked the lib's max over "
            + "the pinned net8.0, deriving a phantom obj path -> \"no mutant catalog\":\n" + mutate.Merged);
        await Assert.That(mutate.StdOut).Contains("honouring the TFM the test pins on the target: net8.0");
        await Assert.That(mutate.StdOut).Contains("baseline green");
    }

    [Test]
    public async Task A_tf_the_tests_dont_compile_instruments_the_one_they_do()
    {
        // #605 filters the target's compiles to the framework mutato resolved. --tf net10.0 names one the tests'
        // build never compiles (they pin net8.0, #522's shape): the filter must not leave the run without a
        // catalog. It instruments the build the tests do compile, as before, and says so.
        Harness.CleanFixture("PinnedRefTf");
        var fx = Harness.Fixture("PinnedRefTf");
        var mutate = Harness.Mutate("PinnedRefTf",
            "--project", Path.Combine(fx, "PinnedRefTf", "PinnedRefTf.csproj"),
            "--tests-project", Path.Combine(fx, "PinnedRefTf.Tests", "PinnedRefTf.Tests.csproj"),
            "--tf", "net10.0",
            "--baseline-only");

        await Assert.That(mutate.TimedOut).IsFalse().Because("mutato timed out:\n" + mutate.Merged);
        await Assert.That(mutate.ExitCode == 0).IsTrue().Because(
            $"--baseline-only exited {mutate.ExitCode} (0 = green):\n" + mutate.Merged);
        await Assert.That(mutate.StdOut).Contains(
                "compiles PinnedRefTf.dll for .NETCoreApp,Version=v8.0, not net10.0: instrumenting that build")
            .Because(mutate.Merged);
        await Assert.That(mutate.StdOut).Contains("baseline green");
    }

    [Test]
    public async Task A_source_edit_after_a_tf_fallback_instruments_the_loaded_build_again()
    {
        // After --tf net10.0 fell back to the net8.0 build the tests load, the committed stamp still names net10.0.
        // A source edit recompiles net8.0 through the filter, which passes it through; the old catalog is still
        // there, so only the ledger shows the tests now load an uninstrumented assembly. It must be rebuilt, or
        // Grow's mutant reads NoCoverage instead of Killed.
        var root = Harness.CopyFixture("PinnedRefTf", "pinned-ref-tf-edit");
        var report = Path.Combine(root, "report.json");
        string[] args =
        [
            "--project", Path.Combine(root, "PinnedRefTf", "PinnedRefTf.csproj"),
            "--tests-project", Path.Combine(root, "PinnedRefTf.Tests", "PinnedRefTf.Tests.csproj"),
            "--tf", "net10.0",
            "--no-html",
        ];

        var first = Harness.MutateIn(root, [.. args, "--baseline-only"]);
        await Assert.That(first.ExitCode).IsEqualTo(0).Because(first.Merged);

        File.AppendAllText(Path.Combine(root, "PinnedRefTf", "Calc.cs"), "// edited\n");
        var r = Harness.MutateIn(root, [.. args, "--json", report]);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("instrumenting that build").Because(r.Merged);
        var rows = Harness.ParseReport(report);
        await Assert.That(rows.Count).IsGreaterThan(0).Because(r.Merged);
        await Assert.That(rows.All(m => m.Status == "Killed")).IsTrue()
            .Because(Harness.RenderRows(rows) + r.Merged);
    }

    [Test]
    public async Task A_tf_fallback_reaches_the_loaded_build_under_a_runtime_identifier()
    {
        // A RuntimeIdentifier puts the RID below the TFM (obj/.../net8.0/<rid>/). The rebuild for the framework
        // the tests load has to force that compile; read off the last directory, the RID, it forced only the
        // --tf one, the net8.0 compile stayed up to date, and the run ended with no catalog.
        var root = Harness.CopyFixture("PinnedRefTf", "pinned-ref-tf-rid");
        File.WriteAllText(Path.Combine(root, "Directory.Build.props"), """
            <Project>
              <PropertyGroup>
                <RuntimeIdentifier>$(NETCoreSdkRuntimeIdentifier)</RuntimeIdentifier>
                <SelfContained>false</SelfContained>
              </PropertyGroup>
            </Project>
            """);
        var r = Harness.MutateIn(root,
            "--project", Path.Combine(root, "PinnedRefTf", "PinnedRefTf.csproj"),
            "--tests-project", Path.Combine(root, "PinnedRefTf.Tests", "PinnedRefTf.Tests.csproj"),
            "--tf", "net10.0",
            "--baseline-only",
            "--no-html");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        await Assert.That(r.StdOut).Contains("instrumenting that build").Because(r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
    }
}
