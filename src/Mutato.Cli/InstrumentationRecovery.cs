using System.Text.Json;

namespace Mutato.Cli;

/// <summary>Arms thrown away at one gate, with the diagnostic that caused it.
/// <paramref name="Reverted"/> marks the wholesale case: the file's every remaining arm
/// went because nothing could be attributed.</summary>
internal sealed record RecoveryLoss(string Reason, int Dropped, bool Reverted, string Diagnostic);

internal sealed record RecoveryFile(string File, int Collected, int Kept, RecoveryLoss[] Losses)
{
    public int Lost => Collected - Kept;

    /// <summary>The file went whole — the loss that matters most, because its blast radius
    /// is the file rather than the arm (Fantomas.Core's `CodePrinter.fs` is 4,121 lines and
    /// 492 candidates, lost to one unattributable type error).</summary>
    public RecoveryLoss? Revert => Array.Find(Losses, l => l.Reverted);
}

/// <summary>
/// The instrumentation's own ledger, read back from the sidecar both wrappers write beside
/// the catalog — fsc-mutato since #238, csc-mutato since #430, in one shape. The catalog is
/// a flat array of SURVIVING mutants, so without this a run has no way to say what it
/// lost: a score is quoted against the mutants that made it through instrumentation, never
/// against the candidates the source actually holds.
///
/// <para>Absent when the wrapper never ran (an up-to-date compile with no persisted record,
/// or an older wrapper) — every reader here treats null as "nothing to report".</para>
/// </summary>
internal sealed record InstrumentationRecovery(
    string Outcome, string Reason, int Collected, int Kept, RecoveryFile[] Files)
{
    /// <summary>The wrapper forwarded the ORIGINAL argv: the assembly built unmutated and
    /// there is no catalog. Distinguishing this from a project with nothing to mutate is
    /// half of what the sidecar exists for — both used to look like a missing file.</summary>
    public bool Bailed => Outcome == "bail";

    public int Lost => Collected - Kept;

    public int RevertedFiles => Files.Count(f => f.Revert is not null);

    public static string PathFor(string catalogPath) => catalogPath + ".recovery";

    /// <summary>Several targets' records as one run's (ADR 0002): their candidates and survivors summed and their files
    /// together, so the run's figure is kept of all collected. Null when no target has a record; one record is itself.
    /// </summary>
    public static InstrumentationRecovery? Combine(IReadOnlyList<InstrumentationRecovery?> records)
    {
        var present = records.OfType<InstrumentationRecovery>().ToList();
        return present.Count switch
        {
            0 => null,
            1 => present[0],
            _ => present[0] with
            {
                Collected = present.Sum(r => r.Collected),
                Kept = present.Sum(r => r.Kept),
                Files = [.. present.SelectMany(r => r.Files)],
            },
        };
    }

    public static InstrumentationRecovery? Load(string catalogPath)
    {
        var path = PathFor(catalogPath);
        try
        {
            if (!File.Exists(path) ||
                JsonSerializer.Deserialize<InstrumentationRecovery>(File.ReadAllText(path)) is not { } rec)
            {
                return null;
            }

            // The producer is a different process in a different language, so every field
            // here is a claim rather than an invariant. A record that reads back short
            // qualifies a score with what it does have; it never throws on the way.
            return rec with
            {
                Outcome = rec.Outcome ?? "",
                Reason = rec.Reason ?? "",
                Files = (rec.Files ?? []).Select(f => f with
                {
                    Losses = (f.Losses ?? []).Select(l => l with
                    {
                        Reason = l.Reason ?? "",
                        Diagnostic = l.Diagnostic ?? "",
                    }).ToArray(),
                }).ToArray(),
            };
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            // A record we cannot read is a record we do not report. It qualifies the score;
            // it never gates the run.
            return null;
        }
    }

    /// <summary>The build-phase lines: what each file lost and why. Ordered by loss, so the
    /// whole-file reverts — the ones worth acting on — come first. Empty when nothing was
    /// lost, which is the common case and should print nothing at all.</summary>
    public IEnumerable<string> BuildLines()
    {
        if (Lost <= 0)
        {
            yield break;
        }

        var lossy = Files.Where(f => f.Lost > 0).OrderByDescending(f => f.Lost).ToList();
        yield return $"  ! instrumentation kept {Kept:N0} of {Collected:N0} candidates — "
                   + $"{Lost:N0} lost to compile-error recovery in {lossy.Count} file(s):";
        foreach (var f in lossy.Take(10))
        {
            // The revert carries its OWN count, which is the number worth reading: an
            // arm-at-a-time drop costs one mutant, a revert costs every other mutant in the
            // file. On Fantomas.Core that is 490 against 1 in the same row.
            var reasons = string.Join(", ", f.Losses.Select(l =>
                l.Reverted
                    ? $"{l.Dropped:N0} lost when the {l.Reason} reverted the whole file"
                    : $"{l.Dropped:N0} by {l.Reason}"));
            yield return $"      {Path.GetFileName(f.File),-28} {f.Kept,6:N0} of {f.Collected,6:N0} kept — {reasons}";
            // One diagnostic per file, and the revert's wins: an arm-at-a-time drop is
            // ordinary and attributable, a revert is the one nobody could attribute.
            if ((f.Revert ?? Array.Find(f.Losses, l => l.Diagnostic.Length > 0)) is { Diagnostic.Length: > 0 } d)
            {
                yield return $"          {Truncate(Compact(d.Diagnostic), 150)}";
            }
        }

        if (lossy.Count > 10)
        {
            yield return $"      … and {lossy.Count - 10} more file(s)";
        }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";

    /// <summary>Both compilers open a diagnostic with the full path — fsc the RELOCATED
    /// obj/mutato mirror, Roslyn the source — a hundred characters of noise ahead of the one
    /// sentence that says why the file was lost. The file is already the row's left column.</summary>
    private static string Compact(string diagnostic)
    {
        int paren = diagnostic.IndexOf('(');
        if (paren <= 0)
        {
            return diagnostic;
        }

        var head = diagnostic[..paren];
        int slash = head.LastIndexOfAny(['/', '\\']);
        return slash < 0 ? diagnostic : diagnostic[(slash + 1)..];
    }
}
