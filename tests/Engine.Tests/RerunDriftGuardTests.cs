namespace Engine.Tests;

/// <summary>
/// #302: the CI guard against a returning rerun slowdown, and criterion 4 of map #293.
///
/// <para><b>The bug it was built for.</b> #298 needed a TRIPLE: per-<c>RunTests</c> DiaSession re-entry x an F#-typed
/// test assembly x an FSharp.Core the worker's trusted platform assemblies shadowed at a lower version. Each reflection
/// touch of the unbindable name re-failed and pinned a fresh exception, so every rerun cost more than the one before.
/// The third leg was mutato's: the worker was `dotnet exec Mutato.Cli.dll`, whose trusted list carried mutato's own
/// FSharp.Core. The worker is now the suite's own app, whose trusted list is the suite's, so the leg can't be built any
/// more, and neither can the guard's old proof that it could fail (re-enabling the pre-#311 resolver).</para>
///
/// <para><b>What it still pins.</b> The one pairing in this repo that drifted (an F# xUnit v2 suite on the VSTest host,
/// with an FSharp.Core newer than any mutato has shipped) runs with no assembly name missing more than a handful of
/// times, and the field signal (#334) stays silent. It counts binds instead of timing anything: a timing gate in CI is a
/// failure mode this repo already has a scar from, while a leaking worker adds the same integer to the count every
/// rerun and a healthy one is flat.</para>
/// </summary>
public class RerunDriftGuardTests
{
    // Two of the fixture's twenty F# modules: 24 mutants, one lane, so a single worker sees more
    // than the detector's 10-observation window. Naming is FSharp-module-qualified — F# emits
    // `RerunDrift.FSharp.Ops.Ops00` as the declaring type.
    private const string TwoModules = "RerunDrift.FSharp.Ops.Ops00,RerunDrift.FSharp.Ops.Ops01";

    /// <summary>Worst recurrence in a <c>MUTATO_BIND_TRACE</c> log: how many times the SAME
    /// assembly name came back unresolved. The pathology is the recurrence, not the miss.</summary>
    private static int WorstRepeatedMiss(string tracePath) =>
        File.ReadLines(tracePath)
            .Where(l => l.EndsWith(" -> MISS", StringComparison.Ordinal))
            .GroupBy(l => l, StringComparer.Ordinal)
            .Select(g => g.Count())
            .DefaultIfEmpty(0)
            .Max();

    private static ProcResult Run(string fx, IReadOnlyDictionary<string, string>? env, string report)
    {
        return Harness.MutateIn(fx, env,
            "--project", Path.Combine(fx, "RerunDrift.FSharp", "RerunDrift.FSharp.fsproj"),
            "--test-project", Path.Combine(
                fx,
                "RerunDrift.FSharp.XunitV2.Tests",
                "RerunDrift.FSharp.XunitV2.Tests.fsproj"),
            "--filter", TwoModules,
            "--json", report,
            "--workers", "1",
            "--no-html");
    }

    [Test]
    public async Task The_bind_odometer_stays_flat_on_the_suite_that_drifted()
    {
        var fx = Harness.CopyFixture("RerunDrift", "rerun-drift-guard-fixture");
        var scratch = Harness.ScratchDir("rerun-drift-guard");
        var control = Path.Combine(scratch, "control.json");
        var cleanTrace = Path.Combine(scratch, "clean-binds.log");

        // A healthy engine runs the one pairing in this repo that drifted, and no name comes back unbound twice, so
        // nothing accumulates and no rerun can cost more than the one before it.
        var clean = Run(fx, new Dictionary<string, string> { ["MUTATO_BIND_TRACE"] = cleanTrace }, control);
        await Assert.That(clean.TimedOut).IsFalse().Because("mutato timed out:\n" + clean.Merged);
        await Assert.That(File.Exists(control)).IsTrue().Because($"no report (exit {clean.ExitCode}):\n{clean.Merged}");
        var trace = File.Exists(cleanTrace) ? File.ReadAllText(cleanTrace) : "";
        await Assert.That(File.Exists(cleanTrace) ? WorstRepeatedMiss(cleanTrace) : 0).IsLessThan(5).Because(
            "a warm worker asked for the same assembly name over and over and never got it. That is #298 exactly: a "
            + "failed bind is not cached as an answer, so every reflection touch re-fails and the runtime pins a fresh "
            + "FileLoadException per attempt, until GC is scanning a handle table that grows with every rerun. "
            + $"MUTATO_BIND_TRACE:\n{trace}");

        // The field signal's healthy half (#334): the worker pushes the same number to the run once one name crosses
        // BindMissOdometer.RecurringMissThreshold, and a signal that fires on healthy runs is the cry-wolf failure #302
        // named.
        await Assert.That(clean.Merged).DoesNotContain("repeatedly failed to bind");
        await Assert.That(clean.Merged).DoesNotContain("and never got it");

        // The drift watch is the belt to those braces: mechanism-agnostic, so it covers whatever ELSE might make a
        // reused worker slower.
        await Assert.That(clean.StdOut).DoesNotContain("drift watch recycled");
        await Assert.That(clean.Merged).DoesNotContain("worker recycled");
    }
}
