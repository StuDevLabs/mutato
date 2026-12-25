using Jint;

namespace Cli.Tests;

/// <summary>
/// The HTML report's summary page, as its script draws it: it says every covered mutant was killed only of a run that
/// decided every mutant and gives a score.
/// </summary>
public class HtmlReportSummaryTests
{
    private const string AllKilled = "every covered mutant was killed";

    readonly string dir = Directory.CreateTempSubdirectory("mutato-html-summary-").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    [Test]
    public async Task A_run_whose_every_mutant_was_killed_says_so()
    {
        await Assert.That(SummaryPage(Outcome(killed: 2, pending: 0))).Contains(AllKilled);
    }

    [Test]
    public async Task A_run_that_gives_no_score_does_not_say_every_mutant_was_killed()
    {
        var page = SummaryPage(Outcome(killed: 2, pending: 0), noScore: RunSummary.SystemicNoteFor(2));

        await Assert.That(page).DoesNotContain(AllKilled);
        await Assert.That(page).Contains("No score: all 2 warm run(s) were hard-killed with no test running");
    }

    [Test]
    public async Task An_interrupted_run_with_no_survivors_does_not_say_every_mutant_was_killed()
    {
        var page = SummaryPage(Outcome(killed: 2, pending: 3));

        await Assert.That(page).DoesNotContain(AllKilled);
        await Assert.That(page).Contains("<b>3 mutants got no verdict</b>: these results are partial.");
    }

    [Test]
    public async Task A_run_with_nothing_to_mutate_shows_only_that()
    {
        var html = HtmlReport.Render(RunOutcome.Empty, "Calc.dll", TimeProvider.System, noScore: "none in scope",
            nothingToMutate: true);

        var page = Drawn(html);
        await Assert.That(page).Contains("<b>Nothing to mutate</b>: none in scope.");
        await Assert.That(page).DoesNotContain("None in scope");
    }

    private RunOutcome Outcome(int killed, int pending)
    {
        var file = Path.Combine(dir, "Calc.cs");
        File.WriteAllText(file, "class Calc { int Add(int a, int b) => a + b; }\n");
        var ledger = new VerdictLedger();
        for (var id = 1; id <= killed; id++)
        {
            ledger.Record(id, MutantStatus.Killed);
        }
        return ledger.Snapshot([.. Enumerable.Range(1, killed + pending).Select(id => new Mutant
            {
                Id = id,
                DeclaringType = "Calc",
                MethodName = "Add",
                Operator = "Arithmetic",
                Symbol = "+ -> -",
                Replacement = "a - b",
                Source = new SourceInfo(file, 1, 39, 1, 44, "class Calc { int Add(int a, int b) => a + b; }"),
            })]);
    }

    private static string SummaryPage(RunOutcome outcome, string? noScore = null) =>
        Drawn(HtmlReport.Render(outcome, "Calc.dll", TimeProvider.System, noScore: noScore));

    // What the report's script puts in <main>, over a page of elements that only hold what is put in them.
    private static string Drawn(string html)
    {
        var engine = new Engine();
        engine.Execute("""
            var elements = {};
            var element = () => ({ innerHTML: "", addEventListener() {}, before() {} });
            var window = this;
            var document = {
              getElementById: id => elements[id] ??= element(),
              createElement: element,
              querySelectorAll: () => [],
              addEventListener() {},
            };
            var requestAnimationFrame = () => {};
            """);
        const string open = "<script>", close = "</script>";
        for (var at = html.IndexOf(open, StringComparison.Ordinal); at >= 0; at = html.IndexOf(
            open,
            at,
            StringComparison.Ordinal))
        {
            at += open.Length;
            engine.Execute(html[at..html.IndexOf(close, at, StringComparison.Ordinal)]);
        }
        return engine.Evaluate("elements.main.innerHTML").AsString();
    }
}
