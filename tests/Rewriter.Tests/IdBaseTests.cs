using System.Reflection;
using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// Several instrumented targets loaded by one test process (ADR 0002). Each front-end numbers a target's mutants from
/// 1, and every injected <see cref="MutantContext"/> copy shares one active id and one coverage map, so the run gives
/// each target an id base (<see cref="MutantContext.IdBasesVariable"/>): a copy records and answers to its base plus
/// the id it wove. The snippets load as separate assemblies, each with its own copy, which reads the map when it
/// initializes. Every other test's snippet is named <c>Snippet</c> and the map gives it 0, as no map would, so setting the
/// variable here can't move them.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class IdBaseTests
{
    private const string Calc = """
        public static class Calc
        {
            public static int Add(int a, int b) => a + b;
        }
        """;

    private const int BaseB = 1000;

    private static int Add(Assembly asm) => (int)Snippets.Call(asm, "Calc", "Add", 2, 3)!;

    private static T WithBases<T>(string map, Func<T> body)
    {
        Environment.SetEnvironmentVariable(MutantContext.IdBasesVariable, map);
        try
        {
            return body();
        }
        finally
        {
            Environment.SetEnvironmentVariable(MutantContext.IdBasesVariable, null);
        }
    }

    [Test]
    public async Task Two_targets_in_one_process_each_answer_only_to_their_own_range()
    {
        var r = Snippets.Rewrite(new Dictionary<string, string> { ["Calc.cs"] = Calc });
        var (a, b) = WithBases($"Snippet:0|TargetB:{BaseB}", () =>
        {
            var a = r.LoadMutated();
            var b = Snippets.Load(r.Mutated.WithAssemblyName("TargetB"));
            // A copy reads the map when it initializes, at its first IsActive, so call each while it's set.
            Add(a);
            Add(b);
            return (a, b);
        });
        var mutant = r.In("Add").First(m => Activation.With(m.Id, () => Add(a)) != 5);
        var mutated = Activation.With(mutant.Id, () => Add(a));

        await Assert.That(Activation.With(mutant.Id, () => (Add(a), Add(b)))).IsEqualTo((mutated, 5));
        await Assert.That(Activation.With(BaseB + mutant.Id, () => (Add(a), Add(b)))).IsEqualTo((5, mutated));
    }

    [Test]
    public async Task Coverage_records_each_target_under_its_global_ids()
    {
        var r = Snippets.Rewrite(new Dictionary<string, string> { ["Calc.cs"] = Calc });
        MutantContext.ClearCoverage();
        MutantContext.Recording = true;
        try
        {
            WithBases($"Snippet:0|TargetB:{BaseB}", () => Add(Snippets.Load(r.Mutated.WithAssemblyName("TargetB"))));
        }
        finally
        {
            MutantContext.Recording = false;
        }

        var covered = MutantContext.Coverage.Keys.Order().ToArray();
        MutantContext.ClearCoverage();
        await Assert.That(covered).IsEquivalentTo(r.In("Add").Select(m => BaseB + m.Id).Order().ToArray());
    }

    [Test]
    public async Task A_woven_assembly_the_map_does_not_name_fails_instead_of_sharing_ids()
    {
        var r = Snippets.Rewrite(new Dictionary<string, string> { ["Calc.cs"] = Calc });
        var thrown = WithBases("Snippet:0", () =>
        {
            var stray = Snippets.Load(r.Mutated.WithAssemblyName("Stray"));
            try
            {
                Add(stray);
                return null;
            }
            catch (TargetInvocationException e)
            {
                return e.InnerException;
            }
        });

        await Assert.That(thrown).IsTypeOf<InvalidOperationException>();
        await Assert.That(thrown!.Message).Contains("Stray");
    }

    [Test]
    [Arguments(null, "A", 0)]
    [Arguments("", "A", 0)]
    [Arguments("A:0|B:120", "B", 120)]
    [Arguments("A:0|b:120", "B", 120)]
    [Arguments("Name:With:Colons:7", "Name:With:Colons", 7)]
    public async Task The_map_gives_each_assembly_its_base(string? map, string assembly, int expected) =>
        await Assert.That(MutantContext.IdBaseOf(map, assembly)).IsEqualTo(expected);

    [Test]
    [Arguments("A:0", "B")]
    [Arguments("B:-1", "B")]
    [Arguments("B:x", "B")]
    [Arguments("B", "B")]
    public async Task A_map_without_a_usable_base_for_the_assembly_throws(string map, string assembly) =>
        await Assert.That(() => MutantContext.IdBaseOf(map, assembly)).Throws<InvalidOperationException>();
}
