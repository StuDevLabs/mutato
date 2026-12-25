using System.Collections.Concurrent;
using Mutato.Cli.Model;

namespace Mutato.Cli.Verdicts;

/// <summary>One mutant's scored outcome: the status, the wall time the deciding run took, and —
/// when the verdict was inferred from a budget rather than observed from a test — the reason.
/// <see cref="KilledBy"/> is the test whose failure scored a kill and <see cref="Reason"/> says, in
/// a line, which path decided the verdict and on what evidence — the report's provenance,
/// never an input to the score. <see cref="Overrun"/>, on a hang, is how many whole times its tests' unmutated
/// time the deciding run ran (0 when unknown), so the run history can tell one far past that time from one a busy
/// machine could have caused.
/// The default value reads as an unscored <see cref="MutantStatus.Pending"/>, which is exactly
/// what an unrecorded mutant is.</summary>
internal readonly record struct Verdict(MutantStatus Status, long Millis, string? InferredReason,
    string? KilledBy = null, string? Reason = null, int Overrun = 0, bool DeadlineEnded = false,
    bool Unconfirmed = false, bool Unstable = false)
{
    // Unstable: an Unconfirmed kill by a test that also fails that way with no mutant active, which no other test made.

    // Unconfirmed: a kill held for a reading alone (AloneRescore) that the alone pass stopped before reading. A busy
    // machine or a neighbour's mutant could have made it, so it counts in no score and the run history doesn't keep it.

    // DeadlineEnded: a warm kill whose failure came from a deadline guard stopping a wait (a guard kill, or a failure
    // naming MutationTimeoutException), not from an assertion. Read only by the reports that say how far a verdict can
    // be trusted: unlike InferredReason it moves nothing in the run history or the isolation audit.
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
internal sealed class VerdictLedger
{
    // Keyed by mutant id. Each mutant is decided by exactly one phase (uncovered -> coverage mark,
    // warm -> its lane, cold/rerouted -> its one-shot subprocess), so writers never contend on a
    // key — the concurrent map is for cross-lane visibility, and last-write-wins is the
    // (unexercised) tie rule. The audit's second pass records into its OWN ledger, never this one.
    private readonly ConcurrentDictionary<int, Verdict> verdicts = new();

    public void Record(int mutantId, MutantStatus status, long millis = 0, string? inferredReason = null,
        string? killedBy = null, string? reason = null, int overrun = 0, bool deadlineEnded = false) =>
        verdicts[mutantId] = new Verdict(status, millis, inferredReason, killedBy, reason, overrun, deadlineEnded);

    public void Record(int mutantId, Verdict verdict) => verdicts[mutantId] = verdict;

    /// <summary>The verdict so far; an unrecorded mutant is Pending.</summary>
    public Verdict this[int mutantId] => verdicts.GetValueOrDefault(mutantId);

    public MutantStatus StatusOf(int mutantId) => this[mutantId].Status;

    /// <summary>The answer, frozen: the catalog aggregated against the verdicts recorded so far.
    /// Everything that renders or serialises consumes a snapshot, never the live ledger.</summary>
    public RunOutcome Snapshot(IReadOnlyList<Mutant> catalog, IReadOnlySet<int>? firstTouchLeftWarm = null) =>
        RunOutcome.From(catalog, verdicts.ToDictionary(kv => kv.Key, kv => kv.Value), firstTouchLeftWarm);
}

/// <summary>
/// One run's scored result — the record every report sink (stdout summary, HTML, Stryker JSON,
/// timing TSV) consumes, so they cannot disagree. Data-table mutants (<c>--data-detail</c>) are
/// run but scored as "data coverage", not adequacy: excluded from <see cref="Scored"/>, the
/// score and the survivors, and counted in <see cref="DataKilled"/>/<see cref="DataDenom"/>.
/// </summary>
internal sealed record RunOutcome(
    IReadOnlyList<Mutant> Catalog,
    IReadOnlyDictionary<int, Verdict> Verdicts,
    int Scored, int Killed, int Survived, int NoCoverage, int Pending,
    double Score, int DataKilled, int DataDenom)
{
    public static RunOutcome Empty
    {
        get;
    } = From([], new Dictionary<int, Verdict>());

    /// <param name="firstTouchLeftWarm">The mutants a sweep left in a warm lane though they only run on first touch
    /// (<see cref="FirstTouchLeftWarm"/>): a survivor among them is counted in <see cref="Unverified"/>, not in
    /// <see cref="Survived"/> or the score.</param>
    public static RunOutcome From(
        IReadOnlyList<Mutant> catalog,
        IReadOnlyDictionary<int, Verdict> verdicts,
        IReadOnlySet<int>? firstTouchLeftWarm = null)
    {
        // A copy: the outcome is a frozen answer, and its counts must keep agreeing with the set it reports.
        firstTouchLeftWarm = firstTouchLeftWarm?.ToHashSet() ?? new HashSet<int>();
        int scored = 0, killed = 0, survived = 0, unverified = 0, nocov = 0, pending = 0, dataKilled = 0, dataDenom = 0, unconfirmed = 0;
        foreach (var m in catalog)
        {
            var v = verdicts.GetValueOrDefault(m.Id);
            var s = v.Status;
            if (m.IsData)
            {
                if (v.Unconfirmed)
                {
                    continue;
                }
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
                case MutantStatus.Killed when v.Unconfirmed:
                    unconfirmed++;
                    break;
                case MutantStatus.Killed:
                    killed++;
                    break;
                case MutantStatus.Survived when firstTouchLeftWarm.Contains(m.Id):
                    unverified++;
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

        // Zero denominator (no mutants scored at all) is a 0% score, not a NaN.
        // NoCoverage counts in the denominator (as in Stryker / mutation-testing-elements).
        int denom = killed + survived + nocov;
        return new RunOutcome(catalog, verdicts, scored, killed, survived, nocov, pending,
            denom == 0 ? 0 : 100.0 * killed / denom, dataKilled, dataDenom)
        {
            FirstTouchLeftWarm = firstTouchLeftWarm,
            Unverified = unverified,
            Unconfirmed = unconfirmed,
        };
    }

    /// <summary>The mutants a disable comment took out (ADR 0004): never run, so in no count or score, and kept apart
    /// from <see cref="Catalog"/> for the reports that list them as Ignored.</summary>
    public IReadOnlyList<Mutant> Disabled
    {
        get; init;
    } = [];

    /// <summary>The <c>statusReason</c> lead for a mutant in <see cref="FirstTouchLeftWarm"/>.</summary>
    public const string FirstTouchLeftWarmReason =
        "first touch only, left in a warm lane past the reroute budget: this verdict depends on what ran before it in "
        + "the same worker, so it may not reproduce";

    /// <summary>Mutants that only execute on first touch but were left in a warm lane, past the reroute budget:
    /// a later one finds the cache already filled and goes inert, the first one can freeze a mutated cache that kills
    /// whatever follows. Every report marks them so a reader knows which to distrust. A kill among them stands in the
    /// score; a survivor doesn't (<see cref="Unverified"/>). Set only through <see cref="From"/>, so the counts always
    /// agree with it.</summary>
    public IReadOnlySet<int> FirstTouchLeftWarm
    {
        get; private init;
    } = new HashSet<int>();

    /// <summary>Survivors in <see cref="FirstTouchLeftWarm"/>: left out of <see cref="Survived"/>, the score and
    /// <see cref="Survivors"/>, and shown apart, much as NoCoverage is. Most are not real survivors: an earlier mutant
    /// in the same worker had filled the cache it would have changed.</summary>
    public int Unverified
    {
        get; private init;
    }

    /// <summary>Kills held for a reading alone that the alone pass stopped before reading (<see cref="AloneRescore"/>):
    /// left out of <see cref="Killed"/> and the score, and shown apart. Some are a busy machine's doing, and nothing
    /// says which.</summary>
    public int Unconfirmed
    {
        get; private init;
    }

    /// <summary>The covered mutants the score leaves out: <see cref="Unverified"/> and <see cref="Unconfirmed"/>.
    /// </summary>
    public int LeftOut => Unverified + Unconfirmed;

    /// <summary>The <c>statusReason</c> lead for a kill in <see cref="Unconfirmed"/>.</summary>
    public const string UnconfirmedReason =
        "killed beside other lanes, where a busy machine or a neighbour's mutant can end a run, and not read again: the "
        + "alone pass stopped first, after confirming other kills in a row";

    private const string UnstableReason =
        "killed only by a failure its test, or another of the same class, also gave with no mutant active";

    /// <summary>Why <paramref name="v"/>, an unconfirmed kill, isn't confirmed.</summary>
    public static string WhyUnconfirmed(Verdict v) => v.Unstable ? UnstableReason : UnconfirmedReason;

    /// <summary>The files holding the most NoCoverage mutants, most first: where a test would reach the most
    /// untested mutants. Keyed by source path, or by declaring type for a mutant without one.</summary>
    public IReadOnlyList<(string File, int Count)> UntestedByFile() =>
        [.. Catalog
                .Where(m => !m.IsData && StatusOf(m) == MutantStatus.NoCoverage)
                .GroupBy(m => m.Source?.File ?? m.DeclaringType)
                .Select(g => (g.Key, g.Count()))
                .OrderByDescending(x => x.Item2)
                .ThenBy(x => x.Key, StringComparer.Ordinal)];

    public Verdict Of(Mutant m) => Verdicts.GetValueOrDefault(m.Id);
    public MutantStatus StatusOf(Mutant m) => Of(m).Status;

    /// <summary>The test gaps: scored mutants that ran under their covering tests and lived, less the
    /// <see cref="UnverifiedSurvivors"/>.</summary>
    public IEnumerable<Mutant> Survivors =>
        Catalog.Where(m => !m.IsData && StatusOf(m) == MutantStatus.Survived && !FirstTouchLeftWarm.Contains(m.Id));

    /// <summary>Whether <paramref name="m"/> is counted in <see cref="Unverified"/>.</summary>
    public bool IsUnverified(Mutant m) =>
        !m.IsData && StatusOf(m) == MutantStatus.Survived && FirstTouchLeftWarm.Contains(m.Id);

    /// <summary>Whether <paramref name="m"/> is counted in <see cref="Unconfirmed"/>.</summary>
    public bool IsUnconfirmed(Mutant m) => !m.IsData && Of(m).Unconfirmed;

    /// <summary>The survivors counted in <see cref="Unverified"/>: first touch only, left warm past the reroute
    /// budget.</summary>
    public IEnumerable<Mutant> UnverifiedSurvivors => Catalog.Where(IsUnverified);

    /// <summary>The kills counted in <see cref="Unconfirmed"/>.</summary>
    public IEnumerable<Mutant> UnconfirmedKills => Catalog.Where(IsUnconfirmed);

    /// <summary>How many of <see cref="Unconfirmed"/> rest on a test that also fails with no mutant active.</summary>
    public int UnconfirmedByUnstable => UnconfirmedKills.Count(m => Of(m).Unstable);

    /// <summary>What stands in for the score when unverified survivors and unconfirmed kills are all that is left to
    /// score: a 0% there would read as measured.</summary>
    public static string NoVerifiedScore(int unverified, int unconfirmed) => (unverified, unconfirmed) switch
    {
        (var n, 0) => $"no verified score: all {n:N0} survivor{(n == 1 ? " is" : "s are")} unverified",
        (0, var n) => $"no verified score: all {n:N0} kill{(n == 1 ? " is" : "s are")} unconfirmed",
        _ => $"no verified score: {unverified:N0} unverified survivor{(unverified == 1 ? "" : "s")} and "
            + $"{unconfirmed:N0} unconfirmed kill{(unconfirmed == 1 ? "" : "s")} are all there is",
    };

    /// <summary>The one line that names <see cref="Unverified"/> wherever the survivors are counted.</summary>
    public static string UnverifiedNote(int n) =>
        $"{n:N0} survivor{(n == 1 ? "" : "s")} not verified: first touch, over the reroute budget";

    /// <summary>The one line that names <see cref="Unconfirmed"/> wherever the kills are counted.</summary>
    /// <param name="unstable">How many of them rest on a test that also fails with no mutant active.</param>
    public static string UnconfirmedNote(int n, int unstable = 0)
    {
        var alone = $"by the alone pass (stopped after {AloneRescore.StreakToStop} confirmed)";
        var test = "because only a test that also fails with no mutant active made them";
        return UnconfirmedCount(n) + " " + (unstable == 0 ? alone
            : unstable >= n ? test
                : $"({n - unstable:N0} {alone}, {unstable:N0} {test})");
    }

    /// <summary>The same count for a reader of the results, whose rows each say why.</summary>
    public static string UnconfirmedCount(int n) => $"{n:N0} kill{(n == 1 ? "" : "s")} left unconfirmed";
}
