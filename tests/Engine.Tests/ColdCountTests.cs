namespace Engine.Tests;

/// <summary>
/// A green cold run under TUnit's <c>--fail-fast</c> needs no re-run when the runner's summary shows every
/// test the baseline passed. The baseline comes from the direct host, which leaves out <c>[Skip]</c> and
/// <c>[Explicit]</c> tests, while TUnit's runner counts a skip under <c>skipped</c> and an explicit test not
/// at all, so this pins that the two counts agree on a suite with both, and with data rows.
///
/// Revert check: comparing <c>total</c> with the baseline, or dropping the count check, sends the green run
/// back through the re-run and the note below disappears.
/// </summary>
public class ColdCountTests
{
    [Test, NotInParallel("fixture:TUnitColdCount")]
    [Arguments(null, null)]
    // In CI the runner colours its summary, even into a pipe.
    [Arguments(null, null, true)]
    [Arguments("--test-class", "TUnitColdCount.Tests.LimitsTests")]
    // The same scope as an exclusion; the cold exec's tree filter must still run exactly the baseline's tests.
    [Arguments("--exclude-test-class", "OtherTests")]
    public async Task A_green_fail_fast_run_with_the_full_count_is_not_re_run(string? flag, string? value,
        bool ci = false)
    {
        Harness.CleanFixture("TUnitColdCount");
        var fx = Harness.Fixture("TUnitColdCount");
        var report = Path.Combine(Harness.ScratchDir("tunit-cold-count"), "report.json");
        string[] args =
        [
            "--project", Path.Combine(fx, "TUnitColdCount/TUnitColdCount.csproj"),
            "--test-project", Path.Combine(fx, "TUnitColdCount.Tests/TUnitColdCount.Tests.csproj"),
            "--json", report,
            "--workers", "2",
        ];
        // The harness sets NO_COLOR, which would keep the colour out.
        var env = ci ? new Dictionary<string, string> { ["CI"] = "true", ["NO_COLOR"] = "" } : null;
        var r = Harness.Mutate("TUnitColdCount", env, flag is null ? args : [.. args, flag, value!]);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        var statuses = Harness
            .ParseReport(report)
            .GroupBy(m => m.Replacement)
            .ToDictionary(g => g.Key, g => g.First().Status);
        await Assert.That(statuses["10 - 5"]).IsEqualTo("Killed").Because(r.Merged);
        await Assert.That(statuses["2 - 3"]).IsEqualTo("Survived").Because(r.Merged);
        await Assert.That(r.StdOut).Contains(
                "1 cold run(s) came back green under fail-fast and passed as many tests as the baseline")
            .Because(r.Merged);
        await Assert.That(r.StdOut).DoesNotContain("were re-run without it").Because(r.Merged);
    }
}
