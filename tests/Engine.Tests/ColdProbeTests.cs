namespace Engine.Tests;

/// <summary>
/// The cold probe end to end, on a TUnit suite whose cold mutants are a type's field initializers, killed by the test
/// that covers the type's member. With no run history to name a killer, the probe decides the cold kill in fresh
/// workers, leaves the survivor to the suite, and never takes a test that fails alone for a killer. Its verdicts
/// match a run with it off.
///
/// Revert check: without the probe the note and the trace's probe tags are missing. Without the unmutated control,
/// Needs_warm_up, which fails in any fresh worker, is taken for Seed's killer and the survivor reads Killed. If the
/// probe gave up at a failure the control rejects, Needs_warm_up, which runs before Scaled_uses_base, would hide
/// Base's killer and the probe would kill nothing.
/// </summary>
public class ColdProbeTests
{
    [Test, NotInParallel("fixture:TUnitColdProbe")]
    public async Task A_cold_kill_is_decided_by_the_probe_and_a_test_that_fails_alone_never_kills()
    {
        Harness.CleanFixture("TUnitColdProbe");
        var fx = Harness.Fixture("TUnitColdProbe");
        var scratch = Harness.ScratchDir("cold-probe");

        string[] Args(string report) =>
        [
            "--project", Path.Combine(fx, "TUnitColdProbe/TUnitColdProbe.csproj"),
            "--test-project", Path.Combine(fx, "TUnitColdProbe.Tests/TUnitColdProbe.Tests.csproj"),
            "--json", report,
            "--workers", "2",
            "--no-history",
        ];

        // The fixture's whole suite runs in a second, under what a fresh worker is worth on a real suite.
        var traceFile = Path.Combine(scratch, "trace.jsonl");
        var on = Path.Combine(scratch, "on.json");
        var r = Harness.Mutate("TUnitColdProbe",
            new Dictionary<string, string>
            {
                ["MUTATO_KNOWN_KILLER_PAYOFF"] = "0",
                ["MUTATO_COLD_PROBE_PAYOFF"] = "0",
                ["MUTATO_TRACE"] = traceFile
            },
            Args(on));
        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(r.StdOut)
            .Contains("cold probe: 1 cold mutant(s) killed by a likely killer")
            .Because(r.Merged);

        var killed = Harness.ReportMutantNodes(on).Single(m => m["replacement"]!.GetValue<string>() == "10 - 5");
        await Assert.That(killed["status"]!.GetValue<string>()).IsEqualTo("Killed").Because(r.Merged);
        await Assert.That(killed["killedBy"]?[0]?.GetValue<string>()).Contains("Scaled_uses_base").Because(r.Merged);
        await Assert.That(killed["statusReason"]!.GetValue<string>()).Contains(
                "a likely killer, alone in a fresh process")
            .Because(r.Merged);
        var statuses = Harness.ParseReport(on).ToDictionary(m => m.Replacement, m => m.Status);
        await Assert.That(statuses["2 - 3"]).IsEqualTo("Survived").Because(r.Merged);

        var t = RunTraceTests.Trace.Read(traceFile);
        var probes = t.Spans("mutato.cold.mutant").Select(s => (string?)s["probe"]).ToList();
        await Assert
            .That(probes.Count(p => p is "killed" or "killed alone"))
            .IsEqualTo(1)
            .Because(string.Join(",", probes));
        await Assert.That(probes).Contains("no kill").Because(string.Join(",", probes));
        // Needs_warm_up failed in the probe and again alone with no mutant: never a killer.
        await Assert.That(t.Spans("mutato.warm.run").Any(s => (string?)s["alone"] == "known-killer-control"
                && (int?)s["failed"] > 0))
            .IsTrue();

        var off = Path.Combine(scratch, "off.json");
        var r0 = Harness.Mutate("TUnitColdProbe",
            new Dictionary<string, string>
            {
                ["MUTATO_KNOWN_KILLER_PAYOFF"] = "0",
                ["MUTATO_COLD_PROBE_PAYOFF"] = "0",
                ["MUTATO_COLD_PROBE"] = "0"
            },
            Args(off));
        await Assert.That(r0.TimedOut).IsFalse().Because("mutato timed out:\n" + r0.Merged);
        await Assert.That(r0.StdOut).DoesNotContain("cold probe:").Because(r0.Merged);

        string Verdicts(string report) => string.Join("\n", Harness.ParseReport(report)
            .Select(m => $"{m.Line} {m.Replacement}={m.Status}")
            .Order(StringComparer.Ordinal));

        await Assert.That(Verdicts(on)).IsEqualTo(Verdicts(off)).Because(r.Merged + "\n----\n" + r0.Merged);
    }

    /// <summary>
    /// The probe's kill goes into the run history like any other, so the next run decides it on last run's killer.
    /// The survivor is reused from the history, so the second run starts no probe worker at all.
    ///
    /// Revert check: if the probe recorded its kills without their killer, the second run would have no killer to
    /// try and its note would be missing.
    /// </summary>
    [Test, NotInParallel("fixture:TUnitColdProbe")]
    public async Task The_next_run_decides_a_probe_kill_on_last_runs_killer_and_probes_nothing()
    {
        Harness.CleanFixture("TUnitColdProbe");
        var fx = Harness.Fixture("TUnitColdProbe");
        var scratch = Harness.ScratchDir("cold-probe-history");
        var history = Path.Combine(scratch, "history.bin");

        string[] Args(string report) =>
        [
            "--project", Path.Combine(fx, "TUnitColdProbe/TUnitColdProbe.csproj"),
            "--test-project", Path.Combine(fx, "TUnitColdProbe.Tests/TUnitColdProbe.Tests.csproj"),
            "--json", report,
            "--workers", "2",
            "--history", history,
            "--reuse",
        ];

        var first = Path.Combine(scratch, "first.json");
        var r1 = Harness.Mutate("TUnitColdProbe",
            new Dictionary<string, string> { ["MUTATO_KNOWN_KILLER_PAYOFF"] = "0", ["MUTATO_COLD_PROBE_PAYOFF"] = "0" }, Args(
                first));
        await Assert.That(r1.TimedOut).IsFalse().Because("mutato timed out:\n" + r1.Merged);
        await Assert
            .That(r1.StdOut)
            .Contains("cold probe: 1 cold mutant(s) killed by a likely killer")
            .Because(r1.Merged);

        var traceFile = Path.Combine(scratch, "trace.jsonl");
        var second = Path.Combine(scratch, "second.json");
        var r2 = Harness.Mutate("TUnitColdProbe",
            new Dictionary<string, string>
            {
                ["MUTATO_KNOWN_KILLER_PAYOFF"] = "0",
                ["MUTATO_COLD_PROBE_PAYOFF"] = "0",
                ["MUTATO_TRACE"] = traceFile
            },
            Args(second));
        await Assert.That(r2.TimedOut).IsFalse().Because("mutato timed out:\n" + r2.Merged);
        await Assert
            .That(r2.StdOut)
            .Contains("1 cold mutant(s) killed by last run's killer alone")
            .Because(r2.Merged);
        await Assert.That(r2.StdOut).DoesNotContain("cold probe:").Because(r2.Merged);
        var probeRuns = RunTraceTests
            .Trace
            .Read(traceFile)
            .Spans("mutato.warm.run")
            .Count(s => ((string?)s["alone"])?.StartsWith("cold-probe", StringComparison.Ordinal) == true);
        await Assert.That(probeRuns).IsEqualTo(0).Because(r2.Merged);

        var statuses = Harness.ParseReport(second).ToDictionary(m => m.Replacement, m => m.Status);
        await Assert.That(statuses["10 - 5"]).IsEqualTo("Killed").Because(r2.Merged);
        await Assert.That(statuses["2 - 3"]).IsEqualTo("Survived").Because(r2.Merged);
    }
}
