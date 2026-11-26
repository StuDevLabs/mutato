namespace Engine.Tests;

/// <summary>
/// Several targets, one suite (ADR 0002, #630). TwoTargets.Tests reaches Core only through Extras, and both are
/// targets of one run: one build instruments both, each target's ids follow the one before's, and the report covers
/// both under one score with a line for each. Then a run of Extras alone finds Core still woven from the run before and
/// compiles it plain, so its mutants can't answer to Extras' ids (#628).
/// </summary>
[NotInParallel("fixture:TwoTargets")]
public class TwoTargetsTests
{
    [Test]
    public async Task One_run_scores_both_targets_with_ids_kept_apart()
    {
        Harness.CleanFixture("TwoTargets");
        var scratch = Harness.ScratchDir("two-targets");
        var report = Path.Combine(scratch, "report.json");
        var history = Path.Combine(scratch, "history");
        var fx = Harness.Fixture("TwoTargets");
        var core = Path.Combine(fx, "Core", "Core.csproj");
        var extras = Path.Combine(fx, "Extras", "Extras.csproj");
        var testsProject = Path.Combine(fx, "TwoTargets.Tests", "TwoTargets.Tests.csproj");

        // Extras first on the command line: the run orders its targets by path, whatever order they're given in.
        var r = Harness.Mutate("TwoTargets",
            "--project", extras, "--project", core,
            "--tests-project", testsProject,
            "--json", report, "--history", history, "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(File.Exists(report)).IsTrue()
            .Because($"no JSON report (exit {r.ExitCode}):\n{r.Merged}");
        var nodes = Harness.ReportMutantNodes(report);
        var mutants = Harness.ParseReport(report);
        var ids = nodes.Select(n => int.Parse(n["id"]!.GetValue<string>())).ToList();

        // Both targets' mutants, under ids that never repeat and run unbroken from 1: Core's, then Extras'.
        await Assert.That(mutants.Any(m => m.File.EndsWith("Calc.cs"))).IsTrue().Because(r.Merged);
        await Assert.That(mutants.Any(m => m.File.EndsWith("Words.cs"))).IsTrue().Because(r.Merged);
        await Assert.That(ids.Distinct().Count()).IsEqualTo(ids.Count);
        await Assert.That(ids.Order().ToList()).IsEquivalentTo(Enumerable.Range(1, ids.Count).ToList());

        // Each target's verdicts are its own: Add is pinned, Scale's zero operand leaves a survivor, IsLong is pinned
        // at its boundary. A Words mutant answering to a Calc id would show here as a wrong verdict.
        await Assert.That(mutants.Where(m => m.File.EndsWith("Calc.cs") && m.Line == 7).All(m => m.Status == "Killed"))
            .IsTrue().Because(Harness.RenderRows(mutants));
        await Assert.That(mutants.Any(m => m.File.EndsWith("Calc.cs") && m.Line == 10 && m.Status == "Survived"))
            .IsTrue().Because(Harness.RenderRows(mutants));
        await Assert.That(mutants.Where(m => m.File.EndsWith("Words.cs") && m.Line == 9).All(m => m.Status == "Killed"))
            .IsTrue().Because(Harness.RenderRows(mutants));

        await Assert.That(r.Merged).Contains("target    Core.dll").And.Contains("target    Extras.dll");
        await Assert.That(File.Exists(history + ".Core.bin")).IsTrue().Because(r.Merged);
        await Assert.That(File.Exists(history + ".Extras.bin")).IsTrue().Because(r.Merged);

        // Extras alone: Core was a target of the run before, and is still woven in its obj/mutato.
        var alone = Harness.Mutate("TwoTargets",
            "--project", extras, "--tests-project", testsProject, "--json", report, "--workers", "2");

        await Assert.That(alone.Merged).Contains("Core.csproj: an earlier run instrumented it as its target");
        var aloneMutants = Harness.ParseReport(report);
        await Assert.That(aloneMutants.All(m => m.File.EndsWith("Words.cs"))).IsTrue().Because(alone.Merged);
        await Assert.That(aloneMutants.Where(m => m.Line == 9).All(m => m.Status == "Killed")).IsTrue()
            .Because(Harness.RenderRows(aloneMutants));
    }

    [Test]
    public async Task A_target_the_tests_do_not_reach_is_refused_before_building()
    {
        Harness.CleanFixture("TwoTargets");
        var fx = Harness.Fixture("TwoTargets");
        var scratch = Harness.ScratchDir("two-targets-unreached");
        var stray = Path.Combine(scratch, "Stray", "Stray.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(stray)!);
        File.WriteAllText(stray, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        var r = Harness.Mutate("TwoTargets",
            "--project", Path.Combine(fx, "Core", "Core.csproj"), "--project", stray,
            "--tests-project", Path.Combine(fx, "TwoTargets.Tests", "TwoTargets.Tests.csproj"));

        await Assert.That(r.ExitCode).IsNotEqualTo(0);
        await Assert.That(r.Merged).Contains("doesn't reference Stray.csproj");
        await Assert.That(Directory.Exists(Path.Combine(fx, "Core", "obj"))).IsFalse().Because(r.Merged);
    }
}
