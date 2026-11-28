using System.Collections.Concurrent;

namespace Mutato;

/// <summary>One mutant's scored outcome: the status, the wall time the deciding run took, and —
/// when the verdict was inferred from a budget rather than observed from a test — the reason.
/// <see cref="KilledBy"/> is the test whose failure scored a kill and <see cref="Reason"/> says, in
/// a line, which path decided the verdict and on what evidence (#467) — the report's provenance,
/// never an input to the score. <see cref="Overrun"/>, on a hang, is how many whole times its tests' unmutated
/// time the deciding run ran (0 when unknown), so the run history can tell one far past that time from one a busy
/// machine could have caused (#612).
/// The default value reads as an unscored <see cref="MutantStatus.Pending"/>, which is exactly
/// what an unrecorded mutant is.</summary>
public readonly record struct Verdict(MutantStatus Status, long Millis, string? InferredReason,
    string? KilledBy = null, string? Reason = null, int Overrun = 0, bool DeadlineEnded = false)
{
    // DeadlineEnded: a warm kill whose failure came from a deadline guard stopping a wait (a guard kill, or a failure
    // naming MutationTimeoutException), not from an assertion. Read only by the reports that say how far a verdict can
    // be trusted (#641): unlike InferredReason it moves nothing in the run history or the isolation audit.
    /// <summary>Scored on the conservative "an untrusted run is not a survivor" principle (a hang
    /// past its budget, a cooperative timeout, an under-ran covering set) rather than on a watched
    /// test result. Timing-dependent by construction — the isolation audit must not read a flip in
    /// one of these as evidence of leaked state.</summary>
    public bool Inferred => InferredReason is not null;
}

/// <summary>
/// The run's verdict state, owned in one place: every status transition goes through
/// <see cref="Record"/> — the phases write, everything else reads. Before this existed the mutant
/// catalog was the accumulator (five writers setting <c>Mutant.Status</c> across N warm lanes and
/// M cold subprocesses), the isolation audit had to snapshot-and-rollback the shared objects to
/// run its second pass, and the report re-derived every number by rescanning the catalog.
/// </summary>
public sealed class VerdictLedger
{
    // Keyed by mutant id. Each mutant is decided by exactly one phase (uncovered -> coverage mark,
    // warm -> its lane, cold/rerouted -> its one-shot subprocess), so writers never contend on a
    // key — the concurrent map is for cross-lane visibility, and last-write-wins is the
    // (unexercised) tie rule. The audit's second pass records into its OWN ledger, never this one.
    private readonly ConcurrentDictionary<int, Verdict> verdicts = new();

    public void Record(int mutantId, MutantStatus status, long millis = 0, string? inferredReason = null,
        string? killedBy = null, string? reason = null, int overrun = 0, bool deadlineEnded = false) =>
        verdicts[mutantId] = new Verdict(status, millis, inferredReason, killedBy, reason, overrun, deadlineEnded);

    /// <summary>The verdict so far; an unrecorded mutant is Pending.</summary>
    public Verdict this[int mutantId] => verdicts.GetValueOrDefault(mutantId);

    public MutantStatus StatusOf(int mutantId) => this[mutantId].Status;

    /// <summary>The answer, frozen: the catalog aggregated against the verdicts recorded so far.
    /// Everything that renders or serialises consumes a snapshot, never the live ledger.</summary>
    public RunOutcome Snapshot(IReadOnlyList<Mutant> catalog) =>
        RunOutcome.From(catalog, verdicts.ToDictionary(kv => kv.Key, kv => kv.Value));
}

/// <summary>
/// One run's scored result — the record every report sink (stdout summary, HTML, Stryker JSON,
/// timing TSV) consumes, so they cannot disagree. Data-table mutants (<c>--data-detail</c>) are
/// run but scored as "data coverage", not adequacy: excluded from <see cref="Scored"/>, the
/// score and the survivors, and counted in <see cref="DataKilled"/>/<see cref="DataDenom"/>.
/// </summary>
public sealed record RunOutcome(
    IReadOnlyList<Mutant> Catalog,
    IReadOnlyDictionary<int, Verdict> Verdicts,
    int Scored, int Killed, int Survived, int NoCoverage, int Pending,
    double Score, int DataKilled, int DataDenom)
{
    public static RunOutcome Empty
    {
        get;
    } = From([], new Dictionary<int, Verdict>());

    public static RunOutcome From(IReadOnlyList<Mutant> catalog, IReadOnlyDictionary<int, Verdict> verdicts)
    {
        int scored = 0, killed = 0, survived = 0, nocov = 0, pending = 0, dataKilled = 0, dataDenom = 0;
        foreach (var m in catalog)
        {
            var s = verdicts.GetValueOrDefault(m.Id).Status;
            if (m.IsData)
            {
                if (s is MutantStatus.Killed)
                {
                    dataKilled++;
                }
                if (s is MutantStatus.Killed or MutantStatus.Survived)
                {
                    dataDenom++;
                }
                continue;
            }

            scored++;
            switch (s)
            {
                case MutantStatus.Killed:
                    killed++;
                    break;
                case MutantStatus.Survived:
                    survived++;
                    break;
                case MutantStatus.NoCoverage:
                    nocov++;
                    break;
                case MutantStatus.Pending:
                    pending++;
                    break;
            }
        }

        // Zero denominator (nothing covered, or nothing scored at all) is a 0% score, not a NaN.
        int denom = killed + survived;
        return new RunOutcome(catalog, verdicts, scored, killed, survived, nocov, pending,
            denom == 0 ? 0 : 100.0 * killed / denom, dataKilled, dataDenom);
    }

    /// <summary>The <c>statusReason</c> lead for a mutant in <see cref="FirstTouchLeftWarm"/>.</summary>
    public const string FirstTouchLeftWarmReason =
        "first touch only, left in a warm lane past the reroute budget: this verdict depends on what ran before it in "
        + "the same worker, so it may not reproduce";

    /// <summary>Mutants that only execute on first touch but were left in a warm lane, past the reroute budget (#567):
    /// a later one finds the cache already filled and goes inert, the first one can freeze a mutated cache that kills
    /// whatever follows. Their verdicts stand in the score; every report marks them so a reader knows which to
    /// distrust.</summary>
    public IReadOnlySet<int> FirstTouchLeftWarm
    {
        get; init;
    } = new HashSet<int>();

    /// <summary>The score with NoCoverage counted as survived, the one Stryker headlines (#575). 0 when nothing
    /// was scored.</summary>
    public double ScoreAll => Killed + Survived + NoCoverage == 0
        ? 0
        : 100.0 * Killed / (Killed + Survived + NoCoverage);

    /// <summary>The files holding the most NoCoverage mutants, most first: where a test would reach the most
    /// untested mutants (#575). Keyed by source path, or by declaring type for a mutant without one.</summary>
    public IReadOnlyList<(string File, int Count)> UntestedByFile() =>
        [.. Catalog
                .Where(m => !m.IsData && StatusOf(m) == MutantStatus.NoCoverage)
                .GroupBy(m => m.Source?.File ?? m.DeclaringType)
                .Select(g => (g.Key, g.Count()))
                .OrderByDescending(x => x.Item2)
                .ThenBy(x => x.Key, StringComparer.Ordinal)];

    public Verdict Of(Mutant m) => Verdicts.GetValueOrDefault(m.Id);
    public MutantStatus StatusOf(Mutant m) => Of(m).Status;

    /// <summary>The test gaps: scored mutants that ran under their covering tests and lived.</summary>
    public IEnumerable<Mutant> Survivors =>
        Catalog.Where(m => !m.IsData && StatusOf(m) == MutantStatus.Survived);
}
