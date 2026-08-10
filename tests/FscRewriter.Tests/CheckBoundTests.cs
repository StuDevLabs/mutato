using System.Text.Json;

namespace FscRewriter.Tests;

/// <summary>
/// #285's acceptance surface: neither gate that judges a mutated compile can wait for ever.
///
/// <para>The defect was availability, not correctness — FSharp.Stats spent 2h19m in the
/// in-process check and then 9h58m in one <c>fsc</c> probe, with no output either time, on a
/// library whose plain build is 20s. Both bounds here are WATCHDOGS: expiry stands the phase
/// down or bails the run, and neither can convict an arm, so no value of either bound can
/// change which mutants exist. That is what these fixtures pin — not the numbers, which are
/// three orders of magnitude clear of anything the corpus does, but the two branches, and
/// that taking them costs the run nothing it could otherwise have kept.</para>
/// </summary>
/// <remarks>
/// Every fixture runs through the wrapper BINARY. The bounds are read from the environment,
/// and an in-process <see cref="Snippets.Rewrite"/> would hold them as process-globals the
/// whole suite would have to serialise around — the same reason <c>RecoveryRecordTests</c>
/// reaches for a subprocess to exercise its bail.
///
/// <para>A subprocess does not buy independence from the OTHER process-global, though:
/// <see cref="Snippets.RunWrapper"/> inherits this process's environment into the child, so a
/// concurrent test holding <c>MUTATO_FSHARP_TYPES</c> at 1 screens the one arm every fixture
/// here blames on (see <see cref="AttributableArm"/>) out at collection, and there is nothing
/// left for either gate to judge. Hence the same lane <c>BlameFrontRunTests</c>,
/// <c>RewriteTests</c> and <c>TypedGuardTests</c> share.</para>
/// </remarks>
[NotInParallel(TypedTierGroup)]
public class CheckBoundTests
{
    /// <summary>MUTATO_FSHARP_TYPES is process-global, so the tier's on/off tests share a lane.</summary>
    private const string TypedTierGroup = "mutato-typed-tier";

    /// <summary>
    /// The corpus's one standing backstop shape: <c>+</c> between two string-typed VARIABLES
    /// is collected as Arithmetic (untyped collection cannot see the operands' type) and the
    /// arms that are not <c>+</c> do not exist on string. Both compilers blame the mutated
    /// line, so it is attributable at either gate — which is the point here. The front-run
    /// normally takes this arm in-process; under a bound it cannot answer, and the probe
    /// behind it has to take exactly the same arm.
    ///
    /// <para><c>g</c> carries arms nothing objects to, so the file is not emptied by the one
    /// drop and there is still a catalog to compare.</para>
    /// </summary>
    private const string AttributableArm = """
        namespace Probe

        module P =
            let join (a: string) (b: string) =
                let s = a + b
                s.Length

            let g (n: int) = if n > 0 then n + 1 else n - 1
        """;

    private static Dictionary<string, string> Env(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value);

    /// <summary>
    /// The catalog stripped of what a second run cannot reproduce. Every fixture here runs
    /// the wrapper twice in two temp directories, so the raw JSON differs by an absolute
    /// path in every row — comparing the text would fail for a reason that has nothing to do
    /// with the bound.
    /// </summary>
    private static string[] Rows(string catalog) =>
        JsonDocument.Parse(catalog).RootElement.EnumerateArray()
            .Select(m => string.Join('|',
                m.GetProperty("Id").GetInt32(),
                m.GetProperty("Category").GetString(),
                m.GetProperty("Symbol").GetString(),
                m.GetProperty("StartLine").GetInt32(),
                m.GetProperty("StartColumn").GetInt32()))
            .ToArray();

    [Test]
    public async Task A_check_that_will_not_answer_stands_the_front_run_down_and_costs_no_mutant()
    {
        // 1ms is not a smaller version of 120s — it is the same branch, reached in
        // milliseconds instead of in the two minutes the real bound would take. The
        // assertion is about what the branch DOES.
        var bounded = Snippets.RunWrapper(AttributableArm,
            extraEnv: Env(("MUTATO_FSHARP_CHECK_BOUND_MS", "1")));
        var dump = string.Join("\n", bounded.Log) + "\n" + bounded.Output;

        await Assert.That(bounded.Log.Any(l => l.Contains("did not answer") && l.Contains("standing down")))
            .IsTrue().Because($"the bound did not fire:\n{dump}");
        await Assert.That(bounded.Log.Any(l => l.Contains("blame front-run handed over")))
            .IsTrue().Because($"the front-run kept a phase it could not finish:\n{dump}");

        // The stand-down is not a loss. The probe is the gate that was always going to make
        // this call — the front-run only ever answers it EARLIER — so the arm still goes,
        // under the backstop's name, and everything else still ships.
        await Assert.That(bounded.Log.Any(l => l.Contains("backstop dropped")))
            .IsTrue().Because($"the arm the front-run could not judge reached nobody:\n{dump}");

        var unbounded = Snippets.RunWrapper(AttributableArm,
            extraEnv: Env(("MUTATO_FSHARP_CHECK_BOUND_MS", "0")));
        // Two empty catalogs are also equal, and would be this fixture's whole point missed.
        await Assert.That(Rows(bounded.Catalog).Length).IsGreaterThan(0).Because(dump);
        await Assert.That(Rows(bounded.Catalog)).IsEquivalentTo(Rows(unbounded.Catalog)).Because(
            "a watchdog that changed the mutant set would be a screen, and this one must not be:\n"
            + dump + "\n---\n" + string.Join("\n", unbounded.Log));
    }

    [Test]
    public async Task Zero_restores_the_unbounded_check_so_the_pre_285_engine_stays_reachable()
    {
        // The A/B, and the way the old cliff stays reachable from a fixture — the same shape
        // and the same reason as MUTATO_FSHARP_NO_BISECT (#237) and NO_FRONTRUN (#240).
        var r = Snippets.RunWrapper(AttributableArm,
            extraEnv: Env(("MUTATO_FSHARP_CHECK_BOUND_MS", "0")));
        var dump = string.Join("\n", r.Log) + "\n" + r.Output;

        await Assert.That(r.Log.Any(l => l.Contains("did not answer"))).IsFalse().Because(
            $"a bound of 0 still bounded something:\n{dump}");
        await Assert.That(r.Log.Any(l => l.Contains("blame front-run dropped mutant"))).IsTrue()
            .Because($"the unbounded front-run did not run:\n{dump}");
    }

    [Test]
    public async Task A_probe_that_will_not_finish_bails_loudly_rather_than_hanging()
    {
        // The out-of-process half, and the one bound that is really enforceable: a compile is
        // killable, where the in-process check's cancellation stops the caller and leaves the
        // solver running. The front-run is switched off so the probe is the gate under test —
        // on this snippet it would otherwise answer everything before a probe was spent.
        var r = Snippets.RunWrapper(AttributableArm,
            extraEnv: Env(("MUTATO_FSHARP_NO_FRONTRUN", "1"), ("MUTATO_FSHARP_PROBE_BOUND_MS", "1")));
        var dump = string.Join("\n", r.Log) + "\n" + r.Output;
        var rec = r.Recovery ?? throw new InvalidOperationException(dump);

        // Loud, and specific enough to act on: the phase, how long it waited, and the switch.
        var bail = r.Log.SingleOrDefault(l => l.Contains("BAIL to pass-through"))
            ?? throw new InvalidOperationException($"no bail line:\n{dump}");
        await Assert.That(bail).Contains("fsc probe did not finish").Because(dump);
        await Assert.That(bail).Contains("MUTATO_FSHARP_PROBE_BOUND_MS").Because(dump);

        // A bail is fail-open by construction — the user's build compiles the ORIGINAL
        // sources — and the record has to say so rather than leaving a catalog behind that
        // describes an assembly nobody built (#238).
        await Assert.That(r.Catalog).IsEmpty().Because(dump);
        await Assert.That(rec.Outcome).IsEqualTo("bail").Because(dump);
        await Assert.That(rec.Reason).Contains("probe").Because(dump);
        await Assert.That(rec.Collected).IsGreaterThan(0).Because(
            $"a bail is not 'nothing to mutate' — the candidates existed and were abandoned:\n{dump}");
    }
}
