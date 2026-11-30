using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

sealed partial class SchemataRewriter
{
    public override SyntaxNode? VisitLiteralExpression(LiteralExpressionSyntax node)
    {
        var kind = node.Kind();

        // Boolean literal flip: true <-> false.
        if (kind is SyntaxKind.TrueLiteralExpression or SyntaxKind.FalseLiteralExpression)
        {
            // Skip the argument to ConfigureAwait(...): flipping continueOnCapturedContext has no
            // observable behavioural difference in a test host (no captured SynchronizationContext),
            // so it is an equivalent-mutant factory — on async-heavy code it dominates the survivor
            // list and depresses the score with noise no assertion can catch. (Real-world:
            // EnumerableAsyncProcessor, 53 of 96 survivors were ConfigureAwait(false)->true.)
            // Skip an infinite loop's condition too: reachability reads `while (true)` as a
            // constant, and a method whose only exits are returns inside the loop compiles only
            // because the loop's end is unreachable. An IsActive() ternary is not constant, so the
            // method falls off its end (CS0161) on its NAME, where no mutant can be blamed and
            // the backstop reverts the whole file. (Real-world: Dekaf, a CAS-retry loop.)
            if (IsConfigureAwaitArgument(node) || IsLoopCondition(node) || !ExprMutable(node)
                || OperandOfValueDecidingSite(node))
            {
                return node;
            }

            var flip = kind == SyntaxKind.TrueLiteralExpression
                ? SyntaxKind.FalseLiteralExpression
                : SyntaxKind.TrueLiteralExpression;
            var flipText = kind == SyntaxKind.TrueLiteralExpression ? "false" : "true";
            return Schemata(node, node, "Boolean",
                new() { ((ExpressionSyntax)LiteralExpression(flip), $"{node} -> {flipText}", flipText) });
        }

        // String literal: "x" -> "" (or a marker if already empty).
        if (kind == SyntaxKind.StringLiteralExpression)
        {
            // Skip diagnostic message text, an argument to any call in the carve-out registry
            // (CarveOuts.cs: exception ctors, ILogger.Log*, Debug / Trace): no assertion checks
            // the wording, so blanking it is an equivalent-mutant factory that dominates the
            // survivor list on guard-heavy code — same failure mode as ConfigureAwait above.
            // (Real-world: Polly.Specs, 56 of 114 survivors were exception-message strings;
            // Polly.Core, all 14 String survivors were exception / Debug.Assert messages.)
            if (CarveOuts.IsCarvedArgument(node, _model) || !ExprMutable(node))
            {
                return node;
            }

            var s = node.Token.ValueText;
            var repl = s.Length == 0 ? "Mutato mutato mutato!" : "";
            return Schemata(node, node, "String", new()
            {
                ((ExpressionSyntax)LiteralExpression(SyntaxKind.StringLiteralExpression, Literal(repl)),
                 $"\"{Trunc(s)}\" -> \"{Trunc(repl)}\"", $"\"{repl}\"")
            });
        }

        // Numeric literal: n -> n±1 (opt-in; noisy, many equivalents). A literal that reaches
        // its slot only as a constant (`byte b = 127;`) stops converting inside an IsActive() ternary.
        if (_numericLiterals && kind == SyntaxKind.NumericLiteralExpression && node.Token.Value is int v)
        {
            if (!ExprMutable(node) || ConvertsOnlyAsConstant(node))
            {
                return node;
            }

            return Schemata(node, node, "Literal", new()
            {
                ((ExpressionSyntax)LiteralExpression(
                    SyntaxKind.NumericLiteralExpression,
                    Literal(v + 1)), $"{v} -> {v + 1}", $"{v + 1}"),
                ((ExpressionSyntax)LiteralExpression(
                    SyntaxKind.NumericLiteralExpression,
                    Literal(v - 1)), $"{v} -> {v - 1}", $"{v - 1}"),
            });
        }

        return base.VisitLiteralExpression(node);
    }

    // string.Empty -> the marker "" gets (#528): the field spelling of the same value, so
    // `return string.Empty;` scores as `return "";` does. Same carve-outs as a
    // literal. Being a static readonly field, not a constant, it never sits in a constant
    // context; what a literal never meets is a nameof, a ref / in slot (the ternary is not a
    // variable, CS8156), and an expression tree (ExprMutable).
    public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
    {
        var rewritten = GuardResult(node, base.VisitMemberAccessExpression(node));
        if (!IsStringEmpty(node) || InNameof(node) || IsRefOperand(node)
            || CarveOuts.IsCarvedArgument(node, _model) || !ExprMutable(node))
        {
            return rewritten;
        }

        const string marker = "Mutato mutato mutato!";
        return Schemata(node, node, "String", new()
        {
            ((ExpressionSyntax)LiteralExpression(SyntaxKind.StringLiteralExpression, Literal(marker)),
             $"{node} -> \"{marker}\"", $"\"{marker}\""),
        });
    }

    // Bound to System.String.Empty, however it is spelled (`string.Empty`, `String.Empty`,
    // `System.String.Empty`, an alias): a user type's own `Empty` is not this value.
    private bool IsStringEmpty(MemberAccessExpressionSyntax node) =>
        node.IsKind(SyntaxKind.SimpleMemberAccessExpression)
        && node.Name.Identifier.ValueText == "Empty"
        && _model.GetSymbolInfo(node).Symbol is IFieldSymbol
        {
            Name: "Empty",
            ContainingType.SpecialType: SpecialType.System_String
        };

    private static bool InNameof(SyntaxNode node) =>
        node.Ancestors().Any(a => a is InvocationExpressionSyntax
        {
            Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" }
        });

    // `ref string.Empty` and `M(in string.Empty)` need a variable; a ternary is a value.
    private static bool IsRefOperand(SyntaxNode node)
    {
        var n = node;
        while (n.Parent is ParenthesizedExpressionSyntax p)
        {
            n = p;
        }

        return n.Parent is RefExpressionSyntax
            || n.Parent is ArgumentSyntax a && !a.RefKindKeyword.IsKind(SyntaxKind.None);
    }

    // The bool literal is the sole argument to `.ConfigureAwait(<here>)` — an equivalent mutant.
    private static bool IsConfigureAwaitArgument(SyntaxNode node) =>
        node.Parent is ArgumentSyntax
        {
            Parent: ArgumentListSyntax
            {
                Arguments.Count: 1,
                Parent: InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ConfigureAwait" }
                }
            }
        };

    // The node, unparenthesised, is the whole condition of a while / do / for loop.
    private static bool IsLoopCondition(SyntaxNode node)
    {
        var n = node;
        while (n.Parent is ParenthesizedExpressionSyntax p)
        {
            n = p;
        }

        return n.Parent switch
        {
            WhileStatementSyntax w => w.Condition == n,
            DoStatementSyntax d => d.Condition == n,
            ForStatementSyntax f => f.Condition == n,
            _ => false,
        };
    }

    // A literal whose flip changes what its expression's value says about a conditional write:
    // `(b && M(out v)) == true` -> `== false` is true when M never ran, and so is
    // `x?.M(out v) ?? false` -> `?? true` when x is null. `x?.M(out v) == true` -> `== false`
    // is not: either comparison is false on null. Only when the `?.` access IS the other
    // operand: `(x?.M(out v) == true) == true` -> `== false` is true on null. The literal
    // stands for the whole constant around it (`(bool)true`, `!false`): the flip makes all of it
    // non-constant.
    private bool OperandOfValueDecidingSite(LiteralExpressionSyntax literal)
    {
        SyntaxNode n = literal;
        while (n.Parent is ExpressionSyntax p
               && (p is ParenthesizedExpressionSyntax || _model.GetConstantValue(p).HasValue))
        {
            n = p;
        }

        return n.Parent switch
        {
            BinaryExpressionSyntax b when b.Kind() is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression =>
                ValueDecidesAssignment(
                    b,
                    Unparenthesize(b.Left == n ? b.Right : b.Left) as ConditionalAccessExpressionSyntax),
            BinaryExpressionSyntax b => ValueDecidesAssignment(b),
            ConditionalExpressionSyntax c => ValueDecidesAssignment(c),
            _ => false,
        };
    }

    private static string Trunc(string s) => s.Length <= 16 ? s : s[..16] + "…";
}
