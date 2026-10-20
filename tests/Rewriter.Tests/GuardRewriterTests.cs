namespace Rewriter.Tests;

/// <summary>
/// The guard pass (<c>GuardRewriter</c>) turns a mutated expression body into a block so it
/// can prepend <c>GuardStack()</c>: <c>=> e;</c> becomes <c>{ GuardStack(); return e; }</c>.
/// </summary>
public class GuardRewriterTests
{
    [Test]
    public async Task An_expression_body_followed_by_a_directive_keeps_the_directive_on_its_own_line()
    {
        // The `;` an expression body ends with carries the line's newline as trailing
        // trivia. Dropping the token dropped the newline, and an `#endif` on the next line
        // fused onto the block's `}` — CS1040, unattributable to any Sel() id, so the
        // backstop reverted the whole file. Latent since the guard pass was written; found
        // by the return-value operator (#412) on OpenTelemetry.Api's BaggagePropagator,
        // because a Return mutant puts a schema in nearly every expression body.
        const string Directive = """
            namespace Probe;

            public class Api
            {
            #if !NEVER_DEFINED
                public static int Method(int a, int b) => a + b;
            #endif
            #if !NEVER_DEFINED
                public int Property => Field + 1;
            #endif
                public int Field;
                public int Accessor
                {
                    get => Field - 1;
            #if !NEVER_DEFINED
                    set => Field = value * 2;
            #endif
                }

                public static int Local(int n)
                {
                    return Inner(n);
            #if !NEVER_DEFINED
                    static int Inner(int k) => k * 3;
            #endif
                }
            }
            """;

        var r = Snippets.Rewrite(Directive);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "Arithmetic")).IsEqualTo(5).Because(r.Dump());
    }
}
