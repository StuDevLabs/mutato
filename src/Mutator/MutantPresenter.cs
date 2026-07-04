using System.Text;

namespace Mutator;

/// <summary>
/// Presents mutants as code: the source line with an exact before/after diff,
/// spliced from the rewriter-emitted replacement text at the mutant's node span.
/// (The IL-era token-matching heuristics are gone — the source front-end knows
/// the exact edit, so the diff is exact by construction.)
/// </summary>
public static class MutantPresenter
{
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
    public static string Render(Mutant m, bool color = false)
    {
        var sb = new StringBuilder();
        var loc = m.Source?.Where ?? m.Location;
        sb.AppendLine($"#{m.Id,-3} {loc,-34} {m.Operator,-11} [{StatusTag(m.Status)}]");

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

    /// <summary>
    /// Render a self-contained HTML report: mutants grouped by file, colour-coded
    /// by status, each with a before/after code view. No external dependencies.
    /// </summary>
    public static string RenderHtml(IReadOnlyList<Mutant> mutants, string title = "Mutation report")
    {
        static string E(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        var sb = new StringBuilder();
        int killed = mutants.Count(m => m.Status is MutantStatus.Killed or MutantStatus.Timeout);
        int surv = mutants.Count(m => m.Status == MutantStatus.Survived);
        int nocov = mutants.Count(m => m.Status == MutantStatus.NoCoverage);
        int denom = killed + surv;
        double score = denom == 0 ? 0 : 100.0 * killed / denom;

        sb.Append($@"<!doctype html><html><head><meta charset=""utf-8""><title>{E(title)}</title><style>
body{{font:14px/1.5 -apple-system,Segoe UI,Roboto,sans-serif;margin:0;background:#0d1117;color:#c9d1d9}}
header{{padding:20px 28px;background:#161b22;border-bottom:1px solid #30363d}}
h1{{margin:0 0 6px;font-size:18px}} .score{{font-size:28px;font-weight:700}}
.pill{{display:inline-block;padding:2px 10px;border-radius:12px;font-size:12px;margin-right:8px}}
.k{{background:#1a4d2e;color:#7ee2a8}} .s{{background:#5a1e1e;color:#ff9b9b}} .n{{background:#3a3f47;color:#aab}}
.file{{margin:24px 28px 8px;font-weight:600;color:#9ecbff}}
.m{{margin:0 28px 10px;border:1px solid #30363d;border-radius:8px;overflow:hidden}}
.mh{{display:flex;gap:10px;align-items:center;padding:6px 12px;background:#161b22;font-size:13px}}
.loc{{color:#8b949e}} .op{{color:#d2a8ff}}
pre{{margin:0;padding:8px 12px;background:#0d1117;overflow-x:auto;font:13px/1.45 ui-monospace,Menlo,Consolas,monospace}}
.del{{color:#ff9b9b;background:#3a1e1e}} .add{{color:#7ee2a8;background:#163a26}} .ctx{{color:#8b949e}}
.tag-killed{{background:#1a4d2e;color:#7ee2a8}} .tag-SURVIVED{{background:#5a1e1e;color:#ff9b9b}}
.tag{{padding:1px 8px;border-radius:10px;font-size:11px;font-weight:600}}
.tag-nocov{{background:#3a3f47;color:#aab}}
</style></head><body><header><h1>{E(title)}</h1>
<div class=""score"">{score:F1}%</div>
<span class=""pill k"">{killed} killed</span><span class=""pill s"">{surv} survived</span><span class=""pill n"">{nocov} no-coverage</span>
</header>");

        foreach (var file in mutants.Where(m => m.Status != MutantStatus.CompileError)
                     .GroupBy(m => m.Source?.File ?? "(no source)").OrderBy(g => g.Key))
        {
            sb.Append($"<div class=\"file\">{E(System.IO.Path.GetFileName(file.Key))}</div>");
            foreach (var m in file.OrderBy(m => m.Source?.StartLine ?? 0).ThenBy(m => m.Id))
            {
                string tagClass = m.Status switch
                {
                    MutantStatus.Killed or MutantStatus.Timeout => "tag-killed",
                    MutantStatus.Survived => "tag-SURVIVED",
                    _ => "tag-nocov",
                };
                sb.Append($"<div class=\"m\"><div class=\"mh\"><span class=\"tag {tagClass}\">{E(StatusTag(m.Status))}</span>" +
                          $"<span class=\"loc\">{E(m.Source?.Where ?? m.Location)}</span><span class=\"op\">{E(m.Operator)}</span></div><pre>");
                if (m.Source is { } src && src.LineText.Length > 0)
                {
                    var (before, after) = MutatedLine(m);
                    if (after is not null)
                    {
                        sb.Append($"<span class=\"del\">- {E(before.Trim())}</span>\n<span class=\"add\">+ {E(after.Trim().Length == 0 ? "/* statement removed */" : after.Trim())}</span>");
                    }
                    else
                    {
                        sb.Append($"<span class=\"ctx\">  {E(src.LineText.Trim())}</span>\n<span class=\"ctx\">  ~ {E(m.Symbol)}</span>");
                    }
                }
                else
                {
                    sb.Append($"<span class=\"ctx\">{E(m.Symbol)}</span>");
                }

                sb.Append("</pre></div>");
            }
        }
        sb.Append("</body></html>");
        return sb.ToString();
    }

    /// <summary>Group mutants by file and render an annotated report.</summary>
    public static string RenderReport(IReadOnlyList<Mutant> mutants)
    {
        var sb = new StringBuilder();
        var byFile = mutants
            .Where(m => m.Status is not MutantStatus.CompileError)
            .GroupBy(m => m.Source?.File ?? "(no source)")
            .OrderBy(g => g.Key);

        foreach (var file in byFile)
        {
            var name = System.IO.Path.GetFileName(file.Key);
            sb.AppendLine($"╶─ {name} " + new string('─', Math.Max(0, 60 - name.Length)));
            foreach (var m in file.OrderBy(m => m.Source?.StartLine ?? 0).ThenBy(m => m.Id))
            {
                sb.Append(Render(m));
            }
        }
        return sb.ToString();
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
