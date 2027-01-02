using System.Text;
using Mutato.Cli.Model;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Records;

/// <summary>
/// Presents mutants as code: the source line with an exact before/after diff,
/// spliced from the rewriter-emitted replacement text at the mutant's node span.
/// (The IL-era token-matching heuristics are gone — the source front-end knows
/// the exact edit, so the diff is exact by construction.)
/// </summary>
internal static class MutantPresenter
{
    private const int ExcerptChars = 80;

    /// <summary>Code to quote inside a sentence: on one line, and cut where it runs long.</summary>
    public static string Excerpt(string code)
    {
        var flat = string.Join(' ', code.Split((char[])['\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
        return flat.Length > ExcerptChars ? flat[..(ExcerptChars - 1)] + "…" : flat;
    }

    public static string StatusTag(MutantStatus s) => s switch
    {
        MutantStatus.Killed => "killed",
        MutantStatus.Survived => "SURVIVED",
        MutantStatus.NoCoverage => "no coverage",
        MutantStatus.Timeout => "killed (timeout)",
        MutantStatus.CompileError => "compile error",
        _ => "pending",
    };

    /// <summary>Render one mutant as a small annotated code block.</summary>
    public static string Render(Mutant m, MutantStatus status, bool color = false, bool unconfirmed = false)
    {
        var sb = new StringBuilder();
        var loc = m.Source?.Where ?? m.Location;
        sb.AppendLine(
            $"#{m.Id,-3} {loc,-34} {m.Operator,-11} [{(unconfirmed ? "unconfirmed kill" : StatusTag(status))}]");

        if (m.Source is not { } src || src.LineText.Length == 0)
        {
            sb.AppendLine($"      {m.Symbol}");
            return sb.ToString();
        }

        var (before, after) = MutatedLine(m);
        string indent = "      ";
        if (after is not null)
        {
            sb.AppendLine($"{indent}- {before.Trim()}");
            sb.AppendLine($"{indent}+ {(after.Trim().Length == 0 ? "/* statement removed */" : after.Trim())}");
        }
        else
        {
            // Multi-line span — show the first line + the symbolic change.
            sb.AppendLine($"{indent}  {src.LineText.Trim()}");
            sb.AppendLine($"{indent}  ~ {m.Symbol}");
        }
        return sb.ToString();
    }

    /// <summary>Group mutants by file and render an annotated report, statuses from the
    /// run's <paramref name="outcome"/>.</summary>
    public static string RenderReport(IReadOnlyList<Mutant> mutants, RunOutcome outcome)
    {
        var sb = new StringBuilder();
        var byFile = mutants
            .Where(m => outcome.StatusOf(m) is not MutantStatus.CompileError)
            .GroupBy(m => m.Source?.File ?? "(no source)")
            .OrderBy(g => g.Key);

        // Survivors of one idiom print as one entry: they are the same gap once per overload, or once per table row.
        var grouped = MutantIdioms.Groups(mutants.Where(m => outcome.StatusOf(m) == MutantStatus.Survived))
            .Select(g => (First: g.MinBy(m => (m.Source!.StartLine, m.Id)), Members: g))
            .SelectMany(g => g.Members, (g, m) => (Mutant: m, Group: g))
            .ToDictionary(x => x.Mutant, x => x.Group);
        foreach (var file in byFile)
        {
            var name = System.IO.Path.GetFileName(file.Key);
            sb.AppendLine($"╶─ {name} " + new string('─', Math.Max(0, 60 - name.Length)));
            foreach (var m in file.OrderBy(m => m.Source?.StartLine ?? 0).ThenBy(m => m.Id))
            {
                if (grouped.TryGetValue(m, out var group))
                {
                    if (m == group.First)
                    {
                        sb.AppendLine(GroupLine([.. group.Members]));
                    }
                    continue;
                }
                sb.Append(Render(m, outcome.StatusOf(m), unconfirmed: outcome.IsUnconfirmed(m)));
            }
        }
        return sb.ToString();
    }

    /// <summary>One entry for the survivors of one idiom: what they are, how many, and where.</summary>
    public static string GroupLine(IReadOnlyCollection<Mutant> group)
    {
        var lines = group.Select(m => m.Source!.StartLine).Distinct().Order().ToList();
        string at = string.Join(", ", lines.Take(8)) + (lines.Count > 8 ? $", +{lines.Count - 8} more" : "");
        var (what, why) = MutantIdioms.RepeatedCallee(group.First().Idiom) is { } callee
            ? ($"in repeated {callee}(…) calls",
                "the calls read as a table of fixed values; no test notices these changes")
            : ("fluent return → null", "each overload hands back what it was called on; no test chains a call after it");
        return $"{group.Count,4}× {what} [SURVIVED]  lines {at}\n      {why}";
    }

    /// <summary>
    /// The effective source change as a full-line before/after: splice the exact
    /// replacement into the node span. Null "after" only for multi-line spans
    /// (rendered symbolically) or mutants with no replacement/source info.
    /// </summary>
    public static (string original, string? mutated) MutatedLine(Mutant m)
    {
        if (m.Source is not { } src || src.LineText.Length == 0)
        {
            return ("", null);
        }

        if (m.Replacement is null || src.StartLine != src.EndLine
            || src.StartColumn < 1 || src.EndColumn - 1 > src.LineText.Length)
        {
            return (src.LineText, null);
        }

        var after = src.LineText[..(src.StartColumn - 1)] + m.Replacement + src.LineText[(src.EndColumn - 1)..];
        return (src.LineText, after);
    }
}
