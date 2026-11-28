using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>
/// Code inside a lazy initialization of a static field (#569): <c>F ??= init</c>,
/// <c>F ?? (F = init)</c>, <c>if (F == null) { F = init; }</c> and the early-return
/// <c>if (F != null) return F; F = init;</c> or <c>…; return F = init;</c> (the check, its exit and the fall-through assignment). The null check runs on every call, so the second
/// coverage pass sees it and the first-touch scan never flags it; but only its first evaluation
/// decides anything. Once the field is filled, a warm worker takes the same path whatever the
/// mutant does, so a mutant there is inert and falsely survives (Pidgin's
/// <c>if (_returnUnit == null)</c> flipped to <c>!=</c>). Routed cold, the mutant is active before
/// the field is first filled.
/// <para>
/// Narrow on purpose, because a false hit costs a full-suite cold run per mutant: only a static
/// field, only a null check that is the whole condition, and only when the pattern itself assigns
/// that field: inside the <c>==</c> body, or, for the early-return form, in a statement after an
/// <c>if</c> whose body returns or throws. The pattern's own lambdas and local functions are left
/// out: they run whenever they are called, and read the active mutant then.
/// </para>
/// <para>
/// The factory of a <c>System.Lazy</c> built during type initialization
/// (<c>static readonly Lazy&lt;T&gt; F = new(() =&gt; …)</c>) is the same shape in a library type: it runs
/// once per process, on the first <c>Value</c>. It is not part of type initialization, so the
/// rewriter no longer names it <c>.cctor</c> (#608), and it is routed cold from here instead.
/// </para>
/// </summary>
static class LazyStaticInit
{
    /// <summary>True when <paramref name="node"/> sits in the check, the body, or the initializer of a
    /// lazy static initialization, in the same function.
    /// <paramref name="reach"/> extends the <c>Lazy</c> factory rule to a <c>Lazy</c> built in a function
    /// only type initialization reaches.</summary>
    public static bool Covers(SyntaxNode node, SemanticModel model, StaticInitReach? reach = null)
    {
        if (node.SyntaxTree != model.SyntaxTree)
        {
            return false;
        }

        for (var n = node; n is not null; n = n.Parent)
        {
            switch (n)
            {
                case AnonymousFunctionExpressionSyntax fn:
                    if (StaticLazyFactory(fn, model, reach))
                    {
                        return true;
                    }
                    // A callback the enclosing code runs on the spot (`src.Select(x => …).ToArray()`)
                    // runs inside its evaluation, once like the rest of it. One it keeps runs later.
                    if (!StaticInitReach.RunsOnTheSpot(fn, model))
                    {
                        return false;
                    }
                    break;
                case LocalFunctionStatementSyntax or MemberDeclarationSyntax:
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
                        && (isNull ? Assigns(s.Statement, f2, model) : EarlyReturn(s, f2, model)))
                    {
                        return true;
                    }
                    break;
                case StatementSyntax { Parent: BlockSyntax block } e when FieldAssignment(e) is { } a2
                    && StaticField(a2.Left, model) is { } f3
                    && block.Statements.TakeWhile(x => x != e).Any(x => x is IfStatementSyntax i
                        && NullCheck(i.Condition, model) is (var f4, false)
                        && SymbolEqualityComparer.Default.Equals(f4, f3) && Exits(i.Statement)):
                    // The fall-through initializer of the early-return form.
                    return true;
            }
        }
        return false;
    }

    // The value factory of `new Lazy<T>(() => …)` or `new(() => …)`, created during type initialization or in a
    // function only it reaches. A cast, parentheses or `new Func<T>(…)` around the lambda change nothing; a Lazy<T, TMetadata>'s
    // metadata is a value, even when it is a delegate.
    internal static bool StaticLazyFactory(AnonymousFunctionExpressionSyntax fn, SemanticModel model,
        StaticInitReach? reach = null) =>
        StaticInitReach.Unwrapped(fn, model, throughDelegateCreation: true).Parent is ArgumentSyntax
        {
            Parent: ArgumentListSyntax { Parent: BaseObjectCreationExpressionSyntax oc }
        } arg
        && model.GetSymbolInfo(oc).Symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } ctor
        && ctor.ContainingType.OriginalDefinition.ToDisplayString() is "System.Lazy<T>" or "System.Lazy<T, TMetadata>"
        && StaticInitReach.ParameterOf(arg, ctor) is { Name: "valueFactory" }
        && (StaticInitReach.RunsDuringTypeInit(oc, model) || reach?.Covers(oc, model) == true);

    private static bool IsIn(SyntaxNode node, SyntaxNode? scope) => scope is not null && scope.Span.Contains(node.Span);

    // `if (F != null) return F;` followed, in the same block, by a statement that assigns F (or returns that assignment).
    private static bool EarlyReturn(IfStatementSyntax s, IFieldSymbol field, SemanticModel model) =>
        Exits(s.Statement) && s.Parent is BlockSyntax block
        && block.Statements.SkipWhile(x => x != s).Skip(1).Any(x => FieldAssignment(x) is { } a
            && SymbolEqualityComparer.Default.Equals(StaticField(a.Left, model), field));

    // The assignment a statement makes as a whole: `F = init;` or `return F = init;`.
    private static AssignmentExpressionSyntax? FieldAssignment(StatementSyntax s) =>
        (s switch
        {
            ExpressionStatementSyntax e => Unwrap(e.Expression),
            ReturnStatementSyntax { Expression: { } r } => Unwrap(r),
            _ => null
        }) as AssignmentExpressionSyntax;

    // A branch that always leaves the function: a return or throw, alone or ending its block.
    private static bool Exits(StatementSyntax s) =>
        (s is BlockSyntax b ? b.Statements.LastOrDefault() : s) is ReturnStatementSyntax or ThrowStatementSyntax;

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

    // Any plain or coalescing assignment to the field in the scope, outside the scope's own lambdas and local
    // functions. Compared as constructed symbols, so Slot<int>.Value is not Slot<string>.Value.
    private static bool Assigns(SyntaxNode? scope, IFieldSymbol field, SemanticModel model) =>
        scope is not null && scope.DescendantNodesAndSelf(d => d == scope
                || d is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
            .OfType<AssignmentExpressionSyntax>()
            .Any(a => (a.IsKind(SyntaxKind.SimpleAssignmentExpression) || a.IsKind(
                SyntaxKind.CoalesceAssignmentExpression))
                && SymbolEqualityComparer.Default.Equals(StaticField(a.Left, model), field));
}
