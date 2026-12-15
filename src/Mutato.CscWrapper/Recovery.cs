using System.Text.Json;
using Mutato;

// ---------- recovery record — the catalog's missing denominator ----------
//
// The catalog is a flat array of SURVIVING mutants, so without this record everything the
// backstop throws away leaves no trace but a MUTATO_LOG line.
//
// The same `<catalog>.recovery` sidecar fsc-mutato writes, field for field, so the
// CLI's InstrumentationRecovery reads both front-ends unchanged. A sidecar rather than a
// catalog field for the reason the F# side gives: the catalog is a JSON array at the top
// level, and there is no additive change to one.

/// <summary>Arms thrown away at ONE gate, with the diagnostic that caused it.
/// <c>Reverted</c> marks the wholesale case — the file's every remaining arm went, the
/// culprit unidentified.</summary>
sealed record RecoveryLoss(
    string Reason,
    int Dropped,
    bool Reverted,
    string Diagnostic); // Reason: "backstop" | "csc" | "rewriter"

sealed record RecoveryFile(string File, int Collected, int Kept, RecoveryLoss[] Losses);

/// <summary><c>Outcome</c> is "ok" or "bail"; on a bail <c>Reason</c> carries the verdict
/// and every file's <c>Kept</c> is zero, because the wrapper forwarded the ORIGINAL argv
/// and nothing is instrumented. <c>Excluded</c> counts what the rewrite left out on purpose (<see cref="Exclusions"/>),
/// which no file's <c>Collected</c> holds, a mutant a disable comment took out among them. <c>Warnings</c> names each
/// disable comment that took nothing out or couldn't be read.</summary>
sealed record RecoveryRecord(
    string Outcome,
    string Reason,
    int Collected,
    int Kept,
    RecoveryFile[] Files,
    RecoveryExclusion[] Excluded,
    string[] Warnings);

/// <summary>
/// Collects the record as the rewrite runs: RewriteCore reports what each file offered,
/// the backstop what it took back. Kept is never tallied here — it is read off the final
/// catalog, so the record cannot drift from what actually shipped.
/// </summary>
sealed class RecoveryLedger
{
    private readonly Dictionary<string, int> collected = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<RecoveryLoss>> losses = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ExcludedSite> excluded = [];
    private readonly List<string> warnings = [];

    /// <summary>Set when the backstop stopped with errors still standing: the mutated
    /// sources were never confirmed clean, so a failed real compile is explained by THIS
    /// rather than by whatever csc happened to print first. Phrased as the F# verdicts are,
    /// so the CLI's ExplainBail glosses both front-ends alike.</summary>
    public string? BackstopVerdict
    {
        get; set;
    }

    public void Collect(string file, int arms)
    {
        if (arms > 0)
        {
            collected[file] = collected.GetValueOrDefault(file) + arms;
        }
    }

    public void Exclude(IEnumerable<ExcludedSite> sites) => excluded.AddRange(sites);

    public void Warn(IEnumerable<string> lines) => warnings.AddRange(lines);

    /// <summary>Records <paramref name="dropped"/> arms lost in <paramref name="file"/> at
    /// one gate. Repeated arm-at-a-time losses of the same reason MERGE — the backstop drops
    /// one arm per diagnostic and a 600-drop file would otherwise carry 600 rows — keeping
    /// the first diagnostic, which is the one that started the cascade. A revert is never
    /// merged: it is a distinct verdict about the whole file, and its diagnostic is the one
    /// nothing could attribute.</summary>
    public void AddLoss(string file, string reason, int dropped, bool reverted, string diagnostic)
    {
        if (dropped <= 0)
        {
            return;
        }

        if (!losses.TryGetValue(file, out var l))
        {
            losses[file] = l = [];
        }

        var i = reverted ? -1 : l.FindIndex(x => x.Reason == reason && !x.Reverted);
        if (i >= 0)
        {
            l[i] = l[i] with { Dropped = l[i].Dropped + dropped };
        }
        else
        {
            l.Add(new RecoveryLoss(reason, dropped, reverted, diagnostic));
        }
    }

    /// <summary><paramref name="bailReason"/> empty means the instrumentation stands;
    /// otherwise nothing was instrumented at all, so every file's Kept is zero whatever its
    /// candidates survived.</summary>
    public RecoveryRecord Build(IEnumerable<CatalogMutant> catalog, string bailReason = "")
    {
        var kept = catalog.Where(m => m.Disabled is null).GroupBy(m => m.File, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var files = collected
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new RecoveryFile(kv.Key, kv.Value,
                bailReason.Length > 0 ? 0 : kept.GetValueOrDefault(kv.Key),
                losses.TryGetValue(kv.Key, out var l) ? l.ToArray() : []))
            .ToArray();
        return new RecoveryRecord(bailReason.Length > 0 ? "bail" : "ok", bailReason,
            files.Sum(f => f.Collected), files.Sum(f => f.Kept), files, Exclusions.Tally(excluded), [.. warnings]);
    }

    public static string PathFor(string catalogPath) => catalogPath + ".recovery";

    public static void Write(string catalogPath, RecoveryRecord record) =>
        File.WriteAllText(
            PathFor(catalogPath),
            JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true }));
}
