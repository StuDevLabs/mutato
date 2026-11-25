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
