using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Mutato;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

/// <summary>
/// The null-handling family, category <c>NullHandling</c>, behind <c>--null-handling</c>:
/// <c>a ?? b</c> → <c>a</c> and → <c>b</c>, <c>x?.M()</c> → <c>x.M()</c> (member access,
/// invocation and element access, each <c>?</c> of a chain on its own), and <c>x ??= y</c> →
/// <c>x = y</c>.
///
/// <para><b>The NRT-flow carve-out.</b> No mutant where Roslyn's nullable flow analysis proves
/// the operand non-null at the site: after a null check, a non-nullable local, field or
/// parameter, a <c>new</c>. There the null path is dead code, so <c>a ?? b</c> → <c>a</c>,
/// <c>?.</c> → <c>.</c> and <c>??=</c> → <c>=</c>'s skipped read are provable equivalents; the
/// whole site goes, as the dead arm <c>b</c> is not a null-handling question either. Where
/// nullable analysis is disabled the flow state is unknown (<see cref="NullableFlowState.None"/>)
/// and the mutant is emitted. So is a value whose type is oblivious (a library compiled without
/// annotations): Roslyn reports it NotNull, but only because it cannot say otherwise.</para>
///
/// <para>Opt-in on the noise floor (docs/wayfinder/NULL-HANDLING.md): most survivors are
/// equivalent by convention, not by flow (an optional dependency's default the suite never
/// varies, a memoised <c>??=</c>, an extension tolerating a null receiver), which the flow query
/// cannot see.</para>
/// </summary>
sealed partial class SchemataRewriter
{
    private const string NullHandlingCategory = "NullHandling";

    private bool NullHandlingOn => _gated.Contains(GatedOperator.NullHandling);

    // The `??` and `??=` sites the gate holds back still show their mutants to the disable comments, as the forced
    // conditions do (ForceCondition), so a Stryker `NullCoalescing` comment isn't warned about as covering nothing.
    private void ShowToComments(SyntaxNode loc, IEnumerable<string> symbols)
    {
        foreach (var symbol in symbols)
        {
            _comments.Reason(loc, NullHandlingCategory, symbol);
        }
    }

    // Proven, not assumed: NotNull flow state on a value whose type carries an annotation.
    private bool ProvenNonNull(ExpressionSyntax e) =>
        _model.GetTypeInfo(e).Nullability is { FlowState: NullableFlowState.NotNull } n
        && n.Annotation != NullableAnnotation.None;

    // `a ?? b` -> `a` and -> `b`. Each arm is offered only where it has the site's own type
    // (or converts to it by reference), so the schema's ternary keeps the type the site had:
    // `n ?? 0` on an int? is an int, and `n` alone would make it an int? (CS0266 at `int x =`).
    // `?.` feeding `??` is the same case (`s?.Length ?? 0` -> `s?.Length` is refused).
    // Refused: a throw arm, which cannot stand parenthesised in a ternary (and always throws);
    // `-> a` where b is the null literal (equivalent); `-> b` where a writes an outer local
    // through `out` (CS0165 once a is skipped).
    private ExpressionSyntax NullCoalesce(BinaryExpressionSyntax node, BinaryExpressionSyntax rewritten)
    {
        if (!ExprMutable(node) || DeclaresVariable(node) || node.ContainsDirectives || ProvenNonNull(node.Left)
            || _model.GetTypeInfo(node).Type is not { TypeKind: not TypeKind.Error } site)
        {
            return rewritten;
        }

        var mutants = new List<(ExpressionSyntax, string, string)>();
        if (KeepsSiteType(node.Left, site) && !IsNullLiteral(node.Right))
        {
            mutants.Add((rewritten.Left, "a ?? b -> a", node.Left.ToString()));
        }

        if (node.Right is not ThrowExpressionSyntax && KeepsSiteType(node.Right, site)
            && !FirstAssignsOuterVariable(node.Left))
        {
            mutants.Add((rewritten.Right, "a ?? b -> b", node.Right.ToString()));
        }

        if (!NullHandlingOn)
        {
            ShowToComments(node, mutants.Select(m => m.Item2));
            return rewritten;
        }

        return mutants.Count == 0 ? rewritten : Schemata(node, rewritten, NullHandlingCategory, mutants);
    }

    private bool KeepsSiteType(ExpressionSyntax arm, ITypeSymbol site)
    {
        if (_model.GetTypeInfo(arm).Type is not { TypeKind: not TypeKind.Error } t)
        {
            return false;
        }

        var conversion = _model.Compilation.ClassifyConversion(t, site);
        return conversion.IsIdentity || (conversion.IsImplicit && conversion.IsReference);
    }

    private static bool IsNullLiteral(ExpressionSyntax e)
    {
        while (e is ParenthesizedExpressionSyntax p)
        {
            e = p.Expression;
        }

        return e.Kind() is SyntaxKind.NullLiteralExpression or SyntaxKind.DefaultLiteralExpression;
    }

    // `x ??= y` -> `x = y` in expression position (`return _cache ??= Load();`). The statement
    // form is VisitExpressionStatement's (NullHandlingStatement). Refused where `x ??= y` and
    // `x = y` differ in type: on an int? x, `x ??= 1` is an int and `x = 1` an int?.
    public override SyntaxNode? VisitAssignmentExpression(AssignmentExpressionSyntax node)
    {
        var rewritten = (AssignmentExpressionSyntax)base.VisitAssignmentExpression(node)!;
        if (!NullHandlingOn && _comments.IsEmpty || !node.IsKind(SyntaxKind.CoalesceAssignmentExpression)
            || node.Parent is ExpressionStatementSyntax || IsDiscarded(node)
            || !CoalesceAssignmentMutable(node)
            || _model.GetTypeInfo(node).Type is not { TypeKind: not TypeKind.Error } site
            || _model.GetTypeInfo(node.Left).Type is not { } target
            || !SymbolEqualityComparer.Default.Equals(site, target))
        {
            return rewritten;
        }

        if (!NullHandlingOn)
        {
            ShowToComments(node, ["??= -> ="]);
            return rewritten;
        }

        return Schemata(node, rewritten, NullHandlingCategory,
        [
            (AssignmentExpression(SyntaxKind.SimpleAssignmentExpression, rewritten.Left, rewritten.Right),
                "??= -> =", $"{node.Left} = {node.Right}"),
        ]);
    }

    private bool CoalesceAssignmentMutable(AssignmentExpressionSyntax node) =>
        ExprMutable(node) && !DeclaresVariable(node) && !node.ContainsDirectives && !ProvenNonNull(node.Left);

    // `x?.M()` -> `x.M()`. Emitted once, at the outermost conditional access of a chain, with
    // one mutant per `?`: `a?.B?.C` -> `a.B?.C` and `a?.B.C`. A binding (`.B`) cannot leave its
    // chain, so the inner nodes have no schema of their own. The ternary keeps the site's type:
    // `s?.Length` is an int? and `s.Length` an int, which the ternary lifts back to int?.
    // A discarded result is a statement a ternary cannot be: `x?.M();` is mutated as a statement
    // (NullHandlingStatement), and a void expression body (`=> _timer?.Dispose()`) is refused.
    // So is a chain that first assigns an outer variable (`_map?.TryGetValue(k, out v) == true`):
    // Roslyn tracks `v` as assigned when the comparison is true only on the bare `?.`, not
    // through the schema's ternary (CS0165, or CS0177 on an out parameter).
    public override SyntaxNode? VisitConditionalAccessExpression(ConditionalAccessExpressionSyntax node)
    {
        var rewritten = (ConditionalAccessExpressionSyntax)base.VisitConditionalAccessExpression(node)!;
        if (!NullHandlingOn || IsInnerConditionalAccess(node) || node.Parent is ExpressionStatementSyntax
            || !ExprMutable(node) || DeclaresVariable(node) || node.ContainsDirectives || IsDiscarded(node)
            || FirstAssignsOuterVariable(node)
            || _model.GetTypeInfo(node).Type is not
            {
                TypeKind: not TypeKind.Error,
                SpecialType: not SpecialType.System_Void
            } site)
        {
            return rewritten;
        }

        var mutants = ConditionalAccessRemovals(node, rewritten, site);
        return mutants.Count == 0
            ? rewritten
            : Schemata(node, rewritten, NullHandlingCategory,
                mutants.Select(m => (m.Rewritten, m.Symbol, m.Replacement)).ToList());
    }

    private static bool IsInnerConditionalAccess(ConditionalAccessExpressionSyntax node) =>
        node.Parent is ConditionalAccessExpressionSyntax p && p.WhenNotNull == node;

    // The statement forms: `x?.M();` -> `x.M();` and `x ??= y;` -> `x = y;`. Null when the
    // statement is neither, or is refused. A variable the statement declares would be scoped
    // to one arm's block (CS0103 after it), so that is refused as everywhere else.
    private StatementSyntax? NullHandlingStatement(ExpressionStatementSyntax node, ExpressionStatementSyntax rw)
    {
        if (!NullHandlingOn && _comments.IsEmpty || DeclaresVariable(node) || node.ContainsDirectives)
        {
            return null;
        }

        if (node.Expression is AssignmentExpressionSyntax asn
            && asn.IsKind(SyntaxKind.CoalesceAssignmentExpression) && CoalesceAssignmentMutable(asn)
            && rw.Expression is AssignmentExpressionSyntax rwAsn)
        {
            if (!NullHandlingOn)
            {
                ShowToComments(node, ["??= -> ="]);
                return null;
            }

            return StmtSwitch(node, rw,
                ExpressionStatement(AssignmentExpression(SyntaxKind.SimpleAssignmentExpression, rwAsn.Left,
                    rwAsn.Right)), NullHandlingCategory, "??= -> =", $"{asn.Left} = {asn.Right};");
        }

        if (NullHandlingOn && node.Expression is ConditionalAccessExpressionSyntax ca
            && rw.Expression is ConditionalAccessExpressionSyntax rwCa
            && ConditionalAccessRemovals(ca, rwCa, site: null) is { Count: > 0 } removals)
        {
            return StmtSwitch(node, rw, NullHandlingCategory, removals
                .Select(m => (ExpressionStatement(m.Rewritten), m.Symbol, m.Replacement + ";")).ToList());
        }

        return null;
    }

    // One removal per `?` of the chain rooted at `node`, each bound before it is offered:
    // - the receiver of that `?` is not proven non-null (the carve-out);
    // - it is not a nullable value: `n?.CompareTo(1)` on an int? reaches int's members, and
    //   `n.CompareTo(1)` would look them up on Nullable<int> (CS1061, or another member);
    // - the removed chain binds speculatively at the site, to a type that converts to the
    //   site's (when `site` is null the statement form discards the value anyway).
    // A chain the walk cannot follow (a null-conditional assignment `a?.B = c`, a schema
    // already standing on the chain) offers nothing.
    private List<(ExpressionSyntax Rewritten, string Symbol, string Replacement)> ConditionalAccessRemovals(
        ConditionalAccessExpressionSyntax node, ConditionalAccessExpressionSyntax rewritten, ITypeSymbol? site)
    {
        var removals = new List<(ExpressionSyntax, string, string)>();
        var level = 0;
        for (var c = node; c is not null; c = c.WhenNotNull as ConditionalAccessExpressionSyntax, level++)
        {
            if (ProvenNonNull(c.Expression)
                || _model.GetTypeInfo(c.Expression).Type is not { } receiver
                || receiver.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                || receiver.TypeKind == TypeKind.Error
                || LeftmostBinding(c.WhenNotNull) is not { } binding
                || RemoveAt(node, level) is not { } removed
                || RemoveAt(rewritten, level) is not { } removedRw)
            {
                continue;
            }

            var bound = _model.GetSpeculativeTypeInfo(node.SpanStart, removed,
                SpeculativeBindingOption.BindAsExpression).Type;
            if (bound is null || bound.TypeKind == TypeKind.Error
                || (site is not null && !_model.Compilation.ClassifyConversion(bound, site).IsImplicit))
            {
                continue;
            }

            var symbol = binding is ElementBindingExpressionSyntax ? "?[] -> []" : "?. -> .";
            removals.Add((removedRw.WithoutTrivia(), symbol, removed.WithoutTrivia().ToString()));
        }

        return removals;
    }

    // The chain with the `?` at `level` (0 = outermost) removed.
    private static ExpressionSyntax? RemoveAt(ConditionalAccessExpressionSyntax c, int level)
    {
        if (level == 0)
        {
            return Splice(c.WhenNotNull, c.Expression);
        }

        return c.WhenNotNull is ConditionalAccessExpressionSyntax inner && RemoveAt(inner, level - 1) is { } r
            ? c.WithWhenNotNull(r)
            : null;
    }

    // `when` with its leftmost binding (`.M`, `[i]`) turned into an access on `receiver`.
    private static ExpressionSyntax? Splice(ExpressionSyntax when, ExpressionSyntax receiver) => when switch
    {
        MemberBindingExpressionSyntax mb => MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
            receiver.WithoutTrailingTrivia(), mb.Name),
        ElementBindingExpressionSyntax eb => ElementAccessExpression(receiver.WithoutTrailingTrivia(),
            eb.ArgumentList),
        InvocationExpressionSyntax i => Splice(i.Expression, receiver) is { } e ? i.WithExpression(e) : null,
        MemberAccessExpressionSyntax m => Splice(m.Expression, receiver) is { } e ? m.WithExpression(e) : null,
        ElementAccessExpressionSyntax a => Splice(a.Expression, receiver) is { } e ? a.WithExpression(e) : null,
        PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } p =>
            Splice(p.Operand, receiver) is { } e ? p.WithOperand(e) : null,
        ConditionalAccessExpressionSyntax ca => Splice(ca.Expression, receiver) is { } e
            ? ca.WithExpression(e)
            : null,
        _ => null,
    };

    private static ExpressionSyntax? LeftmostBinding(ExpressionSyntax when) => when switch
    {
        MemberBindingExpressionSyntax or ElementBindingExpressionSyntax => when,
        InvocationExpressionSyntax i => LeftmostBinding(i.Expression),
        MemberAccessExpressionSyntax m => LeftmostBinding(m.Expression),
        ElementAccessExpressionSyntax a => LeftmostBinding(a.Expression),
        PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } p =>
            LeftmostBinding(p.Operand),
        ConditionalAccessExpressionSyntax ca => LeftmostBinding(ca.Expression),
        _ => null,
    };
}
