namespace Engine.Tests;

/// <summary>
/// Selectors through the whole wire (ADR 0005): csc-mutato records what the compile declares, and the CLI stops a run
/// whose <c>--filter</c> or <c>--files</c> entry names nothing before the baseline, with exit 1 and the nearest
/// names; a line range on <c>--files</c> takes only the mutants on those lines. The fixture's Calc.cs has its mutants
/// on line 7, Bundled.cs on line 12.
/// </summary>
[NotInParallel("fixture:GeneratedCodeExclusion")]
public class ScopeSelectorTests
{
    const string Target = "GeneratedCodeExclusion/GeneratedCodeExclusion.csproj";
    const string Tests = "GeneratedCodeExclusion.Tests/GeneratedCodeExclusion.Tests.csproj";

    private static (ProcResult Mutate, List<ReportMutant> Rows) Run(params string[] extraArgs)
    {
        Harness.CleanFixture("GeneratedCodeExclusion");
        var fx = Harness.Fixture("GeneratedCodeExclusion");
        var report = Path.Combine(Harness.ScratchDir("scope-selectors"), "report.json");
        File.Delete(report);
        var args = new List<string>
        {
            "--project",
            Path.Combine(fx, Target),
            "--test-project",
            Path.Combine(fx, Tests),
            "--json",
            report,
            "--workers",
            "2",
        };
        args.AddRange(extraArgs);
        var mutate = Harness.Mutate("GeneratedCodeExclusion", args.ToArray());
        return (mutate, File.Exists(report) ? Harness.ParseReport(report) : []);
    }

    [Test]
    public async Task A_filter_entry_that_names_nothing_stops_the_run_and_suggests_the_type()
    {
        var (mutate, rows) = Run("--filter", "GeneratedCodeExclusion.Calc,GeneratedCodeExclusion.Clac");

        await Assert.That(mutate.TimedOut).IsFalse().Because("mutato timed out:\n" + mutate.Merged);
        await Assert.That(mutate.ExitCode).IsEqualTo(1).Because(mutate.Merged);
        await Assert.That(mutate.Merged).Contains(
            "--filter entry 'GeneratedCodeExclusion.Clac' names no type, namespace or member in GeneratedCodeExclusion. "
            + "Did you mean GeneratedCodeExclusion.Calc?");
        await Assert.That(mutate.Merged).DoesNotContain("baseline green");
        await Assert.That(rows).IsEmpty();
    }

    [Test]
    public async Task A_files_entry_that_matches_no_file_stops_the_run()
    {
        var (mutate, _) = Run("--files", "Nope*.cs,Calc.cs");

        await Assert.That(mutate.ExitCode).IsEqualTo(1).Because(mutate.Merged);
        await Assert.That(mutate.Merged).Contains(
            "--files entry 'Nope*.cs' matches no source file of GeneratedCodeExclusion.");
        await Assert.That(mutate.Merged).DoesNotContain("baseline green");
    }

    [Test]
    public async Task A_line_range_takes_only_the_mutants_on_its_lines()
    {
        var (mutate, rows) = Run("--files", "Calc.cs:7,Bundled.cs:1-5");

        await Assert.That(mutate.ExitCode).IsEqualTo(0).Because(mutate.Merged);
        await Assert.That(mutate.StdOut).Contains("baseline green");
        await Assert.That(rows).IsNotEmpty();
        await Assert.That(rows.All(r => r is { File: "Calc.cs", Line: 7 })).IsTrue()
            .Because(string.Join("\n", rows));
    }

    [Test]
    public async Task A_range_with_no_mutant_on_it_is_an_empty_scope_not_a_miss()
    {
        var (mutate, rows) = Run("--files", "Bundled.cs:1-5");

        await Assert.That(mutate.ExitCode).IsEqualTo(0).Because(mutate.Merged);
        await Assert.That(mutate.Merged).Contains("no mutants in Bundled.cs:1-5");
        await Assert.That(mutate.Merged).DoesNotContain("baseline green");
        await Assert.That(rows).IsEmpty();
    }

    [Test]
    public async Task A_range_past_the_end_of_the_file_is_a_miss()
    {
        var (mutate, _) = Run("--files", "Calc.cs:40-50");

        await Assert.That(mutate.ExitCode).IsEqualTo(1).Because(mutate.Merged);
        await Assert.That(mutate.Merged).Contains("starts past the end of every file it matches");
    }
}
