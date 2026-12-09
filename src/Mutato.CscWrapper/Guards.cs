using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

// The injected runtime (MutantContext + the guard exceptions) is compiled INTO the
// target assembly, so its top-level types would otherwise land on the target's PUBLIC
// API surface — tripping public-API-approval / reflect-over-types convention tests
// (e.g. PublicApiGenerator, ApiApprover) that many libraries run. The instrumented code
// only ever calls the runtime from within the same assembly, and cross-copy state is
// shared through corlib-typed AppDomain cells (never a direct type reference), so the
// injected copy needs no more than assembly-internal visibility. Demote every top-level
// `public` type in the injected source to `internal`; members and nested types are left
// alone (an internal container already caps their effective accessibility). This runs
// only on the injected tree — the standalone Mutato.Runtime.dll stays public.
sealed class RuntimeVisibilityRewriter : CSharpSyntaxRewriter
{
    public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax node)
    {
        if (node.Parent is BaseNamespaceDeclarationSyntax or CompilationUnitSyntax)
        {
            var pub = node.Modifiers.FirstOrDefault(m => m.IsKind(SyntaxKind.PublicKeyword));
            if (pub != default)
            {
                var intl = Token(SyntaxKind.InternalKeyword)
                    .WithLeadingTrivia(pub.LeadingTrivia)
                    .WithTrailingTrivia(pub.TrailingTrivia);
                node = node.WithModifiers(node.Modifiers.Replace(pub, intl));
            }
        }

        return base.VisitClassDeclaration(node);
    }
}

/// <summary>
/// Second pass — weaves the loop / recursion guards into the schemata-rewritten tree,
/// giving the source front-end parity with the retired IL weave's hazard hardening.
/// Runs AFTER <see cref="SchemataRewriter"/>: it keys off the <c>MutantContext.IsActive(id)</c>
/// markers the schemata leaves behind, so a guard is only injected into a scope that
/// actually contains a mutation — matching the IL weave's "only woven methods" blast
/// radius (crucial: the loop budget must never fire on an un-mutated legitimate hot loop).
///
/// - Recursion guard: <c>MutantContext.GuardStack()</c> prepended at method entry — a
///   mutant that breaks a base case throws a catchable exception instead of overflowing
///   the stack and killing the warm host.
/// - Loop guard: each <c>for/foreach/while/do</c> gets a per-call counter and a
///   <c>MutantContext.LoopStep(++counter)</c> at the top of its body — a mutant that turns
///   the loop infinite (<c>i++</c>→<c>i--</c>, flipped condition) throws at the budget
///   rather than hanging until the orchestrator timeout.
///
/// Scope-precise: a member is only guarded when the mutation is in its OWN body (nested
/// lambdas / local functions are separate scopes, guarded when visited in their own right).
/// Note (parity gaps, backstopped by the orchestrator timeout): recursion guards are not
/// woven into lambdas (self-recursion via a captured delegate is exotic — lambdas still get
/// loop guards); goto-based loops have no loop syntax to wrap and rely on the timeout.
/// </summary>
sealed class GuardRewriter : CSharpSyntaxRewriter
{
    private int _seq;
    private int Next() => _seq++;

    // ---- Method-like scopes: recursion guard + loop guard ----------------

    public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
    {
        var v = (MethodDeclarationSyntax)base.VisitMethodDeclaration(node)!;
        if (v.Body is { } b)
        {
            return HasOwnMutation(node.Body!) ? v.WithBody(GuardBlock(b, addStack: true)) : v;
        }

        if (v.ExpressionBody is { } arrow && HasOwnMutation(node.ExpressionBody!) && Blockable(
                node.ExpressionBody!,
                v.SemicolonToken))
        {
            return v.WithBody(
                    ArrowToBlock(
                    arrow,
                    ValueReturning(node.ExpressionBody!, node.Modifiers, node.ReturnType),
                    v.SemicolonToken))
                .WithExpressionBody(null).WithSemicolonToken(default);
        }

        return v;
    }

    public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node)
    {
        var v = (LocalFunctionStatementSyntax)base.VisitLocalFunctionStatement(node)!;
        if (v.Body is { } b)
        {
            return HasOwnMutation(node.Body!) ? v.WithBody(GuardBlock(b, addStack: true)) : v;
        }

        if (v.ExpressionBody is { } arrow && HasOwnMutation(node.ExpressionBody!) && Blockable(
                node.ExpressionBody!,
                v.SemicolonToken))
        {
            return v.WithBody(
                    ArrowToBlock(
                    arrow,
                    ValueReturning(node.ExpressionBody!, node.Modifiers, node.ReturnType),
                    v.SemicolonToken))
                .WithExpressionBody(null).WithSemicolonToken(default);
        }

        return v;
    }

    public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax node)
    {
        var v = (ConstructorDeclarationSyntax)base.VisitConstructorDeclaration(node)!;
        if (v.Body is { } b)
        {
            return HasOwnMutation(node.Body!) ? v.WithBody(GuardBlock(b, addStack: true)) : v;
        }

        if (v.ExpressionBody is { } arrow && HasOwnMutation(node.ExpressionBody!) && Blockable(
                node.ExpressionBody!,
                v.SemicolonToken))
        {
            return v.WithBody(ArrowToBlock(arrow, valueReturning: false, v.SemicolonToken))
                .WithExpressionBody(null).WithSemicolonToken(default);
        }

        return v;
    }

    public override SyntaxNode? VisitOperatorDeclaration(OperatorDeclarationSyntax node)
    {
        var v = (OperatorDeclarationSyntax)base.VisitOperatorDeclaration(node)!;
        if (v.Body is { } b)
        {
            return HasOwnMutation(node.Body!) ? v.WithBody(GuardBlock(b, addStack: true)) : v;
        }

        if (v.ExpressionBody is { } arrow && HasOwnMutation(node.ExpressionBody!) && Blockable(
                node.ExpressionBody!,
                v.SemicolonToken))
        {
            return v.WithBody(ArrowToBlock(arrow, valueReturning: true, v.SemicolonToken))
                .WithExpressionBody(null).WithSemicolonToken(default);
        }

        return v;
    }

    public override SyntaxNode? VisitConversionOperatorDeclaration(ConversionOperatorDeclarationSyntax node)
    {
        var v = (ConversionOperatorDeclarationSyntax)base.VisitConversionOperatorDeclaration(node)!;
        if (v.Body is { } b)
        {
            return HasOwnMutation(node.Body!) ? v.WithBody(GuardBlock(b, addStack: true)) : v;
        }

        if (v.ExpressionBody is { } arrow && HasOwnMutation(node.ExpressionBody!) && Blockable(
                node.ExpressionBody!,
                v.SemicolonToken))
        {
            return v.WithBody(ArrowToBlock(arrow, valueReturning: true, v.SemicolonToken))
                .WithExpressionBody(null).WithSemicolonToken(default);
        }

        return v;
    }

    public override SyntaxNode? VisitAccessorDeclaration(AccessorDeclarationSyntax node)
    {
        var v = (AccessorDeclarationSyntax)base.VisitAccessorDeclaration(node)!;
        // get returns the property value; set/init/add/remove are void.
        var valueReturning = node.Keyword.IsKind(SyntaxKind.GetKeyword);
        if (v.Body is { } b)
        {
            return HasOwnMutation(node.Body!) ? v.WithBody(GuardBlock(b, addStack: true)) : v;
        }

        if (v.ExpressionBody is { } arrow && HasOwnMutation(node.ExpressionBody!) && Blockable(
                node.ExpressionBody!,
                v.SemicolonToken))
        {
            return v.WithBody(ArrowToBlock(arrow, valueReturning, v.SemicolonToken))
                .WithExpressionBody(null).WithSemicolonToken(default);
        }

        return v;
    }

    // ---- Lambda scopes: loop guard only (block-bodied) -------------------

    public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node)
    {
        var v = (ParenthesizedLambdaExpressionSyntax)base.VisitParenthesizedLambdaExpression(node)!;
        return v.Block is { } b && HasOwnMutation(node.Block!) ? v.WithBlock(GuardBlock(b, addStack: false)) : v;
    }

    public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node)
    {
        var v = (SimpleLambdaExpressionSyntax)base.VisitSimpleLambdaExpression(node)!;
        return v.Block is { } b && HasOwnMutation(node.Block!) ? v.WithBlock(GuardBlock(b, addStack: false)) : v;
    }

    public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node)
    {
        var v = (AnonymousMethodExpressionSyntax)base.VisitAnonymousMethodExpression(node)!;
        return v.Block is { } b && HasOwnMutation(node.Block!) ? v.WithBlock(GuardBlock(b, addStack: false)) : v;
    }

    // ---- Builders --------------------------------------------------------

    // Guard this scope's OWN loops (LoopWrapper stops at nested scopes, which were
    // already guarded by base.Visit), then optionally prepend the recursion guard.
    private BlockSyntax GuardBlock(BlockSyntax body, bool addStack)
    {
        var guarded = (BlockSyntax)new LoopWrapper(Next).Visit(body)!;
        if (addStack)
        {
            guarded = guarded.WithStatements(guarded.Statements.Insert(0, GuardStackStmt()));
        }

        return guarded;
    }

    // A `;` with directives in its LEADING trivia is shared by alternative declarations
    // (`#if A … => x #else … => y #endif ;`). Dropping it drops the `#else`/`#endif` (CS1027),
    // so such a member keeps its arrow body: its mutants still run, without the recursion
    // guard, which is hardening rather than correctness. The same goes for a directive inside
    // the arrow clause: the conversion drops the `=>` token and resets the expression's leading
    // trivia, so an `#endif` closing an `#if` around the constraint clause or an `#if`
    // splitting the body (`=> #if NET false; #else … #endif`) would be lost.
    private static bool Blockable(ArrowExpressionClauseSyntax arrow, SyntaxToken semicolon) =>
        !semicolon.LeadingTrivia.Any(t => t.IsDirective) && !arrow.DescendantTrivia().Any(t => t.IsDirective);

    // The `;` the conversion drops carries the line's trailing newline. Without it on the
    // block's `}`, a directive that follows the member (`#endif` closing an `#if NET`
    // around it) lands mid-line: CS1040, a whole-file revert (OpenTelemetry's
    // BaggagePropagator, once the Return operator put a mutant in nearly every expression body).
    private static BlockSyntax ArrowToBlock(
        ArrowExpressionClauseSyntax arrow,
        bool valueReturning,
        SyntaxToken semicolon)
    {
        // `=> throw e` is valid for any return type; it becomes a throw STATEMENT, not
        // `return throw e` (which is illegal). A leading space keeps `return`/`throw`
        // from fusing with the expression (the tree is rendered verbatim, not normalized).
        var sp = SyntaxFactory.Space;
        StatementSyntax body = arrow.Expression is ThrowExpressionSyntax te
            ? SyntaxFactory.ThrowStatement(te.Expression.WithLeadingTrivia(sp))
            : valueReturning
                ? SyntaxFactory.ReturnStatement(arrow.Expression.WithLeadingTrivia(sp))
                : SyntaxFactory.ExpressionStatement(arrow.Expression);
        return SyntaxFactory.Block(GuardStackStmt(), body)
            .WithCloseBraceToken(
                SyntaxFactory.Token(SyntaxKind.CloseBraceToken).WithTrailingTrivia(semicolon.TrailingTrivia));
    }

    // Trailing newline is REQUIRED: an injected statement inserted before one whose
    // leading trivia begins with a preprocessor directive (`#if`, `#region`) would
    // otherwise fuse `GuardStack();#if …` onto one line — invalid (CS1040/CS1028).
    private static StatementSyntax GuardStackStmt() =>
        SyntaxFactory.ParseStatement("global::Mutato.MutantContext.GuardStack();")
            .WithTrailingTrivia(SyntaxFactory.LineFeed);

    // Set by SchemataRewriter from the semantic model on a method's or local function's
    // arrow body: whether it returns a value. Preferred to the syntactic guess below, which
    // cannot see through a type alias.
    private const string ArrowReturnsKind = "mutato.arrow-returns-value";

    public static SyntaxAnnotation ArrowReturns(bool value) => new(ArrowReturnsKind, value ? "1" : "0");

    private static bool ValueReturning(
        ArrowExpressionClauseSyntax arrow,
        SyntaxTokenList modifiers,
        TypeSyntax returnType) =>
        arrow.GetAnnotations(ArrowReturnsKind).FirstOrDefault() is { } a
            ? a.Data == "1"
            : ValueReturning(modifiers, returnType);

    // Async Task/ValueTask (non-generic) carries no value; async Task<T>/ValueTask<T> does.
    // Otherwise a member is value-returning unless its return type is the void keyword.
    private static bool ValueReturning(SyntaxTokenList modifiers, TypeSyntax returnType)
    {
        if (modifiers.Any(SyntaxKind.AsyncKeyword))
        {
            // The return type may be qualified (System.Threading.Tasks.Task<T>) or
            // alias-qualified (global::...Task<T>) — unwrap to the trailing name so
            // async Task<T>/ValueTask<T> is still recognised as value-returning.
            var name = returnType switch
            {
                QualifiedNameSyntax q => q.Right,
                AliasQualifiedNameSyntax aq => aq.Name,
                SimpleNameSyntax s => s,
                _ => null,
            };
            return name is GenericNameSyntax g && g.Identifier.Text is "Task" or "ValueTask";
        }
        return !(returnType is PredefinedTypeSyntax p && p.Keyword.IsKind(SyntaxKind.VoidKeyword));
    }

    // A mutation is "own" if an IsActive() marker sits in this scope's body but NOT inside a
    // nested lambda / local function (those are separate scopes with their own guards).
    private static bool HasOwnMutation(SyntaxNode scopeBody)
    {
        foreach (var child in scopeBody.ChildNodes())
        {
            if (Descend(child))
            {
                return true;
            }
        }

        return false;

        static bool Descend(SyntaxNode n)
        {
            if (LoopWrapper.IsNestedScope(n))
            {
                return false;
            }

            if (LoopWrapper.IsActiveCall(n))
            {
                return true;
            }

            foreach (var child in n.ChildNodes())
            {
                if (Descend(child))
                {
                    return true;
                }
            }

            return false;
        }
    }
}

/// <summary>
/// Wraps every loop in a scope with an iteration guard: <c>{ long __c = 0; LOOP }</c> where
/// the loop body is prefixed with <c>MutantContext.LoopStep(++__c)</c>. Wrapping in a block
/// keeps it valid in any statement position (e.g. a brace-less <c>if</c> body) and scopes the
/// counter. Does not descend into nested lambdas / local functions — those are guarded as
/// their own scopes by <see cref="GuardRewriter"/>.
/// </summary>
sealed class LoopWrapper : CSharpSyntaxRewriter
{
    private readonly Func<int> _next;
    public LoopWrapper(Func<int> next) => _next = next;

    // Stop at nested scopes (guarded separately).
    public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) => node;
    public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node) => node;
    public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node) => node;
    public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node) => node;

    public override SyntaxNode? VisitForStatement(ForStatementSyntax node)
    {
        var v = (ForStatementSyntax)base.VisitForStatement(node)!;
        return Wrap(node, v.Statement, nb => v.WithStatement(nb));
    }
    public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node)
    {
        var v = (ForEachStatementSyntax)base.VisitForEachStatement(node)!;
        return Wrap(node, v.Statement, nb => v.WithStatement(nb));
    }
    public override SyntaxNode? VisitForEachVariableStatement(ForEachVariableStatementSyntax node)
    {
        var v = (ForEachVariableStatementSyntax)base.VisitForEachVariableStatement(node)!;
        return Wrap(node, v.Statement, nb => v.WithStatement(nb));
    }
    public override SyntaxNode? VisitWhileStatement(WhileStatementSyntax node)
    {
        var v = (WhileStatementSyntax)base.VisitWhileStatement(node)!;
        return Wrap(node, v.Statement, nb => v.WithStatement(nb));
    }
    public override SyntaxNode? VisitDoStatement(DoStatementSyntax node)
    {
        var v = (DoStatementSyntax)base.VisitDoStatement(node)!;
        return Wrap(node, v.Statement, nb => v.WithStatement(nb));
    }

    private StatementSyntax Wrap(
        SyntaxNode original,
        StatementSyntax body,
        Func<StatementSyntax, StatementSyntax> withBody)
    {
        var name = "__mut_loop_" + _next();
        // Trailing newlines: see GuardStackStmt — avoid fusing with a following directive.
        var step = SyntaxFactory.ParseStatement($"global::Mutato.MutantContext.LoopStep(++{name});")
            .WithTrailingTrivia(SyntaxFactory.LineFeed);

        var newBody = body is BlockSyntax blk
            ? blk.WithStatements(blk.Statements.Insert(0, step))
            // A brace-less empty body (`for (…) ;`) is fully replaced by the guard call —
            // re-emitting the bare `;` would leave a redundant empty statement that style
            // analyzers reject (e.g. Meziantou MA0037) and fail the build under WarningsAsErrors.
            : body is EmptyStatementSyntax
                ? SyntaxFactory.Block(step)
                : SyntaxFactory.Block(step, body);

        var decl = SyntaxFactory.ParseStatement($"long {name} = 0;")
            .WithTrailingTrivia(SyntaxFactory.LineFeed);

        // The guard block takes over the loop's trivia, so the loop must give it up: a
        // directive in it (the #endif closing a region just above the loop) emitted twice
        // leaves an unmatched directive, CS1028, and the backstop reverts the whole file.
        var loop = withBody(newBody).WithoutLeadingTrivia().WithoutTrailingTrivia();
        return SyntaxFactory.Block(decl, loop).WithTriviaFrom(original);
    }

    public static bool IsNestedScope(SyntaxNode n) =>
        n is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax or LocalFunctionStatementSyntax;

    // The emitted name exactly, not a suffix: a user's own `UserMutantContext.IsActive(1)` is not a schema, and
    // the backstop would otherwise prune its conditional along with mutant 1's.
    public static bool IsActiveCall(SyntaxNode n) =>
        n is InvocationExpressionSyntax
        {
            Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "IsActive" } expr
        }
        && expr.ToString() == SchemataRewriter.IsActiveName;
}
