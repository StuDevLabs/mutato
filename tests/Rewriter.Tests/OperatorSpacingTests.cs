namespace Rewriter.Tests;

/// <summary>csc reads the schema's text, so a swapped operator must not run into the sign its right operand starts
/// with: <c>x --y</c> isn't <c>x - -y</c>, <c>x /*p</c> opens a comment, and <c>x ---y</c> compiles as
/// <c>x-- - y</c>, another mutant than the one reported. Update is excluded because an operand with mutants of its own
/// is in parentheses already.</summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class OperatorSpacingTests
{
    [Test]
    [Arguments("return x + -y;", "+  ->  -", "10 7 3")]
    [Arguments("return x+-y;", "+  ->  -", "10 7 3")]
    [Arguments("return x + -y * 2;", "+  ->  -", "13 7 3")]
    [Arguments("return x - +y;", "-  ->  +", "10 7 3")]
    [Arguments("return x + --y;", "+  ->  -", "5 7 2")]
    [Arguments("return x - ++y;", "-  ->  +", "11 7 4")]
    [Arguments("fixed (int* p = &y) return x * *p;", "*  ->  /", "2 7 3")]
    public async Task A_swapped_operator_keeps_apart_from_the_sign_after_it(string body, string swap, string expected)
    {
        var r = Snippets.Rewrite($$"""
            namespace Probe;

            public static class Signs
            {
                public static string Run()
                {
                    int x = 7, y = 3;
                    var result = Apply(ref x, ref y);
                    return $"{result} {x} {y}";
                }

                private static unsafe int Apply(ref int x, ref int y) { {{body}} }
            }
            """, excludeOperators: ["Update"]);
        await Snippets.AssertMutatedCompiles(r);
        var mutant = r.In("Apply").Single(m => m.Symbol == swap);

        var result = Activation.With(mutant.Id, () => Snippets.Call(r.LoadMutated(), "Probe.Signs", "Run"));

        await Assert.That(result).IsEqualTo(expected).Because(r.Dump());
    }
}
