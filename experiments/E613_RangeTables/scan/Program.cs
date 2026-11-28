// range-scan: the counter behind docs/wayfinder/RANGE-TABLES.md (#613).
//
// Finds every maximal `||` chain whose terms are range conjunctions (`x >= C1 && x <= C2`, any
// of the `>`/`<`/`C <= x` spellings) or point tests (`x == C`) on one operand, and every chain
// that comes close (at least two range terms, but a term or an operand that doesn't fit).
// Syntax-only: a bound counts as constant when it is a literal (signed, cast or parenthesised);
// an identifier or member access bound is reported separately as "named", since only the
// semantic model knows whether it is a const.
//
// Usage: range-scan < files.txt > chains.tsv   (one .cs path per line)
// Columns: file, start line, start col, end line, end col (1-based, mutato's convention),
//          shape (exact | near), ranges, points, other terms, bounds (literal | named),
//          operand, first line of the chain.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal static class Program
{
    private static int Main()
    {
        Console.WriteLine("file\tsl\tsc\tel\tec\tshape\tranges\tpoints\tother\tbounds\toperand\ttext");
        string? path;
        while ((path = Console.ReadLine()) is not null)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path);
            foreach (var or in tree.GetRoot().DescendantNodes().OfType<BinaryExpressionSyntax>())
            {
                if (!or.IsKind(SyntaxKind.LogicalOrExpression) || IsInnerOr(or))
                {
                    continue;
                }

                Report(path, or);
            }
        }

        return 0;
    }

    // Only the outermost || of a chain (looking through parentheses) is reported.
    private static bool IsInnerOr(SyntaxNode n)
    {
        var p = n.Parent;
        while (p is ParenthesizedExpressionSyntax)
        {
            p = p.Parent;
        }

        return p is BinaryExpressionSyntax b && b.IsKind(SyntaxKind.LogicalOrExpression);
    }

    private static ExpressionSyntax Strip(ExpressionSyntax e)
    {
        while (e is ParenthesizedExpressionSyntax p)
        {
            e = p.Expression;
        }

        return e;
    }

    private static void Flatten(ExpressionSyntax e, List<ExpressionSyntax> terms)
    {
        e = Strip(e);
        if (e is BinaryExpressionSyntax b && b.IsKind(SyntaxKind.LogicalOrExpression))
        {
            Flatten(b.Left, terms);
            Flatten(b.Right, terms);
        }
        else
        {
            terms.Add(e);
        }
    }

    private enum Bound { None, Lower, Upper }

    // A literal, possibly signed, cast or parenthesised: constant on syntax alone.
    private static bool IsLiteral(ExpressionSyntax e) => Strip(e) switch
    {
        LiteralExpressionSyntax l => l.IsKind(SyntaxKind.NumericLiteralExpression) || l.IsKind(SyntaxKind.CharacterLiteralExpression),
        PrefixUnaryExpressionSyntax u => IsLiteral(u.Operand),
        CastExpressionSyntax c => IsLiteral(c.Expression),
        _ => false,
    };

    // A name that may be a const (only the semantic model can say).
    private static bool IsNamed(ExpressionSyntax e) => Strip(e) switch
    {
        IdentifierNameSyntax => true,
        MemberAccessExpressionSyntax m => m.Expression is IdentifierNameSyntax or MemberAccessExpressionSyntax or PredefinedTypeSyntax,
        CastExpressionSyntax c => IsNamed(c.Expression),
        _ => false,
    };

    private sealed class Chain
    {
        public ExpressionSyntax? Operand;
        public bool OperandMismatch;
        public bool Named;
        public int Ranges, Points, Other;
    }

    // One side of a comparison is the bound, the other the operand. When both sides are names
    // (`Lo <= x`), syntax can't tell which is the const, so both readings are offered and the
    // caller keeps the one whose operand agrees with the rest of the term or chain.
    private static List<(ExpressionSyntax operand, ExpressionSyntax bound, Bound kind)> Compare(ExpressionSyntax e)
    {
        var found = new List<(ExpressionSyntax, ExpressionSyntax, Bound)>();
        if (Strip(e) is not BinaryExpressionSyntax b)
        {
            return found;
        }

        var (l, r) = (Strip(b.Left), Strip(b.Right));
        bool lc = IsLiteral(l) || IsNamed(l), rc = IsLiteral(r) || IsNamed(r);
        foreach (var constRight in new[] { true, false })
        {
            // the bound side must look constant, and a literal is never the operand
            if (constRight ? !rc || IsLiteral(l) : !lc || IsLiteral(r))
            {
                continue;
            }

            Bound? kind = b.Kind() switch
            {
                SyntaxKind.GreaterThanOrEqualExpression or SyntaxKind.GreaterThanExpression => constRight ? Bound.Lower : Bound.Upper,
                SyntaxKind.LessThanOrEqualExpression or SyntaxKind.LessThanExpression => constRight ? Bound.Upper : Bound.Lower,
                SyntaxKind.EqualsExpression => Bound.None,
                _ => null,
            };
            if (kind is { } k)
            {
                found.Add(constRight ? (l, r, k) : (r, l, k));
            }
        }

        return found;
    }

    private static void Use(Chain c, ExpressionSyntax operand, ExpressionSyntax bound)
    {
        if (!IsLiteral(bound))
        {
            c.Named = true;
        }

        if (c.Operand is null)
        {
            c.Operand = operand;
        }
        else if (!SyntaxFactory.AreEquivalent(c.Operand, operand))
        {
            c.OperandMismatch = true;
        }
    }

    private static bool Agrees(Chain c, ExpressionSyntax operand) =>
        c.Operand is null || SyntaxFactory.AreEquivalent(c.Operand, operand);

    private static void Classify(Chain c, ExpressionSyntax term)
    {
        if (term is BinaryExpressionSyntax and && and.IsKind(SyntaxKind.LogicalAndExpression))
        {
            var pairs = (from a in Compare(and.Left)
                         from b in Compare(and.Right)
                         where a.kind != Bound.None && b.kind != Bound.None && a.kind != b.kind
                             && SyntaxFactory.AreEquivalent(a.operand, b.operand)
                         select (a, b)).ToList();
            if (pairs.Count > 0)
            {
                var (a, b) = pairs.FirstOrDefault(p => Agrees(c, p.a.operand), pairs[0]);
                Use(c, a.operand, a.bound);
                Use(c, b.operand, b.bound);
                c.Ranges++;
                return;
            }
        }

        if (term is BinaryExpressionSyntax eq && eq.IsKind(SyntaxKind.EqualsExpression) && Compare(eq) is { Count: > 0 } ps)
        {
            var p = ps.FirstOrDefault(x => Agrees(c, x.operand), ps[0]);
            Use(c, p.operand, p.bound);
            c.Points++;
            return;
        }

        c.Other++;
    }

    // A TSV cell on one line: tabs and line breaks inside an operand or chain text become spaces.
    private static string OneCell(string s) => s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

    private static void Report(string path, BinaryExpressionSyntax or)
    {
        var terms = new List<ExpressionSyntax>();
        Flatten(or, terms);
        var c = new Chain();
        foreach (var t in terms)
        {
            Classify(c, t);
        }

        if (c.Ranges < 2)
        {
            return;
        }

        var shape = c.Other == 0 && !c.OperandMismatch ? "exact" : "near";
        var span = or.GetLocation().GetLineSpan();
        var first = OneCell(or.ToString().Split('\n')[0].Trim());
        Console.WriteLine(string.Join('\t',
            path,
            span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
            span.EndLinePosition.Line + 1, span.EndLinePosition.Character + 1,
            c.OperandMismatch ? shape + "-operands" : shape, c.Ranges, c.Points, c.Other,
            c.Named ? "named" : "literal", OneCell(c.Operand?.ToString() ?? ""), first.Length > 100 ? first[..100] : first));
    }
}
