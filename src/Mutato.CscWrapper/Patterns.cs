using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Mutato;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

/// <summary>
/// The pattern rows. Pattern operators (#416, category <c>Pattern</c>, default-on) flip a
/// pattern test: <c>x is P</c> ↔ <c>x is not P</c>, and the combinators <c>and</c> ↔
/// <c>or</c>. Measured on four targets (docs/wayfinder/PATTERN-OPERATORS.md), they survive
/// below the shipped set's rate. <c>--pattern-constants</c> (category <c>PatternConstant</c>,
/// gated, #454) is the
/// C# half of the F# row of the same name: a string or char constant inside a pattern is
/// blanked (<c>"b"</c> → <c>""</c>, <c>'b'</c> → <c>'\0'</c>).
///
/// No pattern position admits a schema, because a schema is an expression. So, as in F#,
/// the site is the smallest enclosing construct that IS one: the is-expression, or the
/// whole switch, which each mutant carries a complete copy of. That duplication is why a
/// switch with more than <see cref="PatternSiteMax"/> mutants of one row is declined, the
/// same cap and the same reason as F#'s data-table boundary.
///
/// A switch copy can be invalid where the original was not, and the error lands on a
/// pattern or on the method's name, not on an IsActive() id: a subsumed arm (CS8510, CS8120), a
/// duplicate case label (CS0152), or a switch statement whose patterns stop being exhaustive
/// so the method's end becomes reachable (CS0161) or a local unassigned (CS0165). The
/// backstop can only revert the file for those, so every mutant is bound once on its own
/// (<see cref="Binds"/>) and refused at the seam if it adds an error. That includes the plain
/// <c>is</c> ↔ <c>is not</c> flip: the complement of a pattern that always matches
/// (<c>n is not &gt;= int.MinValue</c>) can never match, which is CS8518.
/// </summary>
sealed partial class SchemataRewriter
{
    // F#'s SmallCollectionMax: above it a switch is a dispatch table, and N copies of it
    // cost more than its mutants are worth. Counted per row, so one row's table does not
    // decline the other's few mutants.
    private const int PatternSiteMax = 8;

    // One mutant of a pattern site: replace Target (a node of the ORIGINAL tree, inside one
    // pattern root) with Replacement.
    private readonly record struct PatternSlot(
        SyntaxNode Target, SyntaxNode Replacement, string Category, string Symbol);

    public override SyntaxNode? VisitIsPatternExpression(IsPatternExpressionSyntax node)
    {
        var rw = (IsPatternExpressionSyntax)base.VisitIsPatternExpression(node)!;
        // The ternary writes the expression twice in one scope, so a designation anywhere in
        // it (`is Foo f`, `is { } x`, `is [var head, ..]`, `M(out var v) is true`) would be
        // declared twice (CS0128), and a flip under `not` / `or` changes where it is
        // definitely assigned (CS0165) — unattributable either way. A directive inside is
        // the CS1027 hazard of any duplicated operand.
        if (!ExprMutable(node) || DeclaresVariable(node)
            || node.ContainsDirectives || ValueDecidesAssignment(node))
        {
            return rw;
        }

        var slots = new List<PatternSlot>();
        if (!ReturnNegates(node))
        {
            slots.Add(TopFlip(node.Pattern));
        }

        slots.AddRange(Capped(PatternSlots(node.Pattern, designationsOutside: false)));
        if (slots.Count == 0)
        {
            return rw;
        }

        var mutants = new List<(SyntaxNode, string, string, string, ExpressionSyntax)>();
        foreach (var s in slots)
        {
            if (!Binds(s.Target, s.Replacement))
            {
                continue;
            }

            mutants.Add((s.Target, s.Category, s.Symbol, s.Replacement.ToString(),
                rw.WithPattern(Splice(node.Pattern, s))));
        }

        return mutants.Count == 0 ? rw : PatternSchemata(rw, mutants);
    }

    // `o is string` is not a pattern to Roslyn but the older type test, a binary `is`; its
    // flip is the pattern `o is not string`. Called from VisitBinaryExpression.
    private ExpressionSyntax? TypeTestFlip(BinaryExpressionSyntax node, BinaryExpressionSyntax rw)
    {
        if (!node.IsKind(SyntaxKind.IsExpression) || node.Right is not TypeSyntax type
            || !ExprMutable(node) || DeclaresVariable(node.Left) || node.ContainsDirectives || ReturnNegates(node)
            || ValueDecidesAssignment(node))
        {
            return null;
        }

        // `n is int` for an int n always matches, so `n is not int` never does (CS8518).
        // Bound on the pristine operand, like every other mutant, and on the pattern csc will
        // lex from the text: the binary `is` binds its right side as a type, but a bare name in
        // a pattern binds as an expression first, so a member of that name shadows the type
        // there. A method makes it an error (#849: akka.net's `message is OnComplete` beside
        // `OnComplete()`, CS0150; `e is TryPull` beside `TryPull()`, CS9135); a constant binds,
        // and the flip would test the constant. Unless the name, read as an expression, is the
        // type, the type is spelled in full.
        if (_model.GetTypeInfo(type).Type is not { TypeKind: not TypeKind.Error } tested)
        {
            return null;
        }

        var spelled = type is NameSyntax && !NamesType(type, tested)
            ? tested.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            : type.WithoutTrivia().ToString();
        if (NotPattern(spelled) is not { } negated || !Binds(node, Flip(negated)))
        {
            return null;
        }

        var flipped = IsPatternExpression(rw.Left, rw.OperatorToken, negated.WithTriviaFrom(type));
        return PatternSchemata(rw, [(node.Right, "Pattern", "is -> is not", negated.ToString(), flipped)]);

        ExpressionSyntax Flip(PatternSyntax p) =>
            IsPatternExpression(node.Left, node.OperatorToken, p.WithTriviaFrom(type)).WithTriviaFrom(node);

        bool NamesType(TypeSyntax name, ITypeSymbol t) =>
            SymbolEqualityComparer.Default.Equals(
                _model.GetSpeculativeSymbolInfo(name.SpanStart, ParseExpression(name.ToString()),
                    SpeculativeBindingOption.BindAsExpression).Symbol,
                t);

        // `not T` as csc parses it from the text (`int?` does not parse as a pattern at all).
        static PatternSyntax? NotPattern(string t) =>
            ParseExpression("_ is not " + t) is IsPatternExpressionSyntax { Pattern: var p, ContainsDiagnostics: false }
                ? p
                : null;
    }

    public override SyntaxNode? VisitSwitchExpression(SwitchExpressionSyntax node)
    {
        var rw = (SwitchExpressionSyntax)base.VisitSwitchExpression(node)!;
        // A switch expression is target-typed, and a ternary of two copies is not: it takes
        // the arms' natural type. `Pick(s switch { … => 1, _ => 2 })` converts the arms to
        // short and picks Pick(short); the schema, with no mutant active, would pick
        // Pick(long). Only a plain conversion keeps the original's meaning (ReturnValue's
        // rule).
        if (!ExprMutable(node) || !PlainConversion(node)
            || DeclaresVariable(node.GoverningExpression) || node.ContainsDirectives)
        {
            return rw;
        }

        // Arm designations are scoped to the arm, so a copy of the whole switch redeclares
        // nothing. Children were rewritten, never patterns (a pattern holds only constants),
        // so the arm's pattern in `rw` is the original one and the mutated root drops in.
        var mutants = new List<(SyntaxNode, string, string, string, ExpressionSyntax)>();
        var slots = Capped(node.Arms.SelectMany(a => PatternSlots(a.Pattern, designationsOutside: true)));
        foreach (var s in slots)
        {
            var i = node.Arms.IndexOf(a => a.Pattern.Span.Contains(s.Target.Span));
            if (!Binds(s.Target, s.Replacement))
            {
                continue;
            }

            var arm = rw.Arms[i];
            mutants.Add((s.Target, s.Category, s.Symbol, s.Replacement.ToString(),
                rw.WithArms(rw.Arms.Replace(arm, arm.WithPattern(Splice(node.Arms[i].Pattern, s))))));
        }

        return mutants.Count == 0 ? rw : PatternSchemata(rw, mutants);
    }

    public override SyntaxNode? VisitSwitchStatement(SwitchStatementSyntax node)
    {
        var rw = (SwitchStatementSyntax)base.VisitSwitchStatement(node)!;
        if (!ExprMutable(node)
            || DeclaresVariable(node.Expression) || node.ContainsDirectives)
        {
            return rw;
        }

        // A section's locals, labels and local functions are scoped to the switch block, so
        // the copies, siblings under one if/else, collide on none of them.
        var labels = node.Sections.SelectMany(s => s.Labels).ToList();
        var rwLabels = rw.Sections.SelectMany(s => s.Labels).ToList();
        var slots = Capped(labels.SelectMany(l => l switch
        {
            CasePatternSwitchLabelSyntax p => PatternSlots(p.Pattern, designationsOutside: true),
            CaseSwitchLabelSyntax c when _gated.Contains(GatedOperator.PatternConstants) && BlankedConstant(
                c.Value) is { } blank =>
                [new PatternSlot(c.Value, blank, "PatternConstant", ConstantSymbol(c.Value, orAlternative: false))],
            _ => [],
        }));

        var mutants = new List<(SyntaxNode, string, string, string, StatementSyntax)>();
        foreach (var s in slots)
        {
            var i = labels.FindIndex(l => l.Span.Contains(s.Target.Span));
            if (!Binds(s.Target, s.Replacement))
            {
                continue;
            }

            SwitchLabelSyntax mutated = labels[i] switch
            {
                CasePatternSwitchLabelSyntax p =>
                    ((CasePatternSwitchLabelSyntax)rwLabels[i]).WithPattern(Splice(p.Pattern, s)),
                _ => ((CaseSwitchLabelSyntax)rwLabels[i]).WithValue((ExpressionSyntax)s.Replacement),
            };
            mutants.Add((s.Target, s.Category, s.Symbol, s.Replacement.ToString(),
                rw.ReplaceNode(rwLabels[i], mutated)));
        }

        if (mutants.Count == 0)
        {
            return rw;
        }

        // { if (IsActive(a)) { copy a } else if (IsActive(b)) { copy b } else { original } } —
        // StmtSwitch's shape with N arms, outer block for the same dangling-else reason.
        StatementSyntax chain = Block(rw.WithoutTrivia());
        for (int k = mutants.Count - 1; k >= 0; k--)
        {
            var (loc, category, symbol, repl, copy) = mutants[k];
            var id = _nextId();
            var (type, method) = Describe(loc);
            Record(id, loc, type, method, category, symbol, repl);
            chain = IfStatement(IsActive(id), Block(copy.WithoutTrivia()))
                .WithElse(ElseClause(Token(SyntaxKind.ElseKeyword).WithTrailingTrivia(Space), chain));
        }

        return Block(chain).WithTriviaFrom(node);
    }

    // The mutants of one pattern root, in source order: the and/or flips, then the
    // constants. `designationsOutside` is true where the site's copy scopes the root's
    // designations away (a switch arm or case label): a flip is then refused only when the
    // flipped combinator itself contains one — `or` and `not` may not declare (CS8780), and
    // `and` -> `or` would make it so.
    //
    // `or` -> `and` between constants is refused: `"a" and "b"` never matches, so on a
    // k-way chain it is one always-false mutant offered k - 1 times. Measured on Shouldly,
    // where four of them survived beside the seven blanked constants of the same untested
    // list (docs/wayfinder/PATTERN-OPERATORS.md).
    private IEnumerable<PatternSlot> PatternSlots(PatternSyntax root, bool designationsOutside)
    {
        foreach (var b in root.DescendantNodesAndSelf().OfType<BinaryPatternSyntax>())
        {
            if ((!designationsOutside || !DeclaresVariable(b))
                && !(b.IsKind(SyntaxKind.OrPattern) && ConstantsOnly(b.Left) && ConstantsOnly(b.Right)))
            {
                yield return Flip(b);
            }
        }

        if (!_gated.Contains(GatedOperator.PatternConstants))
        {
            yield break;
        }

        // Blanking an `or` alternative behaves as dropping it, so the drop is not a second
        // shape: measured, the drop's own sites (type and enum alternatives) were mostly
        // fast-path equivalents, and only the blank reaches a constant outside an `or`.
        foreach (var c in root.DescendantNodesAndSelf().OfType<ConstantPatternSyntax>())
        {
            if (BlankedConstant(c.Expression) is { } blank)
            {
                yield return new(c.Expression, blank, "PatternConstant", ConstantSymbol(
                    c.Expression, orAlternative: c.Parent is BinaryPatternSyntax { RawKind: (int)SyntaxKind.OrPattern }));
            }
        }
    }

    // A constant, or an `or` of constants, possibly parenthesised.
    private static bool ConstantsOnly(PatternSyntax p) => p switch
    {
        ConstantPatternSyntax => true,
        ParenthesizedPatternSyntax q => ConstantsOnly(q.Pattern),
        BinaryPatternSyntax { RawKind: (int)SyntaxKind.OrPattern } o => ConstantsOnly(o.Left) && ConstantsOnly(o.Right),
        _ => false,
    };

    // A site with more than PatternSiteMax mutants of one row keeps none of that row's.
    private static List<PatternSlot> Capped(IEnumerable<PatternSlot> slots) =>
        slots.GroupBy(s => s.Category).Where(g => g.Count() <= PatternSiteMax).SelectMany(g => g).ToList();

    // `x is P` -> `x is not P`, `x is not P` -> `x is P`. `not` binds tighter than the
    // combinators, so a combined P is parenthesised: `not (A or B)`.
    private static PatternSlot TopFlip(PatternSyntax root)
    {
        if (root is UnaryPatternSyntax { RawKind: (int)SyntaxKind.NotPattern } not)
        {
            return new(root, not.Pattern.WithTriviaFrom(root), "Pattern", "is not -> is");
        }

        var operand = root is BinaryPatternSyntax ? ParenthesizedPattern(root.WithoutTrivia()) : root.WithoutTrivia();
        return new(root, UnaryPattern(Token(SyntaxKind.NotKeyword).WithTrailingTrivia(Space), operand)
            .WithTriviaFrom(root), "Pattern", "is -> is not");
    }

    // `and` <-> `or`, keeping the operator token's trivia. `and` binds tighter than `or`, so
    // the tree is re-parenthesised where the flipped text would re-associate: a new `or`
    // under an `and` (`A and B and C`, inner flip, is `(A or B) and C`), and an `or` child
    // of a new `and` (`A or B or C`, outer flip, is `(A or B) and C`).
    private static PatternSlot Flip(BinaryPatternSyntax b)
    {
        var toOr = b.IsKind(SyntaxKind.AndPattern);
        var op = b.OperatorToken;
        var token = Token(op.LeadingTrivia, toOr ? SyntaxKind.OrKeyword : SyntaxKind.AndKeyword, op.TrailingTrivia);

        PatternSyntax Operand(PatternSyntax p) =>
            !toOr && p is BinaryPatternSyntax { RawKind: (int)SyntaxKind.OrPattern }
                ? ParenthesizedPattern(p.WithoutTrivia()).WithTriviaFrom(p)
                : p;

        PatternSyntax flipped = BinaryPattern(
            toOr ? SyntaxKind.OrPattern : SyntaxKind.AndPattern, Operand(b.Left), token, Operand(b.Right));
        if (toOr && b.Parent is BinaryPatternSyntax { RawKind: (int)SyntaxKind.AndPattern })
        {
            flipped = ParenthesizedPattern(flipped.WithoutTrivia()).WithTriviaFrom(b);
        }

        return new(b, flipped, "Pattern", toOr ? "and -> or" : "or -> and");
    }

    // F#'s law for the row: string and char literals only, never one already blank. Bool
    // is out (two constants: blanking one makes a duplicate or unreachable arm) and numeric
    // is out (that is --numeric-literals' mutant). A named constant (`Tags.Em`) is not a
    // literal and is left alone, as F# leaves a non-literal constant.
    private static ExpressionSyntax? BlankedConstant(ExpressionSyntax e) => e switch
    {
        LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } s when s.Token.ValueText != "" =>
            LiteralExpression(SyntaxKind.StringLiteralExpression, Literal("")).WithTriviaFrom(e),
        LiteralExpressionSyntax
        {
            RawKind: (int)SyntaxKind.CharacterLiteralExpression
        } c when c.Token.ValueText != "\0" =>
            LiteralExpression(SyntaxKind.CharacterLiteralExpression, Literal('\0')).WithTriviaFrom(e),
        _ => null,
    };

    // Category-level symbols, not per-value ones: the measurement reads survival by symbol,
    // and a blanked or-alternative (which behaves as the alternative dropped) is scored
    // apart from a lone constant.
    private static string ConstantSymbol(ExpressionSyntax e, bool orAlternative) =>
        (orAlternative ? "or-alternative " : "") + (e.IsKind(SyntaxKind.CharacterLiteralExpression)
            ? "constant -> '\\0'"
            : "constant -> \"\"");

    // The root with one slot applied.
    private static PatternSyntax Splice(PatternSyntax root, PatternSlot s) =>
        s.Target == root ? (PatternSyntax)s.Replacement : root.ReplaceNode(s.Target, s.Replacement);

    // (IsActive(a) ? (copy a) : (IsActive(b) ? (copy b) : (original))) — Schemata's chain, with
    // each mutant recorded at its own sub-span and category: a mutant's span and Replacement
    // are the constant or combinator it changes, not the switch that carries its copy.
    private ExpressionSyntax PatternSchemata(ExpressionSyntax original,
        List<(SyntaxNode Loc, string Category, string Symbol, string Repl, ExpressionSyntax Copy)> mutants)
    {
        ExpressionSyntax chain = ParenNoTrivia(original);
        for (int k = mutants.Count - 1; k >= 0; k--)
        {
            var (loc, category, symbol, repl, copy) = mutants[k];
            var id = _nextId();
            var (type, method) = Describe(loc);
            Record(id, loc, type, method, category, symbol, repl);
            chain = ConditionalExpression(IsActive(id), ParenNoTrivia(Deschema(copy)), chain)
                .WithAdditionalAnnotations(SchemaArm);
        }

        return ParenthesizedExpression(chain).WithTriviaFrom(original);
    }

    // The is-expression is the whole value a bool member returns, where the Return family
    // already offers `!(x is P)` — the is/is-not flip would be that mutant twice. ReturnValue's
    // own conditions, minus the ones an is-expression always meets. That includes its
    // out-parameter refusal: `int.TryParse(s, out value) is true` gets no Return mutant, so
    // the flip, which keeps the assignment, is the only negation on offer.
    private bool ReturnNegates(ExpressionSyntax test)
    {
        var e = test;
        while (e.Parent is ParenthesizedExpressionSyntax p)
        {
            e = p;
        }

        var returned = e.Parent switch
        {
            ReturnStatementSyntax r => r.Expression,
            ArrowExpressionClauseSyntax a => a.Expression,
            AnonymousFunctionExpressionSyntax l => l.ExpressionBody,
            _ => null,
        };
        return returned == e && ReturnedType(e) is { SpecialType: SpecialType.System_Boolean } && PlainConversion(e)
            && _model.AnalyzeDataFlow(e) is { Succeeded: true } flow
            && !flow.WrittenInside.Any(v => v is IParameterSymbol { RefKind: RefKind.Out });
    }

    // Does the program still bind with this one mutant applied, and nothing else? The member
    // is bound in a copy of the compilation with Target replaced, and refused if it reports
    // an error the original member did not have. Warnings, including ones a project elevates,
    // are not errors here: the mutated build runs with /warn:0 /warnaserror- (Program.cs).
    // A primary constructor's base argument (`class D(Mask a, Mask b) : B(a | b)`) belongs to
    // no member, so the type it sits in is bound instead.
    private bool Binds(SyntaxNode target, SyntaxNode replacement)
    {
        var member = target.Ancestors().OfType<MemberDeclarationSyntax>()
            .FirstOrDefault(m => m is not BaseTypeDeclarationSyntax and not BaseNamespaceDeclarationSyntax)
            ?? (target.Ancestors().Any(a => a is PrimaryConstructorBaseTypeSyntax)
                ? target.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()
                : null);
        if (member is null)
        {
            return false;
        }

        var tree = target.SyntaxTree;
        var mark = new SyntaxAnnotation();
        var root = tree.GetRoot().ReplaceNode(
            member,
            member.ReplaceNode(target, replacement).WithAdditionalAnnotations(mark));
        var mutatedTree = tree.WithRootAndOptions(root, tree.Options);
        var model = _model.Compilation.ReplaceSyntaxTree(tree, mutatedTree).GetSemanticModel(mutatedTree);
        var span = root.GetAnnotatedNodes(mark).Single().Span;

        if (!_memberErrors.TryGetValue(member, out var before))
        {
            before = Errors(_model.GetDiagnostics(member.Span));
            _memberErrors[member] = before;
        }

        return Errors(model.GetDiagnostics(span)).IsSubsetOf(before);
    }

    private readonly Dictionary<SyntaxNode, HashSet<(string, string)>> _memberErrors = new();

    private static HashSet<(string, string)> Errors(IEnumerable<Diagnostic> ds) =>
        ds.Where(d => d.Severity == DiagnosticSeverity.Error && !d.IsWarningAsError)
            .Select(d => (d.Id, d.GetMessage())).ToHashSet();
}

static class PatternListExtensions
{
    public static int IndexOf<T>(this SeparatedSyntaxList<T> list, Func<T, bool> match) where T : SyntaxNode
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (match(list[i]))
            {
                return i;
            }
        }

        return -1;
    }
}
