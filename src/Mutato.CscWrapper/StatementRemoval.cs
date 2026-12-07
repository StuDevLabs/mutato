using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Mutato;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

sealed partial class SchemataRewriter
{
    // ======================================================================
    //  Statement-level mutations (if-switch / if-guard)
    // ======================================================================

    public override SyntaxNode? VisitExpressionStatement(ExpressionStatementSyntax node)
    {
        var rw = (ExpressionStatementSyntax)base.VisitExpressionStatement(node)!;
        if (!ExprMutable(node.Expression))
        {
            return rw;
        }

        // Compound assignment operator swap: x += y -> x -= y (etc). Not when the statement
        // declares a variable (`total += Read(out var n);`): it would be scoped to each switch
        // arm's block, out of reach of the statements after it (CS0103).
        if (node.Expression is AssignmentExpressionSyntax asn && CompoundSwap(asn.Kind()) is { } swapKind
            && !DeclaresVariable(asn) && CompoundOperandsValid(asn, swapKind))
        {
            var rwAsn = (AssignmentExpressionSyntax)rw.Expression;
            var mutated = ExpressionStatement(AssignmentExpression(swapKind, rwAsn.Left, rwAsn.Right));
            return StmtSwitch(node, rw, mutated, "Assignment",
                $"{asn.OperatorToken.Text} -> {CompoundText(swapKind)}",
                $"{asn.Left} {CompoundText(swapKind)} {asn.Right};");
        }

        // Bitwise compound swap (#417): x ^= y -> x &= y / x |= y, x <<= n <-> x >>= n.
        if (node.Expression is AssignmentExpressionSyntax bAsn && BitwiseCompound(bAsn) is
            {
                Count: > 0
            } bKinds)
        {
            var rwAsn = (AssignmentExpressionSyntax)rw.Expression;
            return StmtSwitch(node, rw, "Bitwise", bKinds.Select(k => (
                ExpressionStatement(AssignmentExpression(k, rwAsn.Left, rwAsn.Right)),
                $"{bAsn.OperatorToken.Text} -> {CompoundText(k)}",
                $"{bAsn.Left} {CompoundText(k)} {bAsn.Right};")).ToList());
        }

        // Increment/decrement swap: x++ <-> x-- as a statement. Inside an expression, and in a for
        // initializer or incrementor, it is ExpressionIncrement's (#527).
        if (node.Expression is PostfixUnaryExpressionSyntax post && UnarySwap(post.Kind()) is { } postKind)
        {
            var rwPost = (PostfixUnaryExpressionSyntax)rw.Expression;
            var opText = postKind == SyntaxKind.PostDecrementExpression ? "--" : "++";
            var mutated = ExpressionStatement(PostfixUnaryExpression(postKind, rwPost.Operand));
            return StmtSwitch(node, rw, mutated, "Update", $"{post.OperatorToken.Text} -> {opText}",
                $"{post.Operand}{opText};");
        }
        if (node.Expression is PrefixUnaryExpressionSyntax pre && UnarySwap(pre.Kind()) is { } preKind)
        {
            var rwPre = (PrefixUnaryExpressionSyntax)rw.Expression;
            var opText = preKind == SyntaxKind.PreDecrementExpression ? "--" : "++";
            var mutated = ExpressionStatement(PrefixUnaryExpression(preKind, rwPre.Operand));
            return StmtSwitch(node, rw, mutated, "Update", $"{pre.OperatorToken.Text} -> {opText}",
                $"{opText}{pre.Operand};");
        }

        // Statement removal: drop a void-returning call statement (side-effect removal).
        // Not when the call DECLARES a variable (`M(out var x);`) — the guard block would
        // shrink x's scope and break every later use (CS0103 far from the schema). Not a call
        // that only writes diagnostics either (logging, Trace, Debug.Write*,
        // GC.SuppressFinalize): nothing observable is left to kill, so the carve-out registry
        // (F2) skips it, unless its operands do work of their own. So is a declared invariant
        // (Debug.Assert, ThrowIf*): asserting it holds is not the suite's job.
        if (node.Expression is InvocationExpressionSyntax inv
            && _model.GetSymbolInfo(inv).Symbol is IMethodSymbol m && m.ReturnsVoid
            && !DeclaresVariable(node.Expression)
            && !FirstAssignsOuterVariable(node)
            && !CarveOuts.RemovalIsUnobservable(inv, _model))
        {
            return StmtGuard(node, rw, "BlockRemoval", $"remove {m.Name}()");
        }

        // Call removal (#418) — the same rule past void: a call statement whose result is
        // discarded (`list.Remove(x);`, `sb.Append(y);`, `dict.TryAdd(k, v);`). Gated behind
        // --call-removal. The refusals are BlockRemoval's, through the same registry. It keys
        // on the statement, so a fluent chain `sb.A().B();` is one mutant, and a void call has
        // already returned above, so the two never both emit. `await M();`, `x?.M();` and
        // `=> M()` are not invocation statements and are never reached.
        //
        // Gated on N by composition, measured (docs/wayfinder/CALL-REMOVAL.md): 9.6% of covered
        // survive against the shipped set's 17.9%, but 19 of 30 survivors repeat state another
        // statement already establishes (a pool that clears on Rent AND Return, a reader
        // advanced to the token it is on), which no registry context can spell. Fluent calls
        // returning their receiver survive least (3.2%), but 4 of their 7 survivors are that
        // same class, so return type is not the split that would promote a subset.
        if (_gated.Contains(GatedOperator.CallRemoval) && node.Expression is InvocationExpressionSyntax call
            && _model.GetSymbolInfo(call).Symbol is IMethodSymbol cm && !cm.ReturnsVoid
            && !DeclaresVariable(node.Expression)
            && !FirstAssignsOuterVariable(node)
            && !CarveOuts.RemovalIsUnobservable(call, _model))
        {
            return StmtGuard(node, rw, "CallRemoval", $"remove {cm.Name}()");
        }

        // Assignment removal (#361) — DELETE a simple assignment statement: `_x = x;`,
        // `this.Prop = value;`, `items[i] = v;`. Gated behind --assignment-removal. This is
        // the largest shape no shipped operator reaches (#354: 12.4 sites/kLOC at the median
        // target, present in 38 of 38), because a bare `x = y;` carries no operator and no
        // literal for any expression-position schema to key on.
        //
        // Gated on a close-call N, measured (docs/wayfinder/ASSIGNMENT-REMOVAL.md): it
        // survives at the shipped set's own rate (18.4% vs 15.8% on Shouldly, 2.8% vs 9.2% on
        // OpenMcdf), but on Shouldly 14 of its 27 survivors are one idiom — a parameter
        // re-normalised only to appear in a failure message — which is F1's family in a slot
        // the carve-out registry cannot spell. V is not in doubt: 26/27 and 5/9 survivors sit
        // at sites no shipped mutant touches, and a ctor parameter-to-field write is killed
        // by anything that then uses the object.
        //
        // The general jump-removal row is parked behind CS0161; this shape cannot trip it,
        // but it has a hazard of its own — CS0165. The schema makes the statement
        // CONDITIONAL, so a local that was assigned only here becomes "possibly unassigned"
        // at every later read. AssignmentRemovable answers that with Roslyn's own
        // definite-assignment analysis rather than a syntactic guess.
        if (_gated.Contains(GatedOperator.AssignmentRemoval) && node.Expression is AssignmentExpressionSyntax plain
            && plain.IsKind(SyntaxKind.SimpleAssignmentExpression)
            && AssignmentRemovable(node, plain) is { } label)
        {
            return StmtGuard(node, rw, "AssignmentRemoval", $"remove {label} assignment");
        }

        return rw;
    }

    // Is deleting this assignment a type-valid mutant, and what is it an assignment TO?
    // Returns the catalog label (`ctor field`, `setter field`, `local`, `element`, …) or
    // null when the site is refused. The label is not decoration: #361's V question is
    // whether a constructor parameter-to-field write is the strong case the audited sample
    // suggested, and the N question is whether never-read options fields are the noise, so
    // the target kind and the enclosing member have to be scorable apart.
    private string? AssignmentRemovable(ExpressionStatementSyntax stmt, AssignmentExpressionSyntax asn)
    {
        // Only a plain target. A deconstruction `(a, b) = …`, `this = …` in a struct, or
        // anything odder is out of scope for the census's shape and for this operator.
        if (asn.Left is not (IdentifierNameSyntax or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax))
        {
            return null;
        }

        foreach (var d in asn.DescendantNodes())
        {
            switch (d)
            {
                // A declaration anywhere in the statement (`x = M(out var y)`) would be
                // re-scoped into the schema's block — the BlockRemoval `M(out var x)` case.
                case SingleVariableDesignationSyntax or DeclarationExpressionSyntax:
                // A nested write (`a = b = c`, `x = M(out y)`, `x = M(&y)`) makes a SECOND
                // variable conditionally assigned, and the definite-assignment check below
                // covers only the statement's own target. Refuse rather than analyse both.
                case AssignmentExpressionSyntax:
                case ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.OutKeyword }:
                case PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.AddressOfExpression }:
                // `x = ref y;` re-points a ref local — a different statement kind in spirit,
                // and one whose conditional form has its own ref-safety rules.
                case RefExpressionSyntax:
                // A stackalloc (or a collection expression / ref-struct value that might
                // hide one) assigned from INSIDE the schema's block escapes that block —
                // CS8353 / CS9203. The ref-like check on the target below catches the rest.
                case StackAllocArrayCreationExpressionSyntax or ImplicitStackAllocArrayCreationExpressionSyntax:
                    return null;
            }
        }

        if (_model.GetTypeInfo(asn.Left).Type is { IsRefLikeType: true })
        {
            return null;
        }

        var sym = _model.GetSymbolInfo(asn.Left).Symbol;
        string kind;
        switch (sym)
        {
            case ILocalSymbol or IParameterSymbol:
                // The CS0165 answer. Making the statement conditional is only safe when the
                // variable is already definitely assigned on entry to it — a local with an
                // initialiser, a reassignment, an `out` parameter written earlier on every
                // path. Roslyn's region analysis says exactly that; anything it cannot
                // analyse (Succeeded == false) is refused, never assumed.
                if (sym is ILocalSymbol { IsRef: true })
                {
                    return null;
                }

                var flow = _model.AnalyzeDataFlow(stmt);
                if (flow is not { Succeeded: true } || !flow.DefinitelyAssignedOnEntry.Contains(sym))
                {
                    return null;
                }

                kind = sym is ILocalSymbol ? "local" : "parameter";
                break;
            case IFieldSymbol f:
                // A struct constructor must definitely assign every field before it returns
                // (CS0171 below C# 11); a conditional write no longer does. Refuse the
                // shape outright rather than reason about the target's LangVersion.
                //
                // Outside the constructor a value-type field write has the same hazard one
                // level out: field-wise initialisation (`Pair p; p.A = 1; p.B = 2;`, or the
                // same on an `out Pair p`) is what makes the RECEIVER definitely assigned,
                // so a conditional write leaves every later read CS0170 / the method's exit
                // CS0177. Ask Roslyn about the variable the target roots at.
                if (f.ContainingType.IsValueType && !f.IsStatic
                    && (InConstructorOf(stmt, f.ContainingType) || !RootDefinitelyAssigned(stmt, asn.Left)))
                {
                    return null;
                }

                kind = "field";
                break;
            case IPropertySymbol p:
                if (p.ContainingType.IsValueType && !p.IsStatic && InConstructorOf(stmt, p.ContainingType))
                {
                    return null;
                }

                kind = p.IsIndexer ? "indexer" : "property";
                break;
            case IEventSymbol:
                kind = "event";
                break;
            case null when asn.Left is ElementAccessExpressionSyntax:
                // Array element writes bind to no symbol.
                kind = "element";
                break;
            default:
                return null;
        }

        // The enclosing member, with lambdas and local functions walked out of (the same
        // outward walk Describe does) — a `ctor` label means the write is the constructor's
        // own, even if it sits inside a lambda the constructor builds.
        var enclosing = _model.GetEnclosingSymbol(stmt.SpanStart);
        while (enclosing is IMethodSymbol
            {
                MethodKind: MethodKind.LambdaMethod or MethodKind.LocalFunction or MethodKind.AnonymousFunction
            })
        {
            enclosing = enclosing.ContainingSymbol;
        }

        var context = enclosing switch
        {
            IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } => "ctor ",
            IMethodSymbol { MethodKind: MethodKind.PropertySet } => "setter ",
            _ => "",
        };
        return context + kind;
    }

    // Is the variable this target roots at already definitely assigned on entry to the
    // statement? `p.A = n` walks out to `p`, `w.Slots[i].X = n` to `w`. Only a local or a
    // non-`this` parameter can be un-assigned at all — a field, an array element or a
    // struct method's `this` is always assigned — so anything else needs no check and is
    // allowed. Same question, same Roslyn call as the local/parameter case above.
    private bool RootDefinitelyAssigned(ExpressionStatementSyntax stmt, ExpressionSyntax target)
    {
        var node = target;
        while (node is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax)
        {
            node = node switch
            {
                MemberAccessExpressionSyntax ma => ma.Expression,
                ElementAccessExpressionSyntax ea => ea.Expression,
                _ => ((ParenthesizedExpressionSyntax)node).Expression,
            };
        }

        var root = _model.GetSymbolInfo(node).Symbol;
        if (root is not (ILocalSymbol or IParameterSymbol { IsThis: false }))
        {
            return true;
        }

        var flow = _model.AnalyzeDataFlow(stmt);
        return flow is { Succeeded: true } && flow.DefinitelyAssignedOnEntry.Contains(root);
    }

    private bool InConstructorOf(SyntaxNode node, INamedTypeSymbol type)
    {
        var enclosing = _model.GetEnclosingSymbol(node.SpanStart);
        while (enclosing is IMethodSymbol
            {
                MethodKind: MethodKind.LambdaMethod or MethodKind.LocalFunction or MethodKind.AnonymousFunction
            })
        {
            enclosing = enclosing.ContainingSymbol;
        }

        return enclosing is IMethodSymbol { MethodKind: MethodKind.Constructor } ctor
            && SymbolEqualityComparer.Default.Equals(ctor.ContainingType, type);
    }

    // Guard-clause removal (#357) — DELETE an else-less `if` whose whole body is a jump:
    // `if (x is null) throw new ArgumentNullException(…);`, `if (!Enabled) return;`. Gated
    // behind --guard-removal on the NOISE floor, measured: survivors run at roughly twice
    // the shipped set's rate on both targets #357 scored, and a fast-path guard — one whose
    // two paths agree by design — is an equivalent no syntactic carve-out can spot.
    //
    // This is not the mutant that flipping the condition already gives. A negated guard
    // fires on VALID input, so any happy-path test through the method kills it; the guard
    // REMOVED never fires, so the only test that can kill it is one that feeds invalid
    // input and asserts the rejection. The two are killed by disjoint populations, which is
    // why "76.5% of guards are already reachable" (#354) measures reach and not value.
    //
    // Flow-validity — the CS0161 blocker parked on the general jump/return/throw removal
    // row — cannot fire on this shape. The schema KEEPS the original statement and makes it
    // conditional on IsActive(), so the compiler sees exactly the guard-not-taken fall-through
    // the original `if` already forced it to accept. `Else: null` is load-bearing for that:
    // removing an `if/else` whose arms both return would delete every return on the path.
    public override SyntaxNode? VisitIfStatement(IfStatementSyntax node)
    {
        var rw = (IfStatementSyntax)base.VisitIfStatement(node)!;

        // Force-FALSE on the guard shape IS guard removal (#357) — the same behaviour minus
        // the condition's evaluation — so it belongs to --guard-removal and is never offered
        // here, with that flag on or off: one site, one operator.
        var guardShaped = node.Else is null && GuardJump(node.Statement) is not null;
        if (ForceCondition(node.Condition, rw.Condition, node.Else is null ? "if" : "if-else",
                forceFalse: !guardShaped) is { } forced)
        {
            rw = rw.WithCondition(forced);
        }

        if (!_gated.Contains(GatedOperator.GuardRemoval) || node.Else is not null || GuardJump(
                node.Statement) is not { } jump
            || !_typeMatches(Describe(node).Type)
            // Not when the CONDITION declares a variable (`if (v is not string text) return;`,
            // `if (!map.TryGetValue(k, out var found)) return;`). Such a declaration is scoped
            // to the ENCLOSING block, which is precisely why the jump-bodied idiom works —
            // `text` is definitely assigned on the fall-through. The schema's wrapper block
            // re-scopes it, and every later use becomes CS0103 reported at `Use(text)`, OUTSIDE
            // the schema, so the backstop cannot pin it on an IsActive() id and reverts the whole
            // file — taking every innocent mutant in it. Same reason BlockRemoval refuses
            // `M(out var x);`, and deliberately the same conservative shape: a condition whose
            // declaration is used only inside the jump would be safe, but proving that needs a
            // reference walk to buy back a sub-case the corpus barely has.
            || DeclaresVariable(node.Condition)
            // Nor when the condition is what first assigns an outer variable
            // (`if (!map.TryGetValue(k, out value)) return false;`): the mutant never evaluates
            // it, so `value` is unassigned at the exit (CS0177) or the next read (CS0165).
            // FirstAssignsOuterVariable, as ForceCondition refuses the same site.
            || FirstAssignsOuterVariable(node.Condition))
        {
            return rw;
        }

        // Guard proper vs mid-algorithm early exit. #354 expected the V case to be much
        // stronger for preconditions; #357 measured it and it is NOT — pooled 31% vs 25%
        // survival, and the two targets contradict each other (22/5 against 38/34), so the
        // split is a property of the target, not of the shape. Both are emitted. The label
        // is kept because it costs nothing and it is what made the negative result
        // visible — drop it and the next ticket re-asks the same question blind.
        var position = InOpeningRun(node) ? "guard" : "early-exit";
        return StmtGuard(node, rw, "GuardRemoval", $"remove {jump} {position}");
    }

    // The then-branch is a bare throw/return, or a block holding exactly one — the two
    // spellings of the guard-clause idiom. A multi-statement block is a real branch body,
    // not a precondition, and is deliberately excluded. Same shape #354's counter measured
    // (experiments/E38_SiteHistogram, `Jump`), so what this emits is directly comparable to
    // its 11,088 sites.
    private static string? GuardJump(StatementSyntax s) =>
        (s is BlockSyntax { Statements.Count: 1 } b ? b.Statements[0] : s) switch
        {
            ThrowStatementSyntax => "throw",
            ReturnStatementSyntax => "return",
            _ => null,
        };

    // One of the first three statements of the enclosing method / accessor / local function
    // / lambda body — "guard position". Ported from the #354 counter so the emitted split
    // matches the measured one.
    private static bool InOpeningRun(StatementSyntax s)
    {
        if (s.Parent is not BlockSyntax block
            || block.Parent is not (BaseMethodDeclarationSyntax or AccessorDeclarationSyntax
                or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
        {
            return false;
        }

        for (int i = 0; i < Math.Min(3, block.Statements.Count); i++)
        {
            if (block.Statements[i] == s)
            {
                return true;
            }
        }

        return false;
    }
}
