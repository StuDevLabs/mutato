using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The surviving mutants as GitHub Actions warning annotations: one per line with any, on the file's path in the
/// repository, at most ten, and a notice for the rest.
/// </summary>
public class SurvivorAnnotationsTests
{
    private static readonly string Workspace = Path.Combine(Path.GetTempPath(), "ws");

    private static readonly GitHubActionsRun Gh = new(
        StepSummary: null, RuntimeToken: null, ResultsUrl: null, ServerUrl: "https://github.com",
        Repository: "acme/calc", RunId: "42", Sha: "abc123", Workspace: Workspace);

    private static Mutant Sourced(int id, string file, int line, int column = 16, string span = "a + b",
        string replacement = "a - b", string op = "Arithmetic") => new()
    {
        Id = id,
        DeclaringType = "Calc",
        MethodName = "Add",
        Operator = op,
        Symbol = "+  ->  -",
        Replacement = replacement,
        Source = new SourceInfo(Path.IsPathRooted(file) ? file : Path.Combine(Workspace, file), line, column, line,
            column + span.Length, new string(' ', column - 1) + span + ";"),
    };

    private static RunOutcome Outcome(params (Mutant M, MutantStatus Status)[] mutants)
    {
        var ledger = new VerdictLedger();
        foreach (var (m, status) in mutants)
        {
            ledger.Record(m.Id, status);
        }

        return ledger.Snapshot([.. mutants.Select(x => x.M)]);
    }

    [Test]
    public async Task Each_line_with_survivors_gets_one_warning_listing_its_changes()
    {
        var commands = SurvivorAnnotations.Commands(Outcome(
            (Sourced(1, "src/Calc.cs", 12, span: "qty > 10", replacement: "qty >= 10", op: "Comparison"),
                MutantStatus.Survived),
            (Sourced(2, "src/Calc.cs", 10), MutantStatus.Survived),
            (Sourced(3, "src/Calc.cs", 12, column: 3, span: "Log()", replacement: ""), MutantStatus.Survived),
            (Sourced(4, "src/Calc.cs", 11), MutantStatus.Killed)), Gh);

        await Assert.That(string.Join('\n', commands)).IsEqualTo(string.Join('\n',
            "::warning file=src/Calc.cs,line=10,title=Surviving mutant::a + b → a - b (Arithmetic)%0ANo test failed with this change.",
            "::warning file=src/Calc.cs,line=12,title=2 surviving mutants::Log() removed (Arithmetic)%0Aqty > 10 → qty >= 10 (Comparison)%0ANo test failed with any of these changes."));
    }

    [Test]
    public async Task A_file_outside_the_workspace_is_not_annotated()
    {
        var outside = Path.Combine(Path.GetTempPath(), "elsewhere", "Gen.cs");

        await Assert.That(SurvivorAnnotations.Commands(Outcome((Sourced(1, outside, 3), MutantStatus.Survived)), Gh))
            .IsEmpty();
    }

    [Test]
    public async Task Past_ten_lines_a_notice_says_where_the_rest_are()
    {
        var commands = SurvivorAnnotations.Commands(Outcome([
            .. Enumerable.Range(1, 12).Select(i => (Sourced(i, "src/Calc.cs", i), MutantStatus.Survived))
        ]), Gh);

        await Assert.That(commands.Count(c => c.StartsWith("::warning ", StringComparison.Ordinal)))
            .IsEqualTo(SurvivorAnnotations.MaxWarnings);
        await Assert.That(commands[^1]).IsEqualTo(
            "::notice title=Mutato::2 more lines with surviving mutants: see the job summary and the HTML report.");
    }

    [Test]
    public async Task What_would_end_the_command_early_is_escaped()
    {
        var command = SurvivorAnnotations.Commands(Outcome(
            (Sourced(1, "src/a,b:c.cs", 1, span: "x % 2", replacement: "x * 2"), MutantStatus.Survived)), Gh).Single();

        await Assert.That(command).StartsWith("::warning file=src/a%2Cb%3Ac.cs,line=1,");
        await Assert.That(command).Contains("::x %25 2 → x * 2 (Arithmetic)%0A");
    }
}
