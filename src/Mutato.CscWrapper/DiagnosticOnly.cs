using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Mutato;

// Diagnostic-only code (docs/adr/0006): what an IDE would let you delete once every diagnostic
// sink in a member were gone. The sinks are the registry's Call and Invariant calls, the calls
// `ignore-methods` lists, and the message of a Message call. Deleting a sink takes the pure parts
// of its arguments with it; a local whose every read was deleted, and whose every write is pure,
// goes too, to a fixed point, as IDE0059 would grey it out. No mutant is generated in what goes.
//
// Invariant and ignore-methods calls are left whole by the rewriter already; here they only
// count as places a local may be read from.
sealed class DiagnosticOnly
{
    private readonly SemanticModel _model;
    private readonly IgnoredMethods _ignored;

    // Everything deleted with the sinks, whole sinks included: a node inside any of these is gone.
    private readonly HashSet<SyntaxNode> _gone = [];

    // The nodes this analysis took out, each with what the rewriter records for it.
    private readonly Dictionary<SyntaxNode, (string Kind, int Position)> _taken = [];

    public DiagnosticOnly(SemanticModel model, IgnoredMethods ignored)
    {
        _model = model;
        _ignored = ignored;
    }

    /// <summary>Called on every node the rewriter visits, before it looks inside: analyses each
    /// member as the walk enters it.</summary>
    public void Enter(SyntaxNode node)
    {
        if (node is BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or BaseFieldDeclarationSyntax
                or GlobalStatementSyntax
            && node.SyntaxTree == _model.SyntaxTree)
        {
            Analyse(node);
        }
    }

    /// <summary>What to record when <paramref name="node"/> is diagnostic-only: an <c>Exclusions.Call</c>
    /// for a sink's argument, keyed by the sink, or an <c>Exclusions.Local</c> keyed by the local's
    /// declarator. Null when the node keeps its mutants.</summary>
    public (string Kind, int Position)? Taken(SyntaxNode node) => _taken.TryGetValue(node, out var t) ? t : null;

    private void Analyse(SyntaxNode member)
    {
        var any = false;
        foreach (var node in member.DescendantNodes())
        {
            any |= MarkSink(node);
        }

        if (any)
        {
            MarkUnreadLocals(member);
        }
    }

    // One possible sink: true when it is one.
    private bool MarkSink(SyntaxNode node)
    {
        if (node is not (InvocationExpressionSyntax or ObjectCreationExpressionSyntax or ExpressionStatementSyntax))
        {
            return false;
        }

        if (_ignored.Matches(node, _model))
        {
            _gone.Add(node);
            return true;
        }

        if (node is ExpressionStatementSyntax)
        {
            return false;
        }

        var arguments = node switch
        {
            InvocationExpressionSyntax inv => inv.ArgumentList.Arguments,
            ObjectCreationExpressionSyntax { ArgumentList: { } list } => list.Arguments,
            _ => default,
        };
        switch (CarveOuts.Of(node, _model))
        {
            case Carve.Invariant:
                _gone.Add(node);
                return true;
            case Carve.Call:
                foreach (var a in arguments)
                {
                    MarkPureParts(a.Expression, node);
                }

                if (node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma })
                {
                    MarkPureParts(ma.Expression, node);
                }

                return true;
            case Carve.Message:
                foreach (var a in arguments.Where(a => IsMessage(a.Expression)))
                {
                    MarkPureParts(a.Expression, node);
                }

                return true;
            default:
                return false;
        }
    }

    // A Message call's text: a string literal, or any argument typed as a string.
    private bool IsMessage(ExpressionSyntax e) =>
        e.IsKind(SyntaxKind.StringLiteralExpression)
        || _model.GetTypeInfo(e).ConvertedType?.SpecialType == SpecialType.System_String;

    // Deleting an expression keeps its impure parts (`_ = Next();`), and with an impure call all
    // that feeds it. Everything else goes.
    private void MarkPureParts(ExpressionSyntax e, SyntaxNode sink)
    {
        if (_model.GetOperation(e) is { } op)
        {
            MarkPureParts(op, sink.SpanStart);
        }
    }

    private void MarkPureParts(IOperation op, int sink)
    {
        if (!op.IsImplicit && op.Syntax is ExpressionSyntax or ArgumentSyntax && Purity.IsPure(op))
        {
            Take(op.Syntax, Exclusions.Call, sink);
            return;
        }

        // A lambda with an effect runs as a whole wherever it is passed. An operand that decides
        // whether an impure sibling runs (`ok ? Next() : 0`, `a && Next()`, `x ?? Next()`, `x?.Next()`)
        // is read by that effect, so the whole expression stays.
        if (op is IAnonymousFunctionOperation or IDelegateCreationOperation or IConditionalOperation
            or ICoalesceOperation or IConditionalAccessOperation or ISwitchExpressionOperation
            or IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr })
        {
            return;
        }

        if (op.IsImplicit || Purity.IsOwnEffectFree(op))
        {
            foreach (var child in op.ChildOperations)
            {
                MarkPureParts(child, sink);
            }
        }
    }

    private void Take(SyntaxNode node, string kind, int position)
    {
        _gone.Add(node);
        _taken.TryAdd(node, (kind, position));
    }

    private bool IsGone(SyntaxNode node, SyntaxNode member)
    {
        for (var cur = node; cur is not null && cur != member.Parent; cur = cur.Parent)
        {
            if (_gone.Contains(cur))
            {
                return true;
            }
        }

        return false;
    }

    // IDE0059's fixed point: a local with no read left outside what is gone, every value written
    // to it pure, goes with its declaration and its writes, which may leave another local unread.
    private void MarkUnreadLocals(SyntaxNode member)
    {
        var locals = new Dictionary<ILocalSymbol, VariableDeclaratorSyntax>(SymbolEqualityComparer.Default);
        foreach (var declarator in member.DescendantNodes().OfType<VariableDeclaratorSyntax>())
        {
            if (declarator.Parent is VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax stmt } decl
                && !stmt.IsConst && stmt.UsingKeyword == default && decl.Type is not RefTypeSyntax
                && _model.GetDeclaredSymbol(declarator) is ILocalSymbol { IsRef: false } local)
            {
                locals[local] = declarator;
            }
        }

        if (locals.Count == 0)
        {
            return;
        }

        var names = locals.Keys.Select(l => l.Name).ToHashSet(StringComparer.Ordinal);
        var references = new Dictionary<ILocalSymbol, List<IdentifierNameSyntax>>(SymbolEqualityComparer.Default);
        foreach (var local in locals.Keys)
        {
            references[local] = [];
        }

        foreach (var id in member.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (names.Contains(id.Identifier.ValueText) && _model.GetSymbolInfo(id).Symbol is ILocalSymbol l
                && references.TryGetValue(l, out var list))
            {
                list.Add(id);
            }
        }

        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var (local, declarator) in locals)
            {
                if (!IsGone(declarator, member) && Unread(declarator, references[local], member) is { } writes)
                {
                    Take(declarator, Exclusions.Local, declarator.SpanStart);
                    foreach (var write in writes)
                    {
                        Take(write, Exclusions.Local, declarator.SpanStart);
                    }

                    changed = true;
                }
            }
        }
    }

    // The write statements to delete when the local can go, else null.
    private List<ExpressionStatementSyntax>? Unread(VariableDeclaratorSyntax declarator,
        List<IdentifierNameSyntax> references, SyntaxNode member)
    {
        if (declarator.Initializer is { } init && !Purity.IsPure(_model.GetOperation(init.Value)))
        {
            return null;
        }

        var writes = new List<ExpressionStatementSyntax>();
        foreach (var id in references)
        {
            if (WriteStatement(id) is { } write)
            {
                if (!Purity.IsPure(_model.GetOperation(write.Expression) switch
                    {
                        ISimpleAssignmentOperation a => a.Value,
                        ICompoundAssignmentOperation { OperatorMethod: null } c => c.Value,
                        IIncrementOrDecrementOperation { OperatorMethod: null } i => i.Target,
                        _ => null,
                    }))
                {
                    return null;
                }

                writes.Add(write);
            }
        }

        foreach (var id in references)
        {
            if (WriteStatement(id) is null && !writes.Any(w => w.Span.Contains(id.Span)) && !IsGone(id, member))
            {
                return null;
            }
        }

        return writes;
    }

    // `x = v;`, `x += v;`, `x++;`: a statement that only writes the local.
    private static ExpressionStatementSyntax? WriteStatement(IdentifierNameSyntax id) => id.Parent switch
    {
        AssignmentExpressionSyntax a when a.Left == id => a.Parent as ExpressionStatementSyntax,
        PostfixUnaryExpressionSyntax u when u.IsKind(SyntaxKind.PostIncrementExpression)
            || u.IsKind(SyntaxKind.PostDecrementExpression) => u.Parent as ExpressionStatementSyntax,
        PrefixUnaryExpressionSyntax u when u.IsKind(SyntaxKind.PreIncrementExpression)
            || u.IsKind(SyntaxKind.PreDecrementExpression) => u.Parent as ExpressionStatementSyntax,
        _ => null,
    };
}
