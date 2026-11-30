using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Mutato;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

sealed partial class SchemataRewriter
{
    // Sibling swap: xs.First() -> xs.Last(), s.StartsWith(p) -> s.EndsWith(p), etc. One
    // mechanism over every table in _siblingTables (SiblingSwap.cs), verified against the semantic model
    // so we never emit a swap without a matching overload (would break the build).
    public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
    {
        // A declared invariant (Debug.Assert, ThrowIf*): no mutant anywhere inside it.
        if (CarveOuts.Of(node, _model) == Carve.Invariant)
        {
            return node;
        }

        var rewritten = GuardSyncWait(node, (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!);
        if (node.Expression is not MemberAccessExpressionSyntax ma)
        {
            return rewritten;
        }

        if (_model.GetSymbolInfo(node).Symbol is not IMethodSymbol sym)
        {
            return rewritten;
        }

        if (_gated.Contains(GatedOperator.LinqUnwrap) && LinqUnwrap(node, rewritten, ma, sym) is { } unwrapped)
        {
            return unwrapped;
        }

        if (SiblingSwap.Find(sym, _siblingTables) is not var (table, sibling))
        {
            return rewritten;
        }

        // Both arms carry the whole call, so a variable the receiver or an argument declares
        // (outside a lambda, whose locals are its own) would be declared twice (CS0128).
        if (!ExprMutable(node) || DeclaresVariable(node.Expression) || DeclaresVariableOutsideLambdas(node))
        {
            return rewritten;
        }

        // Two sites where the swapped call is fine but the schema around it is not: inside a
        // `?.` chain the receiver is a member BINDING (`s?.Trim().ToUpper()`), which a ternary
        // cannot carry out of the chain (CS1525); and a discarded result (`s.ToUpper();`,
        // `() => s.ToUpper()` as an Action) is a statement a ternary cannot be (CS0201) — an
        // equivalent mutant besides. Every table, the original Linq one included (#547): its
        // emission at these sites never compiled, and the backstop's revert took the whole
        // file's mutants with it.
        if (IsDiscarded(node) || InConditionalAccessChain(node))
        {
            return rewritten;
        }

        // A same-signature sibling is not yet a proof that the swapped call binds: a named
        // argument keeps its name, and `Math.Round(a: x)` has no `Truncate(a:)`. Every table
        // after the original Linq one (whose emission is pinned as is) binds the swap first.
        if (table != SiblingSwap.Linq && !SwapBinds(node, ma, sym, sibling))
        {
            return rewritten;
        }

        // IndexOf and LastIndexOf agree on whether the value occurs at all, so where the result
        // is only tested for that (`s.IndexOf(c) != -1`, `>= 0`) the swap is a provable
        // equivalent. Measured, not guessed: it was 5 of the first 10 survivors on LunrCore
        // and Shouldly (docs/wayfinder/STRING-METHOD-SWAP.md).
        if (table == SiblingSwap.StringMethods && sym.Name is "IndexOf" or "LastIndexOf"
            && SearchesWholeString(sym) && IsExistenceTest(node))
        {
            return rewritten;
        }

        // Floor, Ceiling, Round and Truncate all return an integral value unchanged, so
        // rounding one (`Math.Floor((double)(a / b))`) is a provable equivalent whichever way.
        if (table.Category == "Math" && sym.Name is "Floor" or "Ceiling" or "Round" or "Truncate"
            && node.ArgumentList.Arguments is [var rounded] && IsIntegralValue(rounded.Expression))
        {
            return rewritten;
        }

        // Zero of one unit is zero of every unit: `t.AddDays(0)`, `TimeSpan.FromSeconds(0)`.
        if (table.Category == "DateTime" && node.ArgumentList.Arguments is [var amount]
            && IsConstantZero(amount.Expression))
        {
            return rewritten;
        }

        var rwMa = (MemberAccessExpressionSyntax)rewritten.Expression;
        var swapped = rewritten.WithExpression(rwMa.WithName(IdentifierName(sibling).WithTriviaFrom(rwMa.Name)));
        var mutants = new List<(ExpressionSyntax, string, string)>
        {
            (swapped, $"{ma.Name.Identifier.Text}() -> {sibling}()",
                node.WithExpression(ma.WithName(IdentifierName(sibling).WithTriviaFrom(ma.Name))).ToString()),
        };
        return Schemata(node, rewritten, table.Category, mutants);
    }

    // The sibling tables' proof (#414, #419, #420): the swapped call, bound where the original stands,
    // resolves to the sibling on the same type and returns exactly what the original did, so
    // nothing around the site can tell the two apart at compile time.
    private bool SwapBinds(InvocationExpressionSyntax node, MemberAccessExpressionSyntax ma, IMethodSymbol sym,
        string sibling)
    {
        var swapped = node.WithExpression(ma.WithName(IdentifierName(sibling).WithTriviaFrom(ma.Name)));
        return _model.GetSpeculativeSymbolInfo(node.SpanStart, swapped, SpeculativeBindingOption.BindAsExpression)
            .Symbol is IMethodSymbol bound
            && bound.Name == sibling
            && SymbolEqualityComparer.Default.Equals(bound.ContainingType, sym.ContainingType)
            && SymbolEqualityComparer.Default.Equals(bound.ReturnType, sym.ReturnType);
    }

    // Linq unwrap (#415): `xs.Where(p)` -> `xs`, `xs.Distinct()` -> `xs`, `xs.Reverse()` -> `xs`.
    // Only Enumerable's own extension, called in reduced form, and only where the receiver's
    // static type IS the call's result type, so the unwrapped site has the type the original
    // had and nothing downstream rebinds: a List<T>, an array, an IOrderedEnumerable<T> or a
    // string receiver is refused rather than left to the backstop. Queryable.Where,
    // List<T>.Reverse() (void, an instance method) and MemoryExtensions.Reverse (a span, void)
    // are other methods and never reach here.
    private static readonly HashSet<string> Unwrappable = ["Where", "Distinct", "Reverse"];

    private ExpressionSyntax? LinqUnwrap(InvocationExpressionSyntax node, InvocationExpressionSyntax rewritten,
        MemberAccessExpressionSyntax ma, IMethodSymbol sym)
    {
        if (!Unwrappable.Contains(sym.Name) || sym.ReducedFrom is null
            || sym.ContainingType?.ToDisplayString() != "System.Linq.Enumerable"
            || ma.Expression is BaseExpressionSyntax
            || _model.GetTypeInfo(ma.Expression).Type is not { } receiverType
            || !SymbolEqualityComparer.Default.Equals(receiverType, sym.ReturnType))
        {
            return null;
        }

        // A variable declared in the call (outside a lambda, whose locals are its own) would be
        // declared in both arms; an outer local the arguments first assign is unassigned after
        // the unwrap arm, which skips them (CS0165); inside a `?.` chain or discarded, a ternary
        // cannot stand.
        if (!ExprMutable(node) || DeclaresVariableOutsideLambdas(node) || FirstAssignsOuterVariable(node)
            || IsDiscarded(node) || InConditionalAccessChain(node))
        {
            return null;
        }

        var receiver = ((MemberAccessExpressionSyntax)rewritten.Expression).Expression;
        return Schemata(node, rewritten, "LinqUnwrap",
            [(receiver.WithoutTrivia(), $"unwrap {sym.Name}()", ma.Expression.ToString())]);
    }

    private static bool DeclaresVariableOutsideLambdas(SyntaxNode n) =>
        n.DescendantNodesAndSelf(d => d is not AnonymousFunctionExpressionSyntax)
            .Any(d => d is SingleVariableDesignationSyntax or DeclarationExpressionSyntax);

    // An expression whose value is already a whole number: integral by type, or converted
    // from one (`(double)(a / b)`, `(double)(long)x`). A built-in cast to a floating type is
    // looked through; a cast to an integral one is the answer. A user-defined conversion is
    // user code, which may return a fraction, so it is never looked through.
    private bool IsIntegralValue(ExpressionSyntax e)
    {
        while (true)
        {
            switch (e)
            {
                case ParenthesizedExpressionSyntax p:
                    e = p.Expression;
                    continue;
                case CastExpressionSyntax c when !IsIntegral(_model.GetTypeInfo(c).Type)
                    && _model.GetOperation(c) is Microsoft.CodeAnalysis.Operations.IConversionOperation
                    {
                        Conversion.IsUserDefined: false
                    }:
                    e = c.Expression;
                    continue;
                default:
                    return IsIntegral(_model.GetTypeInfo(e).Type);
            }
        }
    }

    // The call's value goes nowhere: an expression statement, or the expression body of a
    // lambda / member whose result is void (or a bare Task, for an async lambda).
    private bool IsDiscarded(ExpressionSyntax call)
    {
        if (call.Parent is ExpressionStatementSyntax)
        {
            return true;
        }

        if (call.Parent is not (ArrowExpressionClauseSyntax or LambdaExpressionSyntax { ExpressionBody: not null }))
        {
            return false;
        }

        return _model.GetEnclosingSymbol(call.SpanStart) is IMethodSymbol m
            && (m.ReturnsVoid || (m.IsAsync && m.ReturnType is INamedTypeSymbol { Arity: 0 }));
    }

    // No startIndex / count: the two searches cover the same whole string, which is what
    // makes them agree on found / not found. `IndexOf(v, 5)` searches forward from 5 and
    // `LastIndexOf(v, 5)` backward from it, so a bounded existence test is a real mutant.
    // The searched value is a char, string or Rune, never an int.
    private static bool SearchesWholeString(IMethodSymbol sym) =>
        sym.Parameters.All(p => p.Type.SpecialType != SpecialType.System_Int32);

    // The index is compared only against "not found": `== -1`, `!= -1`, `> -1`, `<= -1`,
    // `>= 0`, `< 0`, either way round, or the same as a pattern (`is -1`, `is not -1`,
    // `is >= 0`). `== 0` ("starts with") and `> 0` are positions, not existence, and stay
    // swappable.
    private bool IsExistenceTest(ExpressionSyntax call)
    {
        SyntaxNode e = call;
        while (e.Parent is ParenthesizedExpressionSyntax p)
        {
            e = p;
        }

        if (e.Parent is IsPatternExpressionSyntax isp && isp.Expression == e)
        {
            return IsExistencePattern(isp.Pattern);
        }

        if (e.Parent is not BinaryExpressionSyntax bin)
        {
            return false;
        }

        var callOnLeft = bin.Left == e;
        var other = callOnLeft ? bin.Right : bin.Left;
        if (ConstantInt(other) is not { } k)
        {
            return false;
        }

        // Normalise to `call <op> k`.
        var kind = callOnLeft ? bin.Kind() : bin.Kind() switch
        {
            SyntaxKind.LessThanExpression => SyntaxKind.GreaterThanExpression,
            SyntaxKind.GreaterThanExpression => SyntaxKind.LessThanExpression,
            SyntaxKind.LessThanOrEqualExpression => SyntaxKind.GreaterThanOrEqualExpression,
            SyntaxKind.GreaterThanOrEqualExpression => SyntaxKind.LessThanOrEqualExpression,
            var same => same,
        };
        return IsExistenceComparison(kind, k);
    }

    private bool IsExistencePattern(PatternSyntax pattern) => pattern switch
    {
        ParenthesizedPatternSyntax p => IsExistencePattern(p.Pattern),
        UnaryPatternSyntax { RawKind: (int)SyntaxKind.NotPattern } n => IsExistencePattern(n.Pattern),
        ConstantPatternSyntax c => ConstantInt(c.Expression) is -1,
        RelationalPatternSyntax r => ConstantInt(
                r.Expression) is { } k && IsExistenceComparison(r.OperatorToken.Kind() switch
            {
                SyntaxKind.LessThanToken => SyntaxKind.LessThanExpression,
                SyntaxKind.LessThanEqualsToken => SyntaxKind.LessThanOrEqualExpression,
                SyntaxKind.GreaterThanToken => SyntaxKind.GreaterThanExpression,
                SyntaxKind.GreaterThanEqualsToken => SyntaxKind.GreaterThanOrEqualExpression,
                _ => SyntaxKind.None,
            }, k),
        _ => false,
    };

    // A constant's integer value whatever its numeric type: `0L` and `0u` ask the same
    // question of an index as `0` (the comparison widens both sides).
    private int? ConstantInt(ExpressionSyntax e) =>
        _model.GetConstantValue(e) is { HasValue: true, Value: { } v } ? v switch
        {
            sbyte or byte or short or ushort or int or uint or long or ulong =>
                Convert.ToDecimal(v) is var d && d is >= int.MinValue and <= int.MaxValue ? (int)d : null,
            float or double => Convert.ToDouble(v) is var x && x == Math.Floor(
                x) && x is >= int.MinValue and <= int.MaxValue ? (int)x : null,
            decimal m => m == decimal.Truncate(m) && m is >= int.MinValue and <= int.MaxValue ? (int)m : null,
            _ => null,
        } : null;

    // `index <op> k` asks only whether the value occurs.
    private static bool IsExistenceComparison(SyntaxKind kind, int k) => (kind, k) switch
    {
        (SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression
            or SyntaxKind.GreaterThanExpression or SyntaxKind.LessThanOrEqualExpression, -1) => true,
        (SyntaxKind.GreaterThanOrEqualExpression or SyntaxKind.LessThanExpression, 0) => true,
        _ => false,
    };

    // The call's receiver chain bottoms out in a `?.` binding: `.Trim().ToUpper()` in
    // `s?.Trim().ToUpper()`.
    private static bool InConditionalAccessChain(ExpressionSyntax e)
    {
        while (true)
        {
            switch (e)
            {
                case InvocationExpressionSyntax i:
                    e = i.Expression;
                    break;
                case MemberAccessExpressionSyntax m:
                    e = m.Expression;
                    break;
                case ElementAccessExpressionSyntax a:
                    e = a.Expression;
                    break;
                case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } p:
                    e = p.Operand;
                    break;
                case MemberBindingExpressionSyntax or ElementBindingExpressionSyntax:
                    return true;
                default:
                    return false;
            }
        }
    }
}
