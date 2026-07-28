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
/// composition differs, and diff the verdicts. A disagreement is direct proof that the verdict is an
/// artifact of scheduling — there is no benign explanation, so the audit cannot produce a false
/// alarm. Agreement is weaker evidence: the second pass shares the warm model, so it can miss
/// contamination both passes happen to reproduce identically.
/// </para>
/// </summary>
internal sealed record IsolationAudit(int Sampled, IReadOnlyList<IsolationAudit.Divergence> Divergences)
{
    internal sealed record Divergence(Mutant Mutant, MutantStatus First, MutantStatus Second);

    public bool Clean => Divergences.Count == 0;

    /// <summary>
    /// A deterministic spread of <paramref name="percent"/>% of the warm mutants: ordered by id and
    /// strided, so the sample covers every file and type rather than clustering in whichever one
    /// happened to sort first — and so two runs of the same catalog audit the same mutants.
    /// </summary>
    public static List<Mutant> Sample(IReadOnlyList<Mutant> warmCovered, int percent)
    {
        if (percent >= 100)
        {
            return warmCovered.ToList();
        }

        var ordered = warmCovered.OrderBy(m => m.Id).ToList();
        // Ceil so a small percent of a small catalog still audits something rather than silently
        // auditing nothing — a stride wider than the catalog would sample only the first mutant.
        int stride = Math.Max(1, (int)Math.Ceiling(100.0 / percent));
        var sample = new List<Mutant>(ordered.Count / stride + 1);
        for (int i = 0; i < ordered.Count; i += stride)
        {
            sample.Add(ordered[i]);
        }

        return sample;
    }

    /// <summary>
    /// Compare the second pass's verdicts against the first's. <paramref name="first"/> is the
    /// authoritative map captured before the audit ran; the audit never changes a reported verdict,
    /// it only reports that a verdict is untrustworthy.
    /// </summary>
    public static IsolationAudit Compare(IReadOnlyList<Mutant> sample, IReadOnlyDictionary<int, MutantStatus> first)
    {
        var diverged = new List<Divergence>();
        foreach (var m in sample)
        {
            if (!first.TryGetValue(m.Id, out var before))
            {
                continue;
            }

            // Pending means the audit pass was aborted (Ctrl-C) before deciding this mutant —
            // absence of a verdict is not a disagreement.
            if (m.Status != MutantStatus.Pending && m.Status != before)
            {
                diverged.Add(new Divergence(m, before, m.Status));
            }
        }

        return new IsolationAudit(sample.Count, diverged);
    }
}
