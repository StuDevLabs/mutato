using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Rewriter.Tests;

/// <summary>
/// The purity table's hand additions each name a real method of the BCL the snippets compile
/// against, so a typo or a removed overload fails here instead of silently listing nothing.
/// </summary>
public class PurityTableTests
{
    private static readonly Lazy<CSharpCompilation> Bcl = new(() =>
        CSharpCompilation.Create("purity", references: Snippets.Refs));

    public static IEnumerable<Func<string>> Added()
    {
        using var stream = typeof(Purity).Assembly.GetManifestResourceStream("PureMethods.Added.txt")!;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0 && line[0] != '#')
            {
                var id = line.Trim();
                yield return () => id;
            }
        }
    }

    [Test]
    [MethodDataSource(nameof(Added))]
    public async Task A_hand_entry_names_a_method_and_is_pure(string id)
    {
        var symbol = DocumentationCommentId.GetFirstSymbolForDeclarationId(id, Bcl.Value) as IMethodSymbol;
        await Assert.That(symbol).IsNotNull().Because($"{id} resolves to no method");
        await Assert.That(Purity.IsPureMethod(symbol!)).IsTrue();
    }

    [Test]
    public async Task The_import_lists_the_core_formatting_methods()
    {
        await Assert.That(Purity.Listed).Contains("M:System.Object.GetType");
        await Assert.That(Purity.Listed).Contains("M:System.DateTime.ToString(System.String)");
        await Assert.That(Purity.Listed)
            .Contains(
                "M:System.Linq.Enumerable.Select``2(System.Collections.Generic.IEnumerable{``0},System.Func{``0,``1})");
    }
}
