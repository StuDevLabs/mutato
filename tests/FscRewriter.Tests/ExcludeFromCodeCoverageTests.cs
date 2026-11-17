namespace FscRewriter.Tests;

/// <summary>
/// The F# spelling of C#'s <c>ExcludeFromCodeCoverageTests</c>: a binding or type marked
/// <c>[&lt;ExcludeFromCodeCoverage&gt;]</c> gets no mutants, nor does anything inside it. The
/// front-end is untyped, so the attribute is matched by name: bare (the usual
/// <c>open System.Diagnostics.CodeAnalysis</c> form) or qualified by its BCL namespace. A
/// look-alike qualified by any other namespace is still mutated.
/// </summary>
public class ExcludeFromCodeCoverageTests
{
    [Test]
    public async Task Nothing_inside_an_excluded_binding_or_type_is_mutated()
    {
        var r = Snippets.Collect("""
            namespace Probe

            open System.Diagnostics.CodeAnalysis

            module Mine =
                [<System.AttributeUsage(System.AttributeTargets.All)>]
                type ExcludeFromCodeCoverageAttribute() =
                    inherit System.Attribute()

            module Fns =
                let kept (x: int) = x + 1

                [<ExcludeFromCodeCoverage>]
                let skipped (x: int) =
                    let inner y = y * 2
                    if x > 3 then inner x else x - 1

                [<System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage>]
                let qualified (x: int) = x < 5

                [<ExcludeFromCodeCoverageAttribute>]
                let longName (x: int) = x - 4

                [<Mine.ExcludeFromCodeCoverage>]
                let lookAlike (x: int) = x + 9

            [<ExcludeFromCodeCoverage>]
            type WholeType(n: int) =
                member _.Twice() = n * 2
                member _.Check(x: int) = x > n

            type Members(n: int) =
                member _.Kept(x: int) = x + n

                [<ExcludeFromCodeCoverage>]
                member _.Skipped(x: int) = x - n

                [<ExcludeFromCodeCoverage>]
                member val Flag = n > 2 with get, set

                member val Open = n < 4 with get, set

            [<ExcludeFromCodeCoverage>]
            module Excluded =
                let hidden (x: int) = x * 3

                module Inner =
                    let deeper (x: int) = x / 2

            module Sibling =
                let visible (x: int) = x * 4
            """);

        var methods = r.Catalog.Select(m => m.MethodName).ToHashSet();
        foreach (var excluded in new[]
        {
            "skipped",
            "inner",
            "qualified",
            "longName",
            "Twice",
            "Check",
            "Skipped",
            "hidden",
            "deeper"
        })
        {
            await Assert.That(methods.Contains(excluded)).IsFalse().Because($"{excluded}\n{r.Dump()}");
        }

        foreach (var kept in new[] { "kept", "lookAlike", "Kept", "visible" })
        {
            await Assert.That(methods.Contains(kept)).IsTrue().Because($"{kept}\n{r.Dump()}");
        }

        // an auto-property's initializer is not a binding: only the unmarked one is mutated
        await Assert.That(r.Catalog.Where(m => m.LineText.Contains("member val Flag", StringComparison.Ordinal)))
            .IsEmpty().Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.LineText.Contains("member val Open", StringComparison.Ordinal)))
            .IsNotEmpty().Because(r.Dump());
    }

    [Test]
    public async Task An_excluded_top_level_module_is_not_mutated()
    {
        var r = Snippets.Collect("""
            [<System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage>]
            module Probe.Whole

            let hidden (x: int) = x + 5
            """);

        await Assert.That(r.Catalog).IsEmpty().Because(r.Dump());
    }
}
