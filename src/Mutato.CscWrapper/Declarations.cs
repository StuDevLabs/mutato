using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Mutato;

/// <summary>What a compile's user sources declare, for <see cref="DeclaredCode"/>: the types, named as
/// <see cref="SchemataRewriter"/> names a mutant's declaring type, and their members, named as a mutant's owner is
/// (<see cref="OwnerId"/>). Read from the declarations alone, so no reference has to resolve.</summary>
internal static class Declarations
{
    public static IEnumerable<string> TypesIn(Compilation comp, IReadOnlyList<string> files) =>
        Types(comp, files).Select(t => t.ToDisplayString()).ToList();

    /// <summary>The members of the types <paramref name="reached"/> takes, by their documentation-comment IDs: every
    /// member that can own code, constructors the compiler declares included, accessors as their property or
    /// event.</summary>
    public static IEnumerable<string> MembersIn(
        Compilation comp,
        IReadOnlyList<string> files,
        Func<string, bool> reached) =>
        Types(comp, files)
            .Where(t => reached(t.ToDisplayString()))
            .SelectMany(t => t.GetMembers())
            .Where(m => m is not INamedTypeSymbol && !(m.IsImplicitlyDeclared && m is IFieldSymbol))
            .Select(OwnerId)
            .OfType<string>()
            .ToList();

    /// <summary>The documentation-comment ID of the member that owns code in <paramref name="symbol"/>, the symbol the
    /// code is declared in once lambdas, anonymous methods and local functions are looked through: an accessor's
    /// property or event, an auto-property's backing field's property, or the member itself. Null for code in no
    /// member.</summary>
    public static string? OwnerId(ISymbol? symbol)
    {
        while (symbol is IMethodSymbol
            {
                MethodKind: MethodKind.LambdaMethod or MethodKind.LocalFunction or MethodKind.AnonymousFunction
            })
        {
            symbol = symbol.ContainingSymbol;
        }
        symbol = symbol switch
        {
            IMethodSymbol { AssociatedSymbol: IPropertySymbol or IEventSymbol } accessor => accessor.AssociatedSymbol,
            IFieldSymbol { AssociatedSymbol: { } property } => property,
            _ => symbol,
        };
        return symbol is IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol
            ? symbol.GetDocumentationCommentId()
            : null;
    }

    static IEnumerable<INamedTypeSymbol> Types(Compilation comp, IReadOnlyList<string> files)
    {
        var declared = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        return comp.GetSymbolsWithName(_ => true, SymbolFilter.Type)
            .OfType<INamedTypeSymbol>()
            .Where(t => t.DeclaringSyntaxReferences.Any(r => declared.Contains(r.SyntaxTree.FilePath)));
    }

    /// <summary>For a compile with nothing left in scope, which never built its compilation: the files are parsed
    /// here, into one that only declares.</summary>
    public static Compilation DeclarationsOnly(IReadOnlyList<string> files, ParseOptions options)
    {
        var trees = new SyntaxTree?[files.Count];
        Parallel.For(0, files.Count, i =>
        {
            try
            {
                trees[i] = CSharpSyntaxTree.ParseText(File.ReadAllText(files[i]), (CSharpParseOptions)options,
                    files[i]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        });
        return CSharpCompilation.Create("declared", trees.OfType<SyntaxTree>());
    }
}
