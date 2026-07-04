using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>
/// The compile-error backstop — the source-level analog of the engine's ILVerify
/// backstop. Builds the mutated compilation in-process, and for every compile error
/// located in a rewritten file it drops the responsible mutant (or, if the error can't
/// be attributed, reverts that whole file), iterating until the mutated program
/// compiles. This makes the source-rewrite approach robust to ANY operator that emits
/// occasionally-uncompilable code (LINQ return-type changes, target-typing, ...) without
/// hand-proving each one — the real csc invocation that follows is then guaranteed to succeed.
/// </summary>
static class Backstop
{
    public static int Prune(CSharpCompilation baseComp, Dictionary<string, SyntaxTree> mutated,
        IReadOnlyList<MetadataReference> refs, CSharpCompilationOptions options,
        SyntaxTree? runtimeTree, List<Mutant> catalog, Action<string> log)
    {
        int startCount = catalog.Count;

        for (int iter = 0; iter < 12 && mutated.Count > 0; iter++)
        {
            // Compilation = the base trees with our rewritten versions swapped in, plus
            // the injected runtime tree (inject mode) so MutantContext.Sel resolves.
            // CRUCIAL: re-PARSE the mutated tree from its serialized text — that is exactly
            // what the real csc will lex, so this catches text-level breakage (e.g. an
            // injected statement fusing with a following #if directive) that validating the
            // in-memory tree would miss.
            var trees = baseComp.SyntaxTrees
                .Select(t => mutated.TryGetValue(t.FilePath, out var mt)
                    ? CSharpSyntaxTree.ParseText(mt.ToString(), (CSharpParseOptions?)mt.Options, t.FilePath)
                    : t)
                .Concat(runtimeTree is null ? Array.Empty<SyntaxTree>() : new[] { runtimeTree });
            // Same assembly name as the real compile — InternalsVisibleTo is name-matched.
            var comp = CSharpCompilation.Create(baseComp.AssemblyName, trees, refs, options);

            // Only errors located inside a file WE rewrote are ours to fix.
            var errors = comp.GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error
                    && d.Location.SourceTree is { } st && mutated.ContainsKey(st.FilePath))
                .ToList();
            if (errors.Count == 0)
            {
                break;
            }

            var badIds = new HashSet<int>();
            var revertFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in errors)
            {
                if (TryAttribute(e.Location, out var id))
                {
                    badIds.Add(id);
                }
                else
                {
                    revertFiles.Add(e.Location.SourceTree!.FilePath);   // unattributable -> revert file
                }
            }

            // Revert whole files whose errors we couldn't pin on a specific mutant.
            foreach (var f in revertFiles)
            {
                mutated.Remove(f);
                catalog.RemoveAll(m => string.Equals(m.File, f, StringComparison.OrdinalIgnoreCase));
                var first = errors.First(e => e.Location.SourceTree!.FilePath == f);
                log($"[csc-mut] backstop: reverted {Path.GetFileName(f)} (unattributable: {first.Id} {first.GetMessage()} @ {first.Location.GetLineSpan().StartLinePosition})");
            }

            if (badIds.Count > 0)
            {
                catalog.RemoveAll(m => badIds.Contains(m.Id));
                foreach (var abs in mutated.Keys.ToList())
                {
                    var pruned = new Pruner(badIds).Visit(mutated[abs].GetRoot());
                    mutated[abs] = mutated[abs].WithRootAndOptions(pruned, mutated[abs].Options);
                }
            }
            else if (revertFiles.Count == 0)
            {
                break;   // errors we can neither attribute nor revert — give up pruning
            }
        }

        return startCount - catalog.Count;
    }

    // Walk out from the error to the nearest enclosing schema (ternary / if-switch) and
    // read the mutant id from its `Sel(id)` condition.
    private static bool TryAttribute(Location loc, out int id)
    {
        id = 0;
        var root = loc.SourceTree!.GetRoot();
        var node = root.FindNode(loc.SourceSpan, getInnermostNodeForTie: true);
        foreach (var a in node.AncestorsAndSelf())
        {
            var cond = a switch
            {
                ConditionalExpressionSyntax c => c.Condition,
                IfStatementSyntax f => f.Condition,
                _ => null
            };
            if (cond is not null && SelId(cond) is int found)
            {
                id = found;
                return true;
            }
        }
        return false;
    }

    private static int? SelId(ExpressionSyntax condition)
    {
        foreach (var inv in condition.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            if (inv.Expression.ToString().EndsWith("Sel", StringComparison.Ordinal)
                && inv.ArgumentList.Arguments.Count == 1
                && inv.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax lit
                && lit.Token.Value is int v)
            {
                return v;
            }
        }

        return null;
    }

    // Removes a specific set of mutants from a mutated tree by collapsing each schema
    // back to its original branch.
    private sealed class Pruner : CSharpSyntaxRewriter
    {
        private readonly HashSet<int> _bad;
        public Pruner(HashSet<int> bad) => _bad = bad;

        public override SyntaxNode? VisitConditionalExpression(ConditionalExpressionSyntax node)
        {
            var v = (ConditionalExpressionSyntax)base.VisitConditionalExpression(node)!;
            if (SelId(v.Condition) is int id && _bad.Contains(id))
            {
                return v.WhenFalse.WithTriviaFrom(node);   // drop this mutant, keep the rest of the chain
            }

            return v;
        }

        public override SyntaxNode? VisitIfStatement(IfStatementSyntax node)
        {
            var v = (IfStatementSyntax)base.VisitIfStatement(node)!;
            if (SelId(v.Condition) is int id && _bad.Contains(id))
            {
                // switch form -> the original lives in `else`; guard form -> in `then`.
                var original = v.Else is not null ? v.Else.Statement : v.Statement;
                var unwrapped = original is BlockSyntax b && b.Statements.Count == 1 ? b.Statements[0] : original;
                return unwrapped.WithTriviaFrom(node);
            }
            return v;
        }
    }
}
