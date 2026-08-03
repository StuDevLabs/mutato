namespace Engine.Tests;

/// <summary>
/// The rewritten sources csc actually compiles are written into the isolated output tree —
/// <c>obj/mutato/&lt;config&gt;/&lt;tfm&gt;/mutants/</c>, mirroring each file's project-relative
/// path — not into a random system temp directory. Three reasons that matters: the run is
/// self-contained (nothing accumulates under /tmp), the compile inputs live under the
/// repository root where SourceLink / deterministic-source-path tooling expects them, and
/// "what exactly did mutato compile?" is answerable with <c>ls</c> instead of log archaeology.
///
/// The one behaviour that must NOT change with the move: the mutated sources are now inside
/// the project tree, so the repo's path-scoped .editorconfig would start applying to them —
/// and a <c>severity = error</c> entry beats the wrapper's global "all analyzers off" config,
/// which is exactly the SuperLinq MA0037 failure (an analyzer failing the instrument build on
/// machine-rewritten code the real build never sees). A <c>root = true</c> .editorconfig in
/// the mutant directory cuts the lookup chain, so the effective severity set matches the old
/// out-of-tree location.
/// </summary>
[NotInParallel("fixture-copy:MutantSourceLocation")]
public class MutantSourceLocationTests
{
    [Test]
    public async Task Rewritten_sources_are_written_into_the_isolated_obj_tree()
    {
        var fx = Harness.CopyFixture("KnownVerdicts", "mutant-source-location");
        var r = Harness.MutateIn(fx,
            "--project", Path.Combine(fx, "KnownVerdicts", "KnownVerdicts.csproj"),
            "--tests-project", Path.Combine(fx, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj"),
            "--baseline-only");
        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode == 0).IsTrue().Because($"--baseline-only exited {r.ExitCode}:\n" + r.Merged);

        // Path mirrors the source's project-relative layout, so a reader can match rewritten
        // file to original at a glance (and two same-named files in different folders can't
        // collide the way the old flat temp dir made them).
        var mutantDir = Path.Combine(fx, "KnownVerdicts", "obj", "mutato", "Debug", "net10.0", "mutants");
        var rewritten = Path.Combine(mutantDir, "Verdicts.cs");
        await Assert.That(File.Exists(rewritten)).IsTrue()
            .Because("no rewritten source in the isolated tree: " + rewritten);

        // It really is the mutated copy, not a verbatim one — otherwise this passes vacuously.
        var text = File.ReadAllText(rewritten);
        await Assert.That(text).Contains("MutantContext")
            .Because("the file under mutants/ is not schemata-rewritten");
        await Assert.That(text).IsNotEqualTo(File.ReadAllText(Path.Combine(fx, "KnownVerdicts", "Verdicts.cs")));

        // The original source is untouched — the whole reason mutants live in a copy.
        await Assert.That(File.ReadAllText(Path.Combine(fx, "KnownVerdicts", "Verdicts.cs")))
            .IsEqualTo(File.ReadAllText(Path.Combine(Harness.Fixture("KnownVerdicts"), "KnownVerdicts", "Verdicts.cs")));

        // The rest of the compile's scratch state is co-located, so the folder answers
        // "what did csc actually see?" on its own.
        foreach (var name in new[] { "mutated.rsp", "__MutantContext.g.cs", "cscmut.globalconfig" })
        {
            await Assert.That(File.Exists(Path.Combine(mutantDir, name))).IsTrue()
                .Because(name + " should sit beside the rewritten sources");
        }

        // The editorconfig chain-cut described above.
        await Assert.That(File.ReadAllText(Path.Combine(mutantDir, ".editorconfig"))).Contains("root = true");
        await Assert.That(File.ReadAllText(Path.Combine(mutantDir, "mutated.rsp")))
            .Contains(Path.Combine(mutantDir, ".editorconfig"))
            .Because("the root config must be PASSED to csc — MSBuild's EditorConfigFiles glob never sees a file under obj");
    }
}
