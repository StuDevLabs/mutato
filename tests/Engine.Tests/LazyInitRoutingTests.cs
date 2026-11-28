namespace Engine.Tests;

/// <summary>
/// A lazy static (Pidgin's <c>Parser.ReturnUnit</c>, #569): <c>if (_unit == null) _unit = …</c>. The check runs on
/// every call, so the second unmutated pass sees it and the first-touch scan never flags it, but only its first
/// evaluation decides anything. csc-mutato routes the pattern's mutants cold at rewrite time, where the mutant is
/// active before the field is first filled. <c>--no-recheck</c> keeps the measured scan out of it, as in
/// <see cref="StaticInitRoutingTests"/>.
/// </summary>
[NotInParallel("fixture:StaticInitHelper")]
public class LazyInitRoutingTests
{
    [Test]
    public async Task A_lazy_static_check_and_body_are_killed_cold()
    {
        Harness.CleanFixture("StaticInitHelper");
        var fx = Harness.Fixture("StaticInitHelper");
        var report = Path.Combine(Harness.ScratchDir("lazy-init"), "report.json");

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
        // Units.Unit's check (Tags.cs line 65) and its assignment (line 67).
        var check = rows.Where(m => m.File == "Tags.cs" && m.Line == 65).ToList();
        var body = rows.Where(m => m.File == "Tags.cs" && m.Line == 67).ToList();
        await Assert.That(check).IsNotEmpty().Because("the null check should carry a mutant:\n" + dump);
        await Assert.That(body).IsNotEmpty().Because("the assignment should carry a mutant:\n" + dump);
        await Assert.That(check.Concat(body).All(m => m.Status == "Killed")).IsTrue().Because(
            "scored warm after Label filled _unit, the flipped check and the emptied initializer change nothing "
            + "and falsely survive:\n" + dump);
        // The warm control: Label's unasserted mutant (line 55) runs first in the lane and survives.
        await Assert
            .That(rows)
            .Contains(m => m.File == "Tags.cs" && m.Line == 55 && m.Status == "Survived")
            .Because(dump);
    }
}
