using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

/// <summary>
/// Range tables (category <c>DataTable</c>). A long <c>||</c> chain of constant ranges on
/// one operand is a data table spelled as code:
/// <code>
/// c >= 0x05D0 &amp;&amp; c &lt;= 0x05EA || c >= 0x05F0 &amp;&amp; c &lt;= 0x05F4 || … || c == 0x05BE || …
/// </code>
/// A generated table (the RFC 3454 bidi ones, say) yields a survivor for every range edge and every
/// <c>&amp;&amp;</c>/<c>||</c>. No suite pins every edge of a Unicode
/// table, the same reason a large static literal collection is collapsed
/// (docs/DATA-TABLE-MUTANTS.md), so such a chain is collapsed the same way: its per-term mutants
/// are not emitted, and two mutants stand for the table.
/// <list type="bullet">
/// <item><c>range table (N ranges) -> (1 entry)</c>: only the first term is left, so every
/// member past it reads false.</item>
/// <item><c>range table (N ranges) -> true</c>: every value is a member, so a test that checks a
/// non-member reads true.</item>
/// </list>
/// Those are the two directions killed per-term mutants take: a mutant that makes the predicate
/// wrong for many values (<c>&amp;&amp; -> ||</c>, <c>|| -> &amp;&amp;</c>, <c>&lt;= -> ></c>,
/// <c>== -> !=</c>), never an edge flip (<c>>= -> ></c>, <c>&lt;= -> &lt;</c>). <c>--data-detail</c> restores the per-term mutants as data coverage, as it
/// does for a collection table.
///
/// The shape is held tight so a condition is never taken for a table: every term of the chain
/// (looking through parentheses) is a range, <c>x >= C1 &amp;&amp; x &lt;= C2</c> in any of the
/// <c>></c>/<c>&lt;</c>/<c>C &lt;= x</c> spellings with one lower and one upper bound, or a point,
/// <c>x == C</c>; every bound is a compile-time constant; every term tests the same operand, a
/// plain name, member or constant-indexed element; and more than
/// <see cref="RangeTableMinRanges"/> terms are ranges (points don't count toward it). One term
/// that is anything else (a call, a second operand, a nested <c>||</c> under an <c>&amp;&amp;</c>)
/// and the chain mutates term by term.
///
/// The threshold (docs/wayfinder/RANGE-TABLES.md): a chain written as logic (ASCII letter, digit
/// and hex classes) has 2 or 3 ranges and tests that pin real edges, and a table has 11 or more.
/// The collection tables' bound falls between, so one number says where data starts.
/// </summary>
sealed partial class SchemataRewriter
{
    // More than this many range terms, and an all-range chain is a table.
    private const int RangeTableMinRanges = DataTableMinElements;

    private enum BoundSide
    {
        Lower,
        Upper,
        Point,
    }

    // The chain's shape, or null when it isn't a range table.
    private readonly record struct RangeTable(int Ranges, int Points, ExpressionSyntax First);

    private RangeTable? AsRangeTable(BinaryExpressionSyntax node)
    {
        if (!node.IsKind(SyntaxKind.LogicalOrExpression) || IsInsideOrChain(node))
        {
            return null;
        }

        var terms = new List<ExpressionSyntax>();
        FlattenOr(node, terms);
        if (terms.Count <= RangeTableMinRanges)
        {
            return null;
        }

        ExpressionSyntax? operand = null;
        int ranges = 0, points = 0;
        foreach (var term in terms)
        {
            ExpressionSyntax? x;
            if (RangeTerm(term) is { } r)
            {
                x = r;
                ranges++;
            }
            else if (BoundOf(term) is { Side: BoundSide.Point } p)
            {
                x = p.Operand;
                points++;
            }
            else
            {
                return null;
            }

            if (operand is null)
            {
                operand = x;
            }
            else if (!SyntaxFactory.AreEquivalent(operand, x))
            {
                return null;
            }
        }

        // `-> true` is a bool, so the chain must be one: comparisons whose user-defined operators return
        // a type with operator true/false give a ||-chain of that type, which a bool arm can't replace.
        return ranges > RangeTableMinRanges && IsPlainOperand(operand!)
            && _model.GetTypeInfo(node).Type?.SpecialType == SpecialType.System_Boolean
            ? new(ranges, points, terms[0])
            : null;
    }

    // An inner || of a longer chain: only the outermost one is a table's site.
    private static bool IsInsideOrChain(SyntaxNode node)
    {
        var p = node.Parent;
        while (p is ParenthesizedExpressionSyntax)
        {
            p = p.Parent;
        }

        return p is BinaryExpressionSyntax b && b.IsKind(SyntaxKind.LogicalOrExpression);
    }

    private static void FlattenOr(ExpressionSyntax e, List<ExpressionSyntax> terms)
    {
        e = Unparenthesize(e);
        if (e is BinaryExpressionSyntax b && b.IsKind(SyntaxKind.LogicalOrExpression))
        {
            FlattenOr(b.Left, terms);
            FlattenOr(b.Right, terms);
        }
        else
        {
            terms.Add(e);
        }
    }

    // `x >= C1 && x <= C2`, the bounds in either order and any spelling: the operand, or null.
    private ExpressionSyntax? RangeTerm(ExpressionSyntax term) =>
        Unparenthesize(term) is BinaryExpressionSyntax and && and.IsKind(SyntaxKind.LogicalAndExpression)
        && BoundOf(and.Left) is { Side: not BoundSide.Point } a
        && BoundOf(and.Right) is { Side: not BoundSide.Point } b
        && a.Side != b.Side && SyntaxFactory.AreEquivalent(a.Operand, b.Operand)
            ? a.Operand
            : null;

    // One comparison of an operand with a constant: which side of the operand the constant
    // bounds (`x >= C` and `C <= x` are both a lower bound), or Point for `x == C`.
    private (ExpressionSyntax Operand, BoundSide Side)? BoundOf(ExpressionSyntax e)
    {
        if (Unparenthesize(e) is not BinaryExpressionSyntax b)
        {
            return null;
        }

        bool left = IsConstantBound(b.Left), right = IsConstantBound(b.Right);
        if (left == right)
        {
            return null;
        }

        BoundSide? side = b.Kind() switch
        {
            SyntaxKind.GreaterThanOrEqualExpression or SyntaxKind.GreaterThanExpression => right
                ? BoundSide.Lower
                : BoundSide.Upper,
            SyntaxKind.LessThanOrEqualExpression or SyntaxKind.LessThanExpression => right
                ? BoundSide.Upper
                : BoundSide.Lower,
            SyntaxKind.EqualsExpression => BoundSide.Point,
            _ => null,
        };
        return side is { } s ? (Unparenthesize(right ? b.Left : b.Right), s) : null;
    }

    private bool IsConstantBound(ExpressionSyntax e) => _model.GetConstantValue(e) is
    {
        HasValue: true,
        Value: not null
    };

    // An operand both mutants may stop reading: a name, a member of one, or an element at a
    // constant index. Not a call, whose side effects `-> true` would skip.
    private bool IsPlainOperand(ExpressionSyntax e) => Unparenthesize(e) switch
    {
        IdentifierNameSyntax => true,
        MemberAccessExpressionSyntax m when m.IsKind(SyntaxKind.SimpleMemberAccessExpression) =>
            m.Expression is ThisExpressionSyntax || IsPlainOperand(m.Expression),
        ElementAccessExpressionSyntax ea => IsPlainOperand(ea.Expression)
            && ea.ArgumentList.Arguments.All(a => IsConstantBound(a.Expression)),
        CastExpressionSyntax c => IsPlainOperand(c.Expression),
        _ => false,
    };

    private SyntaxNode EmitRangeTable(BinaryExpressionSyntax node, RangeTable table,
        Func<ExpressionSyntax> baseVisit)
    {
        var size = table.Points > 0
            ? $"{table.Ranges} ranges, {table.Points} value{(table.Points == 1 ? "" : "s")}"
            : $"{table.Ranges} ranges";
        var first = table.First.WithoutTrivia();
        var everything = LiteralExpression(SyntaxKind.TrueLiteralExpression);
        return EmitCollapsed(node, baseVisit, new()
        {
            (first, $"range table ({size}) -> (1 entry)", first.ToString()),
            (everything, $"range table ({size}) -> true", "true"),
        });
    }
}
