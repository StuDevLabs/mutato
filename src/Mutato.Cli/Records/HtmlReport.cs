using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Mutato.Cli.Model;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Records;

/// <summary>
/// The self-contained HTML report: syntax highlighting happens
/// here at generation time via the Roslyn lexer, emitted as per-line HTML strings
/// in a JSON payload; a small embedded vanilla-JS app renders the browsing UI
/// (file tree, summary, and per-mutant "apply this mutation to the code" toggling).
/// Everything — CSS, app, data — is inlined into one file, because the GitHub
/// Actions artifact viewer serves exactly one blob (no sibling files, no CDNs).
/// </summary>
internal static class HtmlReport
{
    public static string Render(
        RunOutcome outcome,
        string title,
        TimeProvider time,
        IReadOnlyDictionary<int, string[]>? coveredBy = null,
        IReadOnlyList<TrustNote>? trustNotes = null,
        Func<Mutant, string>? targetOf = null,
        ReportTests? tests = null,
        string? noScore = null,
        int? high = null,
        int? thresholdBreak = null,
        DiffScope? diff = null,
        string? breakExcused = null,
        bool nothingToMutate = false)
    {
        tests ??= ReportTests.None;
        // CompileError mutants are engine artifacts (backstop-reverted), not test
        // gaps — same exclusion as the console report.
        // A run with several targets (ADR 0002) lists each target's files under it: a source file compiled into two
        // (a linked file) appears under each, with that target's own mutants.
        // A mutant a disable comment took out is listed too, as ignored, with the comment's reason.
        var reportable = outcome.Catalog.Concat(outcome.Disabled)
            .Where(m => m.Source is not null && outcome.StatusOf(m) != MutantStatus.CompileError)
            .GroupBy(m => (Target: targetOf?.Invoke(m), m.Source!.File))
            .OrderBy(g => g.Key.Target, StringComparer.Ordinal)
            .ThenBy(g => g.Key.File, StringComparer.Ordinal)
            .ToList();

        var sources = new Dictionary<string, string>();
        foreach (var file in reportable.Select(g => g.Key.File).Distinct())
        {
            if (File.Exists(file))
            {
                sources[file] = File.ReadAllText(file).Replace("\r\n", "\n");
            }
        }

        var root = CommonRoot(sources.Keys);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            w.WriteStartObject();
            w.WriteString("title", title);
            w.WriteString("generated", time.GetLocalNow().ToString("yyyy-MM-dd HH:mm"));
            w.WriteString("tool", ToolVersion());
            // The header score comes from the run's own counts, not from the mutants below: a mutant with no source
            // location is scored but not listed, and the header must show the number the gate reads.
            w.WriteStartObject("totals");
            w.WriteNumber("killed", outcome.Killed);
            w.WriteNumber("survived", outcome.Survived);
            w.WriteNumber("noCoverage", outcome.NoCoverage);
            // Survivors not verified: first touch, over the reroute budget. Not in "survived" or the score.
            w.WriteNumber("unverified", outcome.Unverified);
            // Kills the alone pass stopped before reading again. Not in "killed" or the score.
            w.WriteNumber("unconfirmed", outcome.Unconfirmed);
            // Mutants with no verdict: an interrupted run's.
            w.WriteNumber("pending", outcome.Pending);
            w.WriteEndObject();
            // The grades scores are coloured by, the run's own as the console and the job summary read them.
            var (gradeHigh, gradeLow) = ReportSchema.Thresholds(high, thresholdBreak);
            w.WriteStartObject("thresholds");
            w.WriteNumber("high", gradeHigh);
            w.WriteNumber("low", gradeLow);
            w.WriteEndObject();
            // A --since run's score is the changed lines', and the page says so beside it.
            if (diff is not null)
            {
                w.WriteStartObject("diff");
                w.WriteString("title", DiffScope.Title);
                w.WriteString("since", diff.Since);
                w.WriteString("base", diff.ShortBase);
                w.WriteEndObject();
            }
            // The run passed its break only by the mutant a diff is excused, so its score is no clean pass.
            if (breakExcused is not null)
            {
                w.WriteString("breakExcused", breakExcused);
            }
            // Why the run gives no score: every warm run stuck with no test running, so the page shows no
            // percentage anywhere, as the console shows none, and its trust note says why.
            if (noScore is not null)
            {
                w.WriteString("noScore", noScore);
            }
            // The scope held no mutant to run. The counts can't say so: a run interrupted before its first verdict has
            // none either.
            if (nothingToMutate)
            {
                w.WriteBoolean("nothingToMutate", true);
            }
            // Trust notes: whatever the run learned about whether these verdicts can be
            // believed — an isolation-audit divergence, a suite that is not idempotent in-process.
            // They have to live HERE and not only on stdout: this report is where mutants are
            // actually read, so a score shown without its caveat is a score that gets acted on.
            if (trustNotes is { Count: > 0 })
            {
                w.WriteStartArray("trust");
                foreach (var n in trustNotes)
                {
                    w.WriteStartObject();
                    w.WriteString("title", n.Title);
                    w.WriteStartArray("facts");
                    foreach (var f in n.Facts)
                    {
                        w.WriteStartArray();
                        w.WriteStringValue(f.Label);
                        w.WriteStringValue(f.Value);
                        w.WriteEndArray();
                    }
                    w.WriteEndArray();
                    w.WriteString("effect", n.Effect);
                    if (n.Fix is not null)
                    {
                        w.WriteString("fix", n.Fix);
                    }
                    w.WriteBoolean("caution", n.Caution);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            // Pre-render each file's syntax-highlighted lines and mutated snippets in parallel (each file is pure
            // Roslyn lexing), then write the JSON in deterministic order so the test-name table stays stable.
            var rendered = new RenderedFile?[reportable.Count];
            if (reportable.Count > 1)
            {
                Parallel.For(0, reportable.Count, i =>
                {
                    var g = reportable[i];
                    if (sources.TryGetValue(g.Key.File, out var text))
                    {
                        rendered[i] = RenderFile(Rel(g.Key.File, root), text, [.. g], outcome, g.Key.Target);
                    }
                });
            }
            else if (reportable.Count == 1 && sources.TryGetValue(reportable[0].Key.File, out var onlyText))
            {
                var g = reportable[0];
                rendered[0] = RenderFile(Rel(g.Key.File, root), onlyText, [.. g], outcome, g.Key.Target);
            }

            // Each test the mutants name, once: a mutant refers to its tests by their index here, so a name used by
            // a thousand mutants costs its bytes once.
            var names = new TestNameTable(tests);
            w.WriteStartArray("files");
            foreach (var file in rendered)
            {
                if (file is not null)
                {
                    WriteFile(w, file, outcome, coveredBy, names);
                }
            }
            w.WriteEndArray();
            w.WriteStartArray("testNames");
            foreach (var n in names.Names)
            {
                w.WriteStringValue(n);
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }

        var payload = SanitizeForInlineScript(Encoding.UTF8.GetString(ms.ToArray()));
        // One copy of the mark serves both the tab icon and the header logo: base64 for
        // the <link> (no percent-encoding of '#' colours to get wrong) and a JSON string
        // for the app, which splices it into the nav as inline SVG.
        var logo = Asset("logo.svg");
        var logoIcon = Convert.ToBase64String(Encoding.UTF8.GetBytes(logo));
        var logoJs = SanitizeForInlineScript(JsonSerializer.Serialize(logo, JsonOpts));
        return $"""
            <!doctype html><html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>{Esc(title)} · mutato mutation report</title>
            <link rel="icon" href="data:image/svg+xml;base64,{logoIcon}">
            <style>{Asset("report.css")}</style></head>
            <body><div id="app"><noscript>This report is an interactive app and needs JavaScript.
            Use the <code>--json</code> Stryker-schema output for a static pipeline-friendly artifact.</noscript></div>
            <script>window.LOGO={logoJs};</script>
            <script>window.REPORT={payload};</script>
            <script>{SanitizeForInlineScript(Asset("report.js"))}</script>
            <details open hidden ontoggle="{StartScripts}"></details>
            </body></html>
            """;
    }

    /// <summary>
    /// Runs the report's scripts where the page was put in place as markup, which leaves a script element unrun: a
    /// pull request's Artifacts tab does that, though it runs event handlers and the scripts they create. An open
    /// <c>details</c> fires its toggle event once parsed, and the handler swaps each script for a copy, which runs as
    /// it goes in. Where the scripts ran, <c>window.REPORT</c> is set and the handler does nothing.
    /// </summary>
    internal const string StartScripts =
        "if(!window.REPORT){document.querySelectorAll('script:not([type])').forEach(function(o){" +
        "var s=document.createElement('script');s.textContent=o.textContent;o.replaceWith(s)})}";

    private sealed record RenderedFile(
        string RelPath,
        string? Target,
        List<string> Lines,
        List<(Mutant Mutant, (int EndLine, List<string> Lines)? Mutated)> Mutants);

    private static RenderedFile RenderFile(string relPath, string text, List<Mutant> fileMutants,
        RunOutcome outcome, string? target)
    {
        var lineStarts = LineStarts(text);
        var hl = Classify(text);
        var spans = fileMutants
            .Select(m => new MutSpan(
                Pos(lineStarts, text, m.Source!.StartLine, m.Source.StartColumn),
                Math.Max(Pos(lineStarts, text, m.Source.EndLine, m.Source.EndColumn),
                         Pos(lineStarts, text, m.Source.StartLine, m.Source.StartColumn) + 1),
                m, m.Source.StartLine, outcome.StatusOf(m), LeftOut(outcome, m)))
            .OrderBy(x => x.Start).ToList();
        var lines = RenderLines(text, hl, spans);
        var mutants = fileMutants
            .OrderBy(m => m.Source!.StartLine)
            .ThenBy(m => m.Id)
            .Select(m => (m, MutatedLines(text, lineStarts, hl, m, outcome.StatusOf(m), LeftOut(outcome, m))))
            .ToList();
        return new RenderedFile(relPath, target, lines, mutants);
    }

    private static void WriteFile(
        Utf8JsonWriter w, RenderedFile file,
        RunOutcome outcome, IReadOnlyDictionary<int, string[]>? coveredBy, TestNameTable names)
    {
        w.WriteStartObject();
        w.WriteString("path", file.RelPath);
        if (file.Target is not null)
        {
            w.WriteString("target", file.Target);
        }
        w.WriteStartArray("lines");
        foreach (var line in file.Lines)
        {
            w.WriteStringValue(line);
        }
        w.WriteEndArray();

        w.WriteStartArray("mutants");
        foreach (var (m, mutated) in file.Mutants)
        {
            w.WriteStartObject();
            w.WriteNumber("id", m.Id);
            w.WriteString("op", m.Operator);
            w.WriteString("desc", m.Symbol);
            w.WriteString("status", ReportSchema.Status(outcome.StatusOf(m)));
            w.WriteNumber("line", m.Source!.StartLine);
            w.WriteNumber("tests", coveredBy?.GetValueOrDefault(m.Id)?.Length ?? 0);
            if (m.IsData)
            {
                w.WriteBoolean("data", true);
            }
            if (m.Disabled is { } reason)
            {
                w.WriteString("ignored", reason);
            }
            // Left in a warm lane though it only runs on first touch: the app badges it.
            if (outcome.FirstTouchLeftWarm.Contains(m.Id))
            {
                w.WriteBoolean("firstTouch", true);
            }
            if (outcome.IsUnconfirmed(m))
            {
                w.WriteBoolean("unconfirmed", true);
            }
            if (m.Idiom is { } idiom)
            {
                w.WriteString("idiom", idiom);
            }
            // The test that killed it, and covering tests only for survivors — that's the actionable case ("these tests
            // execute the line but don't pin it") and keeps the payload flat on multi-thousand-mutant runs. Both as
            // indexes into the payload's testNames.
            if (outcome.Of(m).KilledBy is { } killer)
            {
                w.WriteNumber("killedBy", names.IndexOf(killer));
            }
            if (outcome.StatusOf(m) == MutantStatus.Survived && coveredBy is not null
                && coveredBy.TryGetValue(m.Id, out var cov) && cov.Length > 0)
            {
                w.WriteStartArray("coveredBy");
                foreach (var t in cov.Take(20))
                {
                    w.WriteNumberValue(names.IndexOf(t));
                }
                w.WriteEndArray();
            }
            if (mutated is { } ml)
            {
                w.WriteNumber("endLine", ml.EndLine);
                w.WriteStartArray("ml");
                foreach (var line in ml.Lines)
                {
                    w.WriteStringValue(line);
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    /// <param name="LeftOut">The class of a mutant left out of the score (<see cref="RunOutcome.LeftOut"/>), marked
    /// apart from the ones that count; null for those.</param>
    private readonly record struct MutSpan(
        int Start,
        int End,
        Mutant M,
        int Line,
        MutantStatus Status,
        string? LeftOut = null);

    private static string? LeftOut(RunOutcome outcome, Mutant m) =>
        outcome.IsUnverified(m) ? "Unverified" : outcome.IsUnconfirmed(m) ? "Unconfirmed" : null;

    /// <summary>A span's status class: the status, or Ignored / Data / Unverified / Unconfirmed for the kinds left out
    /// of the score.</summary>
    private static string Css(MutSpan x) =>
        x.M.Disabled is not null ? "Ignored"
            : x.M.IsData ? "Data" : x.LeftOut ?? ReportSchema.Status(x.Status);

    /// <summary>
    /// Splice the mutant's replacement into the source and return the affected
    /// line range re-highlighted — so the client can swap the *mutated* code in
    /// with identical Roslyn-quality highlighting and no browser-side highlighter.
    /// Only the affected lines are re-lexed (a snippet), not the whole file per
    /// mutant; if the mutation site sits inside a multi-line string/comment token
    /// the snippet would mis-lex, so that (rare) case re-lexes the full file.
    /// </summary>
    private static (int EndLine, List<string> Lines)? MutatedLines(
        string text, List<int> lineStarts, List<HlSpan> hl, Mutant m, MutantStatus status, string? leftOut)
    {
        if (m.Replacement is null)
        {
            return null;
        }

        var src = m.Source!;
        int s = Pos(lineStarts, text, src.StartLine, src.StartColumn);
        int e = Math.Max(Pos(lineStarts, text, src.EndLine, src.EndColumn), s);
        if (e <= s && m.Replacement.Length == 0)
        {
            return null;
        }

        int endLine = src.StartLine + m.Replacement.Count(c => c == '\n');
        int snipStart = lineStarts[Math.Min(src.StartLine, lineStarts.Count) - 1];

        // A multi-line lexical token (raw/verbatim string, block comment) crossing
        // the snippet start makes a snippet-scoped lex wrong — fall back.
        bool crossesToken = hl.Any(x => x.Start < snipStart && x.End > snipStart);

        var pseudo = new MutSpan(s - (crossesToken ? 0 : snipStart),
            s - (crossesToken ? 0 : snipStart) + Math.Max(m.Replacement.Length, 1),
            m, src.StartLine, status, leftOut);
        List<string> lines;
        if (crossesToken)
        {
            var mutated = text[..s] + m.Replacement + text[e..];
            lines = RenderLines(mutated, Classify(mutated), [pseudo]);
            int first = src.StartLine - 1, count = Math.Min(endLine - src.StartLine + 1, lines.Count - first);
            if (first < 0 || count <= 0 || first >= lines.Count)
            {
                return null;
            }

            lines = lines.GetRange(first, count);
        }
        else
        {
            // The mutated snippet runs from the start of StartLine through the rest of the line after e,
            // avoiding copying or scanning the whole file per mutant.
            int tailEnd = text.IndexOf('\n', e);
            if (tailEnd < 0)
            {
                tailEnd = text.Length;
            }
            var snippet = string.Concat(
                text.AsSpan(snipStart, s - snipStart),
                m.Replacement,
                text.AsSpan(e, tailEnd - e));
            lines = RenderLines(snippet, Classify(snippet), [pseudo]);
        }
        return (endLine, lines);
    }

    /// <summary>
    /// Merge lexer classification spans and mutant spans (both absolute char
    /// ranges) and emit one HTML string per source line, segmented at every span
    /// boundary. Mutant spans get a status-classed wrapper (worst status wins on
    /// overlap) and a clickable indicator button right after the span — the hook
    /// the client app uses for apply-this-mutation toggling.
    /// </summary>
    private static List<string> RenderLines(string text, List<HlSpan> hl, List<MutSpan> muts)
    {
        var lineStarts = LineStarts(text);
        var bounds = new SortedSet<int> { 0, text.Length };
        foreach (var s in lineStarts)
        {
            bounds.Add(s);
        }
        foreach (var x in hl)
        {
            bounds.Add(x.Start);
            bounds.Add(x.End);
        }
        foreach (var x in muts)
        {
            bounds.Add(Math.Min(x.Start, text.Length));
            bounds.Add(Math.Min(x.End, text.Length));
        }

        var byEnd = muts.GroupBy(x => Math.Min(x.End, text.Length))
            .ToDictionary(g => g.Key, g => g.ToList());
        var lines = new List<string>();
        var sb = new StringBuilder();

        void Indicators(int pos)
        {
            if (!byEnd.Remove(pos, out var ms)) // consume: a span ending at EOF hits both the boundary pass and the final flush
            {
                return;
            }

            foreach (var x in ms)
            {
                var m = x.M;
                // Survivors only. One button per mutant would turn a dense line into a
                // row of confetti — a file that is entirely killed, or entirely
                // uncovered, says so once in the header rather than at every site.
                // The span's own underline marks the location and clicking it
                // applies the mutation, so nothing is unreachable.
                if (m.IsData || x.Status != MutantStatus.Survived)
                {
                    continue;
                }

                sb.Append($"<button class=\"mi {Css(x)}\" data-m=\"{m.Id}\" data-line=\"{x.Line}\" " +
                          $"title=\"#{m.Id} {Esc(m.Operator)}: {Esc(m.Symbol)} — click to apply\"></button>");
            }
        }

        var b = bounds.Where(x => x <= text.Length).ToList();
        int hi = 0;
        for (int i = 0; i + 1 < b.Count; i++)
        {
            int s = b[i], e = b[i + 1];
            if (s >= text.Length)
            {
                break;
            }

            var seg = text[s..e];
            if (seg.EndsWith('\n'))
            {
                if (seg.Length > 1)
                {
                    EmitSegment(sb, text, s, e - 1, hl, ref hi, muts);
                    Indicators(e - 1);
                }
                lines.Add(sb.ToString());
                sb.Clear();
                continue;
            }
            EmitSegment(sb, text, s, e, hl, ref hi, muts);
            Indicators(e);
        }
        Indicators(text.Length);
        lines.Add(sb.ToString());
        return lines;
    }

    private static void EmitSegment(
        StringBuilder sb, string text, int s, int e, List<HlSpan> hl, ref int hi, List<MutSpan> muts)
    {
        if (e <= s)
        {
            return;
        }

        while (hi < hl.Count && hl[hi].End <= s)
        {
            hi++;
        }

        string cls = hi < hl.Count && hl[hi].Start <= s && hl[hi].End >= e ? hl[hi].Class : "";
        var covering = muts.Where(x => x.Start <= s && x.End >= e).ToList();
        string mcls = "", title = "", data = "";
        if (covering.Count > 0)
        {
            var top = covering.OrderBy(Rank).First(); // worst status wins
            mcls = (cls.Length > 0 ? " " : "") + "mut " + Css(top);
            title = string.Join("&#10;", covering.Select(x =>
                $"#{x.M.Id} {Esc(x.M.Operator)}: {Esc(x.M.Symbol)}"));
            // The span is the click target for "apply this mutation" — killed and
            // data mutants carry no indicator button, so this is how they're reached.
            // Only mutants with a replacement can be applied; hooking up the rest
            // would advertise a click that does nothing (and cost payload bytes).
            // The id alone is enough — the client looks the mutant up to reach its
            // line, and one attribute per span matters at multi-thousand scale.
            var click = covering.Where(x => x.M.Replacement is not null)
                .OrderBy(Rank).FirstOrDefault();
            if (click.M is not null)
            {
                data = $" data-m=\"{click.M.Id}\"";
            }
        }
        if (cls.Length > 0 || mcls.Length > 0)
        {
            sb.Append(
                $"<span class=\"{cls}{mcls}\"{(title.Length > 0 ? $" title=\"{title}\"" : "")}{data}>{Esc(text[s..e])}</span>");
        }
        else
        {
            sb.Append(Esc(text[s..e]));
        }
    }

    private static int Rank(MutSpan x) => x.M.Disabled is not null ? 6 : x.M.IsData ? 5 : x.Status switch
    {
        _ when x.LeftOut is not null => 1,
        MutantStatus.Survived => 0,
        MutantStatus.NoCoverage => 2,
        MutantStatus.Pending => 3,
        _ => 4,
    };

    private readonly record struct HlSpan(int Start, int End, string Class);

    /// <summary>Token-level classification via the Roslyn lexer — no compilation, no workspace.</summary>
    private static List<HlSpan> Classify(string text)
    {
        var tree = CSharpSyntaxTree.ParseText(text);
        var spans = new List<HlSpan>();
        foreach (var tok in tree.GetRoot().DescendantTokens())
        {
            foreach (var tr in tok.LeadingTrivia)
            {
                Trivia(tr, spans);
            }

            var cls = tok.Kind() switch
            {
                SyntaxKind.StringLiteralToken or SyntaxKind.CharacterLiteralToken or
                SyntaxKind.InterpolatedStringTextToken or SyntaxKind.InterpolatedStringStartToken or
                SyntaxKind.InterpolatedStringEndToken or SyntaxKind.InterpolatedVerbatimStringStartToken or
                SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken or
                SyntaxKind.Utf8StringLiteralToken => "st",
                SyntaxKind.NumericLiteralToken => "nm",
                SyntaxKind.IdentifierToken when IsTypePosition(tok) => "ty",
                _ when tok.IsKeyword() || tok.IsContextualKeyword() => "kw",
                _ => "",
            };
            if (cls.Length > 0 && tok.Span.Length > 0)
            {
                spans.Add(new HlSpan(tok.SpanStart, tok.Span.End, cls));
            }

            foreach (var tr in tok.TrailingTrivia)
            {
                Trivia(tr, spans);
            }
        }
        spans.Sort((a, b) => a.Start.CompareTo(b.Start));
        return spans;

        static void Trivia(SyntaxTrivia tr, List<HlSpan> spans)
        {
            var c = tr.Kind() switch
            {
                SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia or
                SyntaxKind.SingleLineDocumentationCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia => "cm",
                _ when tr.IsDirective => "pp",
                _ => "",
            };
            if (c.Length > 0 && tr.Span.Length > 0)
            {
                spans.Add(new HlSpan(tr.SpanStart, tr.Span.End, c));
            }
        }

        static bool IsTypePosition(SyntaxToken tok) => tok.Parent switch
        {
            BaseTypeDeclarationSyntax or MethodDeclarationSyntax or ConstructorDeclarationSyntax => true,
            IdentifierNameSyntax
            {
                Parent: ObjectCreationExpressionSyntax or BaseTypeSyntax or TypeArgumentListSyntax
            } => true,
            GenericNameSyntax
            {
                Parent: ObjectCreationExpressionSyntax or BaseTypeSyntax or TypeArgumentListSyntax
            } => true,
            _ => false,
        };
    }

    private static List<int> LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                starts.Add(i + 1);
            }
        }

        return starts;
    }

    private static int Pos(List<int> lineStarts, string text, int line, int col) =>
        Math.Clamp((line - 1 < lineStarts.Count ? lineStarts[line - 1] : text.Length) + col - 1, 0, text.Length);

    /// <summary>
    /// Coverage maps hold host test *uids* (MTP uids interleave U+001F and dotted
    /// numeric hierarchy indices like "Ns.Class.1.1.Method.1.1.0"). For display,
    /// drop control separators and all-numeric dotted segments — C# member names
    /// can't be purely numeric, so real name parts always survive.
    /// </summary>
    /// <summary>The payload's test names, each once, in the order the mutants first name them.</summary>
    private sealed class TestNameTable(ReportTests tests)
    {
        private readonly Dictionary<string, int> indexOf = new(StringComparer.Ordinal);

        public List<string> Names
        {
            get;
        } = [];

        public int IndexOf(string id)
        {
            var name = tests.NameOf(id);
            if (!indexOf.TryGetValue(name, out var i))
            {
                indexOf[name] = i = Names.Count;
                Names.Add(name);
            }
            return i;
        }
    }

    private static string CommonRoot(IEnumerable<string> paths)
    {
        string? root = null;
        foreach (var dir in paths.Select(p => Path.GetDirectoryName(p) ?? ""))
        {
            if (root is null)
            {
                root = dir;
                continue;
            }
            while (root.Length > 0 && !(dir + Path.DirectorySeparatorChar)
                    .StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                root = Path.GetDirectoryName(root) ?? "";
            }
        }
        return root ?? "";
    }

    private static string Rel(string path, string root) =>
        root.Length > 0 && path.StartsWith(root, StringComparison.Ordinal)
            ? path[root.Length..]
                .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Replace('\\', '/')
            : Path.GetFileName(path);

    /// <summary>
    /// Inline-script strings are read by the browser's JS parser, not a JSON reader, so
    /// the default HTML-safe escaping of angle brackets only bloats them (and would leave
    /// the markup unreadable); SanitizeForInlineScript is what keeps them from closing
    /// the shell's tags. Matches the writer options used for the report payload.
    /// </summary>
    private static readonly JsonSerializerOptions JsonOpts =
        new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Neutralize the two byte sequences that can terminate or corrupt an inline
    /// &lt;script&gt; block. Both only ever occur inside string/regex content, where
    /// the escaped forms are equivalent ("!" is JSON- and JS-valid for "!").
    /// </summary>
    private static string SanitizeForInlineScript(string s) =>
        s.Replace("<!--", "<\\u0021--").Replace("</", "<\\/");

    private static string Esc(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private static string Asset(string name)
    {
        using var stream = typeof(HtmlReport).Assembly
            .GetManifestResourceStream($"Mutato.Cli.Assets.{name}")
            ?? throw new InvalidOperationException($"embedded asset missing: {name}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string ToolVersion()
    {
        var v = typeof(HtmlReport).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        int plus = v.IndexOf('+');
        return "mutato " + (plus > 0 ? v[..plus] : v);
    }
}
