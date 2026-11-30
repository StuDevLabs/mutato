using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

sealed partial class SchemataRewriter
{
    // Return-value family (#412) — replace the value a member returns with its type's
    // default, or negate it for bool: `return e` -> `return !(e)` / `return 0` / `return ""`
    // / `return null`. Kills only where a caller asserts the answer, which is the point: a
    // method whose result no test checks scored well because no operator offered a mutant AT
    // the result. Default-on, measured on five targets (docs/wayfinder/RETURN-VALUES.md):
    // per-file counts of every shipped category unchanged, and survival of covered about a
    // third of the shipped set's.
    //
    // A block `return e;` and an expression body `=> e` are the same site, so both visitors
    // hand the returned expression to ReturnValue, which decides everything else.
    public override SyntaxNode? VisitReturnStatement(ReturnStatementSyntax node)
    {
        var rw = (ReturnStatementSyntax)base.VisitReturnStatement(node)!;
        return node.Expression is { } e && ReturnValue(e, rw.Expression!) is { } m
            ? rw.WithExpression(m)
            : rw;
    }

    public override SyntaxNode? VisitArrowExpressionClause(ArrowExpressionClauseSyntax node)
    {
        var rw = (ArrowExpressionClauseSyntax)base.VisitArrowExpressionClause(node)!;
        if (ReturnValue(node.Expression, rw.Expression) is { } m)
        {
            rw = rw.WithExpression(m);
        }

        // Tell the guard pass, which has no semantic model, whether this body is a value. It
        // turns a mutated body into a block and must choose `return e;` or `e;`, and syntax
        // alone cannot read an aliased task type (`using IntTask = Task<int>;`).
        return node.Parent is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax
            && _model.GetDeclaredSymbol(node.Parent) is IMethodSymbol fn
            ? rw.WithAdditionalAnnotations(GuardRewriter.ArrowReturns(
                !fn.ReturnsVoid && !(fn.IsAsync && fn.ReturnType is not INamedTypeSymbol { Arity: 1 })))
            : rw;
    }

    // An expression lambda's body is its returned value; ReturnedType decides which lambdas
    // qualify (those assigned to a member).
    public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node)
    {
        var rw = (ParenthesizedLambdaExpressionSyntax)base.VisitParenthesizedLambdaExpression(node)!;
        return node.ExpressionBody is { } body && ReturnValue(body, rw.ExpressionBody!) is { } m
            ? rw.WithExpressionBody(m)
            : rw;
    }

    public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node)
    {
        var rw = (SimpleLambdaExpressionSyntax)base.VisitSimpleLambdaExpression(node)!;
        return node.ExpressionBody is { } body && ReturnValue(body, rw.ExpressionBody!) is { } m
            ? rw.WithExpressionBody(m)
            : rw;
    }

    // The schema for one returned expression, or null when the site is refused. The type
    // class comes from the DECLARED return type (the awaited T of an async Task<T> /
    // ValueTask<T>), because that is what the replacement has to convert to; the
    // expression's own type is checked too, so the ternary around it has a natural type.
    private ExpressionSyntax? ReturnValue(ExpressionSyntax e, ExpressionSyntax rw)
    {
        // A collection expression has no natural type, but a return is a target-typed slot,
        // so `(IsActive(id) ? null : [x])` binds exactly as `return [x];` did.
        //
        // A preprocessor directive INSIDE the value (`o is int\n#if NET5_0_OR_GREATER\n or
        // Half\n#endif`) is refused: the schema writes the value twice for the negation,
        // and a repeated `#if` whose `#endif` stays on the `;` is CS1027 for the whole file
        // (Shouldly's Numerics.cs, reverted by the backstop on the first corpus pass).
        var info = _model.GetTypeInfo(e);
        if (!ExprMutable(e) || e.ContainsDirectives || _ignoredMethods.MatchesValue(e, _model) || ReturnedType(
                e) is not { } declared
            || (info.Type ?? (e is CollectionExpressionSyntax ? info.ConvertedType : null))
                is not { TypeKind: not TypeKind.Error } actual
            || !PlainConversion(e))
        {
            return null;
        }

        var admitsNull = declared.IsReferenceType && declared.TypeKind != TypeKind.Dynamic
            && declared.NullableAnnotation != NullableAnnotation.NotAnnotated && !IsTask(declared);

        // A constant in place of the value skips the value's evaluation, so an `out`
        // parameter the value assigns (`return Generate(out hash);`, `=> hash = …`) is
        // unassigned at the return: CS0177, reported on the statement and pinned by the
        // backstop on whatever schema encloses it (Cake.Core's PropertyAliasGenerator lost an
        // `if`'s Equality and Logical mutants that way on the second corpus pass). A local
        // has no such hazard: nothing after a return reads it. Asked last, because it is the
        // one region analysis per site.
        if (DefaultValue(e, rw, declared, actual, admitsNull, "return e -> return ") is not var (mut, sym, repl)
            || _model.AnalyzeDataFlow(e) is not { Succeeded: true } flow
            || flow.WrittenInside.Any(v => v is IParameterSymbol { RefKind: RefKind.Out }))
        {
            return null;
        }

        return Schemata(e, rw, "Return", new() { (mut, sym, repl) });
    }

    // The Return family's type table, shared with InitializerValue (#553): the value of
    // `declared` a slot of that type gets in place of `e`, or null where the family has none.
    // `!(e)` for bool, a typed zero for numbers, "" for string, and null where the caller
    // says the slot admits it. The value already being that default, or a shipped operator
    // already offering the same mutant, is refused here, once for both sites. `site` is the
    // Symbol's prefix ("return e -> return "), completed by the replacement's shape.
    private (ExpressionSyntax Mutant, string Symbol, string Replacement)? DefaultValue(
        ExpressionSyntax e, ExpressionSyntax rw, ITypeSymbol declared, ITypeSymbol actual, bool admitsNull,
        string site)
    {
        var bare = Unparenthesize(e);
        if (declared.SpecialType == SpecialType.System_Boolean)
        {
            // A call to a [DoesNotReturn] method never hands back a value, and the negation
            // still makes the call, so it can never run: an equivalent mutant. FlatSharp's
            // generated vectors return `FSThrow.NotMutable_DeserializedVector()` from every
            // mutating IList member, and the negation survived on each one. The constant
            // replacements below skip the call and its exception, so they stay killable.
            if (actual.SpecialType == SpecialType.System_Boolean && !NegationShipped(bare) && !DeclaresVariable(e)
                && !NeverReturns(bare))
            {
                return (PrefixUnaryExpression(
                    SyntaxKind.LogicalNotExpression,
                    ParenthesizedExpression(rw.WithoutTrivia())),
                    site + "!(e)", $"!({e})");
            }
        }
        else if (IsNumeric(declared))
        {
            if (IsNumeric(actual) && !IsConstantZero(e))
            {
                var zero = TypedZero(declared.SpecialType);
                return (ParseExpression(zero), site + "0", zero);
            }
        }
        else if (declared.SpecialType == SpecialType.System_String)
        {
            if (actual.SpecialType == SpecialType.System_String && !IsEmptyOrLiteralString(bare))
            {
                return (LiteralExpression(
                    SyntaxKind.StringLiteralExpression,
                    Literal("")), site + "\"\"", "\"\"");
            }
        }
        else if (admitsNull)
        {
            if (actual.IsReferenceType && actual.TypeKind != TypeKind.Dynamic
                && _model.GetConstantValue(e) is not { HasValue: true, Value: null })
            {
                return (LiteralExpression(SyntaxKind.NullLiteralExpression), site + "null", "null");
            }
        }

        return null;
    }

    // The value reaches the return type by identity, a reference or numeric widening, or as
    // a target-typed `new()` or collection expression (the return slot types those exactly
    // as before). Anything else is a TARGET-TYPED conversion the ternary would
    // break: `$"…"` returned as FormattableString / IFormattable has the natural type string
    // inside `(IsActive(id) ? null : $"…")`, and string does not convert (CS0029). The same
    // goes for interpolated-string handlers and user-defined conversions.
    private bool PlainConversion(ExpressionSyntax e)
    {
        var c = _model.GetConversion(e);
        return c.IsIdentity || (c.IsImplicit && (c.IsReference || c.IsNumeric || c.IsObjectCreation || c.IsCollectionExpression) && !c.IsUserDefined);
    }

    // A null Task is a crash at the caller's await, not a returned value: the family mutates
    // the awaited value of an async method, never the task itself.
    private static bool IsTask(ITypeSymbol t) =>
        t.OriginalDefinition is INamedTypeSymbol
        {
            Name: "Task",
            ContainingNamespace:
            {
                Name: "Tasks",
                ContainingNamespace: { Name: "Threading", ContainingNamespace.Name: "System" }
            },
        };

    // The type a returned expression converts to, or null for a site the family refuses:
    // void, a bare async Task, a `ref` return, and lambdas / anonymous methods that are not
    // assigned to a member. A lambda's return type is the delegate's, which is often
    // inferred from the body itself (`Select(x => x.Length)`, `var f = () => 1`), so it is
    // not a contract a caller asserts against; a field, property or member assignment
    // declares the delegate type.
    private ITypeSymbol? ReturnedType(ExpressionSyntax e)
    {
        if (_model.GetEnclosingSymbol(e.SpanStart) is not IMethodSymbol
            {
                ReturnsVoid: false, ReturnsByRef: false, ReturnsByRefReadonly: false,
            } fn)
        {
            return null;
        }

        if (fn.MethodKind is MethodKind.LambdaMethod or MethodKind.AnonymousFunction
            && !(fn.DeclaringSyntaxReferences is [var decl] && AssignedToMember(decl.GetSyntax())))
        {
            return null;
        }

        // A constant hash keeps the Equals / GetHashCode contract, so `return 0` from an
        // override is observable only by a test that asserts a hash value: an equivalent.
        // Both of LunrCore's survivors on the first corpus pass were this.
        if (fn is { Name: nameof(GetHashCode), IsOverride: true, Parameters.Length: 0 })
        {
            return null;
        }

        if (!fn.IsAsync)
        {
            return fn.ReturnType;
        }

        return fn.ReturnType is INamedTypeSymbol { Arity: 1 } task ? task.TypeArguments[0] : null;
    }

    // `Func<int> F = () => …;` (a field), `Func<int> P { get; } = () => …;` (a property
    // initializer) and `_f = () => …;` (an assignment to a field or property).
    private bool AssignedToMember(SyntaxNode fn) => fn.Parent switch
    {
        EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax } => true,
        EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax } } => true,
        AssignmentExpressionSyntax a when a.Right == fn =>
            _model.GetSymbolInfo(a.Left).Symbol is IFieldSymbol or IPropertySymbol,
        _ => false,
    };

    private bool NeverReturns(ExpressionSyntax e) =>
        e is InvocationExpressionSyntax
        && _model.GetSymbolInfo(e).Symbol is IMethodSymbol method
        && HasCodeAnalysisAttribute(method, "DoesNotReturnAttribute");

    // Where a shipped operator already offers this exact negation, `!(e)` would be the same
    // mutant twice: a literal (Boolean flips it), `!x` (Unary gives `x`), `a == b` / `a != b`
    // (Equality), and a numeric comparison (Comparison's `<` -> `>=` is `!(a < b)`, except on
    // a floating-point NaN: a mutant only a NaN input can tell apart is a duplicate here).
    private bool NegationShipped(ExpressionSyntax bare) => bare switch
    {
        LiteralExpressionSyntax => true,
        PrefixUnaryExpressionSyntax u when u.IsKind(SyntaxKind.LogicalNotExpression) => true,
        BinaryExpressionSyntax b => BinaryCandidates(b).Category is "Equality" or "Comparison",
        _ => false,
    };

    // Each type compared with its own zero: a float or double through decimal would throw on
    // MaxValue / NaN / infinity (and a throw rolls the whole file back), and round 1e-40 to 0.
    private bool IsConstantZero(ExpressionSyntax e) =>
        _model.GetConstantValue(e) is { HasValue: true, Value: { } v } && v switch
        {
            float f => f == 0f,
            double d => d == 0d,
            decimal m => m == 0m,
            sbyte or byte or short or ushort or int or uint or long or ulong => Convert.ToDecimal(v) == 0m,
            _ => false,
        };

    // Already "" (a constant, or string.Empty), or a string literal — the String operator
    // already blanks a literal, so `return ""` there would be its duplicate.
    private bool IsEmptyOrLiteralString(ExpressionSyntax bare) =>
        bare is LiteralExpressionSyntax
        || _model.GetConstantValue(bare) is { HasValue: true, Value: "" }
        || _model.GetSymbolInfo(bare).Symbol is IFieldSymbol
        {
            Name: "Empty",
            ContainingType.SpecialType: SpecialType.System_String
        };

    // A zero OF the declared type, so the ternary `(IsActive(id) ? 0L : e)` has the type the
    // original had and no conversion question arises; the sub-int types have no suffix.
    private static string TypedZero(SpecialType t) => t switch
    {
        SpecialType.System_UInt32 => "0U",
        SpecialType.System_Int64 => "0L",
        SpecialType.System_UInt64 => "0UL",
        SpecialType.System_Single => "0F",
        SpecialType.System_Double => "0D",
        SpecialType.System_Decimal => "0M",
        SpecialType.System_Byte => "(byte)0",
        SpecialType.System_SByte => "(sbyte)0",
        SpecialType.System_Int16 => "(short)0",
        SpecialType.System_UInt16 => "(ushort)0",
        _ => "0",
    };
}
