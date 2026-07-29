using Mutato;

namespace Mutato.Cli;

/// <summary>
/// The second-pass coverage diff (#170): find the mutants that sit in code which only executes
/// ONCE per process, and move them out of the warm lanes.
/// <para>
/// A warm lane is one process draining many mutants with no state reset between them, so any state
/// the code under test — or a dependency — caches at first touch is frozen by whichever mutant
/// reaches it first. Mutants living inside that first-touch code are the *poisoners*: the one that
/// gets there first freezes a mutated cache and falsely kills every equivalent mutant that shares
/// the lane afterwards, while every later one finds the cache already full, goes inert, and is
/// falsely reported Survived. Both of mutato's observed error directions come from this one set.
/// </para>
/// <para>
/// mutato cannot find them by inspection: the state is usually in a dependency, invisible to source
/// analysis and to coverage alike (which is exactly why the <c>.cctor</c> name check and the
/// <c>*</c>-coverage reroute both miss the CSLA and Brighter cases). But it can find them by
/// measurement — run the unmutated suite twice and diff which mutant ids executed. Anything covered
/// in pass 1 and absent in pass 2 ran only on first touch. On the CSLA reproduction that signal is
/// exact: 200 of 1000 mutants, precisely the two first-touch lines per business object, zero false
/// positives. See <c>docs/REALWORLD-CSLA-ISOLATION.md</c> §7.
/// </para>
/// <para>
/// Rerouting them to the cold one-shot path is a real fix rather than a warning: in a fresh process
/// each one IS the first toucher, so its mutation takes effect and its verdict is observed. That is
/// strictly better than the lane-priming alternative, which suppressed the same mutants into
/// <c>NoCoverage</c> — here they keep their place in the score's denominator and get an answer.
/// </para>
/// </summary>
internal sealed class FirstTouchScan
{
    /// <summary>How much extra wall the reroute may spend, estimated. Cold means one FULL-suite run
    /// per mutant, so on a slow suite this is the difference between a fix and an unusable run:
    /// Brighter's suite is 117s, so rerouting its ~200 first-touch mutants unguarded would add
    /// hours. Past the cap the remainder are LEFT WARM and reported, which keeps today's behaviour
    /// (a suspect verdict, but a verdict) instead of silently dropping them from the score.</summary>
    private const int RerouteBudgetMs = 60_000;

    private readonly List<Mutant> warm;
    private readonly List<Mutant> cold;
    private readonly RecheckResult? recheck;
    private readonly int firstPassPassed;
    private readonly HashSet<int> firstTouchIds = new();
    private readonly int capacity;

    /// <summary>Null when the suite could not survive a second in-process run — see
    /// <see cref="Idempotent"/>. Non-null and possibly empty otherwise.</summary>
    public bool Idempotent { get; }
    public bool Ran { get; }
    public bool Unsupported { get; }
    public int Found => firstTouchIds.Count;
    public int Rerouted { get; private set; }

    public FirstTouchScan(BaselineOutcomeView baseline, Dictionary<int, string[]> pass1,
        List<Mutant> warm, List<Mutant> cold, int workers, double baselineSuiteMs)
    {
        this.warm = warm;
        this.cold = cold;
        recheck = baseline.Recheck;
        firstPassPassed = baseline.Passed;
        Ran = recheck is not null;
        Unsupported = recheck is { } r0 && r0.Unsupported;

        // A suite that cannot be run twice in one process invalidates the diff as well as the run:
        // a test that failed early in pass 2 never reached the code whose absence we would otherwise
        // read as "first touch only", so every mutant behind it looks like a hazard. Refuse to route
        // on that evidence and say why — the idempotence failure is the more important finding.
        Idempotent = recheck is { } r && !r.Unsupported && r.Failed == 0 && r.Passed >= firstPassPassed;

        // One cold mutant costs roughly one full suite run; the pool runs `workers` of them at once.
        capacity = baselineSuiteMs <= 0 ? int.MaxValue
            : Math.Max(1, (int)(RerouteBudgetMs * Math.Max(1, workers) / baselineSuiteMs));

        if (!Ran || Unsupported || !Idempotent || baseline.RecheckFile is not { } f || !File.Exists(f))
        {
            return;
        }

        var pass2 = new HashSet<int>();
        foreach (var l in File.ReadLines(f))
        {
            var tab = l.IndexOf('\t');
            if (int.TryParse(tab < 0 ? l : l[..tab], out var mid))
            {
                pass2.Add(mid);
            }
        }

        var stillWarm = warm.Select(m => m.Id).ToHashSet();
        foreach (var mid in pass1.Keys)
        {
            // Only mutants still queued for a warm lane are actionable. A first-touch mutant the
            // .cctor or *-coverage rule already sent cold needs nothing from us, and counting it
            // here would make Found exceed what Apply can possibly reroute — which reads as
            // "over budget" and tells the user to scope their run for no reason.
            if (!pass2.Contains(mid) && stillWarm.Contains(mid))
            {
                firstTouchIds.Add(mid);
            }
        }
    }

    /// <summary>Move the affordable share of the first-touch mutants from the warm queue to the cold
    /// one-shot phase, and report what happened either way.</summary>
    public void Apply(RunUi ui)
    {
        if (!Ran)
        {
            return;
        }

        if (Unsupported)
        {
            ui.Note("  --recheck: this host does not implement a second unmutated pass — no first-touch scan (try --host mtp)");
            return;
        }

        if (!Idempotent)
        {
            var r = recheck!.Value;
            ui.Note($"  ! --recheck: the suite is NOT idempotent in-process — a second unmutated run scored {r.Passed} passed, {r.Failed} failed");
            ui.Note("    State accumulates across runs, so every warm lane is drifting on its own and NO verdict in this");
            ui.Note("    run is reproducible. Fix the shared state (or scope the run) before trusting the score.");
            return;
        }

        if (Found == 0)
        {
            ui.Note("  --recheck: suite is idempotent in-process, no first-touch-only mutants — warm lanes are safe here");
            return;
        }

        // Deterministic order so two runs of the same catalog reroute the same mutants — an
        // arbitrary subset would make the score depend on which half got the cold treatment.
        var candidates = warm.Where(m => firstTouchIds.Contains(m.Id)).OrderBy(m => m.Id).ToList();
        var take = candidates.Take(capacity).ToList();
        var move = take.ToHashSet();
        warm.RemoveAll(move.Contains);
        cold.AddRange(take);
        Rerouted = take.Count;

        ui.Note($"  --recheck: {Found} mutant(s) only execute on first touch (static cache / Lazy / one-time init)"
              + $" → {Rerouted} rerouted to cold full-suite runs");
        if (Rerouted < Found)
        {
            ui.Note($"    {Found - Rerouted} left in warm lanes — rerouting them all would cost far more wall than the"
                  + " budget allows on this suite. Their verdicts are NOT reproducible; scope the run (--filter/--files) to isolate them.");
        }
    }
}

/// <summary>The slice of the baseline outcome the scan needs, so <see cref="FirstTouchScan"/> does
/// not have to live inside <c>Orchestrator</c> just to see its private record.</summary>
internal sealed record BaselineOutcomeView(int Passed, RecheckResult? Recheck, string? RecheckFile);
