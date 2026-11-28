namespace Engine.Tests;

/// <summary>
/// #605: the tests reach a multi-targeted target at two frameworks in one build (directly at net10.0, and at
/// net8.0 through a helper project, Parlot's and NodaTime's shape), so the target compiles twice. Both compiles
/// used to be instrumented and both wrote the one catalog; the last to finish won, and the report pinned the
/// tested build's verdicts on the other build's mutants. The catalog must describe the assembly the tests load:
/// its mutants sit on the net10.0 lines, never on the net8.0-only ones, and every one is killed.
///
/// Revert check: without the framework filter in csc-mutato the net8.0 compile is instrumented too, and the
/// CLI refuses the build (two compiles share the catalog); without that guard as well, the run reports
/// Eightfold/Twice rows whenever the net8.0 compile finishes last.
/// </summary>
[NotInParallel("fixture:TwoTfmTarget")]
public class TwoTfmTargetTests
{
    [Test]
    public async Task The_catalog_is_the_compile_the_tests_load()
    {
        Harness.CleanFixture("TwoTfmTarget");
        var fx = Harness.Fixture("TwoTfmTarget");
        var report = Path.Combine(Harness.ScratchDir("two-tfm-target"), "report.json");
        var r = Harness.Mutate("TwoTfmTarget",
            "--project", Path.Combine(fx, "TwoTfmTarget", "TwoTfmTarget.csproj"),
            "--tests-project", Path.Combine(fx, "TwoTfmTarget.Tests", "TwoTfmTarget.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);

        await AssertNet10Rows(fx, report, r);
    }

    [Test]
    public async Task An_explicit_tf_the_tests_dont_load_instruments_the_one_they_do()
    {
        // --tf net8.0: the filter instruments the net8.0 compile (the helper's), and the tests load net10.0, which
        // it passed through. Scoring that catalog would grade code the tests never ran; the net10.0 build is
        // rebuilt instrumented instead.
        Harness.CleanFixture("TwoTfmTarget");
        var fx = Harness.Fixture("TwoTfmTarget");
        var report = Path.Combine(Harness.ScratchDir("two-tfm-target-tf"), "report.json");
        var r = Harness.Mutate("TwoTfmTarget",
            "--project", Path.Combine(fx, "TwoTfmTarget", "TwoTfmTarget.csproj"),
            "--tests-project", Path.Combine(fx, "TwoTfmTarget.Tests", "TwoTfmTarget.Tests.csproj"),
            "--tf", "net8.0",
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        await Assert.That(r.StdOut)
            .Contains("compiles TwoTfmTarget.dll for .NETCoreApp,Version=v10.0, not net8.0: instrumenting that build")
            .Because(r.Merged);
        await AssertNet10Rows(fx, report, r);
    }

    [Test]
    public async Task Compiles_that_cant_be_told_apart_are_refused_on_every_run()
    {
        // Without a TargetFrameworkAttribute neither compile names its framework, so both are instrumented and
        // share the catalog: the guard refuses. A first green run left a committed stamp; the refusal has to drop
        // it, or the next unchanged run reuses the overwritten catalog without compiling and is never checked.
        var root = Harness.CopyFixture("TwoTfmTarget", "two-tfm-target-guard");
        string[] args =
        [
            "--project", Path.Combine(root, "TwoTfmTarget", "TwoTfmTarget.csproj"),
            "--tests-project", Path.Combine(root, "TwoTfmTarget.Tests", "TwoTfmTarget.Tests.csproj"),
            "--baseline-only",
            "--no-html",
        ];

        var green = Harness.MutateIn(root, args);
        await Assert.That(green.ExitCode).IsEqualTo(0).Because(green.Merged);

        File.WriteAllText(Path.Combine(root, "Directory.Build.props"), """
            <Project>
              <PropertyGroup>
                <GenerateTargetFrameworkAttribute>false</GenerateTargetFrameworkAttribute>
              </PropertyGroup>
            </Project>
            """);
        foreach (var run in new[] { "after the change", "unchanged next run" })
        {
            var r = Harness.MutateIn(root, args);
            await Assert.That(r.TimedOut).IsFalse().Because($"{run}: mutato timed out:\n" + r.Merged);
            await Assert.That(r.ExitCode).IsNotEqualTo(0).Because($"{run}: the run should be refused:\n" + r.Merged);
            await Assert.That(r.StdErr).Contains("they share one mutant catalog").Because($"{run}:\n" + r.Merged);
        }
    }

    static async Task AssertNet10Rows(string fx, string report, ProcResult r)
    {
        var lines = File.ReadAllLines(Path.Combine(fx, "TwoTfmTarget", "Calc.cs"));

        int LineOf(string member) => Array.FindIndex(lines, l => l.Contains($" {member}(")) + 1;

        var rows = Harness.ParseReport(report);
        var rendered = Harness.RenderRows(rows);

        await Assert.That(rows.Select(m => m.Line).Distinct().Order())
            .IsEquivalentTo(new[] { LineOf("Tenfold"), LineOf("Grow") })
            .Because("mutants should sit on the net10.0 build's lines only:\n" + rendered + r.Merged);
        await Assert.That(rows.All(m => m.Status == "Killed")).IsTrue()
            .Because("both tests cover their line, so every mutant of the tested build dies:\n" + rendered);
    }
}
