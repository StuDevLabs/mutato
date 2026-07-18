namespace Engine.Tests;

/// <summary>
/// Generated-code exclusion (#48/#49). Generated source is third-party-like — its
/// intricacies belong to its generator's own suite, and mutating source-you-own is the
/// consistent stance (LocalSqsSnsMessaging: 91% of mutants landed in `.g.cs`, drowning
/// the real score). By default the wrapper skips a file when its name carries a generated
/// suffix (`.g.cs` here) OR it opens with an &lt;auto-generated&gt; header (Legacy.cs);
/// `--include-generated` brings them back.
/// </summary>
public class GeneratedCodeExclusionTests
{
    const string Target = "GeneratedCodeExclusion/GeneratedCodeExclusion.csproj";
    const string Tests = "GeneratedCodeExclusion.Tests/GeneratedCodeExclusion.Tests.csproj";

    [Test]
    public async Task Generated_files_are_skipped_by_default()
    {
        var (mutate, report) = await Parity.Check("GeneratedCodeExclusion", Target, Tests, baselineOnly: false);
        var rows = report!;

        // The hand-written file is still mutated.
        await Assert.That(rows).Contains(m => m.File == "Calc.cs" && m.Mutato == "Arithmetic");
        // Neither generated file contributes a single mutant.
        await Assert.That(rows).DoesNotContain(m => m.File == "Widgets.g.cs");
        await Assert.That(rows).DoesNotContain(m => m.File == "Legacy.cs");
        // …and the run summary says so (suffix + header = 2 files).
        await Assert.That(mutate.StdOut).Contains("skipped 2 generated file(s)");
    }

    [Test]
    public async Task Include_generated_mutates_them()
    {
        var (mutate, report) = await Parity.Check("GeneratedCodeExclusion", Target, Tests, baselineOnly: false,
            env: null, "--include-generated");
        var rows = report!;

        // Both detection signals are overridden: suffix (Widgets.g.cs) and header (Legacy.cs).
        await Assert.That(rows).Contains(m => m.File == "Widgets.g.cs" && m.Mutato == "Arithmetic");
        await Assert.That(rows).Contains(m => m.File == "Legacy.cs");
        await Assert.That(rows).Contains(m => m.File == "Calc.cs");
        // No skip line when nothing is excluded.
        await Assert.That(mutate.StdOut).DoesNotContain("generated file(s)");
    }
}
