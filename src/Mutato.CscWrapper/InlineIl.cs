using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Mutato;

/// <summary>
/// Members that call InlineIL.Fody's API (<c>IL.Emit.Ldarg(…)</c>, <c>IL.Return&lt;T&gt;()</c>, <c>new TypeRef(…)</c>).
/// Its weaver runs after csc and replaces those calls with the instructions they name, which it finds by exact
/// patterns in the compiled IL. A schema around one of them, or around its arguments, breaks the pattern and fails
/// the whole build, too late for compile-error recovery. So a member that uses the API anywhere, in a lambda or local
/// function too, is left whole and recorded in <see cref="SchemataRewriter.Excluded"/>.
/// </summary>
sealed partial class SchemataRewriter
{
    private const string InlineIlNamespace = "InlineIL";

    // Binding every name of every member costs too much for the many targets that don't reference InlineIL.
    private bool? _referencesInlineIl;

    private bool ReferencesInlineIl =>
        _referencesInlineIl ??= _model.Compilation.GetTypesByMetadataName($"{InlineIlNamespace}.IL").Length > 0;

    private bool UsesInlineIl(SyntaxNode node) =>
        node is BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or BaseFieldDeclarationSyntax
            or GlobalStatementSyntax
        && ReferencesInlineIl
        && node.DescendantNodes().OfType<SimpleNameSyntax>().Any(NamesInlineIl);

    private bool NamesInlineIl(SimpleNameSyntax name)
    {
        var symbol = _model.GetSymbolInfo(name).Symbol;
        return (symbol as ITypeSymbol ?? symbol?.ContainingType) is
        {
            ContainingNamespace: { Name: InlineIlNamespace, ContainingNamespace.IsGlobalNamespace: true }
        };
    }

    private void ExcludeInlineIl(SyntaxNode node)
    {
        // At a member's first token the enclosing symbol is still its type.
        var enclosing = _model.GetEnclosingSymbol(node.SpanStart);
        var type = enclosing as INamedTypeSymbol ?? enclosing?.ContainingType;
        if (_typeMatches(type?.ToDisplayString() ?? "?"))
        {
            Excluded.Add(new ExcludedSite(Exclusions.InlineIl, Exclusions.Member, $"{_file}:{node.SpanStart}"));
        }
    }
}
