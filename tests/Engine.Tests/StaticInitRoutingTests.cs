namespace Engine.Tests;

/// <summary>
/// A private helper called only from <c>static readonly</c> initializers runs once per process,
/// before any warm mutant is active (Html2Markdown's <c>MarkdownRenderer.BuildDefaults</c>).
/// csc-mutato routes its mutants cold at rewrite time, so they are Killed without the second
/// unmutated pass. <c>--no-recheck</c> is what makes this test mean something: with recheck on,
/// the first-touch scan would reroute them by measurement and hide a regression in the static
/// routing.
/// </summary>
[NotInParallel("fixture:StaticInitHelper")]
public class StaticInitRoutingTests
{
    [Test]
    public async Task Helper_reached_only_from_a_static_initializer_is_killed_without_recheck()
    {
        Harness.CleanFixture("StaticInitHelper");
        var fx = Harness.Fixture("StaticInitHelper");
        var report = Path.Combine(Harness.ScratchDir("static-init-helper"), "report.json");

        var r = Harness.Mutate("StaticInitHelper",
            "--project", Path.Combine(fx, "StaticInitHelper", "StaticInitHelper.csproj"),
            "--tests-project", Path.Combine(fx, "StaticInitHelper.Tests", "StaticInitHelper.Tests.csproj"),
            "--json", report,
            "--workers", "1",
            "--no-recheck");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green");

        var rows = Harness.ParseReport(report);
        var dump = Harness.RenderRows(rows) + r.Merged;
        // BuildDefaults spans Tags.cs lines 24-33 (the declaration through the closing brace).
        var helper = rows.Where(m => m.File == "Tags.cs" && m.Line is >= 24 and <= 33).ToList();
        await Assert.That(helper.Count >= 3).IsTrue().Because("BuildDefaults should carry mutants:\n" + dump);
        await Assert.That(helper.All(m => m.Status == "Killed")).IsTrue().Because(
            "BuildDefaults runs only inside type initialization; scored warm its mutants never execute "
            + "and falsely survive:\n" + dump);
        await Assert.That(helper).Contains(m => m.Replacement == "\"\"" && m.Status == "Killed").Because(dump);
        // The warm control (Table's label, line 15): public, so not routed, and nothing asserts it.
        // Its survival is also what makes this test bite: it runs first in the one lane and
        // initializes the tables unmutated, so a helper mutant left warm would find them frozen
        // and falsely survive.
        await Assert
            .That(rows)
            .Contains(m => m.File == "Tags.cs" && m.Line == 15 && m.Status == "Survived")
            .Because(dump);
        // Untouched.MakeSeed (line 42) is static-init-only but never executes: NoCoverage, as any
        // unexecuted site is, not a survivor from a green cold run.
        var unrun = rows.Where(m => m.File == "Tags.cs" && m.Line == 42).ToList();
        await Assert.That(unrun.Count >= 1).IsTrue().Because(dump);
        await Assert.That(unrun.All(m => m.Status == "NoCoverage")).IsTrue().Because(dump);
    }
}
