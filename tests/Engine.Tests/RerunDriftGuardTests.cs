using System.Reflection;

namespace Engine.Tests;

/// <summary>
/// #302 — the CI guard against a returning rerun slowdown, and criterion 4 of map #293.
///
/// <para><b>Why this exists next to <see cref="DriftWatchTests"/>.</b> That suite proves the drift
/// watch WORKS, using the worker's <c>MUTATO_INJECT_DRIFT_MS</c> knob to fake a slowdown. It says
/// nothing about whether the watch would notice the actual defect, because — as #301 found — no
/// fixture in this repo could host it: #298's diagnosis needs a TRIPLE (per-<c>RunTests</c>
/// DiaSession re-entry x an F#-typed test assembly x an FSharp.Core the worker's own TPA shadows
/// at a lower version) and <c>tests/fixtures</c> contained no F# at all. This suite is the missing
/// leg, and it runs the REAL mechanism: the pre-#311 resolver, re-enabled, leaking real pinned
/// exceptions in a real warm worker.</para>
///
/// <para><b>Why it counts binds instead of timing anything.</b> A timing gate in CI is the failure
/// mode this repo already has a scar from, and measurement killed both timing shapes here. The
/// ratio the ticket sketched fails on the numbers: the injected fault costs <b>1.83x</b> over 10
/// reruns on this fixture, so a 3x gate lets the real bug straight through (13x belongs to
/// Giraffe's ~1,400 F#-typed entries, against this fixture's ~400 binds a rerun). And asserting on
/// the drift WATCH — which looks categorical — is the same gate wearing a hat: its tolerance is an
/// absolute 500 ms, which the fixture's gentler slope only clears on a loaded machine. An earlier
/// draft of this test asserted exactly that, and passed only because the box happened to be at
/// load average 270.
/// <br/>
/// The odometer has no such dial. Every failed bind is re-attempted on every reflection touch,
/// because a failure is never cached as an answer — so a healthy worker's unresolved-bind count is
/// flat and a leaking one adds <i>the same integer</i> every rerun (+400 here, +1,418 on Giraffe).
/// What this asserts is therefore a shape, not a duration: no assembly name may MISS more than a
/// handful of times. One miss is ordinary — discovery fires the handler before the host ALC has
/// loaded the test closure. A miss that recurs thousands of times is the bug itself.</para>
///
/// <para>Each test works on its own copy of the fixture rather than under a fixture lock: locked,
/// this class and its RerunDrift neighbour formed a ~2 min serial chain that outlasted the rest
/// of the suite.</para>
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
    public async Task The_bind_odometer_catches_the_real_leak_and_stays_flat_without_it()
    {
        var fx = Harness.CopyFixture("RerunDrift", "rerun-drift-guard-fixture");
        var scratch = Harness.ScratchDir("rerun-drift-guard");
        var control = Path.Combine(scratch, "control.json");
        var leaking = Path.Combine(scratch, "leaking.json");
        var cleanTrace = Path.Combine(scratch, "clean-binds.log");
        var leakyTrace = Path.Combine(scratch, "leaky-binds.log");

        // THE GUARD. A healthy engine runs the one pairing in this repo that CAN drift, and its
        // workers resolve everything they are asked for: no name comes back unresolved twice, so
        // nothing accumulates and no rerun can cost more than the one before it.
        var clean = Run(fx, new Dictionary<string, string> { ["MUTATO_BIND_TRACE"] = cleanTrace }, control);
        await Assert.That(clean.TimedOut).IsFalse().Because("mutato timed out:\n" + clean.Merged);
        await Assert.That(File.Exists(control)).IsTrue().Because($"no report (exit {clean.ExitCode}):\n{clean.Merged}");
        await Assert.That(WorstRepeatedMiss(cleanTrace)).IsLessThan(5).Because(
            "a warm worker asked the same assembly for the same name over and over and never got "
            + "it. That is #298 exactly: a failed bind is not cached as an answer, so every "
            + "reflection touch re-fails and the runtime pins a fresh FileLoadException per "
            + "attempt, until GC is scanning a handle table that grows with every rerun. "
            + $"MUTATO_BIND_TRACE:\n{File.ReadAllText(cleanTrace)}");

        // The FIELD signal's healthy half (#334). CI reads the trace file; a user's run has no
        // trace and no guard, so the worker pushes the same number to the run itself once one name
        // crosses LastChanceResolver.RecurringMissThreshold. A clean resolver crosses nothing, and a
        // signal that fires on healthy runs is the cry-wolf failure #302 named — so silence here
        // is as load-bearing as the note in the leaking half below.
        await Assert.That(clean.Merged).DoesNotContain("repeatedly failed to bind");
        await Assert.That(clean.Merged).DoesNotContain("and never got it");

        // The drift watch is the belt to that braces — mechanism-agnostic, so it covers whatever
        // ELSE might make a reused worker slower. It is not the primary assertion because its
        // tolerance is an absolute 500 ms, which this fixture's ~200 closures cannot reach on a
        // quiet machine however badly it leaks; at Giraffe's scale it fires long before CI does.
        await Assert.That(clean.StdOut).DoesNotContain("drift watch recycled");
        await Assert.That(clean.Merged).DoesNotContain("worker recycled");

        // THE GUARD'S OWN PRECONDITION, checked between the two halves because the run above is
        // what puts the fixture's closure in bin/mutato-Debug. Leg 3 of the triple is a VERSION SKEW,
        // and a skew is not a property of the fixture alone: it holds only while the fixture's
        // pinned FSharp.Core stays above the one mutato itself ships (FCS's, on the slower band).
        // If mutato's ever catches up, everything below still passes while guarding nothing —
        // which is exactly how this fixture behaved on its first draft. Fail with the instruction.
        var mine = AssemblyName.GetAssemblyName(
            Path.Combine(Path.GetDirectoryName(Harness.MutateDll)!, "FSharp.Core.dll")).Version!;
        var theirs = AssemblyName.GetAssemblyName(Path.Combine(
            fx, "RerunDrift.FSharp.XunitV2.Tests",
            "bin", "mutato-Debug", "net10.0", "FSharp.Core.dll")).Version!;
        await Assert.That(theirs).IsGreaterThan(mine).Because(
            $"the fixture carries FSharp.Core {theirs} and mutato now ships {mine}. This guard "
            + "needs the fixture's to be STRICTLY HIGHER — that skew IS the failed Default-context "
            + "bind the whole bug class is made of (#298), and without it the fault injected below "
            + "reproduces nothing. Bump the FSharp.Core pin in experiments/E39_RerunDrift/"
            + "gen-fixture.py above mutato's own and regrow the fixture.");

        // THE PROOF THAT THE GUARD CAN FAIL. Re-enable the pre-#311 resolver and the same run
        // leaks hundreds of pinned FileLoadExceptions per rerun again. Without this half, a
        // fixture that had quietly stopped reproducing (a pin that stopped skewing, an adapter
        // that stopped re-entering) would read exactly like a healthy engine — and it is a real
        // failure mode here, not a hypothetical: it is how this fixture behaved on its first draft.
        var leaky = Run(fx, new Dictionary<string, string>
        {
            ["MUTATO_INJECT_NAIVE_RESOLVER"] = "1",
            ["MUTATO_BIND_TRACE"] = leakyTrace,
        }, leaking);
        await Assert.That(leaky.TimedOut).IsFalse().Because("mutato timed out:\n" + leaky.Merged);
        await Assert.That(File.Exists(leaking)).IsTrue().Because($"no report (exit {leaky.ExitCode}):\n{leaky.Merged}");
        await Assert.That(WorstRepeatedMiss(leakyTrace)).IsGreaterThan(500).Because(
            "the fixture has stopped reproducing the bug class, so the assertion above is no "
            + "longer guarding anything. Check the FSharp.Core skew first (the run above proved "
            + "it holds), then that the suite still has its `fun x -> ...` pipelines — closure "
            + "classes deriving from FSharpFunc are what force the Default-context bind, and a "
            + "draft of this fixture with records and unions but no lambdas missed exactly zero "
            + "times. See the F# leg section of experiments/E39_RerunDrift/README.md.");

        // …and the field signal's leaking half, in the same run CI already pays for. The point is
        // that the user is told AT ALL: this fault is 1.83× at fixture scale, so the drift watch's
        // 500 ms tolerance never clears and nothing else in the engine would have said a word.
        // Both surfaces, because they carry different things — the live note fires once, on the
        // first worker to cross, while the summary note carries the run's totals. (This run is
        // --no-html, so the trust banner renders nothing; TrustNotesTests asserts that sentence.)
        await Assert.That(leaky.Merged).Contains("and never got it").Because(
            "the worker crossed LastChanceResolver.RecurringMissThreshold and said nothing to the run. "
            + $"MUTATO_BIND_TRACE worst repeat over the whole run: {WorstRepeatedMiss(leakyTrace)}."
            + $"\n{leaky.Merged}");
        await Assert.That(leaky.Merged).Contains("repeatedly failed to bind");

        // And a property worth pinning while we have both runs in hand: the leak changes no
        // verdict at this scale. It costs wall-clock and, at Giraffe's scale, fabricated timeout
        // kills — but the mutants themselves are scored the same, which is what makes the counter
        // above the honest detector and the score a useless one.
        await Assert.That(Harness.ParseReport(leaking).Select(m => m.ToString()))
            .IsEquivalentTo(Harness.ParseReport(control).Select(m => m.ToString()));
    }
}
