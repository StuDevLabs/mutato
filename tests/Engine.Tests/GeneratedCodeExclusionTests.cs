namespace Engine.Tests;

/// <summary>
/// Generated-code exclusion. Generated source is third-party-like — its intricacies belong
/// to its generator's own suite, and mutating source-you-own is the consistent stance, so
/// generated mutants don't drown the real score. By default the wrapper skips a file when its name carries a generated
/// suffix (`.g.cs` here) OR it opens with an &lt;auto-generated&gt; header that names its generator (Legacy.cs);
/// `--include-generated` brings them back. A bare `// &lt;auto-generated/&gt;` on hand-written source (Bundled.cs, a
/// source-package idiom) is mutated. A NuGet package's content file (Shortcuts.cs) is compiled but never
/// mutated, whatever the flags: the fixture's nuget-packages/ folder stands in for the global packages folder.
/// A hand-written type marked [ExcludeFromCodeCoverage] (Excluded.cs) is compiled unmutated too, and the run counts it,
/// as it counts the files --exclude-files leaves out.
/// </summary>
[NotInParallel("fixture:GeneratedCodeExclusion")]
public class GeneratedCodeExclusionTests
{
    const string Target = "GeneratedCodeExclusion/GeneratedCodeExclusion.csproj";
    const string Tests = "GeneratedCodeExclusion.Tests/GeneratedCodeExclusion.Tests.csproj";

    // These are catalog-membership assertions (which FILES contribute mutants), so a
    // plain full run suffices; an invariant-A parity wrap (pristine build + two standalone
    // reruns per test) would add nothing to what they pin.
    private static (ProcResult Mutate, List<ReportMutant> Rows) Run(params string[] extraArgs)
    {
        Harness.CleanFixture("GeneratedCodeExclusion");
        var fx = Harness.Fixture("GeneratedCodeExclusion");
        var report = Path.Combine(Harness.ScratchDir("generated-exclusion"), "report.json");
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

    private static async Task AssertRan(ProcResult mutate)
    {
        await Assert.That(mutate.TimedOut).IsFalse().Because("mutato timed out:\n" + mutate.Merged);
        await Assert.That(mutate.ExitCode).IsEqualTo(0).Because(
            $"full run exited {mutate.ExitCode} (0 = completed):\n" + mutate.Merged);
        await Assert.That(mutate.StdOut).Contains("baseline green");
    }

    [Test]
    public async Task Generated_files_are_skipped_by_default()
    {
        var (mutate, rows) = Run();
        await AssertRan(mutate);

        // The hand-written files are still mutated, the one with a bare marker included.
        await Assert.That(rows).Contains(m => m.File == "Calc.cs" && m.Mutato == "Arithmetic");
        await Assert.That(rows).Contains(m => m.File == "Bundled.cs");
        // Neither generated file contributes a single mutant.
        await Assert.That(rows).DoesNotContain(m => m.File == "Widgets.g.cs");
        await Assert.That(rows).DoesNotContain(m => m.File == "Legacy.cs");
        // …and the run summary says so (suffix + header = 2 files).
        await Assert.That(mutate.StdOut).Contains("skipped 2 generated file(s)");
        // The package's file is compiled (the tests call it) but contributes no mutants, and the summary names it.
        await Assert.That(rows).DoesNotContain(m => m.File == "Shortcuts.cs");
        await Assert.That(mutate.StdOut)
            .Contains("skipped 1 file from NuGet packages (Vendored.Shortcuts): compiled, not mutated");
        await Assert.That(rows).DoesNotContain(m => m.File == "Excluded.cs");
        await Assert.That(mutate.StdOut).Contains("not mutated: 1 type excluded by [ExcludeFromCodeCoverage]");
    }

    [Test]
    public async Task Include_generated_mutates_them()
    {
        var (mutate, rows) = Run("--include-generated");
        await AssertRan(mutate);

        // Both detection signals are overridden: suffix (Widgets.g.cs) and header (Legacy.cs).
        await Assert.That(rows).Contains(m => m.File == "Widgets.g.cs" && m.Mutato == "Arithmetic");
        await Assert.That(rows).Contains(m => m.File == "Legacy.cs");
        await Assert.That(rows).Contains(m => m.File == "Calc.cs");
        // No skip line when nothing is excluded.
        await Assert.That(mutate.StdOut).DoesNotContain("generated file(s)");
        // Package sources are not generated code: --include-generated leaves them out still.
        await Assert.That(rows).DoesNotContain(m => m.File == "Shortcuts.cs");
    }

    [Test]
    public async Task A_build_left_with_no_mutants_stops_before_the_baseline()
    {
        // The only file in scope is generated: the run says so, names the flag, and never starts the suite. The
        // count is of the generated files in scope (Widgets.g.cs), not the target's (Legacy.cs is outside --files).
        var (mutate, rows) = Run("--files", "Widgets.g.cs");

        await Assert.That(mutate.TimedOut).IsFalse().Because("mutato timed out:\n" + mutate.Merged);
        await Assert.That(mutate.ExitCode).IsEqualTo(0).Because(mutate.Merged);
        await Assert.That(mutate.Merged).Contains(
            "no mutants in Widgets.g.cs after skipping 1 generated file(s): pass --include-generated to mutate them");
        await Assert.That(mutate.Merged).DoesNotContain("baseline green");
        await Assert.That(mutate.Merged).Contains("stops before the baseline");
        await Assert.That(rows).IsEmpty();
    }

    [Test]
    public async Task A_run_the_attribute_empties_says_so()
    {
        var (mutate, rows) = Run("--files", "Excluded.cs");

        await Assert.That(mutate.TimedOut).IsFalse().Because("mutato timed out:\n" + mutate.Merged);
        await Assert.That(mutate.ExitCode).IsEqualTo(0).Because(mutate.Merged);
        await Assert.That(mutate.Merged).Contains(
            "no mutants in Excluded.cs: 1 type excluded by [ExcludeFromCodeCoverage] — nothing to mutate");
        await Assert.That(mutate.Merged).DoesNotContain("baseline green");
        await Assert.That(rows).IsEmpty();
    }

    [Test]
    public async Task Exclude_files_wins_over_include_generated_and_is_counted()
    {
        var (mutate, rows) = Run("--include-generated", "--exclude-files", "*.g.cs", "--exclude-files", "Calc.cs");
        await AssertRan(mutate);

        await Assert.That(rows).DoesNotContain(m => m.File == "Widgets.g.cs");
        await Assert.That(rows).DoesNotContain(m => m.File == "Calc.cs");
        // --include-generated still brings back the generated file no exclusion names.
        await Assert.That(rows).Contains(m => m.File == "Legacy.cs");
        await Assert.That(rows).Contains(m => m.File == "Bundled.cs");
        await Assert.That(mutate.StdOut).Contains(
            "not mutated: 1 type excluded by [ExcludeFromCodeCoverage]; 2 files excluded by exclude-files");
    }

    [Test]
    public async Task A_run_exclude_files_empties_says_so()
    {
        var (mutate, rows) = Run("--files", "Calc.cs", "--exclude-files", "Calc.cs");

        await Assert.That(mutate.TimedOut).IsFalse().Because("mutato timed out:\n" + mutate.Merged);
        await Assert.That(mutate.ExitCode).IsEqualTo(0).Because(mutate.Merged);
        await Assert.That(mutate.Merged).Contains(
            "no mutants in Calc.cs: 1 file excluded by exclude-files — nothing to mutate");
        await Assert.That(mutate.Merged).DoesNotContain("baseline green");
        await Assert.That(rows).IsEmpty();
    }
}
