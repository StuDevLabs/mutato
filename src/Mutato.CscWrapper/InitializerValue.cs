using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

/// <summary>
/// Local initializer value (#553, category <c>InitializerValue</c>, default-on). A local whose initializer is a call, an <c>await</c> or another
/// computed expression starts with the value the Return family would give a <c>return</c> of
/// the local's type: <c>var ok = Validate(x);</c> → <c>!(Validate(x))</c>,
/// <c>var n = s.IndexOf(c);</c> → <c>0</c>, <c>var name = u.Name.Trim();</c> → <c>""</c>, and
/// <c>null</c> for a local whose type is an annotated <c>T?</c>. It is the one operator that
/// changes the RESULT of a call into code outside the project: the Return family covers the
/// project's own callees, and only their arguments are mutated otherwise. PIT's
/// <c>NON_VOID_METHOD_CALLS</c>, scoped to local initializers.
///
/// The type table and its refusals are <see cref="DefaultValue"/>, shared with the Return
/// family. What differs is the slot: a local is read AFTER its initializer, which a return
/// value never is, so an initializer that declares or writes a variable is refused (the
/// replaced value skips the write, and the next read is CS0165), and so is a dead store, where
/// the mutant is equivalent because nothing reads the value before it is overwritten.
///
/// Measured gated on LunrCore, Shouldly, Cake.Core and Html2Markdown (held out),
/// docs/wayfinder/INITIALIZER-VALUE.md: per-file counts of every shipped category unchanged,
/// survival of covered 10.2% against the same runs' 16.2%, and 86% of its kills a failed
/// assertion. Admitting null in nullable-oblivious code was measured too, and refused: two
/// thirds of those kills were a NullReferenceException.
/// </summary>
sealed partial class SchemataRewriter
{
    public override SyntaxNode? VisitEqualsValueClause(EqualsValueClauseSyntax node)
    {
        var rw = (EqualsValueClauseSyntax)base.VisitEqualsValueClause(node)!;
        return InitializerValue(node, rw.Value) is { } m ? rw.WithValue(m) : rw;
    }

    // The schema for one local's initializer, or null when the site is refused.
    private ExpressionSyntax? InitializerValue(EqualsValueClauseSyntax node, ExpressionSyntax rw)
    {
        // Only a local declaration statement: not a field, a parameter default, a `for`
        // initializer, `fixed` or a `using (…)` resource. A `using var` local is disposed at
        // the end of its scope, a `const` or `ref` local cannot take a ternary.
        if (node.Parent is not VariableDeclaratorSyntax
            {
                Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax stmt } decl
            } declarator
            || stmt.IsConst || stmt.UsingKeyword != default || decl.Type is RefTypeSyntax
            || _model.GetDeclaredSymbol(declarator) is not ILocalSymbol { IsRef: false, IsConst: false } local)
        {
            return null;
        }

        var e = node.Value;
        var bare = Unparenthesize(e);
        var info = _model.GetTypeInfo(e);
        if (!ExprMutable(e) || e.ContainsDirectives || !Computed(bare)
            || _ignoredMethods.MatchesValue(e, _model) || CarveOuts.Of(bare, _model) != Carve.None
            || local.Type is not { TypeKind: not (TypeKind.Error or TypeKind.Dynamic) } declared
            || info.Type is not { TypeKind: not (TypeKind.Error or TypeKind.Dynamic) } actual
            || declared.IsAnonymousType || actual.IsAnonymousType || IsTask(declared)
            || !PlainConversion(e))
        {
            return null;
        }

        // null only where the local admits it: a non-nullable reference set to
        // null throws at its next dereference, so any test that reaches the line kills it, the
        // coverage-shaped kill ADR 0001 argues against, and nullable-oblivious code cannot say
        // which locals may hold null (the Return family's null in oblivious code raised
        // Cake.Core's mutant count 31%). A declared type admits null when it is annotated T?.
        // Under `var` the declared type is always annotated, so the initializer decides, as the
        // compiler reads its nullability at the site: Roslyn projects the flow state onto the
        // expression's type, so a call returning `User?` or marked [MaybeNull] admits null,
        // and a T? member already null-checked does not (null there could only throw).
        var annotation = decl.Type.IsVar ? actual.NullableAnnotation : declared.NullableAnnotation;
        var admitsNull = declared.IsReferenceType && annotation == NullableAnnotation.Annotated;

        if (DefaultValue(e, rw, declared, actual, admitsNull, "local = e -> local = ") is not var (mut, sym, repl)
            || DeclaresVariableOutsideLambdas(e) || WritesVariable(e) || IsDeadStore(declarator, local))
        {
            return null;
        }

        return Schemata(e, rw, "InitializerValue", new() { (mut, sym, repl) });
    }

    // A value something computed: a call, an await, an operator, a member read. Refused: a
    // constant (a literal, a `const`, `default`, `null`: the literal operators' sites, and
    // never a call's result), a bare copy of a local, a parameter or `this` (the value came
    // from a site that is already mutated), a lambda (a delegate, not a value; a method
    // group converts to one, which PlainConversion refuses), `stackalloc`, a collection expression (no natural type), an interpolated string
    // (the interpolated-string flip's site, roadmap row 3), and an increment or assignment
    // (Update's and Assignment's sites; replacing the value would also skip the write).
    private bool Computed(ExpressionSyntax bare) =>
        bare is not (AnonymousFunctionExpressionSyntax or StackAllocArrayCreationExpressionSyntax
            or ImplicitStackAllocArrayCreationExpressionSyntax or CollectionExpressionSyntax
            or InterpolatedStringExpressionSyntax or AssignmentExpressionSyntax or RefExpressionSyntax)
        && !bare.IsKind(SyntaxKind.PreIncrementExpression) && !bare.IsKind(SyntaxKind.PreDecrementExpression)
        && !bare.IsKind(SyntaxKind.PostIncrementExpression) && !bare.IsKind(SyntaxKind.PostDecrementExpression)
        && !_model.GetConstantValue(bare).HasValue
        && _model.GetOperation(bare) is not (ILocalReferenceOperation or IParameterReferenceOperation
            or IInstanceReferenceOperation);

    // The initializer writes a local or parameter declared outside it: `d.TryGetValue(k, out v)`,
    // `Next(ref i)`, `(x = F())`. The mutant skips the write, so a later read of a local that
    // was not assigned before is CS0165, an out parameter CS0177, and one that was assigned
    // reads a value the mutant also changed. Anything region analysis cannot answer is refused.
    private bool WritesVariable(ExpressionSyntax e)
    {
        var flow = _model.AnalyzeDataFlow(e);
        return flow is not { Succeeded: true }
            || flow.WrittenInside.Any(v => v is ILocalSymbol or IParameterSymbol
                && !v.DeclaringSyntaxReferences.Any(r => e.Span.Contains(r.Span)));
    }

    // ======================================================================
    //  Dead stores
    // ======================================================================

    // The value is never read: every path from the declaration overwrites the local or leaves
    // its scope first (`var n = F(); n = G();`, `var n = F(); if (c) n = 1; else n = 2;`), so
    // the mutant is equivalent. Walks the body's control-flow graph forward from the
    // declaration. It answers "dead" only when it can see every read: a lambda, local function
    // or query clause that captures the local, or a catch or finally clause that reads it,
    // makes it live, and so does anything it cannot classify. The graph has no exceptional
    // edges, so an overwrite inside a try block that a handler can leave is no overwrite: the
    // value can throw before it is stored, and the code after the handler reads the initial one.
    private bool IsDeadStore(VariableDeclaratorSyntax declarator, ILocalSymbol local)
    {
        if (ReadOutOfFlow(declarator, local) || GraphOf(declarator, local) is not var (graph, start, index))
        {
            return false;
        }

        var seen = new HashSet<int>();
        var pending = new Stack<(BasicBlock Block, int From)>();
        pending.Push((graph.Blocks[start], index + 1));
        while (pending.TryPop(out var at))
        {
            switch (UseIn(at.Block, at.From, local, declarator))
            {
                case LocalUse.Read:
                    return false;
                case LocalUse.Write:
                    continue;
            }

            foreach (var next in new[] { at.Block.FallThroughSuccessor, at.Block.ConditionalSuccessor })
            {
                if (next?.Destination is { } to && seen.Add(to.Ordinal))
                {
                    pending.Push((to, 0));
                }
            }
        }

        return true;
    }

    private enum LocalUse
    {
        None,
        Read,
        Write,
    }

    // The first use of the local in a block, from operation `from` on, then its branch
    // condition. Only a plain `local = value` whose value does not read the local counts as a
    // write; every other reference (`+=`, `++`, `out local`, `ref local`, a member of a struct
    // local) counts as a read, which keeps the store, and so does a write the exception path
    // can skip (BypassedByHandler).
    private static LocalUse UseIn(BasicBlock block, int from, ILocalSymbol local,
        VariableDeclaratorSyntax declarator)
    {
        for (var i = from; i < block.Operations.Length; i++)
        {
            var op = block.Operations[i];
            if (!References(op, local))
            {
                continue;
            }

            if (op is IExpressionStatementOperation s)
            {
                op = s.Operation;
            }

            return op is ISimpleAssignmentOperation { IsRef: false, Target: ILocalReferenceOperation target } assign
                && SymbolEqualityComparer.Default.Equals(target.Local, local) && !References(assign.Value, local)
                && !BypassedByHandler(assign, declarator)
                ? LocalUse.Write
                : LocalUse.Read;
        }

        return block.BranchValue is { } branch && References(branch, local) ? LocalUse.Read : LocalUse.None;
    }

    // The write sits in the try block of a statement with a catch clause, and the declaration
    // does not: a throw before the store lands in the handler with the local still holding its
    // initial value, in scope after the try. Inside the same try block, the throw leaves the
    // local's scope with it. A constant stored by the block's first statement cannot be
    // bypassed: nothing before it in the block runs, and storing a constant does not throw.
    // Any earlier statement might (`_ = int.Parse(s); n = 3;`), so only the first counts.
    private static bool BypassedByHandler(ISimpleAssignmentOperation write, VariableDeclaratorSyntax declarator) =>
        write.Syntax.Ancestors().Any(a => a is BlockSyntax { Parent: TryStatementSyntax { Catches.Count: > 0 } t } block
            && t.Block == block && !block.Span.Contains(declarator.Span)
            && !(write.Value.ConstantValue.HasValue && write.Syntax.Parent is ExpressionStatementSyntax statement
                && block.Statements.FirstOrDefault() == statement));

    private static bool References(IOperation op, ILocalSymbol local) =>
        op.DescendantsAndSelf().Any(d => d is ILocalReferenceOperation r
            && SymbolEqualityComparer.Default.Equals(r.Local, local));

    // A read the graph does not show: inside a lambda, anonymous method, local function or
    // query clause (a capture, run whenever the delegate is: every clause after the first
    // `from` compiles to a lambda), or inside a catch or finally clause.
    private bool ReadOutOfFlow(VariableDeclaratorSyntax declarator, ILocalSymbol local)
    {
        var body = declarator.Ancestors().FirstOrDefault(a => a is AnonymousFunctionExpressionSyntax
            or LocalFunctionStatementSyntax or BaseMethodDeclarationSyntax or AccessorDeclarationSyntax
            or CompilationUnitSyntax);
        if (body is null)
        {
            return true;
        }

        foreach (var id in body.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (id.Identifier.ValueText == local.Name
                && id.Ancestors().TakeWhile(a => a != body).Any(a => a is AnonymousFunctionExpressionSyntax
                    or LocalFunctionStatementSyntax or QueryBodySyntax or CatchClauseSyntax or FinallyClauseSyntax)
                && SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(id).Symbol, local))
            {
                return true;
            }
        }

        return false;
    }

    // One graph per executable root (a method, accessor, constructor or initializer body),
    // built on first use and shared by every local in it.
    private readonly Dictionary<SyntaxNode, ControlFlowGraph?> _graphs = new();

    // The graph that holds the local's declaration, and the block and operation index of its
    // initializing assignment. A local inside a lambda or local function is in that
    // function's own graph, nested in its root's.
    private (ControlFlowGraph Graph, int Block, int Index)? GraphOf(VariableDeclaratorSyntax declarator,
        ILocalSymbol local)
    {
        var root = _model.GetOperation(declarator);
        while (root?.Parent is { } parent)
        {
            root = parent;
        }

        if (root is null)
        {
            return null;
        }

        if (!_graphs.TryGetValue(root.Syntax, out var graph))
        {
            try
            {
                graph = root switch
                {
                    IMethodBodyOperation body => ControlFlowGraph.Create(body),
                    IConstructorBodyOperation body => ControlFlowGraph.Create(body),
                    IBlockOperation body => ControlFlowGraph.Create(body),
                    IFieldInitializerOperation init => ControlFlowGraph.Create(init),
                    IPropertyInitializerOperation init => ControlFlowGraph.Create(init),
                    IParameterInitializerOperation init => ControlFlowGraph.Create(init),
                    _ => null,
                };
            }
            catch (ArgumentException)
            {
                graph = null;
            }

            _graphs[root.Syntax] = graph;
        }

        return graph is null ? null : Find(graph, declarator, local);
    }

    private static (ControlFlowGraph Graph, int Block, int Index)? Find(ControlFlowGraph graph,
        VariableDeclaratorSyntax declarator, ILocalSymbol local)
    {
        foreach (var block in graph.Blocks)
        {
            for (var i = 0; i < block.Operations.Length; i++)
            {
                if (block.Operations[i] is ISimpleAssignmentOperation { Target: ILocalReferenceOperation target } assign
                    && SymbolEqualityComparer.Default.Equals(target.Local, local)
                    && declarator.Span.Contains(assign.Syntax.Span))
                {
                    return (graph, block.Ordinal, i);
                }
            }
        }

        // Not in this graph: descend into the nested function that contains the declaration.
        foreach (var fn in graph.LocalFunctions)
        {
            if (fn.DeclaringSyntaxReferences.Any(r => r.Span.Contains(declarator.Span))
                && Find(graph.GetLocalFunctionControlFlowGraph(fn), declarator, local) is { } found)
            {
                return found;
            }
        }

        foreach (var block in graph.Blocks)
        {
            foreach (var op in block.BranchValue is { } b ? block.Operations.Append(b) : block.Operations)
            {
                foreach (var lambda in op.DescendantsAndSelf().OfType<IFlowAnonymousFunctionOperation>())
                {
                    if (lambda.Syntax.Span.Contains(declarator.Span)
                        && Find(graph.GetAnonymousFunctionControlFlowGraph(lambda), declarator, local) is { } found)
                    {
                        return found;
                    }
                }
            }
        }

        return null;
    }
}
