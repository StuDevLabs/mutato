#:package Microsoft.CodeAnalysis.CSharp@5.0.0
#:property PublishAot=false
// Spike: zero-JS self-contained HTML mutation report from a Stryker-schema JSON.
// Syntax highlighting happens here (Roslyn token classification) so the output
// needs no JavaScript at all — survives any artifact-viewer CSP.
//   dotnet report-gen.cs -- <report.json> <out.html>

using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

if (args.Length < 2) { Console.Error.WriteLine("usage: report-gen <report.json> <out.html>"); return 1; }

var doc = JsonDocument.Parse(File.ReadAllText(args[0]));
var root = doc.RootElement;
var files = new List<FileReport>();
int fi = 0;
foreach (var fp in root.GetProperty("files").EnumerateObject())
{
    var source = fp.Value.GetProperty("source").GetString() ?? "";
    var mutants = new List<Mut>();
    foreach (var m in fp.Value.GetProperty("mutants").EnumerateArray())
    {
        var loc = m.GetProperty("location");
        mutants.Add(new Mut(
            m.GetProperty("id").GetString() ?? "?",
            m.GetProperty("mutatorName").GetString() ?? "?",
            m.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "",
            m.TryGetProperty("replacement", out var r) ? r.GetString() ?? "" : "",
            m.GetProperty("status").GetString() ?? "Pending",
            loc.GetProperty("start").GetProperty("line").GetInt32(),
            loc.GetProperty("start").GetProperty("column").GetInt32(),
            loc.GetProperty("end").GetProperty("line").GetInt32(),
            loc.GetProperty("end").GetProperty("column").GetInt32(),
            m.TryGetProperty("coveredBy", out var cb) ? cb.GetArrayLength() : 0));
    }
    files.Add(new FileReport(++fi, fp.Name, source, mutants));
}

if (args[1].EndsWith(".json"))
{
    // Hybrid payload for a client-rendered app: Roslyn-highlighted lines as HTML
    // strings (no browser-side highlighter needed), mutants attached per file.
    using var ms = new MemoryStream();
    using (var w = new System.Text.Json.Utf8JsonWriter(ms))
    {
        w.WriteStartObject(); w.WriteStartObject("files");
        foreach (var f in files)
        {
            w.WriteStartObject(f.Path);
            w.WriteStartArray("lines");
            foreach (var line in HighlightLines(f, indicators: true)) w.WriteStringValue(line);
            w.WriteEndArray();
            w.WriteStartArray("mutants");
            foreach (var m in f.Mutants)
            {
                w.WriteStartObject();
                w.WriteString("id", m.Id); w.WriteString("mutator", m.Mutator);
                w.WriteString("description", m.Description); w.WriteString("status", m.Status);
                w.WriteNumber("line", m.L1); w.WriteNumber("endLine", m.L2); w.WriteNumber("tests", m.CoveredBy);
                if (MutatedLines(f, m) is { } ml)
                {
                    w.WriteStartArray("mutatedLines");
                    foreach (var line in ml) w.WriteStringValue(line);
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }
            w.WriteEndArray(); w.WriteEndObject();
        }
        w.WriteEndObject(); w.WriteEndObject();
    }
    File.WriteAllBytes(args[1], ms.ToArray());
}
else
{
    var html = new StringBuilder();
    Emit(html, files);
    File.WriteAllText(args[1], html.ToString());
}
Console.WriteLine($"{args[1]}: {new FileInfo(args[1]).Length / 1024.0:F1} KB, {files.Count} files, {files.Sum(f => f.Mutants.Count)} mutants");
return 0;

// Per-line highlighted HTML (mutant spans included), for the hybrid JSON payload.
static List<string> HighlightLines(FileReport f, bool indicators = false)
{
    var sb = new StringBuilder();
    RenderCode(sb, f, indicators);
    var html = sb.ToString();
    var lines = new List<string>();
    foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(html, "<div class=\"l[^\"]*\" id=\"[^\"]*\"><span>(.*?)</span></div>", System.Text.RegularExpressions.RegexOptions.Singleline))
        lines.Add(m.Groups[1].Value);
    return lines;
}

// Splice the mutant's replacement into the source, re-highlight, and return the
// affected lines as HTML — so the client can render the *mutated* code with full
// highlighting when the mutant is toggled on, without any browser-side highlighter.
static List<string>? MutatedLines(FileReport f, Mut m)
{
    var text = f.Source.Replace("\r\n", "\n");
    var starts = new List<int> { 0 };
    for (int i = 0; i < text.Length; i++) if (text[i] == '\n') starts.Add(i + 1);
    int Pos(int line, int col) => Math.Clamp((line - 1 < starts.Count ? starts[line - 1] : text.Length) + col - 1, 0, text.Length);
    int s = Pos(m.L1, m.C1), e = Math.Max(Pos(m.L2, m.C2), s);
    if (e <= s && m.Replacement.Length == 0) return null;             // nothing to show

    var mutated = text[..s] + m.Replacement + text[e..];
    int repNl = m.Replacement.Count(c => c == '\n');
    int endLine = m.L1 + repNl;
    int endCol = repNl > 0 ? m.Replacement.Length - m.Replacement.LastIndexOf('\n') : m.C1 + m.Replacement.Length;
    // Re-render the whole mutated file with a single pseudo-mutant marking the
    // replacement, then keep only the affected line range.
    var pseudo = new Mut(m.Id, m.Mutator, m.Description, m.Replacement, m.Status, m.L1, m.C1, endLine, endCol, m.CoveredBy);
    var all = HighlightLines(new FileReport(f.Index, f.Path, mutated, [pseudo]), indicators: true);
    int first = m.L1 - 1, count = Math.Min(endLine - m.L1 + 1, all.Count - first);
    return first >= 0 && count > 0 && first < all.Count ? all.GetRange(first, count) : null;
}

static void Emit(StringBuilder sb, List<FileReport> files)
{
    var all = files.SelectMany(f => f.Mutants).ToList();
    var (killed, survived, nocov, ignored) = Counts(all);
    double score = Score(killed, survived);

    sb.Append("""
<!doctype html><html lang="en"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Mutato — mutation report</title>
<style>
:root{--bg:#0c0f14;--panel:#141922;--panel2:#1a212c;--line:#242d3b;--fg:#d6dde8;--dim:#7d8898;
--killed:#3fca7b;--survived:#ff6474;--nocov:#8a93a3;--timeout:#e5b356;--ignored:#5b6472;
--accent:#7aa2ff;--mono:ui-monospace,'JetBrains Mono',Menlo,Consolas,monospace}
*{box-sizing:border-box}
body{margin:0;background:var(--bg);color:var(--fg);font:14px/1.55 -apple-system,'Segoe UI',Roboto,sans-serif}
a{color:inherit;text-decoration:none}
.layout{display:grid;grid-template-columns:340px 1fr;min-height:100vh}
/* ---------- sidebar / file browser ---------- */
nav{background:var(--panel);border-right:1px solid var(--line);padding:20px 0;position:sticky;top:0;height:100vh;overflow-y:auto}
.brand{padding:0 20px 14px;border-bottom:1px solid var(--line)}
.brand h1{margin:0;font-size:16px;letter-spacing:.3px}
.brand .sub{color:var(--dim);font-size:12px}
.totals{padding:14px 20px;border-bottom:1px solid var(--line)}
.score{font-size:34px;font-weight:750;letter-spacing:-.5px}
.score small{font-size:13px;color:var(--dim);font-weight:500}
.meter{height:6px;border-radius:3px;background:var(--panel2);overflow:hidden;display:flex;margin:8px 0 10px}
.meter i{display:block;height:100%}
.chips{display:flex;flex-wrap:wrap;gap:6px;font-size:11.5px}
.chip{padding:2px 9px;border-radius:20px;background:var(--panel2);color:var(--dim)}
.chip b{color:var(--fg)}
.chip.k b{color:var(--killed)} .chip.s b{color:var(--survived)} .chip.n b{color:var(--nocov)}
.tree{padding:10px 8px}
.tree .dir{padding:8px 12px 2px;font-size:11px;text-transform:uppercase;letter-spacing:.8px;color:var(--dim)}
.tree a{display:block;padding:7px 12px;border-radius:8px;font-size:13px}
.tree a:hover{background:var(--panel2)}
.tree a .row{display:flex;justify-content:space-between;gap:8px;align-items:baseline}
.tree a .n{font-family:var(--mono);font-size:12.5px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
.tree a .pct{font-size:11.5px;color:var(--dim)}
.tree .meter{margin:5px 0 0;height:4px}
/* ---------- main pane: :target switches views, no JS ---------- */
main{min-width:0}
.view{display:none;padding:26px 34px 60px}
.view:target{display:block}
body:not(:has(.view:target)) #summary{display:block}   /* default view */
body:has(.view:target) #summary:not(:target){display:none}
h2{margin:0 0 4px;font-size:19px} .path{color:var(--dim);font-family:var(--mono);font-size:12px;margin-bottom:18px}
/* summary table */
table{border-collapse:collapse;width:100%;margin-top:18px;font-size:13px}
th{color:var(--dim);text-align:left;font-weight:600;padding:8px 12px;border-bottom:1px solid var(--line);font-size:12px}
td{padding:9px 12px;border-bottom:1px solid var(--line)}
td.num{text-align:right;font-variant-numeric:tabular-nums;color:var(--dim)}
td .meter{width:120px;margin:0}
/* code panel */
.code{background:var(--panel);border:1px solid var(--line);border-radius:10px;overflow-x:auto;
counter-reset:ln;font:12.5px/1.6 var(--mono)}
.l{display:flex;white-space:pre}
.l::before{counter-increment:ln;content:counter(ln);width:52px;flex:none;text-align:right;
padding-right:14px;color:#465064;user-select:none}
.l:hover{background:var(--panel2)}
.l.has-s{background:color-mix(in srgb,var(--survived) 7%,transparent)}
.l.has-s::before{color:var(--survived);font-weight:700}
.l:target{background:color-mix(in srgb,var(--accent) 14%,transparent)}
/* token classes (Roslyn classification, done at generation time) */
.kw{color:#88aaff}.st{color:#a8d08a}.nm{color:#e5b356}.cm{color:#5f6b7d;font-style:italic}
.ty{color:#66d4cf}.pp{color:#c586c0}
/* mutant span decorations */
.mut{border-bottom:2px solid;border-radius:2px;position:relative}
.mut.Killed,.mut.Timeout{border-color:var(--killed);background:color-mix(in srgb,var(--killed) 12%,transparent)}
.mut.Survived{border-color:var(--survived);background:color-mix(in srgb,var(--survived) 18%,transparent)}
.mut.NoCoverage{border-color:var(--nocov);background:color-mix(in srgb,var(--nocov) 15%,transparent)}
.mut.Ignored{border-color:var(--ignored)}
/* mutant table under code */
.badge{display:inline-block;padding:1px 9px;border-radius:10px;font-size:11px;font-weight:650}
.badge.Killed,.badge.Timeout{background:#12351f;color:var(--killed)}
.badge.Survived{background:#42151b;color:var(--survived)}
.badge.NoCoverage{background:#252b35;color:var(--nocov)}
.badge.Ignored{background:#1d222b;color:var(--ignored)}
code.d{font:12px var(--mono);color:var(--dim)}
@media (max-width:900px){.layout{grid-template-columns:1fr}nav{position:static;height:auto}}
</style></head><body><div class="layout">
""");

    // ---- sidebar ----
    sb.Append("<nav><div class=\"brand\"><h1>🧬 Mutato</h1><div class=\"sub\">mutation report</div></div>");
    sb.Append($"<div class=\"totals\"><div class=\"score\">{score:F1}% <small>covered score</small></div>");
    Meter(sb, killed, survived, nocov);
    sb.Append($"<div class=\"chips\"><span class=\"chip k\"><b>{killed}</b> killed</span>" +
              $"<span class=\"chip s\"><b>{survived}</b> survived</span>" +
              $"<span class=\"chip n\"><b>{nocov}</b> no-coverage</span>" +
              (ignored > 0 ? $"<span class=\"chip\"><b>{ignored}</b> data</span>" : "") + "</div></div>");
    sb.Append("<div class=\"tree\"><a href=\"#summary\"><div class=\"row\"><span class=\"n\">▦ Summary</span></div></a>");
    foreach (var dir in files.GroupBy(f => Path.GetDirectoryName(Rel(f.Path)) is { Length: > 0 } d ? d : "."))
    {
        sb.Append($"<div class=\"dir\">{E(dir.Key)}</div>");
        foreach (var f in dir)
        {
            var (k, s, n, _) = Counts(f.Mutants);
            sb.Append($"<a href=\"#f{f.Index}\"><div class=\"row\"><span class=\"n\">{E(Path.GetFileName(f.Path))}</span>" +
                      $"<span class=\"pct\">{Score(k, s):F0}%</span></div>");
            Meter(sb, k, s, n);
            sb.Append("</a>");
        }
    }
    sb.Append("</div></nav><main>");

    // ---- summary view ----
    sb.Append("<section class=\"view\" id=\"summary\"><h2>Summary</h2><div class=\"path\">all mutated files</div>");
    sb.Append("<table><tr><th>File</th><th>Score</th><th></th><th style=\"text-align:right\">Killed</th><th style=\"text-align:right\">Survived</th><th style=\"text-align:right\">No cov.</th><th style=\"text-align:right\">Mutants</th></tr>");
    foreach (var f in files)
    {
        var (k, s, n, _) = Counts(f.Mutants);
        sb.Append($"<tr><td><a href=\"#f{f.Index}\" style=\"color:var(--accent);font-family:var(--mono);font-size:12.5px\">{E(Rel(f.Path))}</a></td>" +
                  $"<td class=\"num\">{Score(k, s):F1}%</td><td>");
        Meter(sb, k, s, n);
        sb.Append($"</td><td class=\"num\">{k}</td><td class=\"num\">{s}</td><td class=\"num\">{n}</td><td class=\"num\">{f.Mutants.Count}</td></tr>");
    }
    sb.Append("</table></section>");

    // ---- per-file views ----
    foreach (var f in files)
    {
        sb.Append($"<section class=\"view\" id=\"f{f.Index}\"><h2>{E(Path.GetFileName(f.Path))}</h2><div class=\"path\">{E(f.Path)}</div>");
        sb.Append("<div class=\"code\">");
        RenderCode(sb, f);
        sb.Append("</div><table><tr><th></th><th>Line</th><th>Mutator</th><th>Change</th><th style=\"text-align:right\">Tests</th></tr>");
        foreach (var m in f.Mutants.OrderBy(m => m.L1).ThenBy(m => int.TryParse(m.Id, out var i) ? i : 0))
            sb.Append($"<tr><td><span class=\"badge {m.Status}\">{StatusLabel(m.Status)}</span></td>" +
                      $"<td class=\"num\"><a href=\"#f{f.Index}L{m.L1}\" style=\"color:var(--accent)\">{m.L1}</a></td>" +
                      $"<td>{E(m.Mutator)}</td><td><code class=\"d\">{E(m.Description)}</code></td><td class=\"num\">{m.CoveredBy}</td></tr>");
        sb.Append("</table></section>");
    }
    sb.Append("</main></div></body></html>");
}

// Merge Roslyn token classification spans with mutant spans (both as absolute
// char ranges), then emit per-line divs segmented at every boundary.
// With indicators=true, a small clickable <button data-m=…> is emitted right after
// each mutant span — the hook the client app uses for toggle-the-mutant-on/off.
static void RenderCode(StringBuilder sb, FileReport f, bool indicators = false)
{
    var text = f.Source.Replace("\r\n", "\n");
    var lineStarts = new List<int> { 0 };
    for (int i = 0; i < text.Length; i++) if (text[i] == '\n') lineStarts.Add(i + 1);
    int Pos(int line, int col) => Math.Clamp((line - 1 < lineStarts.Count ? lineStarts[line - 1] : text.Length) + col - 1, 0, text.Length);

    var hl = Classify(text);                       // [start,end,cssClass] non-overlapping
    var muts = f.Mutants.Select(m => (S: Pos(m.L1, m.C1), E: Math.Max(Pos(m.L2, m.C2), Pos(m.L1, m.C1) + 1), m)).ToList();
    var survLines = f.Mutants.Where(m => m.Status == "Survived").Select(m => m.L1).ToHashSet();

    var bounds = new SortedSet<int> { 0, text.Length };
    foreach (var s in lineStarts) bounds.Add(s);
    foreach (var (s, e, c) in hl) { bounds.Add(s); bounds.Add(e); }
    foreach (var (s, e, _) in muts) { bounds.Add(s); bounds.Add(e); }

    Dictionary<int, List<Mut>> byEnd = indicators
        ? muts.GroupBy(x => x.E).ToDictionary(g => g.Key, g => g.Select(x => x.m).ToList())
        : new();
    void Ind(int pos)
    {
        if (!indicators || !byEnd.TryGetValue(pos, out var ms)) return;
        foreach (var m in ms)
        {
            var (g, cls) = m.Status switch
            {
                "Survived" => ("⚠", "Survived"),
                "Killed" or "Timeout" or "CompileError" => ("✓", "Killed"),
                _ => ("·", "NoCoverage"),
            };
            sb.Append($"<button class=\"mi {cls}\" data-m=\"{E(m.Id)}\" data-line=\"{m.L1}\" title=\"{E(m.Mutator)}: {E(m.Description)} [{StatusLabel(m.Status)}]\">{g}</button>");
        }
    }

    var b = bounds.Where(x => x <= text.Length).ToList();
    int line = 1, hi = 0;
    sb.Append($"<div class=\"l{(survLines.Contains(1) ? " has-s" : "")}\" id=\"f{f.Index}L1\"><span>");
    for (int i = 0; i + 1 < b.Count; i++)
    {
        int s = b[i], e = b[i + 1];
        if (s >= text.Length) break;
        var seg = text[s..Math.Min(e, text.Length)];
        if (seg == "\n" || seg.EndsWith('\n'))
        {
            if (seg.Length > 1) { EmitSeg(sb, text, s, e - 1, hl, ref hi, muts); Ind(e - 1); }
            line++;
            sb.Append($"</span></div><div class=\"l{(survLines.Contains(line) ? " has-s" : "")}\" id=\"f{f.Index}L{line}\"><span>");
            continue;
        }
        EmitSeg(sb, text, s, e, hl, ref hi, muts);
        Ind(e);
    }
    Ind(text.Length);
    sb.Append("</span></div>");
}

static void EmitSeg(StringBuilder sb, string text, int s, int e, List<(int S, int E, string C)> hl, ref int hi, List<(int S, int E, Mut m)> muts)
{
    if (e <= s) return;
    while (hi < hl.Count && hl[hi].E <= s) hi++;
    string cls = hi < hl.Count && hl[hi].S <= s && hl[hi].E >= e ? hl[hi].C : "";
    var covering = muts.Where(x => x.S <= s && x.E >= e).ToList();
    string mcls = "", title = "";
    if (covering.Count > 0)
    {
        var top = covering.OrderBy(x => Rank(x.m.Status)).First().m;    // worst status wins
        mcls = $" mut {top.Status}";
        title = string.Join("&#10;", covering.Select(x => $"#{x.m.Id} {x.m.Mutator}: {E(x.m.Description)} [{StatusLabel(x.m.Status)}]"));
    }
    var open = cls.Length > 0 || mcls.Length > 0;
    if (open) sb.Append($"<span class=\"{cls}{mcls}\"{(title.Length > 0 ? $" title=\"{title}\"" : "")}>");
    sb.Append(E(text[s..e]));
    if (open) sb.Append("</span>");
}

static int Rank(string status) => status switch { "Survived" => 0, "NoCoverage" => 1, "Timeout" => 2, "Killed" => 3, _ => 4 };
static string StatusLabel(string s) => s switch { "NoCoverage" => "no cover", "Ignored" => "data", _ => s.ToLowerInvariant() };

// Token-level classification via the Roslyn lexer — no compilation, no workspace.
static List<(int S, int E, string C)> Classify(string text)
{
    var tree = CSharpSyntaxTree.ParseText(text);
    var spans = new List<(int, int, string)>();
    foreach (var tok in tree.GetRoot().DescendantTokens())
    {
        foreach (var tr in tok.LeadingTrivia) Trivia(tr, spans);
        var cls = tok.Kind() switch
        {
            SyntaxKind.StringLiteralToken or SyntaxKind.CharacterLiteralToken or
            SyntaxKind.InterpolatedStringTextToken or SyntaxKind.InterpolatedStringStartToken or
            SyntaxKind.InterpolatedStringEndToken or SyntaxKind.InterpolatedVerbatimStringStartToken or
            SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken or
            SyntaxKind.Utf8StringLiteralToken => "st",
            SyntaxKind.NumericLiteralToken => "nm",
            SyntaxKind.IdentifierToken when tok.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax { Parent: Microsoft.CodeAnalysis.CSharp.Syntax.ObjectCreationExpressionSyntax }
                or Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax or Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax => "ty",
            _ when tok.IsKeyword() || tok.IsContextualKeyword() => "kw",
            _ => "",
        };
        if (cls.Length > 0 && tok.Span.Length > 0) spans.Add((tok.SpanStart, tok.Span.End, cls));
        foreach (var tr in tok.TrailingTrivia) Trivia(tr, spans);
    }
    spans.Sort((a, b) => a.Item1.CompareTo(b.Item1));
    return spans;

    static void Trivia(SyntaxTrivia tr, List<(int, int, string)> spans)
    {
        var c = tr.Kind() switch
        {
            SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia or
            SyntaxKind.SingleLineDocumentationCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia => "cm",
            _ when tr.IsDirective => "pp",
            _ => "",
        };
        if (c.Length > 0 && tr.Span.Length > 0) spans.Add((tr.SpanStart, tr.Span.End, c));
    }
}

static (int killed, int survived, int nocov, int ignored) Counts(IEnumerable<Mut> ms)
{
    int k = 0, s = 0, n = 0, ig = 0;
    foreach (var m in ms)
        switch (m.Status)
        {
            case "Killed" or "Timeout" or "CompileError": k++; break;
            case "Survived": s++; break;
            case "NoCoverage": n++; break;
            case "Ignored": ig++; break;
        }
    return (k, s, n, ig);
}

static double Score(int killed, int survived) => killed + survived == 0 ? 100 : 100.0 * killed / (killed + survived);

static void Meter(StringBuilder sb, int k, int s, int n)
{
    int t = Math.Max(k + s + n, 1);
    sb.Append($"<div class=\"meter\"><i style=\"width:{100.0 * k / t:F1}%;background:var(--killed)\"></i>" +
              $"<i style=\"width:{100.0 * s / t:F1}%;background:var(--survived)\"></i>" +
              $"<i style=\"width:{100.0 * n / t:F1}%;background:var(--nocov)\"></i></div>");
}

static string Rel(string p)
{
    var i = p.IndexOf("/sample/", StringComparison.Ordinal);
    return i >= 0 ? p[(i + 1)..] : Path.GetFileName(Path.GetDirectoryName(p) ?? "") + "/" + Path.GetFileName(p);
}

static string E(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

record Mut(string Id, string Mutator, string Description, string Replacement, string Status, int L1, int C1, int L2, int C2, int CoveredBy);
record FileReport(int Index, string Path, string Source, List<Mut> Mutants);
