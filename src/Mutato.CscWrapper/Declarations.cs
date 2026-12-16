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
            .Where(t => !t.IsExtension && reached(t.ToDisplayString()))
            .SelectMany(t => t.GetMembers())
            .Where(m => m is not INamedTypeSymbol && !(m.IsImplicitlyDeclared && m is IFieldSymbol))
            .Select(OwnerId)
            .OfType<string>()
            .ToList();

    /// <summary>The documentation-comment ID of the member that owns code in <paramref name="symbol"/>, the symbol the
    /// code is declared in once lambdas, anonymous methods and local functions are looked through: an extension block
    /// member's implementation, an accessor's property or event, an auto-property's backing field's property, or the
    /// member itself. Null for code in no member.</summary>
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
            // A member of an extension block is compiled into its static class: it is named as that method is, the
            // receiver its first parameter, which is how the class declares it.
            IMethodSymbol { ContainingType.IsExtension: true, AssociatedExtensionImplementation: { } implementation } =>
                implementation,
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
}
