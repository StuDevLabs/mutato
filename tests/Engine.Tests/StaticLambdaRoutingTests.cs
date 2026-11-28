namespace Engine.Tests;

/// <summary>
/// A lambda stored in a static property (Superpower's <c>Numerics.IntegerInt64</c>, #608) runs at
/// call time, not in the type initializer. Named <c>.cctor</c>, each of its mutants cost a
/// full-suite cold one-shot, and one that no test calls came back Survived from a green cold run
/// instead of NoCoverage. It is scored warm now, with ordinary coverage. A lambda invoked inside
/// the initializer itself still runs during type initialization and stays cold.
/// </summary>
[NotInParallel("fixture:StaticLambda")]
public class StaticLambdaRoutingTests
{
    [Test]
    public async Task A_stored_lambda_is_scored_warm_and_one_no_test_calls_reads_NoCoverage()
    {
        Harness.CleanFixture("StaticLambda");
        var fx = Harness.Fixture("StaticLambda");
        var report = Path.Combine(Harness.ScratchDir("static-lambda"), "report.json");

        var r = Harness.Mutate("StaticLambda",
            "--project", Path.Combine(fx, "StaticLambda", "StaticLambda.csproj"),
            "--tests-project", Path.Combine(fx, "StaticLambda.Tests", "StaticLambda.Tests.csproj"),
            "--json", report,
            "--workers", "1",
            "--no-recheck");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green");

        var nodes = Harness.ReportMutantNodes(report);
        var dump = string.Join("\n", nodes.Select(n => n.ToJsonString())) + "\n" + r.Merged;

        List<(string Status, string Reason)> At(int from, int to) => nodes
            .Where(n => n["location"]!["start"]!["line"]!.GetValue<int>() is var line && line >= from && line <= to)
            .Select(n => (n["status"]!.GetValue<string>(), n["statusReason"]?.GetValue<string>() ?? ""))
            .ToList();

        // IntegerInt64's body (Numerics.cs lines 10-19): a test calls it, so warm and Killed.
        var parser = At(10, 19);
        await Assert.That(parser.Count >= 3).IsTrue().Because("IntegerInt64 should carry mutants:\n" + dump);
        await Assert.That(parser.All(m => m.Status == "Killed" && !m.Reason.StartsWith("cold one-shot")))
            .IsTrue()
            .Because("IntegerInt64's lambda runs at call time; it should be killed warm:\n" + dump);

        // Untested (line 22): stored the same way, never called. NoCoverage, not Survived.
        var untested = At(22, 22);
        await Assert.That(untested).IsNotEmpty().Because(dump);
        await Assert.That(untested.All(m => m.Status == "NoCoverage")).IsTrue().Because(dump);

        // Base (line 25): the lambda runs inside the initializer, so it is type initialization, cold.
        var inInit = At(25, 25);
        await Assert.That(inInit).IsNotEmpty().Because(dump);
        await Assert.That(
                inInit.All(m => m.Status == "Killed" && m.Reason.StartsWith("cold one-shot (static constructor")))
            .IsTrue()
            .Because("Base's lambda runs during type initialization and must stay cold:\n" + dump);
    }
}
