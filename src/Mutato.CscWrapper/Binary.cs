using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Mutato;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

sealed partial class SchemataRewriter
{
    // ======================================================================
    //  Expression-level mutations (ternary schemata)
    // ======================================================================

    public override SyntaxNode? VisitBinaryExpression(BinaryExpressionSyntax node)
    {
        // A long || chain of constant ranges is a data table (RangeTables.cs). A directive
        // inside it would leave the collapse unemitted (Schemata), so that chain mutates per term.
        if (AsRangeTable(node) is { } table && ExprMutable(node) && !HasInnerDirective(node))
        {
            return EmitRangeTable(node, table, () => (ExpressionSyntax)MutateBinary(node));
        }

        if (IsConstantConcatRoot(node))
        {
            return FoldedConcat(node, (ExpressionSyntax)MutateBinary(node));
        }

        return MutateBinary(node);
    }

    private SyntaxNode MutateBinary(BinaryExpressionSyntax node)
    {
        var rewritten = (BinaryExpressionSyntax)base.VisitBinaryExpression(node)!;
        if (TypeTestFlip(node, rewritten) is { } typeTest)
        {
            return typeTest;
        }

        var (category, ops) = BinaryCandidates(node);
        var bitwiseOps = BitwiseCandidates(node);
        if (ops.Count == 0 && bitwiseOps.Count == 0)
        {
            return rewritten;
        }
        // The ternary duplicates operands; a declaration in one (`is T x`, `out var x`)
        // would be redeclared. And an IsActive() ternary is not valid in a constant context.
        if (!ExprMutable(node) || DeclaresVariable(node.Left) || DeclaresVariable(node.Right))
        {
            return rewritten;
        }

        // && <-> || changes which operand is sure to run, so a local the original assigns
        // through `out` is no longer definitely assigned where it is read next (CS0165).
        if (node.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression
            && FirstAssignsOuterVariable(node))
        {
            return rewritten;
        }

        // == <-> != flips the value an operand's conditional `out` write rides on. The other
        // swaps keep it: a relational on a lifted `x?.Count(out v)` is false on null either way,
        // and arithmetic carries no when-true state at all.
        if (node.Kind() is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression
            && ValueDecidesAssignment(node))
        {
            return rewritten;
        }

        // A constant that reaches its slot only because it is constant (`byte b = 127 + 1;`,
        // `byte b = 1 << 3;`) would stop converting once it is an IsActive() ternary (CS0266).
        if (ConvertsOnlyAsConstant(node))
        {
            return rewritten;
        }

        // Two constant operands stay constant in the mutant, so csc folds it there as well,
        // and an overflow (`int.MaxValue - 1` -> `+`, CS0220) or a division by a constant
        // zero (`n * 0` -> `/`, CS0020) is a compile error rather than a mutant.
        ops.RemoveAll(op => FoldsToError(node, op));
        // A user type's & / | / && / || swap compiles only if the type has the counterpart
        // (a type may define `|` alone: CS0019).
        // == and != always come in pairs (CS0216), and the numeric rows never see a user type.
        if (node.Kind() is SyntaxKind.BitwiseAndExpression or SyntaxKind.BitwiseOrExpression
                or SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression
            && IsUserDefinedOperator(node))
        {
            ops.RemoveAll(op => !UserOperatorSwapBinds(node, op));
        }

        var wideKind = "";
        if (category == "Comparison" && IsWideComparison(node))
        {
            ops.RemoveAll(op => !WideComparisonBinds(node, op));
            wideKind = $" [{WideKind(node)}]";
        }

        if (ops.Count == 0 && bitwiseOps.Count == 0)
        {
            return rewritten;
        }

        // Bitwise: its rows join the same schema as the & <-> | swap, after it, so
        // the shipped rows keep their shape.
        // csc lexes the schema's text, so a bare binary operand of a Bitwise swap is
        // parenthesised: ^ -> & binds tighter than the ^ it replaces.
        var mutants = ops.Select(op => (category, op, rewritten.Left, rewritten.Right))
            .Concat(bitwiseOps.Select(op => ("Bitwise", op, Grouped(rewritten.Left), Grouped(rewritten.Right))))
            .Select(m => (
                m.Item1,
                (ExpressionSyntax)BinaryExpression(m.op, m.Item3, m.Item4),
                $"{node.OperatorToken.Text}  ->  {OpText(m.op)}{(m.Item1 == category ? wideKind : "")}",
                $"{node.Left} {OpText(m.op)} {node.Right}")).ToList();
        return Schemata(node, rewritten, mutants);
    }

    // Would `left op right` be a constant csc refuses to fold? Integral results are folded
    // exactly and range-checked against the result type; decimal arithmetic throws on the
    // same overflow csc reports. Floating-point folds to infinity or NaN, which is legal. An
    // explicit unchecked context would allow the overflow, but refusing there too is cheap.
    private bool FoldsToError(BinaryExpressionSyntax node, SyntaxKind op)
    {
        if (op is not (SyntaxKind.AddExpression or SyntaxKind.SubtractExpression
                or SyntaxKind.MultiplyExpression or SyntaxKind.DivideExpression)
            || _model.GetConstantValue(node.Left) is not { HasValue: true, Value: { } l }
            || _model.GetConstantValue(node.Right) is not { HasValue: true, Value: { } r }
            || _model.GetTypeInfo(node).Type is not { } type)
        {
            return false;
        }

        try
        {
            if (type.SpecialType == SpecialType.System_Decimal)
            {
                decimal a = Convert.ToDecimal(l), b = Convert.ToDecimal(r);
                _ = op switch
                {
                    SyntaxKind.AddExpression => a + b,
                    SyntaxKind.SubtractExpression => a - b,
                    SyntaxKind.MultiplyExpression => a * b,
                    _ => a / b,
                };
                return false;
            }

            if (IntegralRange(type.SpecialType) is not var (min, max))
            {
                return false;
            }

            System.Numerics.BigInteger x = Whole(l), y = Whole(r);
            if (op == SyntaxKind.DivideExpression && y.IsZero)
            {
                return true;
            }

            var v = op switch
            {
                SyntaxKind.AddExpression => x + y,
                SyntaxKind.SubtractExpression => x - y,
                SyntaxKind.MultiplyExpression => x * y,
                _ => x / y,
            };
            return v < min || v > max;
        }
        catch (Exception e) when (e is OverflowException or DivideByZeroException or InvalidCastException)
        {
            return true;
        }

        static System.Numerics.BigInteger Whole(object o) =>
            o is char c ? c : new System.Numerics.BigInteger(Convert.ToDecimal(o));
    }

    private static (System.Numerics.BigInteger Min, System.Numerics.BigInteger Max)? IntegralRange(SpecialType t) =>
        t switch
        {
            SpecialType.System_Int32 => (int.MinValue, int.MaxValue),
            SpecialType.System_UInt32 => (uint.MinValue, uint.MaxValue),
            SpecialType.System_Int64 => (long.MinValue, long.MaxValue),
            SpecialType.System_UInt64 => (ulong.MinValue, ulong.MaxValue),
            _ => null,
        };

    // ======================================================================
    //  Operator tables
    // ======================================================================

    private (string Category, List<SyntaxKind> Ops) BinaryCandidates(BinaryExpressionSyntax node)
    {
        switch (node.Kind())
        {
            // Valid for ANY type — exactly where the IL path went wrong (signed clt for
            // a reference !=). At source it is trivially safe.
            case SyntaxKind.EqualsExpression:
                return ("Equality", new() { SyntaxKind.NotEqualsExpression });
            case SyntaxKind.NotEqualsExpression:
                return ("Equality", new() { SyntaxKind.EqualsExpression });
            case SyntaxKind.LogicalAndExpression:
                return ("Logical", new() { SyntaxKind.LogicalOrExpression });
            case SyntaxKind.LogicalOrExpression:
                return ("Logical", new() { SyntaxKind.LogicalAndExpression });
            case SyntaxKind.BitwiseAndExpression:
                return (AndOrCategory(node), new() { SyntaxKind.BitwiseOrExpression });
            case SyntaxKind.BitwiseOrExpression:
                return (AndOrCategory(node), new() { SyntaxKind.BitwiseAndExpression });
        }

        // Arithmetic & relational require NUMERIC operands. Ask the model.
        var lt = _model.GetTypeInfo(node.Left).ConvertedType;
        var rt = _model.GetTypeInfo(node.Right).ConvertedType;
        if (!(IsNumeric(lt) && IsNumeric(rt)))
        {
            // A relational swap keeps the expression's type, so past the primitive numerics it
            // needs only the replacement operator to bind (MutateBinary asks, per swap).
            return _gated.Contains(GatedOperator.WideComparisons) && ComparisonSwaps(node.Kind()) is { } wide
                ? ("Comparison", wide)
                : ("", new());
        }

        return node.Kind() switch
        {
            SyntaxKind.AddExpression => ("Arithmetic", new() { SyntaxKind.SubtractExpression }),
            SyntaxKind.SubtractExpression => ("Arithmetic", new() { SyntaxKind.AddExpression }),
            SyntaxKind.MultiplyExpression => ("Arithmetic", new() { SyntaxKind.DivideExpression }),
            SyntaxKind.DivideExpression => ("Arithmetic", new() { SyntaxKind.MultiplyExpression }),
            SyntaxKind.ModuloExpression => ("Arithmetic", new() { SyntaxKind.MultiplyExpression }),
            _ when ComparisonSwaps(node.Kind()) is { } swaps => ("Comparison", swaps),
            _ => ("", new())
        };
    }

    // Relational: boundary shift + negation (Stryker-principled, symmetric).
    private static List<SyntaxKind>? ComparisonSwaps(SyntaxKind kind) => kind switch
    {
        SyntaxKind.LessThanExpression =>
            [SyntaxKind.LessThanOrEqualExpression, SyntaxKind.GreaterThanOrEqualExpression],
        SyntaxKind.LessThanOrEqualExpression => [SyntaxKind.LessThanExpression, SyntaxKind.GreaterThanExpression],
        SyntaxKind.GreaterThanExpression =>
            [SyntaxKind.GreaterThanOrEqualExpression, SyntaxKind.LessThanOrEqualExpression],
        SyntaxKind.GreaterThanOrEqualExpression => [SyntaxKind.GreaterThanExpression, SyntaxKind.LessThanExpression],
        _ => null,
    };

    // A comparison outside the primitive numerics: built-in operators (enums, lifted numerics,
    // pointers) come in full sets of four, so any swap binds; a user-defined one (DateTime,
    // TimeSpan, a domain type) need only declare < with > and <= with >=, so the swap must bind
    // to an operator whose result keeps the expression's type. Dynamic binds at run time: left alone.
    private bool IsWideComparison(BinaryExpressionSyntax node) =>
        ComparisonSwaps(node.Kind()) is not null
        && !(IsNumeric(_model.GetTypeInfo(node.Left).ConvertedType)
            && IsNumeric(_model.GetTypeInfo(node.Right).ConvertedType));

    private bool WideComparisonBinds(BinaryExpressionSyntax node, SyntaxKind op) =>
        _model.GetSymbolInfo(node).Symbol switch
        {
            _ when _model.GetTypeInfo(node).Type is not { SpecialType: SpecialType.System_Boolean } => false,
            IMethodSymbol { MethodKind: MethodKind.BuiltinOperator } => true,
            IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator } => UserOperatorSwapBinds(node, op),
            _ => false,
        };

    // Is Comparison's negation swap offered here, and the complement of the original? A lifted
    // comparison is false on null both ways round, so `!(n > 0)` is not `n <= 0`; and a user type
    // may lack the swapped operator.
    private bool ComparisonNegates(BinaryExpressionSyntax node, SyntaxKind negation) =>
        !IsWideComparison(node)
        || (!IsLifted(_model.GetTypeInfo(node.Left).ConvertedType)
            && !IsLifted(_model.GetTypeInfo(node.Right).ConvertedType)
            && WideComparisonBinds(node, negation));

    private static bool IsLifted(ITypeSymbol? t) =>
        t is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };

    // Measurement only: the operand family a wide comparison was offered on.
    private string WideKind(BinaryExpressionSyntax node)
    {
        var t = _model.GetTypeInfo(node.Left).ConvertedType;
        var lifted = t is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
        if (lifted)
        {
            t = ((INamedTypeSymbol)t!).TypeArguments[0];
        }

        var kind = t switch
        {
            { SpecialType: SpecialType.System_DateTime } => "time",
            { ContainingNamespace.Name: "System", Name: "DateTimeOffset" or "TimeSpan" or "DateOnly" or "TimeOnly" }
                => "time",
            { TypeKind: TypeKind.Enum } => "enum",
            _ when IsNumeric(t) => "numeric",
            _ when IsUserDefinedOperator(node) => "user",
            _ => "other",
        };
        return lifted ? kind + "?" : kind;
    }

    // & <-> | is the same swap on every operand type, but on integers and flags enums (nullable or not) it is a bit
    // operation, which the by-operator summary reports as Bitwise; on bools, and a user type's own operator, Logical.
    private string AndOrCategory(BinaryExpressionSyntax node)
    {
        if (IsUserDefinedOperator(node))
        {
            return "Logical";
        }
        var t = _model.GetTypeInfo(node.Left).ConvertedType;
        if (t is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            t = nullable.TypeArguments[0];
        }
        return IsIntegral(t) || t?.TypeKind == TypeKind.Enum ? "Bitwise" : "Logical";
    }

    // A user type's own operator. An && / || on one binds to its & / | (with operator false / true).
    private bool IsUserDefinedOperator(ExpressionSyntax node) =>
        _model.GetSymbolInfo(node).Symbol is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator };

    // Bitwise on integral operands only: bool & / | / ^ are Logical's (it already swaps
    // & <-> | there), and enums and nullables are left out like the numeric rows leave them.
    // A shift's count is an int whatever the left operand is. `|` gains no `^`: integral `|`
    // packs disjoint bit fields (`tag | (n << 2)`, `(x >> 15) | (x << 17)`), where the two
    // agree, so its survivors are nearly all equivalent. Logical's `|` -> `&` stays the site's mutant.
    private List<SyntaxKind> BitwiseCandidates(BinaryExpressionSyntax node)
    {
        var swaps = node.Kind() switch
        {
            SyntaxKind.LeftShiftExpression => new List<SyntaxKind> { SyntaxKind.RightShiftExpression },
            SyntaxKind.RightShiftExpression => new() { SyntaxKind.LeftShiftExpression },
            SyntaxKind.UnsignedRightShiftExpression => new() { SyntaxKind.LeftShiftExpression },
            SyntaxKind.ExclusiveOrExpression => new()
            {
                SyntaxKind.BitwiseAndExpression,
                SyntaxKind.BitwiseOrExpression
            },
            SyntaxKind.BitwiseAndExpression => new() { SyntaxKind.ExclusiveOrExpression },
            _ => new(),
        };
        if (swaps.Count == 0
            || !IsIntegral(_model.GetTypeInfo(node.Left).ConvertedType)
            || !IsIntegral(_model.GetTypeInfo(node.Right).ConvertedType))
        {
            return new();
        }

        return swaps;
    }

    private List<SyntaxKind> BitwiseCompound(AssignmentExpressionSyntax asn)
    {
        var swaps = asn.Kind() switch
        {
            SyntaxKind.ExclusiveOrAssignmentExpression =>
                new List<SyntaxKind> { SyntaxKind.AndAssignmentExpression, SyntaxKind.OrAssignmentExpression },
            SyntaxKind.LeftShiftAssignmentExpression => new() { SyntaxKind.RightShiftAssignmentExpression },
            SyntaxKind.RightShiftAssignmentExpression => new() { SyntaxKind.LeftShiftAssignmentExpression },
            SyntaxKind.UnsignedRightShiftAssignmentExpression => new() { SyntaxKind.LeftShiftAssignmentExpression },
            _ => new(),
        };
        // A variable the statement declares (`h ^= Read(out var v);`) would be scoped to each
        // switch arm's block, out of reach of the statements after it (CS0103).
        if (swaps.Count == 0 || DeclaresVariable(asn)
            || !IsIntegral(_model.GetTypeInfo(asn.Left).Type)
            || !IsIntegral(_model.GetTypeInfo(asn.Right).ConvertedType))
        {
            return new();
        }

        return swaps;
    }

    // The compound swap is syntax-only, so the SWAPPED operator must actually compile for
    // the operand types. `+=` is defined on string (concat) and delegates, but the swapped
    // `-=` is not → CS0019. Arithmetic swaps therefore
    // require numeric operands on both sides, mirroring BinaryCandidates' semantic gate.
    // Built-in `&=`/`|=` swap within one type domain (bool/integral/enum); on a user type the
    // counterpart must exist, as MutateBinary asks of `&`/`|`.
    private bool CompoundOperandsValid(AssignmentExpressionSyntax asn, SyntaxKind swapKind)
    {
        if (swapKind is SyntaxKind.AndAssignmentExpression or SyntaxKind.OrAssignmentExpression)
        {
            return !IsUserDefinedOperator(asn) || UserCompoundSwapBinds(asn, swapKind);
        }
        var lt = _model.GetTypeInfo(asn.Left).ConvertedType;
        var rt = _model.GetTypeInfo(asn.Right).ConvertedType;
        return IsNumeric(lt) && IsNumeric(rt);
    }

    // Speculative binding for user-defined & / | / && / || swaps without cloning the compilation.
    private bool UserOperatorSwapBinds(BinaryExpressionSyntax node, SyntaxKind op)
    {
        if (_model.GetSymbolInfo(node).Symbol is not IMethodSymbol orig)
        {
            return false;
        }

        var swapped = BinaryExpression(op, node.Left, node.Right);
        if (_model.GetSpeculativeSymbolInfo(node.SpanStart, swapped, SpeculativeBindingOption.BindAsExpression)
                .Symbol is not IMethodSymbol bound)
        {
            return false;
        }

        if (op is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression)
        {
            // User-defined && / || requires operator & / | whose parameters and return type all match
            // the declaring type (CS0217); operator true/false come in pairs (CS0216), so the original
            // && / || already establishes both exist on orig.ReturnType.
            return bound.MethodKind == MethodKind.UserDefinedOperator
                && bound.Parameters.Length == 2
                && SymbolEqualityComparer.Default.Equals(bound.ReturnType, orig.ReturnType)
                && SymbolEqualityComparer.Default.Equals(bound.Parameters[0].Type, bound.ReturnType)
                && SymbolEqualityComparer.Default.Equals(bound.Parameters[1].Type, bound.ReturnType);
        }

        var expectedType = _model.GetTypeInfo(node).Type;
        return SymbolEqualityComparer.Default.Equals(bound.ReturnType, orig.ReturnType)
            || (expectedType is not null
                && _model.Compilation.ClassifyConversion(bound.ReturnType, expectedType).IsImplicit);
    }

    private bool UserCompoundSwapBinds(AssignmentExpressionSyntax asn, SyntaxKind swapKind)
    {
        var swapped = AssignmentExpression(swapKind, asn.Left, asn.Right);
        if (_model.GetSpeculativeSymbolInfo(asn.SpanStart, swapped, SpeculativeBindingOption.BindAsExpression)
                .Symbol is not IMethodSymbol bound)
        {
            return false;
        }

        var lhsType = _model.GetTypeInfo(asn.Left).Type;
        return lhsType is not null
            && (SymbolEqualityComparer.Default.Equals(bound.ReturnType, lhsType)
                || _model.Compilation.ClassifyConversion(bound.ReturnType, lhsType).IsImplicit);
    }

    private static SyntaxKind? CompoundSwap(SyntaxKind k) => k switch
    {
        SyntaxKind.AddAssignmentExpression => SyntaxKind.SubtractAssignmentExpression,
        SyntaxKind.SubtractAssignmentExpression => SyntaxKind.AddAssignmentExpression,
        SyntaxKind.MultiplyAssignmentExpression => SyntaxKind.DivideAssignmentExpression,
        SyntaxKind.DivideAssignmentExpression => SyntaxKind.MultiplyAssignmentExpression,
        SyntaxKind.ModuloAssignmentExpression => SyntaxKind.MultiplyAssignmentExpression,
        SyntaxKind.AndAssignmentExpression => SyntaxKind.OrAssignmentExpression,
        SyntaxKind.OrAssignmentExpression => SyntaxKind.AndAssignmentExpression,
        _ => null
    };
    private static string CompoundText(SyntaxKind k) => k switch
    {
        SyntaxKind.AddAssignmentExpression => "+=",
        SyntaxKind.SubtractAssignmentExpression => "-=",
        SyntaxKind.MultiplyAssignmentExpression => "*=",
        SyntaxKind.DivideAssignmentExpression => "/=",
        SyntaxKind.ModuloAssignmentExpression => "%=",
        SyntaxKind.AndAssignmentExpression => "&=",
        SyntaxKind.OrAssignmentExpression => "|=",
        SyntaxKind.ExclusiveOrAssignmentExpression => "^=",
        SyntaxKind.LeftShiftAssignmentExpression => "<<=",
        SyntaxKind.RightShiftAssignmentExpression => ">>=",
        SyntaxKind.UnsignedRightShiftAssignmentExpression => ">>>=",
        _ => "?"
    };
    private static SyntaxKind? UnarySwap(SyntaxKind k) => k switch
    {
        SyntaxKind.PostIncrementExpression => SyntaxKind.PostDecrementExpression,
        SyntaxKind.PostDecrementExpression => SyntaxKind.PostIncrementExpression,
        SyntaxKind.PreIncrementExpression => SyntaxKind.PreDecrementExpression,
        SyntaxKind.PreDecrementExpression => SyntaxKind.PreIncrementExpression,
        _ => null
    };

    private static string OpText(SyntaxKind k) => k switch
    {
        SyntaxKind.AddExpression => "+",
        SyntaxKind.SubtractExpression => "-",
        SyntaxKind.MultiplyExpression => "*",
        SyntaxKind.DivideExpression => "/",
        SyntaxKind.ModuloExpression => "%",
        SyntaxKind.LessThanExpression => "<",
        SyntaxKind.GreaterThanExpression => ">",
        SyntaxKind.LessThanOrEqualExpression => "<=",
        SyntaxKind.GreaterThanOrEqualExpression => ">=",
        SyntaxKind.EqualsExpression => "==",
        SyntaxKind.NotEqualsExpression => "!=",
        SyntaxKind.LogicalAndExpression => "&&",
        SyntaxKind.LogicalOrExpression => "||",
        SyntaxKind.BitwiseAndExpression => "&",
        SyntaxKind.BitwiseOrExpression => "|",
        SyntaxKind.ExclusiveOrExpression => "^",
        SyntaxKind.LeftShiftExpression => "<<",
        SyntaxKind.RightShiftExpression => ">>",
        SyntaxKind.UnsignedRightShiftExpression => ">>>",
        _ => k.ToString()
    };
}
