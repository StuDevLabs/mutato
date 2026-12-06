using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>
/// Brackets the target's type initialization (#825): each static field and auto-property initializer becomes
/// <c>MutantContext.RunTypeInit&lt;T&gt;(() =&gt; init)</c>, and each static constructor body runs between
/// <c>EnterTypeInit()</c> and a <c>finally</c> that calls <c>ExitTypeInit()</c>. The coverage pass marks a mutant
/// hit inside a bracket, whatever file the mutant lives in: a static field's value built there is kept for the
/// process, so every later test reads what that code built without running it, and isn't credited with it.
/// <para>
/// Syntax only, after the mutation passes, over every file in scope, mutated or not: the default instance and the
/// initializers it runs are often in different files. Nothing is added on a new line, so the lines of the rewritten
/// file stay those of the source. Left alone: a const, an initializer that runs no code (see <see cref="RunsCode"/>), a pointer-typed field (not a
/// type argument), an array initializer whose declared type isn't written as an array, and an initializer that writes a
/// variable in place (see <see cref="WritesInPlace"/>).
/// </para>
/// </summary>
sealed class TypeInitBrackets : CSharpSyntaxRewriter
{
    private const string Runtime = "global::Mutato.MutantContext.";

    public static SyntaxNode Apply(SyntaxNode root) => new TypeInitBrackets().Visit(root)!;

    public override SyntaxNode? VisitFieldDeclaration(FieldDeclarationSyntax node)
    {
        if (!IsStatic(node.Modifiers) || node.Modifiers.Any(SyntaxKind.ConstKeyword))
        {
            return node;
        }

        var type = node.Declaration.Type;
        if (!Bracketable(type))
        {
            return node;
        }

        return node.ReplaceNodes(
            node.Declaration.Variables.Select(v => v.Initializer).OfType<EqualsValueClauseSyntax>(),
            (clause, _) => Wrap(clause, type));
    }

    // static event Action Changed = BuildHandler();
    public override SyntaxNode? VisitEventFieldDeclaration(EventFieldDeclarationSyntax node)
    {
        if (!IsStatic(node.Modifiers) || !Bracketable(node.Declaration.Type))
        {
            return node;
        }

        var type = node.Declaration.Type;
        return node.ReplaceNodes(
            node.Declaration.Variables.Select(v => v.Initializer).OfType<EqualsValueClauseSyntax>(),
            (clause, _) => Wrap(clause, type));
    }

    public override SyntaxNode? VisitPropertyDeclaration(PropertyDeclarationSyntax node) =>
        node.Initializer is { } clause && IsStatic(node.Modifiers) && Bracketable(node.Type)
            ? node.WithInitializer(Wrap(clause, node.Type))
            : node;

    public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax node)
    {
        if (!IsStatic(node.Modifiers))
        {
            return node;
        }

        BlockSyntax body;
        var after = SyntaxFactory.TriviaList();
        if (node.Body is { } block)
        {
            body = block;
        }
        else if (node.ExpressionBody is { } arrow)
        {
            // static C() => x = 1;  ->  static C() { x = 1; }. The braces take the arrow's trivia and the closing one the
            // semicolon's line end; the semicolon keeps what precedes it (an #endif, say).
            var semicolon = node.SemicolonToken;
            body = SyntaxFactory.Block(
                SyntaxFactory.Token(arrow.ArrowToken.LeadingTrivia, SyntaxKind.OpenBraceToken,
                    arrow.ArrowToken.TrailingTrivia),
                SyntaxFactory.SingletonList<StatementSyntax>(SyntaxFactory.ExpressionStatement(
                    arrow.Expression,
                    SyntaxFactory.Token(semicolon.LeadingTrivia, SyntaxKind.SemicolonToken, SyntaxFactory.TriviaList()))),
                SyntaxFactory.Token(SyntaxKind.CloseBraceToken));
            after = semicolon.TrailingTrivia;
            node = node.WithExpressionBody(null).WithSemicolonToken(default);
        }
        else
        {
            return node; // extern
        }

        // The body's own braces stay outermost, and what is added goes on their lines: after the opening brace, before
        // whatever ended its line, and before the closing brace, after whatever started its line (an #endif, say). A
        // directive the body opens or closes stays at the start of its line, inside the try.
        var inner = SyntaxFactory.Block(body.Statements)
            .WithOpenBraceToken(SyntaxFactory.Token(SyntaxFactory.TriviaList(), SyntaxKind.OpenBraceToken,
                body.OpenBraceToken.TrailingTrivia))
            .WithCloseBraceToken(SyntaxFactory.Token(body.CloseBraceToken.LeadingTrivia, SyntaxKind.CloseBraceToken,
                SyntaxFactory.TriviaList()));
        var guarded = SyntaxFactory.TryStatement(
            SyntaxFactory.Token(SyntaxKind.TryKeyword).WithTrailingTrivia(SyntaxFactory.Space),
            inner,
            default,
            SyntaxFactory.FinallyClause(
                SyntaxFactory.Token(SyntaxKind.FinallyKeyword)
                    .WithLeadingTrivia(SyntaxFactory.Space)
                    .WithTrailingTrivia(SyntaxFactory.Space),
                (BlockSyntax)SyntaxFactory.ParseStatement("{ " + Runtime + "ExitTypeInit(); }")));
        var outer = SyntaxFactory.Block(
                SyntaxFactory.ParseStatement(Runtime + "EnterTypeInit(); "),
                guarded)
            .WithOpenBraceToken(body.OpenBraceToken.WithTrailingTrivia(SyntaxFactory.Space))
            .WithCloseBraceToken(body.CloseBraceToken.WithLeadingTrivia(SyntaxFactory.Space)
                .WithTrailingTrivia(body.CloseBraceToken.TrailingTrivia.AddRange(after)));
        return node.WithBody(outer);
    }

    private static bool IsStatic(SyntaxTokenList modifiers) => modifiers.Any(SyntaxKind.StaticKeyword);

    private static bool Bracketable(TypeSyntax type) =>
        !type.DescendantNodesAndSelf().Any(n => n is PointerTypeSyntax or FunctionPointerTypeSyntax);

    private static EqualsValueClauseSyntax Wrap(EqualsValueClauseSyntax clause, TypeSyntax type)
    {
        var value = clause.Value;
        if (!RunsCode(value, type) || WritesInPlace(value))
        {
            return clause;
        }

        if (value is InitializerExpressionSyntax array)
        {
            if (type is not ArrayTypeSyntax arrayType)
            {
                return clause;
            }

            // static int[] X = { 1, 2 };  ->  new int[] { 1, 2 }, which a lambda can return.
            value = SyntaxFactory.ArrayCreationExpression(
                SyntaxFactory.Token(SyntaxKind.NewKeyword).WithTrailingTrivia(SyntaxFactory.Space),
                OneLine(arrayType),
                array);
        }

        var call = (InvocationExpressionSyntax)SyntaxFactory.ParseExpression(Runtime + "RunTypeInit<T>(() => 0)");
        var generic = (GenericNameSyntax)((MemberAccessExpressionSyntax)call.Expression).Name;
        var lambda = (ParenthesizedLambdaExpressionSyntax)call.ArgumentList.Arguments[0].Expression;
        call = call.ReplaceNodes(
            [generic.TypeArgumentList.Arguments[0], (SyntaxNode)lambda.ExpressionBody!],
            (original, _) => original == lambda.ExpressionBody
                ? value.WithoutLeadingTrivia().WithoutTrailingTrivia()
                : OneLine(type));
        return clause.WithValue(call.WithTriviaFrom(clause.Value));
    }

    /// <summary>A copy of <paramref name="type"/> on one line: a generic type written over several lines would otherwise
    /// push every later line of the file down.</summary>
    private static T OneLine<T>(T type) where T : SyntaxNode =>
        type.ReplaceTrivia(type.DescendantTrivia(descendIntoTrivia: true), (_, _) => SyntaxFactory.Space)
            .WithoutTrivia();

    /// <summary>
    /// An initializer that writes a variable in place: an <c>out</c> or <c>ref</c> argument, an assignment, an increment.
    /// A static initializer may write a readonly static field (<c>static readonly bool Valid = int.TryParse(s, out
    /// Value);</c>), but a lambda may not, so such an initializer stays as it is, unbracketed. Writes inside an object or
    /// collection initializer (<c>new Options { Name = "a" }</c>) are to the new object's members, and writes inside a
    /// nested lambda already ran outside the initializer's context: both are fine.
    /// </summary>
    private static bool WritesInPlace(ExpressionSyntax value) =>
        value.DescendantNodesAndSelf(n => n is not AnonymousFunctionExpressionSyntax).Any(n => n switch
        {
            ArgumentSyntax a => a.RefKindKeyword.Kind() is SyntaxKind.OutKeyword or SyntaxKind.RefKeyword
                && a.Expression is not DeclarationExpressionSyntax
                && a.Expression is not IdentifierNameSyntax { Identifier.Text: "_" },
            AssignmentExpressionSyntax { Parent: not InitializerExpressionSyntax } => true,
            PrefixUnaryExpressionSyntax u => u.Kind() is SyntaxKind.PreIncrementExpression
                or SyntaxKind.PreDecrementExpression,
            PostfixUnaryExpressionSyntax u => u.Kind() is SyntaxKind.PostIncrementExpression
                or SyntaxKind.PostDecrementExpression,
            _ => false,
        });

    /// <summary>
    /// False for an initializer that runs no code: a lambda or anonymous method, which only builds a delegate, and a
    /// <c>default</c> literal. A literal (<c>null</c> too), <c>default(T)</c>, <c>typeof</c> or <c>nameof</c> runs none
    /// only into a predefined type: into any other it may go through a user-defined conversion
    /// (<c>static readonly Options Default = "app";</c>, or <c>= null</c> through an operator from <c>string?</c>),
    /// which can build an instance.
    /// </summary>
    private static bool RunsCode(ExpressionSyntax value, TypeSyntax type) => value switch
    {
        AnonymousFunctionExpressionSyntax => false,
        LiteralExpressionSyntax l when l.IsKind(SyntaxKind.DefaultLiteralExpression) => false,
        LiteralExpressionSyntax or DefaultExpressionSyntax or TypeOfExpressionSyntax
            or InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } } =>
            type is not (PredefinedTypeSyntax or NullableTypeSyntax { ElementType: PredefinedTypeSyntax }),
        _ => true,
    };
}
