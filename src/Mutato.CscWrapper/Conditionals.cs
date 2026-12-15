using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Mutato;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

sealed partial class SchemataRewriter
{
    // Conditional forcing — replace a condition with `true` and with `false`, the C#
    // half of fsc-mutato's gated row and the same category name. Every site carries its
    // sub-shape in the symbol (`force ternary false (bare)`), because each sub-shape is
    // decided on its own (docs/wayfinder/FORCE-CONDITIONALS.md). TWO sub-shapes are default-on,
    // both over a bare bool: a ternary (`ctx.IsInList ? a : b`) and an `if`/`else`, its
    // statement spelling. No shipped operator offers any mutant there, their survivors run at
    // the shipped set's rate and about half are plain test gaps.
    // The else-less `if` over a bare bool has a flag of its own (--bare-if-conditions): it is
    // where Stryker's negate-condition reaches most often, but forced false it skips a lone body
    // (a cancellation poll's `yield break`, a log call) that suites rarely observe.
    // Every other sub-shape stays behind --force-conditionals: a comparison, negation,
    // pattern or compound condition already has its own mutants at the site, and the loop
    // sub-shapes failed on rate or composition.
    //
    // Loops are forced FALSE only. A loop forced true never exits on its own; the loop guard
    // the second pass weaves in is what ends it, so its kill says nothing about any assertion
    // and costs the iteration budget every time.
    public override SyntaxNode? VisitConditionalExpression(ConditionalExpressionSyntax node)
    {
        var rw = (ConditionalExpressionSyntax)base.VisitConditionalExpression(node)!;
        return ForceCondition(node.Condition, rw.Condition, "ternary") is { } forced
            ? rw.WithCondition(forced)
            : rw;
    }

    public override SyntaxNode? VisitWhileStatement(WhileStatementSyntax node)
    {
        var rw = (WhileStatementSyntax)base.VisitWhileStatement(node)!;
        return ForceCondition(node.Condition, rw.Condition, "while", forceTrue: false) is { } forced
            ? rw.WithCondition(forced)
            : rw;
    }

    public override SyntaxNode? VisitDoStatement(DoStatementSyntax node)
    {
        var rw = (DoStatementSyntax)base.VisitDoStatement(node)!;
        return ForceCondition(node.Condition, rw.Condition, "do", forceTrue: false) is { } forced
            ? rw.WithCondition(forced)
            : rw;
    }

    public override SyntaxNode? VisitForStatement(ForStatementSyntax node)
    {
        var rw = (ForStatementSyntax)base.VisitForStatement(node)!;
        return node.Condition is { } c
            && ForceCondition(c, rw.Condition!, "for", forceTrue: false) is { } forced
            ? rw.WithCondition(forced)
            : rw;
    }

    // The forced condition, or null where the row is off or refuses the site:
    // - a constant condition (`true`, `Debug && x` over a `const`): forcing it is a no-op or
    //   the Boolean operator's mutant, and IsActive() makes it non-constant, which changes
    //   reachability — `while (true)` with only inner returns becomes CS0161 on the method
    //   name, outside every schema (InfiniteLoopConditionTests);
    // - a condition that is not `bool` (a user type's `operator true`): no common type with
    //   the literal;
    // - a condition that declares a variable (`is T t`, `out var v`): forced true, `t` is
    //   read unassigned in the body;
    // - a condition that is what assigns an outer local (`int v; if (TryGet(out v)) Use(v)`):
    //   forced true skips the write, CS0165 — FirstAssignsOuterVariable, as for `&&`↔`||`.
    // A site the gate holds back still shows its mutants to the disable comments, so one written for them (a Stryker
    // `Boolean` above an `if`) isn't warned about as covering nothing, just as one naming an excluded operator isn't.
    private ExpressionSyntax? ForceCondition(ExpressionSyntax cond, ExpressionSyntax rewritten, string site,
        bool forceTrue = true, bool forceFalse = true)
    {
        var kind = ConditionKind(Unparenthesize(cond));
        var on = _gated.Contains(GatedOperator.ForceConditionals)
            || kind == "bare" && (site is "ternary" or "if-else"
                || site == "if" && _gated.Contains(GatedOperator.BareIfConditions));
        if (!on && _comments.IsEmpty || !ExprMutable(cond)
            || _model.GetTypeInfo(cond).Type?.SpecialType != SpecialType.System_Boolean
            || _model.GetConstantValue(cond).HasValue
            || DeclaresVariable(cond) || FirstAssignsOuterVariable(cond))
        {
            return null;
        }

        var mutants = new List<(ExpressionSyntax mut, string sym, string repl)>();
        if (forceTrue)
        {
            mutants.Add((LiteralExpression(SyntaxKind.TrueLiteralExpression), $"force {site} true ({kind})", "true"));
        }

        if (forceFalse)
        {
            mutants.Add(
                (LiteralExpression(SyntaxKind.FalseLiteralExpression), $"force {site} false ({kind})", "false"));
        }

        if (!on)
        {
            foreach (var (_, sym, _) in mutants)
            {
                _comments.Reason(cond, "ForcedConditional", sym);
            }
            return null;
        }

        return mutants.Count == 0 ? null : Schemata(cond, rewritten, "ForcedConditional", mutants);
    }

    // What a forced condition overlaps: a comparison already gets Equality/Comparison
    // mutants, `!x` gets Unary's `x`, `a && b` gets Logical's swap; a bare bool (`flag`,
    // `ctx.IsInList`, `M()`) gets nothing from the shipped set. The label is how the
    // measurement reads that overlap per sub-shape.
    private static string ConditionKind(ExpressionSyntax bare) => bare switch
    {
        PrefixUnaryExpressionSyntax u when u.IsKind(SyntaxKind.LogicalNotExpression) => "negation",
        BinaryExpressionSyntax b when b.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression
            or SyntaxKind.BitwiseAndExpression or SyntaxKind.BitwiseOrExpression or SyntaxKind.ExclusiveOrExpression
            => "compound",
        BinaryExpressionSyntax b when b.Kind() is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression
            or SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression
            or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression => "comparison",
        IsPatternExpressionSyntax => "pattern",
        BinaryExpressionSyntax b when b.IsKind(SyntaxKind.IsExpression) => "pattern",
        _ => "bare",
    };
}
