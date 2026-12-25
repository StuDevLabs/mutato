using Mutato.Cli.History;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;

namespace Mutato.Cli.Coverage;

/// <summary>
/// The second-pass coverage diff: find the mutants that sit in code which only executes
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
/// analysis and to coverage alike (which is why the <c>.cctor</c> name check and the
/// <c>*</c>-coverage reroute both miss them). But it can find them by
/// measurement — run the unmutated suite twice and diff which mutant ids executed. Anything covered
/// in pass 1 and absent in pass 2 ran only on first touch.
/// </para>
/// <para>
/// The diff <b>over-approximates</b>, and that is fine by design. Pass-2 coverage recording has its
/// own run-to-run variance, so the set is not exactly the first-touch set. A
/// false positive costs only wall time — the mutant goes cold, and a cold verdict is honest whether or
/// not the mutant needed isolating — so the *routing* wobbles while the *output* does not. Do not
/// tighten this into an exact test; over-approximating is the safe direction.
/// See <c>docs/REALWORLD-CSLA-ISOLATION.md</c> §7.
/// </para>
/// <para>
/// Rerouting them to the cold one-shot path is a real fix rather than a warning: in a fresh process
/// each one IS the first toucher, so its mutation takes effect and its verdict is observed. That is
/// better than suppressing the same mutants into <c>NoCoverage</c>: here they keep their place in
/// the score's denominator and get an answer.
/// </para>
/// </summary>
internal sealed class FirstTouchScan
{
    /// <summary>How much extra wall the reroute may spend, estimated. Cold means one FULL-suite run
    /// per mutant, so on a slow suite the cap is the difference between a fix and an unusable run.
    /// Past the cap the remainder are LEFT WARM and reported (a suspect verdict, but a verdict)
    /// instead of silently dropping them from the score; a survivor among them is read again in a
    /// fresh worker.
    /// <c>MUTATO_FIRST_TOUCH_BUDGET_MS</c> sets it, for fixtures and measurement: 0 leaves every first-touch mutant warm.
    /// </summary>
    private static readonly int RerouteBudgetMs =
        int.TryParse(EnvKnobs.FirstTouchBudgetMs.Value, out var ms) && ms >= 0
            ? ms
            : 60_000;

    private readonly List<Mutant> warm;
    private readonly List<Mutant> cold;
    private readonly RecheckResult? recheck;
    private readonly SecondPassScope? scope;
    private readonly HashSet<int> firstTouchIds = new();
    private readonly HashSet<int> allFirstTouch = new();
    private readonly HashSet<int> rerouted = new();
    private readonly HashSet<int> fromHistory = new();
    private readonly bool diffRead;
    private readonly int capacity;

    /// <summary>True when a second unmutated run of the whole suite reproduced the first one. False
    /// means state accumulates between runs, which invalidates both the score and this scan (see
    /// <see cref="ReportIdempotence"/>). Meaningless unless <see cref="Ran"/> and not
    /// <see cref="Unsupported"/>.</summary>
    public bool Idempotent
    {
        get;
    }
    /// <summary>Whether a second pass was requested AND produced a reply. False also covers the
    /// failure modes — worker died, read timed out — which is why the caller reports an inconclusive
    /// recheck rather than treating silence as "all clear".</summary>
    public bool Ran
    {
        get;
    }
    /// <summary>The host answered but does not implement a second pass.
    /// Distinct from <see cref="Ran"/> being false so the message can name the reason.</summary>
    public bool Unsupported
    {
        get;
    }
    public int Found => firstTouchIds.Count;

    /// <summary>The second pass's failures, when they stay in a class or two (<see cref="RecheckLeak"/>); null when
    /// the suite is idempotent or the leak spreads.</summary>
    public RecheckLeak? Leak
    {
        get;
    }

    /// <summary>The run history's answer, taken instead of running the second pass; null when this run ran it.
    /// </summary>
    public RecheckRecord? Remembered
    {
        get;
    }

    /// <summary>Every mutant the coverage pass saw and the second pass didn't, whatever its route: what the history
    /// keeps, so a later run with another scope reroutes the same ones. Empty unless the second pass ran and was clean.
    /// </summary>
    public IReadOnlySet<int> AllFirstTouch => allFirstTouch;

    public int Rerouted => rerouted.Count;

    /// <summary>How many of <see cref="Found"/> this run's answer missed and the history's first-touch marks added.
    /// </summary>
    public int FromHistory => fromHistory.Count(firstTouchIds.Contains);

    /// <summary>The first-touch mutants still queued for a warm lane: past the reroute budget once <see cref="Apply"/>
    /// has run, all of them before. Their verdicts depend on what ran first in the same worker, so the reports mark
    /// each one.</summary>
    public IReadOnlySet<int> LeftWarm => firstTouchIds.Where(id => !rerouted.Contains(id)).ToHashSet();

    /// <param name="remembered">The mutants the run history's answer names first-touch only, by this run's ids, when
    /// <see cref="BaselineOutcomeView.Remembered"/> stands in for the second pass.</param>
    /// <param name="marked">The mutants an earlier run's second pass found first-touch only, under the same code and
    /// tests (<see cref="RunHistory.MarkedFirstTouch"/>). The answer is a union with them: which test fills a
    /// cache first changes between runs of a parallel suite, so one pass can see a first-touch mutant run twice and
    /// miss it, and a mutant that was first-touch once stays so until its code or the tests change.</param>
    public FirstTouchScan(BaselineOutcomeView baseline, Dictionary<int, string[]> pass1,
        List<Mutant> warm, List<Mutant> cold, int workers, int coldRunMs, IReadOnlySet<int>? remembered = null,
        IReadOnlySet<int>? marked = null)
    {
        this.warm = warm;
        this.cold = cold;
        recheck = baseline.Recheck;
        scope = baseline.Scope;
        Remembered = baseline.Remembered;
        Ran = recheck is not null || Remembered is not null;
        Unsupported = recheck is { } r0 && r0.Unsupported;

        // A suite that cannot be run twice in one process invalidates the diff as well as the run:
        // a test that failed early in pass 2 never reached the code whose absence we would otherwise
        // read as "first touch only", so every mutant behind it looks like a hazard. Refuse to route
        // on that evidence and say why — the idempotence failure is the more important finding.
        // The history only keeps an answer from clean passes.
        Idempotent = Remembered is not null
            || recheck?.Reproduced(baseline.Passed) == true;
        Leak = Idempotent ? null : baseline.Leak;

        // One cold mutant costs one full suite run in a fresh process (ColdBudget.EstimatedRunMs —
        // measured WALL, not the sum of per-test times, which over-states a parallel suite); the pool
        // runs `workers` of them at once.
        capacity = RerouteBudgetMs == 0 ? 0
            : coldRunMs <= 0 ? int.MaxValue
                : (int)Math.Clamp((long)RerouteBudgetMs * Math.Max(1, workers) / coldRunMs, 1, int.MaxValue);

        if (Remembered is not null)
        {
            allFirstTouch.UnionWith((remembered ?? new HashSet<int>()).Where(pass1.ContainsKey));
        }
        else
        {
            if (!Ran || Unsupported || !Idempotent || baseline.RecheckFile is not { } f || !File.Exists(f))
            {
                return;
            }

            diffRead = true;
            var pass2 = new HashSet<int>();
            foreach (var l in File.ReadLines(f))
            {
                var tab = l.IndexOf('\t');
                if (int.TryParse(tab < 0 ? l : l[..tab], out var mid))
                {
                    pass2.Add(mid);
                }
            }
            // A pass over some of the tests says nothing of the mutants only the others reach.
            allFirstTouch.UnionWith(pass1.Keys.Where(mid => !pass2.Contains(mid)
                && scope?.Mutants.Contains(mid) != false));
        }

        // Only what this run covered: a mark on a mutant nothing reaches now has nothing to reroute.
        fromHistory.UnionWith(
            (marked ?? new HashSet<int>()).Where(id => pass1.ContainsKey(id) && !allFirstTouch.Contains(id)));
        allFirstTouch.UnionWith(fromHistory);

        // Only mutants still queued for a warm lane are actionable. A first-touch mutant the
        // .cctor or *-coverage rule already sent cold needs nothing from us, and counting it
        // here would make Found exceed what Apply can possibly reroute — which reads as
        // "over budget" and tells the user to scope their run for no reason.
        var stillWarm = warm.Select(m => m.Id).ToHashSet();
        firstTouchIds.UnionWith(allFirstTouch.Where(stillWarm.Contains));
    }

    /// <summary>What this run's second pass tells the history, or null when it has nothing to say: the pass didn't
    /// run, the host can't run it, or the answer came from the history in the first place. A clean pass whose diff
    /// couldn't be read is no answer, since it can't say which mutants are first-touch only.</summary>
    public RecheckAnswer? Answer => Remembered is not null || Unsupported || !Ran
        ? null
        : !Idempotent
            ? RecheckAnswer.Failed
            : diffRead
                ? RecheckAnswer.Clean
                : RecheckAnswer.NoAnswer;

    /// <summary>
    /// Report the idempotence half of <c>--recheck</c>. Deliberately static and called straight after
    /// the baseline rather than from <see cref="Apply"/>: the verdict needs nothing but the two pass
    /// counts, it belongs next to the baseline line it qualifies, and <c>--baseline-only</c> returns
    /// before any scan exists — which would otherwise pay for the second suite run and then throw the
    /// answer away. <c>--baseline-only --recheck</c> is the cheapest useful trust check there is
    /// ("is this suite even fit for warm mutation testing?"), so it has to work.
    /// </summary>
    public static void ReportIdempotence(RunUi ui, BaselineOutcomeView baseline)
    {
        if (baseline.Recheck is not { } r || r.Unsupported || r.Reproduced(baseline.Passed))
        {
            return;
        }

        var again = baseline.Scope is { } part
            ? $"a second unmutated run of the {part.Tests.Count:N0} test(s) that reach this run's mutants"
            : "a second unmutated run";

        if (baseline.Leak is { } leak)
        {
            // Confined to a class or two: say which, and what it puts at risk, rather than disown the run.
            ui.Note($"  ! --recheck: the suite is not idempotent in-process — {again} scored {r.Passed} passed, "
                + $"{r.Failed} failed, all in {leak.Named()}");
            ui.Note($"    The {leak.Mutants:N0} of {leak.Covered:N0} covered mutants those tests cover are the most at risk: a warm lane "
                + "can fail the tests on its own, so their verdicts may not reproduce. No other test failed the second run.");
            ui.Note($"    Fix the state those tests share, or leave them out: --exclude-test-class {leak.Exclude}");
        }
        else
        {
            ui.Note(
                $"  ! --recheck: the suite is NOT idempotent in-process — {again} scored {r.Passed} passed, {r.Failed} failed");
            ui.Note(
                "    State accumulates across runs, so every warm lane is drifting on its own and NO verdict in this");
            ui.Note("    run is reproducible. Fix the shared state (or scope the run) before trusting the score.");
        }
        // Name them. "4 failed" tells the user they have a problem; the assertion text tells them
        // WHERE — and for this failure mode it is usually self-evident from the diff ("expected 1,
        // actual 2" is a counter that was never reset).
        foreach (var f in ReadFailures(baseline.RecheckFile).Take(5))
        {
            ui.Note("      " + f);
        }
    }

    /// <summary>The second pass's failures, each naming its test; none when it passed or didn't run.</summary>
    internal static IEnumerable<string> ReadFailures(string? recheckFile)
    {
        if (recheckFile is null || !File.Exists(recheckFile + ".fail"))
        {
            return Array.Empty<string>();
        }

        try
        {
            return File.ReadLines(recheckFile + ".fail").ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private bool planned;

    /// <summary>Move the affordable share of the first-touch mutants from the warm queue to the cold
    /// one-shot phase without printing anything. Idempotent once run.</summary>
    public List<Mutant> Plan()
    {
        if (planned || !Ran || Unsupported || !Idempotent || Found == 0)
        {
            planned = true;
            return [];
        }

        planned = true;
        // Deterministic order so two runs of the same catalog reroute the same mutants — an
        // arbitrary subset would make the score depend on which half got the cold treatment.
        var candidates = warm.Where(m => firstTouchIds.Contains(m.Id)).OrderBy(m => m.Id).ToList();
        var take = candidates.Take(capacity).ToList();
        var move = take.ToHashSet();
        warm.RemoveAll(move.Contains);
        cold.AddRange(take);
        rerouted.UnionWith(take.Select(m => m.Id));
        return take;
    }

    /// <summary>Report what the scan found and rerouted, once <see cref="Plan"/> has run.</summary>
    public void Report(RunUi ui)
    {
        if (!Ran)
        {
            return;
        }

        if (Unsupported)
        {
            ui.Note(
                "  --recheck: this host does not implement a second unmutated pass — no first-touch scan (try --host mtp)");
            return;
        }

        if (!Idempotent)
        {
            return; // already reported by ReportIdempotence, right after the baseline
        }

        if (Remembered is { } h)
        {
            ui.Note($"  recheck   : not run — this exact build of the tests ran twice clean in each of its last {h.CleanStreak} "
                + $"second passes, with {Found} first-touch-only mutant(s); that answer is taken from the run history. "
                + $"The pass runs again within {RecheckMemory.RunEvery} runs · --recheck runs it now");
            if (Found == 0)
            {
                return;
            }
        }
        else if (Found == 0)
        {
            ui.Note(
                $"  --recheck: {(scope is null ? "unmutated suite" : $"the {scope.Tests.Count:N0} test(s) that reach this run's mutants")} ran twice clean, no first-touch-only mutants. State a mutant leaves behind isn't covered; --audit-percent N samples that");
            return;
        }

        ui.Note($"  --recheck: {Found} mutant(s) only execute on first touch (static cache / Lazy / one-time init)"
              + $" → {Rerouted} rerouted to cold full-suite runs");
        if (FromHistory > 0)
        {
            ui.Note($"    {FromHistory} of them are not in this run's answer, but an earlier run's pass found them first-touch only "
                  + "under the same code and tests: which test fills a cache first can change between runs, so they stay "
                  + "first-touch until their member or the tests change");
        }
        if (Rerouted < Found)
        {
            ui.Note($"    {Found - Rerouted} left in warm lanes — rerouting them all would cost far more wall than the"
                  + " budget allows on this suite. Their verdicts are NOT reproducible, and the reports mark each one \"first touch\";"
                  + " scope the run (--filter/--files) to isolate them.");
        }
    }

    /// <summary>Move the affordable share of the first-touch mutants from the warm queue to the cold
    /// one-shot phase, and report what happened either way.</summary>
    public void Apply(RunUi ui)
    {
        Plan();
        Report(ui);
    }
}

/// <summary>The slice of the baseline outcome the scan needs, so <see cref="FirstTouchScan"/> does
/// not have to live inside <c>Orchestrator</c> just to see its private record.
/// <see cref="Remembered"/> is the run history's answer when the second pass wasn't run; <see cref="Leak"/> is
/// the second pass's failures when they stay in a class or two; <see cref="Scope"/> is what the pass answers for when it
/// ran only some of the tests.</summary>
internal sealed record BaselineOutcomeView(int Passed, RecheckResult? Recheck, string? RecheckFile,
    RecheckRecord? Remembered = null, RecheckLeak? Leak = null, SecondPassScope? Scope = null);

/// <summary>Whether the second unmutated pass runs. <see cref="Auto"/> is the default: on, unless the
/// coverage pass alone was slow enough that running the suite again would be a cost nobody asked for.</summary>
internal enum RecheckMode
{
    Off,
    Auto,
    On
}

internal static class RecheckPolicy
{
    /// <summary>The coverage-pass wall above which the DEFAULT second pass stands down. The second
    /// pass records coverage like the first, on the same single worker, so it costs about as much
    /// again, serially. Under a minute that is noise next to the sweep; a suite whose instrumented
    /// pass runs for many minutes would double its baseline for a check the user never asked for.</summary>
    public static readonly TimeSpan AutoCeiling = TimeSpan.FromSeconds(60);

    /// <summary>An explicit flag beats the config, which beats the default (Auto).</summary>
    public static RecheckMode Mode(bool recheckFlag, bool noRecheckFlag, bool? config) =>
        recheckFlag ? RecheckMode.On
            : noRecheckFlag ? RecheckMode.Off
                : config switch
                {
                    true => RecheckMode.On,
                    false => RecheckMode.Off,
                    null => RecheckMode.Auto
                };

    public static bool Runs(RecheckMode mode, TimeSpan coverageWall) =>
        mode == RecheckMode.On || (mode == RecheckMode.Auto && coverageWall <= AutoCeiling);
}
