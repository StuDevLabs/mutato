using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

// SPIKE: the infection screen. A binary operator site whose operands both versions evaluate the same way keeps its
// mutant arms as Schemata builds them, and binds its operands once in the original arm. While the coverage pass runs
// (MutantContext.Screening), that arm also works out each mutant's value from the bound operands, and the runtime
// records whether it differs from the original's. Built only with MUTATO_SCREEN set.
sealed partial class SchemataRewriter
{
    // Off only in tests that weave both ways.
    internal static bool ScreenAll;

    private const string ScreenKind = "mutato-screen";

    // The original arm of each screened site as Schemata would have built it, by its annotation's data: a mutant arm
    // that copies this site (Deschema) takes it, since the bound arm declares variables a second copy would redeclare.
    private static readonly ConcurrentDictionary<string, ExpressionSyntax> PlainArms = new();

    private static ExpressionSyntax IdLiteral(int id) =>
        LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(id).WithAdditionalAnnotations(MutantIdToken));

    // One operand of a screened site: a constant stays inline (`u < 1` on a uint compares as uint only while the 1 is
    // a constant), anything else is bound to a pattern variable at its own type.
    private sealed record ScreenOperand(ExpressionSyntax Code, bool Inline, string? Name = null);

    private ScreenOperand? Bindable(ExpressionSyntax original, ExpressionSyntax rewritten)
    {
        if (_model.GetConstantValue(original).HasValue && rewritten.IsEquivalentTo(original))
        {
            return new ScreenOperand(ParenNoTrivia(rewritten), true);
        }

        var type = _model.GetTypeInfo(original).Type;
        if (type is null or IErrorTypeSymbol or IPointerTypeSymbol or IFunctionPointerTypeSymbol
            || type.TypeKind == TypeKind.Dynamic || type.IsRefLikeType)
        {
            return null;
        }

        return new ScreenOperand(ParenNoTrivia(rewritten), false);
    }

    private bool BuiltInOperator(BinaryExpressionSyntax node) =>
        _model.GetSymbolInfo(node).Symbol is IMethodSymbol { MethodKind: MethodKind.BuiltinOperator };

    private bool IsBool(ExpressionSyntax e) =>
        _model.GetTypeInfo(e).ConvertedType?.SpecialType == SpecialType.System_Boolean;

    /// <summary>The site's schema with a screened original arm, or null where the site can't be screened.</summary>
    private ExpressionSyntax? ScreenedBinary(BinaryExpressionSyntax node, BinaryExpressionSyntax rewritten,
        List<SyntaxKind> ops, List<(string category, ExpressionSyntax mut, string sym, string repl)> mutants)
    {
        if (!(_screen || ScreenAll) || ops.Count is 0 or > 3 || HasInnerDirective(node)
            || ((CSharpParseOptions)node.SyntaxTree.Options).LanguageVersion < LanguageVersion.CSharp7_3)
        {
            return null;
        }

        var logical = node.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression;
        if (logical
            ? ops.Count != 1 || !IsBool(node.Left) || !IsBool(node.Right) || IsUserDefinedOperator(node)
            : !BuiltInOperator(node))
        {
            return null;
        }

        // Refused before any id is taken, so a refused site's schema numbers its mutants as it always did.
        var left = Bindable(node.Left, rewritten.Left);
        var right = Bindable(node.Right, rewritten.Right);
        if (logical
            ? DeclaresVariable(rewritten.Left) || DeclaresVariable(rewritten.Right)
            : left is null || right is null || left.Inline && right.Inline)
        {
            return null;
        }

        var (type, method) = Describe(node);
        var ids = mutants.Select(_ => _nextId()).ToList();
        var first = ids[0];
        var leftName = $"__mutatoL{first}";
        var rightName = $"__mutatoR{first}";
        var original = logical
            ? ScreenedLogical(node, rewritten, first, leftName, rightName)
            : ScreenedValue(node, ops, first, left! with { Name = left.Inline ? null : leftName },
                right! with { Name = right.Inline ? null : rightName });

        for (int i = 0; i < mutants.Count; i++)
        {
            Record(ids[i], node, type, method, mutants[i].category, mutants[i].sym, mutants[i].repl);
        }

        var key = Guid.NewGuid().ToString("N");
        PlainArms[key] = ParenNoTrivia(rewritten);
        ExpressionSyntax chain = ParenthesizedExpression(original)
            .WithAdditionalAnnotations(new SyntaxAnnotation(ScreenKind, key));
        for (int i = mutants.Count - 1; i >= 0; i--)
        {
            chain = ConditionalExpression(IsActive(ids[i]), ParenNoTrivia(Deschema(mutants[i].mut)), chain)
                .WithAdditionalAnnotations(SchemaArm);
        }

        return ParenthesizedExpression(chain).WithTriviaFrom(rewritten);
    }

    // `l OP r` with each mutant's `l M r` worked out beside it:
    //   ((L) is var l && (R) is var r) ? (Screening ? Screen(id, l, r, (x, y) => x OP y, (x, y) => x M y, ...) : (l OP r))
    //     : throw
    private static ExpressionSyntax ScreenedValue(BinaryExpressionSyntax node, List<SyntaxKind> ops, int first,
        ScreenOperand left, ScreenOperand right)
    {
        // A bound operand reads its variable, an inline constant its own code (a placeholder until spliced in).
        string Use(ScreenOperand o, string placeholder) => o.Name ?? placeholder;

        var x = $"__mutatoX{first}";
        var y = $"__mutatoY{first}";

        string InLambda(ScreenOperand o, string param, string placeholder) => o.Name is null ? placeholder : param;

        var op = OpText(node.Kind());
        var orig = $"({Use(left, "__mutatoP0")} {op} {Use(right, "__mutatoP1")})";
        var bound = new[] { (left, x, "__mutatoP0"), (right, y, "__mutatoP1") }.Where(b => b.Item1.Name is not null)
            .ToList();
        var parameters = string.Join(", ", bound.Select(b => b.Item2));
        var lambdas = ops.Select(m =>
            $"({parameters}) => ({InLambda(left, x, "__mutatoP0")} {OpText(m)} {InLambda(right, y, "__mutatoP1")})");
        var self = $"({parameters}) => ({InLambda(left, x, "__mutatoP0")} {op} {InLambda(right, y, "__mutatoP1")})";
        var args = string.Join(", ",
            new[] { "__mutatoId" }.Concat(bound.Select(b => b.Item1.Name!)).Append(self).Concat(lambdas));
        var binding = string.Join(" && ", bound.Select(b => $"{b.Item3} is var {b.Item1.Name}"));
        var text = $"({binding}) ? (global::Mutato.MutantContext.Screening ? "
            + $"global::Mutato.MutantContext.Screen({args}) : {orig}) : throw new global::System.InvalidOperationException()";
        return Splice(text, first, left.Code, right.Code);
    }

    // `a && b` -> `a || b`: with a true the original is b and the mutant true; with a false the original is false and
    // the mutant would evaluate b, which the original skips, so it counts as infected. `||` -> `&&` the other way round.
    //   (A) is var l ? (l ? ((Enter(id) && (B) is var r) ? (Screening ? ScreenValue(id, r, true) : r) : throw)
    //                     : (Screening ? ScreenAssumed(id, false) : false)) : throw
    private static ExpressionSyntax ScreenedLogical(BinaryExpressionSyntax node, BinaryExpressionSyntax rewritten,
        int first, string leftName, string rightName)
    {
        var and = node.IsKind(SyntaxKind.LogicalAndExpression);
        const string Throw = "throw new global::System.InvalidOperationException()";
        const string Ctx = "global::Mutato.MutantContext.";
        var mutant = and ? "true" : "false";
        var shortValue = and ? "false" : "true";
        // ScreenEnter first: b may throw where the mutant, which skips it, would not.
        var readsRight = $"(({Ctx}Screening && {Ctx}ScreenEnter(__mutatoId) || true) && __mutatoP1 is var {rightName} "
            + $"? ({Ctx}Screening ? {Ctx}ScreenValue(__mutatoId, {rightName}, {mutant}) : {rightName}) : {Throw})";
        var shorts = $"({Ctx}Screening ? {Ctx}ScreenAssumed(__mutatoId, {shortValue}) : {shortValue})";
        var body = and ? $"({leftName} ? {readsRight} : {shorts})" : $"({leftName} ? {shorts} : {readsRight})";
        var text = $"__mutatoP0 is var {leftName} ? {body} : {Throw}";
        return Splice(text, first, ParenNoTrivia(rewritten.Left), ParenNoTrivia(rewritten.Right));
    }

    // Parses a scaffold and puts the operands and the site's first id where its placeholders stand: csc re-lexes the
    // woven text, so the scaffold's own tokens need the spacing a parse gives them.
    private static ExpressionSyntax Splice(string text, int first, ExpressionSyntax p0, ExpressionSyntax p1)
    {
        var scaffold = ParseExpression(text);
        return scaffold.ReplaceNodes(scaffold.DescendantNodes().OfType<IdentifierNameSyntax>()
                .Where(n => n.Identifier.ValueText is "__mutatoP0" or "__mutatoP1" or "__mutatoId"),
            (n, _) => n.Identifier.ValueText switch
            {
                "__mutatoP0" => p0.WithTriviaFrom(n),
                "__mutatoP1" => p1.WithTriviaFrom(n),
                _ => IdLiteral(first).WithTriviaFrom(n),
            });
    }

    private static bool IsScreenedArm(SyntaxNode node, out ExpressionSyntax plain)
    {
        foreach (var a in node.GetAnnotations(ScreenKind))
        {
            if (a.Data is { } key && PlainArms.TryGetValue(key, out plain!))
            {
                return true;
            }
        }

        plain = null!;
        return false;
    }
}
