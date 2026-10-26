namespace Rewriter.Tests;

/// <summary>
/// A loop is wrapped in an iteration guard, <c>{ long __mut_loop_N = 0; LOOP }</c>, and the
/// guard block takes the loop's trivia. A directive that closes a region just above the loop
/// (<c>#endif</c>) is leading trivia of the loop's first token, so the loop must hand that
/// trivia over rather than keep a copy: emitted twice, the second <c>#endif</c> has no
/// <c>#if</c> to close (CS1028), the backstop cannot pin it on any mutant, and the whole file
/// reverts. Real-world: Dekaf's RecordAccumulator.cs, 2559 mutants lost to one
/// <c>#if DEBUG</c> counter declared above a <c>for</c>.
/// </summary>
public class LoopGuardDirectiveTests
{
    // DEBUG is defined, as in the Debug build mutato compiles, so the region's statement is
    // live code and only its #endif rides on the loop. An undefined region would sit in the
    // trivia whole and duplicate as a balanced pair, which compiles and hides the bug.
    private const string Source = """
        #define DEBUG
        namespace LoopGuardDirective;

        public static class Batches
        {
            public static int Complete(int[] sources)
            {
                var total = 0;
        #if DEBUG
                var completed = 0;
        #endif
                for (var i = 0; i < sources.Length; i++)
                {
                    total += sources[i];
                }
        #if TRACE
                total++;
        #endif
                while (total > 100)
                {
                    total -= 100;
                }
                return total;
            }
        }
        """;

    private static int Count(string text, string token) =>
        text.Split('\n').Count(l => l.TrimStart().StartsWith(token, StringComparison.Ordinal));

    [Test]
    public async Task A_directive_just_above_a_loop_is_emitted_once()
    {
        var r = Snippets.Rewrite(Source);
        await Snippets.AssertMutatedCompiles(r);
        var mutated = r.Mutated.SyntaxTrees.Single(t => t.FilePath.EndsWith("Snippet.cs")).ToString();
        await Assert.That(Count(mutated, "#endif")).IsEqualTo(Count(Source, "#endif")).Because(mutated);
        await Assert.That(r.Catalog).Contains(m => m.MethodName == "Complete" && m.Category == "Comparison");
    }
}
