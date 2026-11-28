using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Engine.Tests;

/// <summary>
/// The self-contained HTML report (E32 V4 hybrid). Black-box like everything else
/// in this harness: run the CLI on the KnownVerdicts fixture (which forces
/// survivors + kills + no-coverage by design) and assert on the emitted file —
/// single self-contained document, an embedded JSON payload that actually parses,
/// prehighlighted lines, per-mutant mutated-line HTML, and survivor test names.
/// </summary>
[NotInParallel("fixture-copy:HtmlReport")]
public class HtmlReportTests
{
    [Test]
    public async Task Html_report_is_self_contained_with_a_parsable_hybrid_payload()
    {
        // Scratch copy -> own parallel lane off the shared KnownVerdicts tree.
        var fx = Harness.CopyFixture("KnownVerdicts", "html-report-fixture");
        var html = Path.Combine(Harness.ScratchDir("html-report"), "report.html");

        var r = Harness.MutateIn(fx,
            "--project", Path.Combine(fx, "KnownVerdicts", "KnownVerdicts.csproj"),
            "--tests-project", Path.Combine(fx, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj"),
            "--html", html,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(File.Exists(html)).IsTrue().Because("no HTML report (exit " + r.ExitCode + "):\n" + r.Merged);

        var doc = File.ReadAllText(html);

        // Single self-contained blob: inline style + script, no external references
        // (the GHA artifact viewer serves exactly one file — a src/href would be dead).
        await Assert.That(doc).Contains("<style>");
        await Assert.That(doc).Contains("window.REPORT=");
        await Assert.That(doc.Contains("<script src", StringComparison.OrdinalIgnoreCase)).IsFalse();
        // The only <link> the shell emits is the inlined data: favicon; a stylesheet or a
        // remote icon href would be a dead reference in a one-blob artifact viewer.
        foreach (Match link in Regex.Matches(doc, "<link[^>]*>", RegexOptions.IgnoreCase))
        {
            await Assert.That(link.Value).Contains("href=\"data:");
        }

        // The brand mark rides inline too (same artwork as the site's favicon.svg), so
        // the header renders a logo rather than an empty box.
        await Assert.That(doc).Contains("window.LOGO=\"<svg");

        // The payload must survive inline-<script> embedding: no literal "</" outside
        // the shell's own tags, and the JSON must parse after extraction.
        int start = doc.IndexOf("window.REPORT=", StringComparison.Ordinal) + "window.REPORT=".Length;
        int end = doc.IndexOf(";</script>", start, StringComparison.Ordinal);
        await Assert.That(end > start).IsTrue().Because("payload script block not found");
        var payload = JsonNode.Parse(doc[start..end])!;

        var files = payload["files"]!.AsArray();
        await Assert.That(files.Count > 0).IsTrue().Because("payload has no files");

        var mutants = files.SelectMany(f => f!["mutants"]!.AsArray()).Select(m => m!).ToList();
        var statuses = mutants.Select(m => m["status"]!.GetValue<string>()).ToHashSet();
        await Assert
            .That(statuses.Contains("Survived"))
            .IsTrue()
            .Because("fixture forces survivors; payload lost them");
        await Assert.That(statuses.Contains("Killed")).IsTrue();

        foreach (var f in files)
        {
            var lines = f!["lines"]!.AsArray();
            await Assert.That(lines.Count > 0).IsTrue().Because($"{f["path"]} shipped no source lines");
        }

        // Prehighlighted source: Roslyn token classes and mutant span markers are in
        // the line HTML; survivors carry a clickable ⚠ indicator.
        var allLines = string.Join(
            "\n",
            files.SelectMany(f => f!["lines"]!.AsArray()).Select(l => l!.GetValue<string>()));
        await Assert.That(allLines).Contains("class=\"kw");
        await Assert.That(allLines).Contains("mut Survived");
        await Assert.That(allLines).Contains("mi Survived");

        // Indicator buttons are survivors-only: one per killed mutant turned a dense
        // line into confetti. Every mutant span instead carries the data-m hook, so
        // the highlighted code itself is the "apply this mutation" click target.
        await Assert.That(allLines.Contains("mi Killed", StringComparison.Ordinal)).IsFalse()
            .Because("killed mutants must not decorate the code with indicator buttons");
        await Assert.That(Regex.IsMatch(allLines, "class=\"[^\"]*mut Killed[^\"]*\"[^>]*data-m=")).IsTrue()
            .Because("killed spans have no indicator button — they must stay clickable");

        // The toggle payload: every mutant with a replacement ships its mutated
        // line(s), prehighlighted, plus the range they substitute.
        var withMl = mutants.Where(m => m["ml"] is not null).ToList();
        await Assert
            .That(withMl.Count > 0)
            .IsTrue()
            .Because("no mutant shipped mutated lines — toggling would be inert");
        foreach (var m in withMl)
        {
            await Assert.That(m["endLine"] is not null).IsTrue().Because("ml without endLine");
            await Assert.That(m["ml"]!.AsArray().Count > 0).IsTrue();
        }

        // Survivors name the tests that covered-but-missed them (the actionable bit), and kills the test that scored
        // them: indexes into the payload's one table of names (#646).
        var names = payload["testNames"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        await Assert.That(mutants.Any(m =>
            m["status"]!.GetValue<string>() == "Survived" && m["coveredBy"] is JsonArray { Count: > 0 })).IsTrue()
            .Because("no survivor carries coveredBy test names");
        await Assert.That(mutants.Any(m => m["killedBy"] is not null)).IsTrue().Because("no kill names its test");
        var shown = mutants.SelectMany(m => (m["coveredBy"]?.AsArray() ?? []).Append(m["killedBy"]))
            .OfType<JsonNode>().Select(i => names[i.GetValue<int>()]).ToList();
        await Assert.That(
                shown.Where(n => !n.StartsWith("KnownVerdicts.Tests.VerdictsTests.", StringComparison.Ordinal)))
            .IsEmpty();

        // Survivors by design -> still exit 0 (#394) with the HTML path on.
        await Assert.That(r.ExitCode).IsEqualTo(0);
    }
}
