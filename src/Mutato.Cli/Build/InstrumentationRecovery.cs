using System.Text.Json;

namespace Mutato.Cli.Build;

/// <summary>Arms thrown away at one gate, with the diagnostic that caused it.
/// <paramref name="Reverted"/> marks the wholesale case: the file's every remaining arm
/// went because nothing could be attributed.</summary>
internal sealed record RecoveryLoss(string Reason, int Dropped, bool Reverted, string Diagnostic);

internal sealed record RecoveryFile(string File, int Collected, int Kept, RecoveryLoss[] Losses)
{
    public int Lost => Collected - Kept;

    /// <summary>The file went whole — the loss that matters most, because its blast radius
    /// is the file rather than the arm: one unattributable type error can lose hundreds of candidates.</summary>
    public RecoveryLoss? Revert => Array.Find(Losses, l => l.Reverted);
}

/// <summary>
/// The instrumentation's own ledger, read back from the sidecar both wrappers write beside
/// the catalog, in one shape. The catalog is
/// a flat array of SURVIVING mutants, so without this a run has no way to say what it
/// lost: a score is quoted against the mutants that made it through instrumentation, never
/// against the candidates the source actually holds.
///
/// <para>Absent when the wrapper never ran (an up-to-date compile with no persisted record,
/// or an older wrapper) — every reader here treats null as "nothing to report".</para>
/// <para><paramref name="Excluded"/>: what the rewrite left out on purpose (<see cref="Exclusions"/>), outside
/// <paramref name="Collected"/>; empty from a wrapper that doesn't count it.</para>
/// <para><paramref name="Warnings"/>: each disable comment that took nothing out or couldn't be read, as
/// <c>File.cs:12: `comment` why</c>; empty from a wrapper that doesn't read them.</para>
/// </summary>
internal sealed record InstrumentationRecovery(
    string Outcome, string Reason, int Collected, int Kept, RecoveryFile[] Files, RecoveryExclusion[]? Excluded = null,
    string[]? Warnings = null)
{
    /// <summary>The most disable-comment warnings the build lines show; the rest are counted.</summary>
    private const int WarningsShown = 10;

    /// <summary>The wrapper forwarded the ORIGINAL argv: the assembly built unmutated and
    /// there is no catalog. Distinguishing this from a project with nothing to mutate is
    /// half of what the sidecar exists for — otherwise both look like a missing file.</summary>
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
                Excluded = Exclusions.Sum(present.SelectMany(r => r.Excluded ?? [])),
                Warnings = [.. present.SelectMany(r => r.Warnings ?? []).Distinct(StringComparer.Ordinal)],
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
                Excluded = (rec.Excluded ?? []).Where(x => x is { Reason: not null, Kind: not null }).ToArray(),
                Warnings = (rec.Warnings ?? []).OfType<string>().ToArray(),
            };
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            // A record we cannot read is a record we do not report. It qualifies the score;
            // it never gates the run.
            return null;
        }
    }

    /// <summary>What the rewrite left out on purpose, in words: "20 types and 3 members excluded by
    /// [ExcludeFromCodeCoverage]; 5 calls excluded by ignore-methods". <paramref name="invariants"/> adds the
    /// invariant calls and the diagnostic-only code, which nearly every target has, so only a run left with no mutants says them. Null when there is
    /// nothing to say.</summary>
    public string? ExcludedSaid(bool invariants)
    {
        var rows = Excluded ?? [];

        string Counted(string reason) => string.Join(" and ", rows
            .Where(r => r.Reason == reason && r.Count > 0)
            .Select(r => $"{r.Count:N0} {r.Kind}{(r.Count == 1 ? "" : "s")}"));

        List<string> said = [];
        if (Counted(Exclusions.ExcludeFromCodeCoverage) is { Length: > 0 } attribute)
        {
            said.Add($"{attribute} excluded by [ExcludeFromCodeCoverage]");
        }
        if (Counted(Exclusions.IgnoreMethods) is { Length: > 0 } ignored)
        {
            said.Add($"{ignored} excluded by ignore-methods");
        }
        if (Counted(Exclusions.ExcludeFiles) is { Length: > 0 } files)
        {
            said.Add($"{files} excluded by exclude-files");
        }
        if (Counted(Exclusions.ExcludeOperators) is { Length: > 0 } operators)
        {
            said.Add($"{operators} excluded by exclude-operators");
        }
        if (Counted(Exclusions.DisableComment) is { Length: > 0 } comments)
        {
            said.Add($"{comments} disabled by comments");
        }
        if (Counted(Exclusions.LargeLiteral) is { Length: > 0 } literals)
        {
            said.Add($"{literals} left unmutated as too large to instrument in one method");
        }
        if (Counted(Exclusions.InlineIl) is { Length: > 0 } inlineIl)
        {
            said.Add($"{inlineIl} left unmutated as InlineIL.Fody rewrites their IL");
        }
        if (invariants && Counted(Exclusions.Invariant) is { Length: > 0 } invariant)
        {
            said.Add($"{invariant} left unmutated as invariants (asserts, argument guards, disposal)");
        }
        if (invariants && Counted(Exclusions.DiagnosticOnly) is { Length: > 0 } diagnostic)
        {
            said.Add($"{diagnostic} left unmutated as diagnostic-only (log arguments and the locals only they read)");
        }
        return said.Count == 0 ? null : string.Join("; ", said);
    }

    /// <summary>The build-phase lines: what each file lost and why, then what the author excluded, then the disable
    /// comments that did nothing. Ordered by loss, so the whole-file reverts — the ones worth acting on — come first.
    /// Empty when nothing was lost or excluded, which is the common case and should print nothing at all.</summary>
    public IEnumerable<string> BuildLines()
    {
        foreach (var line in LossLines())
        {
            yield return line;
        }
        if (ExcludedSaid(invariants: false) is { } excluded)
        {
            yield return $"  not mutated: {excluded}";
        }
        var warnings = Warnings ?? [];
        foreach (var warning in warnings.Take(WarningsShown))
        {
            yield return $"  ! disable comment {warning}";
        }
        if (warnings.Length > WarningsShown)
        {
            yield return $"      … and {warnings.Length - WarningsShown} more disable comment warning(s)";
        }
    }

    private IEnumerable<string> LossLines()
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
            // file.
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
