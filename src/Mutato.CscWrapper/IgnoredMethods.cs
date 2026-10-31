using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// The user's own carve-outs (`ignore-methods` in .mutato/config.json, #466): calls the
// project has declared out of the suite's scope, such as its own throw helpers. A matched
// call is treated like the registry's Carve.Invariant: no mutant anywhere inside it, and
// removing it is not a mutant either.
//
// The pattern syntax is Stryker.NET's `ignore-methods`, so `mutato init --from-stryker`
// imports the list verbatim: `*` matches within one dotted segment, a pattern matches the
// trailing segments of a name (`Assert` matches `Debug.Assert`), a constructor is spelled
// `Type.ctor`, a trailing generic argument list is ignored, and case is ignored. Stryker
// matches the callee as written; mutato also matches the resolved method's qualified
// name, so `MyLib.*.Throw*` reaches an unqualified `ThrowWildcard()` call too.
sealed class IgnoredMethods
{
    public static readonly IgnoredMethods None = new([]);

    private readonly Regex[] _patterns;

    public IgnoredMethods(IEnumerable<string> patterns) => _patterns = patterns
        .Select(p => p.Trim())
        .Where(p => p.Length > 0)
        .Select(p => new Regex(
            @"^(?:[^.]*\.)*" + Regex.Escape(p).Replace(@"\*", "[^.]*") + @"(<[^>]*>)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        .ToArray();

    public bool IsEmpty => _patterns.Length == 0;

    /// <summary>Is <paramref name="node"/> a call the user ignored, or a statement that only
    /// makes one (<c>Ignored();</c>, <c>await Ignored();</c>, <c>x = Ignored();</c>)? Either
    /// way the rewriter leaves the whole node untouched.</summary>
    public bool Matches(SyntaxNode node, SemanticModel model)
    {
        if (IsEmpty)
        {
            return false;
        }

        if (node is ExpressionStatementSyntax stmt)
        {
            node = Unwrap(stmt.Expression);
        }

        return node switch
        {
            InvocationExpressionSyntax inv => Any(Strip(inv.Expression)) || Any(QualifiedName(model, inv)),
            ObjectCreationExpressionSyntax oce => Any(Strip(oce.Type) + ".ctor") || Any(QualifiedName(model, oce)),
            ImplicitObjectCreationExpressionSyntax ioce => Any(QualifiedName(model, ioce)),
            ConstructorInitializerSyntax ci => Any(QualifiedName(model, ci)),
            // `class E(int x) : Exception("msg " + x)`: the base call a primary constructor makes
            PrimaryConstructorBaseTypeSyntax pc => Any(Strip(pc.Type) + ".ctor") || Any(QualifiedName(model, pc)),
            _ => false,
        };
    }

    /// <summary>Is <paramref name="value"/> an ignored call, through the same wrappers as a
    /// statement (<c>await</c>, parentheses, an assignment)? A schema that replaces the whole
    /// value, such as <c>return Ignored()</c> → <c>return 0</c>, removes the call just as
    /// deleting its statement would.</summary>
    public bool MatchesValue(ExpressionSyntax value, SemanticModel model) =>
        !IsEmpty && Matches(Unwrap(value), model);

    // The call a statement makes, through the wrappers Stryker also looks through.
    private static ExpressionSyntax Unwrap(ExpressionSyntax e) => e switch
    {
        AwaitExpressionSyntax a => Unwrap(a.Expression),
        AssignmentExpressionSyntax a => Unwrap(a.Right),
        ConditionalAccessExpressionSyntax c => Unwrap(c.WhenNotNull),
        ParenthesizedExpressionSyntax p => Unwrap(p.Expression),
        _ => e,
    };

    // A node as written, without trivia: `ThrowHelper.ThrowWildcard`, `Debug.Assert`, `.Log`
    // for the member binding of `x?.Log(…)`. What Stryker matches against.
    private static string Strip(SyntaxNode node) => string.Concat(node.DescendantTokens().Select(t => t.Text));

    private static readonly SymbolDisplayFormat Qualified = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.None);

    // `Namespace.Type.Method`, or `Namespace.Type.ctor` for a constructor.
    private static string? QualifiedName(SemanticModel model, SyntaxNode call)
    {
        var info = model.GetSymbolInfo(call);
        if ((info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is not IMethodSymbol m
            || m.ContainingType is not { } type)
        {
            return null;
        }

        var name = m.MethodKind is MethodKind.Constructor ? "ctor" : m.Name;
        return $"{type.ToDisplayString(Qualified)}.{name}";
    }

    private bool Any(string? name) => name is not null && _patterns.Any(p => p.IsMatch(name));
}
