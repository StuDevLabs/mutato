using System.Text.RegularExpressions;

namespace Engine.Tests;

/// <summary>
/// Host-fidelity fixtures: the warm in-process runners and the cold subprocess must
/// behave exactly like `dotnet exec tests.dll` — runner config honored, execution
/// order preserved, theory cases counted once, native filter flags per framework.
/// These pin the ca4796f runner fixes (xunit.runner.json / Find+Run ordering /
/// ColdFilterArgs).
/// </summary>
[NotInParallel("fixture:SerialSuite")]
public class SerialSuiteTests
{
    [Test]
    public async Task Serialized_suite_stays_green_under_the_warm_host()
    {
        // The suite fails under PARALLEL (gate) or REORDERED (chain) execution; the
        // parity run proves standalone AND warm-host baselines both honor
        // xunit.runner.json parallelizeTestCollections:false.
        var (mutate, _) = await Parity.Check("SerialSuite",
            "SerialSuite/SerialSuite.csproj",
            "SerialSuite.Tests/SerialSuite.Tests.csproj",
            baselineOnly: true);

        await Assert.That(await BaselineCount(mutate)).IsEqualTo(8);
    }

    internal static async Task<int> BaselineCount(ProcResult mutate)
    {
        var m = Regex.Match(mutate.StdOut, @"baseline green \((\d+) tests\)");
        await Assert.That(m.Success).IsTrue().Because("no baseline-green count line in:\n" + mutate.StdOut);
        return int.Parse(m.Groups[1].Value);
    }
}

[NotInParallel("fixture:TheoryRows")]
public class TheoryRowsTests
{
    [Test]
    public async Task Theory_cases_count_once_and_their_uids_drive_the_warm_phase()
    {
        var (mutate, report) = await Parity.Check("TheoryRows",
            "TheoryRows/TheoryRows.csproj",
            "TheoryRows.Tests/TheoryRows.Tests.csproj",
            baselineOnly: false);

        // Exactly 15 inline + 10 member rows — a host that double-counts or splits
        // theory cases (the 1673/829 progress overshoot class) drifts off 25.
        await Assert.That(await SerialSuiteTests.BaselineCount(mutate)).IsEqualTo(25);

        // Theory-case uids must round-trip the worker protocol: the warm phase can
        // only kill through them here (every covering test is a theory row).
        var rows = report!;
        var killed = rows.Count(m => m.Status == "Killed");
        await Assert
            .That(killed >= 4)
            .IsTrue()
            .Because($"expected >= 4 mutants killed via theory-row uids, got {killed}:\n" + string.Join("\n", rows));
    }
}

[NotInParallel("fixture:ColdCctor")]
public class ColdCctorTests
{
    [Test]
    [Arguments("--test-class", "ColdCctor.Tests.ConfigTests", null)]
    // #548: the same scope spelled as an exclusion, on the in-process host (cold runs through mutato's cold
    // worker) and on the MTP host (a --list-tests pass warm, the exact class list on a bare cold exec).
    [Arguments("--exclude-test-class", "OtherTests", null)]
    [Arguments("--exclude-test-class", "*Other*", "mtp")]
    public async Task Scoped_cold_runs_use_the_native_class_filter(string flag, string value, string? host)
    {
        // No parity helper here: the fixture carries an always-red tripwire test that
        // only a correctly-scoped run excludes, so an unscoped standalone pass would
        // (by design) fail.
        Harness.CleanFixture("ColdCctor");
        var fx = Harness.Fixture("ColdCctor");
        var scratch = Harness.ScratchDir("cold-cctor");
        var report = Path.Combine(scratch, "report.json");

        string[] args =
        [
            "--project", Path.Combine(fx, "ColdCctor", "ColdCctor.csproj"),
            "--tests-project", Path.Combine(fx, "ColdCctor.Tests", "ColdCctor.Tests.csproj"),
            flag, value,
            "--json", report,
            "--workers", "2",
        ];
        var r = Harness.Mutate("ColdCctor", host is null ? args : [.. args, "--host", host]);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        // The scoped warm baseline must be green (the tripwire excluded there too), and counts only ConfigTests.
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        await Assert.That(await SerialSuiteTests.BaselineCount(r)).IsEqualTo(2);
        // The Untouched survivor exists by design; a completed run still exits 0 (#394).
        await Assert
            .That(r.ExitCode == 0)
            .IsTrue()
            .Because($"expected exit 0 (completed; survivors are not a failure), got {r.ExitCode}:\n" + r.Merged);

        var rows = Harness.ParseReport(report);
        // Killed cold mutant: ConfigTests pins Threshold, and the cold run must
        // actually EXECUTE the scoped tests (a filter typo that runs nothing would
        // exit 0 and flip this to Survived).
        await Assert.That(rows).Contains(m => m.Replacement == "10 - 5" && m.Status == "Killed");
        // Survivor cold mutant: a wrong filter flag makes the runner exit non-zero
        // (option rejected) or run the red tripwire — either spuriously Kills this.
        await Assert.That(rows).Contains(m => m.Replacement == "2 - 3" && m.Status == "Survived");
    }
}
