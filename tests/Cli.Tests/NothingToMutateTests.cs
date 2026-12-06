using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// A build that leaves no mutants stops the run before the baseline (#822): ImTools, all of whose source carries an
/// <c>&lt;auto-generated&gt;</c> header, went on to a full coverage pass for nothing. The reason names the flag when the
/// generated-file skip is what emptied the run.
/// </summary>
public class NothingToMutateTests
{
    [Test]
    public async Task Skipped_generated_files_name_the_flag()
    {
        var why = Orchestrator.NothingToMutateWhy([new GeneratedSkip(["/r/ImTools.cs"], 1)], "all types");

        await Assert.That(why).IsEqualTo(
            "no mutants in all types after skipping 1 generated file(s): pass --include-generated to mutate them");
    }

    [Test]
    public async Task Every_target_s_skip_counts()
    {
        var why = Orchestrator.NothingToMutateWhy(
            [
                new GeneratedSkip(["/r/a/A.cs"], 1),
                new GeneratedSkip([], 3),
                new GeneratedSkip(["/r/b/B.cs", "/r/b/C.cs"], 2)
            ],
            "Foo*");

        await Assert.That(why).IsEqualTo(
            "no mutants in Foo* after skipping 3 generated file(s): pass --include-generated to mutate them");
    }

    [Test]
    public async Task Without_a_skip_the_scope_is_the_reason()
    {
        var why = Orchestrator.NothingToMutateWhy([new GeneratedSkip([], 4)], "Widget*.cs");

        await Assert.That(why).IsEqualTo("no mutants in Widget*.cs");
    }
}
