using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Mutato;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

sealed partial class SchemataRewriter
{
    // Unary ! removal: !x -> x. With --numeric-unary (#417) also -x <-> +x and ~x -> x.
    public override SyntaxNode? VisitPrefixUnaryExpression(PrefixUnaryExpressionSyntax node)
    {
        var rewritten = (PrefixUnaryExpressionSyntax)base.VisitPrefixUnaryExpression(node)!;
        if (UnarySwap(node.Kind()) is { } flipped)
        {
            return ExpressionIncrement(node, rewritten, node.Operand, rewritten.Operand, flipped);
        }

        if (node.Kind() is SyntaxKind.UnaryMinusExpression or SyntaxKind.UnaryPlusExpression
            or SyntaxKind.BitwiseNotExpression)
        {
            return _gated.Contains(GatedOperator.NumericUnary) ? NumericUnary(node, rewritten) : rewritten;
        }

        if (node.Kind() != SyntaxKind.LogicalNotExpression)
        {
            return rewritten;
        }

        if (!ExprMutable(node) || DeclaresVariable(node.Operand) || ValueDecidesAssignment(node.Operand))
        {
            return rewritten;
        }

        return Schemata(node, rewritten, "Unary", new() { (rewritten.Operand, "!x -> x", node.Operand.ToString()) });
    }

    public override SyntaxNode? VisitPostfixUnaryExpression(PostfixUnaryExpressionSyntax node)
    {
        var rewritten = (PostfixUnaryExpressionSyntax)base.VisitPostfixUnaryExpression(node)!;
        return UnarySwap(node.Kind()) is { } flipped
            ? ExpressionIncrement(node, rewritten, node.Operand, rewritten.Operand, flipped)
            : rewritten;
    }

    // ++/-- outside statement position (#527). `x++;` as a statement is VisitExpressionStatement's;
    // everywhere else the site's slot decides the mutants. All are default-on but the for
    // incrementor, which is behind --for-increments: measured on six targets, its kills were four
    // in five index faults or loop-budget trips, and no covered one survived, so it reports that
    // the loop ran (docs/wayfinder/EXPRESSION-INCREMENTS.md).
    // - a value slot (`buf[pos++]`, `if (--refs == 0)`, `var id = _next++`): the direction
    //   flip `x++ -> x--` and the fix swap `x++ -> ++x`. Postfix, the flip reads the same
    //   value and moves the cursor the wrong way; prefix, it changes the value read too. The
    //   swap keeps the final state and changes only the value read.
    // - a statement-expression slot (a for incrementor or initializer, the body of a void
    //   lambda or member): the value is discarded, so only the flip, and the swap would be
    //   equivalent. A ternary is not a statement expression (CS0201), so the schema is
    //   `_ = (IsActive(n) ? i-- : i++)`. Labelled (for) for an incrementor, which runs every
    //   iteration, and (stmt) for the rest, which are the shipped statement row in another
    //   spelling.
    // Refused:
    // - a user-defined ++ (its type need not define --) and `dynamic` (resolved at run time);
    // - an operand that declares a variable (`a[F(out var k)]++`): both arms would declare it;
    // - a discard slot where a symbol named `_` is in scope (`items.ForEach(_ => n++)`): the
    //   assignment would bind to it instead of discarding.
    // Only one arm of the ternary runs, so the operand's side effects (an indexer argument, a
    // property getter and setter) happen exactly once, as before.
    private ExpressionSyntax ExpressionIncrement(ExpressionSyntax node, ExpressionSyntax rewritten,
        ExpressionSyntax operand, ExpressionSyntax rwOperand, SyntaxKind flipped)
    {
        var slot = IncrementSlot(node);
        if (slot is null || slot == "for" && !_gated.Contains(GatedOperator.ForIncrements))
        {
            return rewritten;
        }

        if (!ExprMutable(node) || DeclaresVariable(operand) || !BuiltinIncrement(node, operand))
        {
            return rewritten;
        }

        var discard = slot is "for" or "stmt";
        if (discard && _model.LookupSymbols(node.SpanStart, name: "_").Any())
        {
            return rewritten;
        }

        var prefix = node is PrefixUnaryExpressionSyntax;
        var op = node.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PostIncrementExpression ? "++" : "--";
        var other = op == "++" ? "--" : "++";
        var text = operand.WithoutTrivia().ToString();
        var bare = rwOperand.WithoutTrivia();
        var mutants = new List<(ExpressionSyntax mut, string sym, string repl)>
        {
            (prefix ? PrefixUnaryExpression(flipped, bare) : PostfixUnaryExpression(flipped, bare),
                $"{op} -> {other} ({slot})", prefix ? other + text : text + other),
        };
        if (!discard)
        {
            // A prefix operand is grouped before the postfix goes on: `++*p` swapped must print
            // `(*p)++`, since the text csc lexes reads `*p++` as `*(p++)`, which moves the pointer.
            var swapped = SwapFix(node.Kind());
            var grouped = operand is PrefixUnaryExpressionSyntax;
            mutants.Add((prefix ? PostfixUnaryExpression(swapped, Grouped(bare)) : PrefixUnaryExpression(swapped, bare),
                prefix ? $"{op}x -> x{op} ({slot})" : $"x{op} -> {op}x ({slot})",
                prefix ? (grouped ? $"({text})" : text) + op : op + text));
        }

        var schema = Schemata(node, rewritten, "Update", mutants);
        return discard
            ? AssignmentExpression(SyntaxKind.SimpleAssignmentExpression, IdentifierName("_"), schema.WithoutTrivia())
                .WithTriviaFrom(rewritten)
            : schema;
    }

    // Where a ++/-- sits, which sets the mutants it gets; null for a statement `x++;`, which
    // the shipped Update row already mutates. The labels match the #527 counter
    // (experiments/E527_ExprIncrement), so the measured split reads against the counted one.
    private string? IncrementSlot(ExpressionSyntax node)
    {
        SyntaxNode child = node;
        var parent = node.Parent;
        while (parent is ParenthesizedExpressionSyntax)
        {
            child = parent;
            parent = parent.Parent;
        }

        switch (parent)
        {
            case ExpressionStatementSyntax:
                return null;
            case ForStatementSyntax f when f.Incrementors.Contains(child):
                return "for";
            case ForStatementSyntax f when f.Initializers.Contains(child):
                return "stmt";
            case AnonymousFunctionExpressionSyntax fn when fn.ExpressionBody == child:
                return _model.GetSymbolInfo(fn).Symbol is IMethodSymbol lambda && ReturnsNoValue(lambda)
                    ? "stmt"
                    : "value";
            case ArrowExpressionClauseSyntax arrow:
                return arrow.Parent is not (PropertyDeclarationSyntax or IndexerDeclarationSyntax)
                    && _model.GetDeclaredSymbol(arrow.Parent!) is IMethodSymbol member && ReturnsNoValue(member)
                    ? "stmt"
                    : "value";
            case ArgumentSyntax { Parent: BracketedArgumentListSyntax }:
                return "index";
            case BinaryExpressionSyntax b when b.Kind() is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression
                or SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression
                or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression:
                return "cond";
            default:
                return "value";
        }
    }

    // The built-in ++/-- on a numeric, char, enum or pointer operand (or a nullable of one),
    // where the other direction exists by construction.
    private bool BuiltinIncrement(ExpressionSyntax node, ExpressionSyntax operand)
    {
        if (_model.GetSymbolInfo(node).Symbol is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator })
        {
            return false;
        }

        var t = _model.GetTypeInfo(operand).Type;
        if (t is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } n)
        {
            t = n.TypeArguments[0];
        }

        return t is not null && (t.TypeKind is TypeKind.Enum or TypeKind.Pointer || t.SpecialType is SpecialType.System_Char
            or SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16
            or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32
            or SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_IntPtr
            or SpecialType.System_UIntPtr or SpecialType.System_Single or SpecialType.System_Double
            or SpecialType.System_Decimal);
    }

    private static SyntaxKind SwapFix(SyntaxKind k) => k switch
    {
        SyntaxKind.PostIncrementExpression => SyntaxKind.PreIncrementExpression,
        SyntaxKind.PreIncrementExpression => SyntaxKind.PostIncrementExpression,
        SyntaxKind.PostDecrementExpression => SyntaxKind.PreDecrementExpression,
        _ => SyntaxKind.PostDecrementExpression,
    };

    // -x <-> +x on a numeric operand, ~x -> x on an integral one. The index-from-end `^1` is a
    // prefix operator too, but of its own kind, so it never reaches here. Refused:
    // - unsigned operands: `+u` is a uint and `-u` a long, so the flip changes the type the
    //   schema has to fit (`uint v = +u;` CS0266), and `-` on a ulong does not exist;
    // - a constant that converts only because it is constant: `short s = -1;` and
    //   `uint u = +5;` stop compiling once the literal is inside an IsActive() ternary (CS0266);
    // - a zero operand, where -0 is 0;
    // - a signed minimum (`+int.MinValue`): its negation overflows a checked constant
    //   (CS0220), and in an unchecked context it is itself again.
    // `~b` on a byte is an int and `b` a byte, but the ternary's type is the int again.
    private ExpressionSyntax NumericUnary(PrefixUnaryExpressionSyntax node, PrefixUnaryExpressionSyntax rewritten)
    {
        if (!ExprMutable(node) || DeclaresVariable(node.Operand) || ConvertsOnlyAsConstant(node))
        {
            return rewritten;
        }

        var operand = _model.GetTypeInfo(node.Operand).Type;
        if (node.IsKind(SyntaxKind.BitwiseNotExpression))
        {
            return IsIntegral(operand)
                ? Schemata(node, rewritten, "Unary", new() { (rewritten.Operand, "~x -> x", node.Operand.ToString()) })
                : rewritten;
        }

        if (!IsNumeric(operand) || operand!.SpecialType is SpecialType.System_UInt32 or SpecialType.System_UInt64
            || _model.GetConstantValue(node.Operand) is { HasValue: true, Value: IConvertible c } && c.ToDouble(
                null) == 0
            || _model.GetConstantValue(node.Operand) is { HasValue: true, Value: int.MinValue or long.MinValue })
        {
            return rewritten;
        }

        var minus = node.IsKind(SyntaxKind.UnaryMinusExpression);
        var (flip, text) = minus ? (SyntaxKind.UnaryPlusExpression, "+") : (SyntaxKind.UnaryMinusExpression, "-");
        return Schemata(node, rewritten, "Unary", new()
        {
            // a bare signed operand would print `+ +x` as `++x`
            (PrefixUnaryExpression(flip, Grouped(rewritten.Operand)), minus
                ? "-x -> +x"
                : "+x -> -x", text + node.Operand),
        });
    }
}
