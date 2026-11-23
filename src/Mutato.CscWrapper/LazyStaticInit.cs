using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>
/// Code inside a lazy initialization of a static field (#569): <c>F ??= init</c>,
/// <c>F ?? (F = init)</c>, <c>if (F == null) { F = init; }</c> and the early-return
/// <c>if (F != null) return F; F = init;</c>. The null check runs on every call, so the second
/// coverage pass sees it and the first-touch scan never flags it; but only its first evaluation
/// decides anything. Once the field is filled, a warm worker takes the same path whatever the
/// mutant does, so a mutant there is inert and falsely survives (Pidgin's
/// <c>if (_returnUnit == null)</c> flipped to <c>!=</c>). Routed cold, the mutant is active before
/// the field is first filled.
/// <para>
/// Narrow on purpose, because a false hit costs a full-suite cold run per mutant: only a static
/// field, only a null check that is the whole condition, and only when the same function assigns
/// that field. The pattern's own lambdas are left out: they run whenever the cached delegate is
/// called, and read the active mutant then.
/// </para>
/// </summary>
static class LazyStaticInit
{
    /// <summary>True when <paramref name="node"/> sits in the check, the body, or the initializer of a
    /// lazy static initialization, in the same function.</summary>
    public static bool Covers(SyntaxNode node, SemanticModel model)
    {
        if (node.SyntaxTree != model.SyntaxTree)
        {
            return false;
        }

        for (var n = node; n is not null; n = n.Parent)
        {
            switch (n)
            {
                case AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or MemberDeclarationSyntax:
                    return false;
                case AssignmentExpressionSyntax
                {
                    RawKind: (int)SyntaxKind.CoalesceAssignmentExpression
                } a when StaticField(a.Left, model) is not null:
                    return true;
                case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } b when StaticField(
                    b.Left,
                    model) is { } f && Assigns(b.Right, f, model):
                    return true;
                case IfStatementSyntax s when n == node || !IsIn(node, s.Else):
                    if (NullCheck(s.Condition, model) is var (f2, isNull)
                        && (isNull ? Assigns(s.Statement, f2, model) : Assigns(Function(s), f2, model)))
                    {
                        return true;
                    }
                    break;
            }
        }
        return false;
    }

    private static bool IsIn(SyntaxNode node, SyntaxNode? scope) => scope is not null && scope.Span.Contains(node.Span);

    // The body the field must be assigned in for the early-return form: the enclosing function's.
    private static SyntaxNode? Function(SyntaxNode n) =>
        n.Ancestors().FirstOrDefault(a => a is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax
            or BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or ArrowExpressionClauseSyntax);

    // `F == null`, `null == F`, `F is null` (isNull: true) or their negations (false), F a static field.
    private static (IFieldSymbol Field, bool IsNull)? NullCheck(ExpressionSyntax cond, SemanticModel model)
    {
        cond = Unwrap(cond);
        switch (cond)
        {
            case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.EqualsExpression) || b.IsKind(
                SyntaxKind.NotEqualsExpression):
                var other = IsNull(b.Right) ? b.Left : IsNull(b.Left) ? b.Right : null;
                return other is not null && StaticField(other, model) is { } eq
                    ? (eq, b.IsKind(SyntaxKind.EqualsExpression))
                    : null;
            case IsPatternExpressionSyntax p when StaticField(p.Expression, model) is { } f:
                return p.Pattern switch
                {
                    ConstantPatternSyntax c when IsNull(c.Expression) => (f, true),
                    UnaryPatternSyntax { Pattern: ConstantPatternSyntax c } u when u.IsKind(
                        SyntaxKind.NotPattern) && IsNull(c.Expression) => (f, false),
                    _ => null
                };
            default:
                return null;
        }
    }

    private static bool IsNull(ExpressionSyntax e) => Unwrap(e).IsKind(SyntaxKind.NullLiteralExpression);

    private static ExpressionSyntax Unwrap(ExpressionSyntax e)
    {
        while (e is ParenthesizedExpressionSyntax p)
        {
            e = p.Expression;
        }
        return e;
    }

    private static IFieldSymbol? StaticField(ExpressionSyntax e, SemanticModel model) =>
        model.GetSymbolInfo(Unwrap(e)).Symbol is IFieldSymbol { IsStatic: true, IsConst: false } f ? f : null;

    // Any plain or coalescing assignment to the field in the scope, outside the scope's own lambdas.
    private static bool Assigns(SyntaxNode? scope, IFieldSymbol field, SemanticModel model) =>
        scope is not null && scope.DescendantNodesAndSelf(d => d == scope || d is not AnonymousFunctionExpressionSyntax)
            .OfType<AssignmentExpressionSyntax>()
            .Any(a => (a.IsKind(SyntaxKind.SimpleAssignmentExpression) || a.IsKind(
                SyntaxKind.CoalesceAssignmentExpression))
                && SymbolEqualityComparer.Default.Equals(
                    StaticField(a.Left, model)?.OriginalDefinition,
                    field.OriginalDefinition));
}
