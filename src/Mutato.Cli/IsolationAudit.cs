using Mutato;

namespace Mutato.Cli;

/// <summary>
/// The isolation audit (#170): proof that a run's verdicts do — or don't — depend on the order
/// mutants happened to be dequeued in.
/// <para>
/// A warm lane is one process and one worker-lifetime ALC draining many mutants with no state
/// reset between them, so any state the code under test (or a dependency) caches at first touch
/// is frozen by whichever mutant reaches that code FIRST in that lane. Every later mutant in the
/// lane then runs against the first one's leftovers, which fabricates verdicts in both directions:
/// an equivalent mutant inheriting a broken cache is reported Killed, and a killable mutant whose
/// mutation sits in already-cached code is reported Survived. See
/// <c>docs/REALWORLD-CSLA-ISOLATION.md</c> for the CSLA reproduction.
/// </para>
/// <para>
/// mutato cannot detect the hazard by inspection — the state usually lives in a dependency, out of
/// reach of both source analysis and coverage (which is why the <c>.cctor</c> and <c>*</c>-coverage
/// cold reroutes miss it, and why Stryker's equivalent classifier gate misses it too). So the audit
/// measures the <em>symptom</em> instead: re-decide a sample of mutants in a second pass whose lane
/// composition differs, and diff the verdicts. Agreement is weak evidence — the second pass shares
/// the warm model, so it can miss contamination both passes reproduce identically — but a
/// disagreement on an <em>observed</em> verdict proves the verdict is not reproducible.
/// </para>
/// <para>
/// Note the limit of that claim, which the Polly.Core sweep forced: a divergence proves
/// non-reproducibility, NOT its cause. Three causes have shown up in the wild — leaked state (the
/// CSLA case), genuinely concurrent code whose outcome races (Polly's <c>ObjectPool.Return</c>, whose
/// pooled <c>Interlocked.CompareExchange</c> its own maintainers annotated "no means to test this"),
/// and a randomized test input (a mutated <c>Debug.Assert</c> reached only for some jitter values).
/// Only the first is mutato's to fix. So the audit reports the fact and lists the candidates rather
/// than asserting a mechanism it cannot see.
/// </para>
/// <para>
/// "Observed" is the load-bearing qualifier, and the Polly.Core sweep is why. Some verdicts are
/// <em>inferred</em> rather than observed: a mutant that hangs past its budget, trips the
/// cooperative timeout, or whose covering tests under-ran is scored Killed on the conservative
/// principle that an untrusted run is not a survivor. Those verdicts are timing-dependent by
/// construction — a mutant sitting near its budget boundary flips between any two runs — so
/// counting them as contamination reports a leak that isn't there. Polly.Core produced exactly one
/// such flip (a hedging mutant that hard-killed in one pass and survived in the other) and nothing
/// else, so the audit splits the two: <see cref="Divergences"/> is evidence, <see cref="Flaky"/> is
/// a timing note.
/// </para>
/// </summary>
internal sealed record IsolationAudit(
    int Sampled,
    IReadOnlyList<IsolationAudit.Divergence> Divergences,
    IReadOnlyList<IsolationAudit.Divergence> Flaky)
{
    internal sealed record Divergence(Mutant Mutant, MutantStatus First, MutantStatus Second, string? InferredReason);

    public bool Clean => Divergences.Count == 0;

    /// <summary>
    /// A deterministic, evenly-spread <paramref name="percent"/>% of the warm mutants: ordered by id,
    /// so the sample covers every file and type rather than clustering in whichever one happened to
    /// sort first — and so two runs of the same catalog audit the same mutants.
    /// </summary>
    public static List<Mutant> Sample(IReadOnlyList<Mutant> warmCovered, int percent)
    {
        if (percent >= 100)
        {
            return warmCovered.ToList();
        }

        var ordered = warmCovered.OrderBy(m => m.Id).ToList();
        // Pick by target COUNT, not by integer stride. A stride of ceil(100/percent) quantises the
        // request to 1/n of the catalog, so --audit 51..99 all silently sampled exactly 50% — the user
        // paid for what they asked and got half the coverage. Round up so a small percent of a small
        // catalog still audits something rather than nothing.
        int want = Math.Min(ordered.Count, Math.Max(1, (int)Math.Ceiling(ordered.Count * percent / 100.0)));
        var sample = new List<Mutant>(want);
        for (int i = 0; i < want; i++)
        {
            // Even spread across the id range rather than a prefix, so the sample still covers every
            // file and type instead of clustering in whichever one sorts first.
            sample.Add(ordered[(int)((long)i * ordered.Count / want)]);
        }

        return sample;
    }

    /// <summary>
    /// Compare the second pass's verdicts against the first's. <paramref name="first"/> is the
    /// authoritative map captured before the audit ran; the audit never changes a reported verdict,
    /// it only reports that a verdict is untrustworthy.
    /// <para>
    /// <paramref name="inferredFirst"/> / <paramref name="inferredSecond"/> are each pass's set of
    /// verdicts it INFERRED rather than observed (hard-kill, cooperative timeout, under-run covering
    /// set). Either side inferring disqualifies the flip as isolation evidence — those verdicts are
    /// timing-dependent by construction. This is the Polly.Core correction; without it a mutant
    /// parked on its budget boundary is reported as leaked state.
    /// </para>
    /// </summary>
    public static IsolationAudit Compare(IReadOnlyList<Mutant> sample, IReadOnlyDictionary<int, MutantStatus> first,
        IReadOnlyDictionary<int, string> inferredFirst, IReadOnlyDictionary<int, string> inferredSecond)
    {
        var diverged = new List<Divergence>();
        var flaky = new List<Divergence>();
        foreach (var m in sample)
        {
            if (!first.TryGetValue(m.Id, out var before))
            {
                continue;
            }

            // Pending means the audit pass was aborted (Ctrl-C) before deciding this mutant —
            // absence of a verdict is not a disagreement.
            if (m.Status == MutantStatus.Pending || m.Status == before)
            {
                continue;
            }

            // Either pass inferring its verdict is enough to disqualify the flip as evidence:
            // the comparison is only sound when both sides actually watched a test pass or fail.
            var reason = inferredFirst.GetValueOrDefault(m.Id) ?? inferredSecond.GetValueOrDefault(m.Id);
            var d = new Divergence(m, before, m.Status, reason);
            (reason is null ? diverged : flaky).Add(d);
        }

        return new IsolationAudit(sample.Count, diverged, flaky);
    }
}
