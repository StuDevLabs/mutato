namespace Engine.Tests;

/// <summary>
/// A library that guards its own recursion with <c>RuntimeHelpers.EnsureSufficientExecutionStack</c>, and a
/// test that expects its <c>InsufficientExecutionStackException</c> (#644, NCalc). The woven recursion guard
/// throws its own exception past the runtime's line: the mutant that removes the library's check reads
/// Killed (without the guard the real suite overflows and dies), and the warm host survives the runaway
/// recursion; mutants that keep the recursion going still meet the library's own check first and survive.
///
/// Revert check: with the guard back on EnsureSufficientExecutionStack, the removal reads Survived. With it
/// throwing its own exception at the runtime's line, the two unbounded mutants read Killed.
/// </summary>
public class OwnStackGuardTests
{
    [Test, NotInParallel("fixture:OwnStackGuard")]
    public async Task Removing_the_library_s_stack_check_is_killed_and_unrelated_mutants_are_not()
    {
        Harness.CleanFixture("OwnStackGuard");
        var fx = Harness.Fixture("OwnStackGuard");
        var report = Path.Combine(Harness.ScratchDir("own-stack-guard"), "report.json");
        var r = Harness.Mutate(
            "OwnStackGuard",
            "--project", Path.Combine(fx, "OwnStackGuard/OwnStackGuard.csproj"),
            "--tests-project", Path.Combine(fx, "OwnStackGuard.Tests/OwnStackGuard.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        var rows = Harness.ParseReport(report);
        var dump = string.Join("\n", rows) + "\n" + r.Merged;

        string StatusOf(string replacement) => rows.Single(m => m.Replacement == replacement).Status;

        await Assert.That(StatusOf("/* removed */")).IsEqualTo("Killed").Because(dump);
        await Assert.That(StatusOf("n + 1")).IsEqualTo("Survived").Because(dump);
        await Assert.That(StatusOf("Depth(n - 1) - 1")).IsEqualTo("Survived").Because(dump);
    }
}
