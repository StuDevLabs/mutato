using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mutato.Cli;
using Mutato.Cli.Model;
using Mutato.Cli.Records;
using Mutato.Cli.Verdicts;
using TUnit.Assertions.Enums;

namespace Cli.Tests;

/// <summary>
/// The report starts where its page is put in place as markup, as a pull request's Artifacts tab does: its script
/// elements don't run there, but an open <c>details</c> element's toggle handler does, and swaps them for copies that
/// run.
/// </summary>
public class HtmlReportStartTests
{
    [Test]
    public async Task The_starter_follows_every_script_and_stays_inside_its_attribute()
    {
        var html = HtmlReport.Render(new VerdictLedger().Snapshot([]), "Calc.dll", TimeProvider.System);

        var starter = html.IndexOf($"<details open hidden ontoggle=\"{HtmlReport.StartScripts}\"></details>",
            StringComparison.Ordinal);
        await Assert.That(starter).IsGreaterThan(html.LastIndexOf("</script>", StringComparison.Ordinal));
        await Assert.That(HtmlReport.StartScripts).DoesNotContain("\"").And.DoesNotContain("&");
        await Assert.That(HtmlReport.StartScripts).StartsWith("if(!window.REPORT)");
    }

    [Test]
    public async Task Multi_file_render_preserves_order_and_mutated_line_snippets()
    {
        var dir = Directory.CreateTempSubdirectory("mutato-html-render-").FullName;
        try
        {
            var fileA = Path.Combine(dir, "A.cs");
            var fileB = Path.Combine(dir, "B.cs");
            File.WriteAllText(fileA, "class A\n{\n    int F(int x) => x + 1;\n    string S() => @\"line1\nline2\";\n}");
            File.WriteAllText(fileB, "class B\n{\n    bool G(int x) => x == 0;\n}");

            var m1 = new Mutant
            {
                Id = 1,
                DeclaringType = "A",
                MethodName = "F",
                Operator = "Arithmetic",
                Symbol = "+ -> -",
                Replacement = "-",
                Source = new SourceInfo(fileA, 3, 23, 3, 24, "    int F(int x) => x + 1;"),
            };
            var m2 = new Mutant
            {
                Id = 2,
                DeclaringType = "A",
                MethodName = "F",
                Operator = "Statement",
                Symbol = "x + 1 -> x\n+ 2",
                Replacement = "x\n+ 2",
                Source = new SourceInfo(fileA, 3, 21, 3, 26, "    int F(int x) => x + 1;"),
            };
            var m3 = new Mutant
            {
                Id = 3,
                DeclaringType = "A",
                MethodName = "S",
                Operator = "String",
                Symbol = "line2 -> x",
                Replacement = "x",
                Source = new SourceInfo(fileA, 5, 1, 5, 6, "line2\";"),
            };
            var m4 = new Mutant
            {
                Id = 4,
                DeclaringType = "B",
                MethodName = "G",
                Operator = "Equality",
                Symbol = "== -> !=",
                Replacement = "!=",
                Source = new SourceInfo(fileB, 3, 24, 3, 26, "    bool G(int x) => x == 0;"),
            };

            var ledger = new VerdictLedger();
            ledger.Record(1, MutantStatus.Killed, killedBy: "T1");
            ledger.Record(2, MutantStatus.Survived);
            ledger.Record(3, MutantStatus.Killed, killedBy: "T2");
            ledger.Record(4, MutantStatus.Survived);
            var outcome = ledger.Snapshot([m1, m2, m3, m4]);

            var html = HtmlReport.Render(outcome, "Sample.dll", TimeProvider.System);
            using var doc = ScoreSummaryTests.Payload(html);
            var files = doc.RootElement.GetProperty("files");
            await Assert.That(files.GetArrayLength()).IsEqualTo(2);
            await Assert.That(files[0].GetProperty("path").GetString()).IsEqualTo("A.cs");
            await Assert.That(files[1].GetProperty("path").GetString()).IsEqualTo("B.cs");

            var aMutants = files[0].GetProperty("mutants");
            await Assert.That(aMutants[0].GetProperty("endLine").GetInt32()).IsEqualTo(3);
            await Assert.That(VisibleLines(aMutants[0])).IsEquivalentTo(
                new[] { "    int F(int x) => x - 1;" },
                CollectionOrdering.Matching);

            await Assert.That(aMutants[1].GetProperty("endLine").GetInt32()).IsEqualTo(4);
            await Assert.That(VisibleLines(aMutants[1])).IsEquivalentTo(
                new[] { "    int F(int x) => x", "+ 2;" },
                CollectionOrdering.Matching);

            // Multi-line verbatim string crossing snippet start falls back cleanly to full-file lexing.
            await Assert.That(aMutants[2].GetProperty("endLine").GetInt32()).IsEqualTo(5);
            await Assert.That(VisibleLines(aMutants[2])).IsEquivalentTo(
                new[] { "x\";" },
                CollectionOrdering.Matching);

            var bMutants = files[1].GetProperty("mutants");
            await Assert.That(bMutants[0].GetProperty("endLine").GetInt32()).IsEqualTo(3);
            await Assert.That(VisibleLines(bMutants[0])).IsEquivalentTo(
                new[] { "    bool G(int x) => x != 0;" },
                CollectionOrdering.Matching);

            // Test names remain in deterministic file/mutant order.
            var testNames = doc
                .RootElement
                .GetProperty("testNames")
                .EnumerateArray()
                .Select(e => e.GetString()!)
                .ToList();
            await Assert.That(testNames).IsEquivalentTo(new[] { "T1", "T2" }, CollectionOrdering.Matching);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static List<string> VisibleLines(JsonElement mutant) =>
        mutant
            .GetProperty("ml")
            .EnumerateArray()
            .Select(line => WebUtility.HtmlDecode(Regex.Replace(line.GetString()!, "<[^>]+>", "")))
            .ToList();
}
