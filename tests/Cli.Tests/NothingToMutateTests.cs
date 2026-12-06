using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// A build that leaves no mutants stops the run before the baseline (#822): ImTools, all of whose source carries an
/// <c>&lt;auto-generated&gt;</c> header, went on to a full coverage pass for nothing. The reason names the flag when
/// generated files the run's scope would have mutated were skipped, and only then.
/// </summary>
public class NothingToMutateTests
{
    [Test]
    public async Task Skipped_generated_files_name_the_flag()
    {
        await Assert.That(Orchestrator.NothingToMutateWhy(1, "all types")).IsEqualTo(
            "no mutants in all types after skipping 1 generated file(s): pass --include-generated to mutate them");
    }

    [Test]
    public async Task Without_a_skip_the_scope_is_the_reason()
    {
        await Assert.That(Orchestrator.NothingToMutateWhy(0, "Widget*.cs")).IsEqualTo("no mutants in Widget*.cs");
    }

    [Test]
    public async Task Every_target_s_skip_counts_once()
    {
        GeneratedSkip[] skipped =
        [
            new(["/r/a/A.cs"], 1),
            new([], 3),
            new(["/r/b/B.cs", "/r/b/C.cs"], 2),
            new(["/r/a/A.cs"], 1),
        ];

        await Assert.That(Orchestrator.GeneratedInScope(skipped, files: null, changed: null)).IsEqualTo(3);
    }

    [Test]
    public async Task A_generated_file_outside_files_is_no_reason()
    {
        GeneratedSkip[] skipped = [new(["/r/src/Widgets.g.cs"], 3)];

        await Assert.That(Orchestrator.GeneratedInScope(skipped, "**/NoSuchFile.cs", null)).IsEqualTo(0);
        await Assert.That(Orchestrator.GeneratedInScope(skipped, "Widgets*.cs", null)).IsEqualTo(1);
    }

    [Test]
    public async Task Under_since_only_changed_generated_files_count()
    {
        GeneratedSkip[] skipped = [new(["/r/src/A.g.cs", "/r/src/B.g.cs"], 4)];

        await Assert.That(Orchestrator.GeneratedInScope(skipped, null, ["/r/src/B.g.cs", "/r/src/Calc.cs"]))
            .IsEqualTo(1);
        await Assert.That(Orchestrator.GeneratedInScope(skipped, null, ["/r/src/Calc.cs"])).IsEqualTo(0);
    }
}
