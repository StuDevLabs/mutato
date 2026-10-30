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
/// Every arm it drops and every file it reverts is entered in the <see cref="RecoveryLedger"/>,
/// so the losses reach the CLI rather than only MUTATO_LOG (#430).
/// </summary>
static class Backstop
{
    public static int Prune(CSharpCompilation baseComp, Dictionary<string, SyntaxTree> mutated,
        IReadOnlyList<MetadataReference> refs, CSharpCompilationOptions options,
        SyntaxTree? runtimeTree, List<Mutant> catalog, Action<string> log, RecoveryLedger? ledger = null)
    {
        int startCount = catalog.Count;
        const int MaxPasses = 12;
        var clean = mutated.Count == 0;

        // Warnings are meaningless for the throwaway mutant build, but a project that
        // elevates them (warnaserror / nullable) would fail here on schemata-shaped code:
        // the Sel() dispatch breaks nullable FLOW analysis, so perfectly-runnable mutants
        // (and, via whole-file revert, every innocent neighbour) get dropped — Brighter's
        // CommandProcessor lost all its mutants to CS8602s. Judge REAL errors only; the
        // real csc invocation gets the matching /warn:0 (see Program's rsp rewrite).
        options = options
            .WithGeneralDiagnosticOption(ReportDiagnostic.Default)
            .WithSpecificDiagnosticOptions(
                System.Collections.Immutable.ImmutableDictionary<string, ReportDiagnostic>.Empty)
            .WithWarningLevel(0);

        // Errors already present in the UNMUTATED compilation are environmental, not caused
        // by the schemata rewrite — e.g. a symbol emitted by a source generator the wrapper's
        // in-process Roslyn couldn't load (a generator built against a newer Roslyn than the
        // wrapper links resolves to 0 generators), so the file references a type that is
        // absent HERE but present in the real csc build (which runs the generator). Without
        // this subtraction the backstop attributes those CS0103s to mutation, fails to pin
        // them on a Sel() id, and reverts the whole file — silently dropping every valid
        // mutant in it (first seen on Humanizer's ByteSize referencing a .yml-generated
        // LocaleNumberFormattingOverrides). Signature-match by (file, id, message) so it
        // survives the line/column shifts the rewrite introduces.
        //
        // Computed LAZILY: it needs a full extra bind of the baseline compilation, so a clean
        // project (the common case, which exits the loop below on its first zero-error pass)
        // never pays for it — we only build it once the loop actually sees an error in a
        // mutated file that we need to decide whether to blame on mutation.
        HashSet<(string, string, string)>? baselineErrors = null;

        HashSet<(string, string, string)> BaselineErrors()
        {
            if (baselineErrors is not null)
            {
                return baselineErrors;
            }

            baselineErrors = new HashSet<(string, string, string)>();
            var baseTrees = baseComp.SyntaxTrees
                .Concat(runtimeTree is null ? Array.Empty<SyntaxTree>() : new[] { runtimeTree });
            var baseline = CSharpCompilation.Create(baseComp.AssemblyName, baseTrees, refs, options);
            foreach (var d in baseline.GetDiagnostics())
            {
                if (d.Severity == DiagnosticSeverity.Error
                    && d.Location.SourceTree is { } st && mutated.ContainsKey(st.FilePath))
                {
                    baselineErrors.Add((st.FilePath, d.Id, d.GetMessage()));
                }
            }

            if (baselineErrors.Count > 0)
            {
                log(
                    $"[csc-mutato] backstop: ignoring {baselineErrors.Count} pre-existing error(s) in mutated file(s) (environmental, e.g. an unloaded source generator) — real csc handles them");
            }

            return baselineErrors;
        }

        for (int iter = 0; iter < MaxPasses && mutated.Count > 0; iter++)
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

            // Only errors located inside a file WE rewrote are ours to fix. Binding the WHOLE
            // program and filtering beats binding just the rewritten trees: measured on
            // Polly.Core (65 of 178 trees mutated), per-tree semantic models took 1146-1252ms
            // against 634-651ms for GetDiagnostics(), because the compilation-wide bind
            // parallelises across trees and the per-tree walk doesn't. Don't "optimise" this.
            var rawErrors = comp.GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error
                    && d.Location.SourceTree is { } st && mutated.ContainsKey(st.FilePath))
                .ToList();
            // Drop the environmental baseline errors only once we have something to filter —
            // this is what triggers the (lazy) baseline bind, so clean projects never do it.
            var errors = rawErrors.Count == 0
                ? rawErrors
                : rawErrors
                    .Where(d => !BaselineErrors().Contains((d.Location.SourceTree!.FilePath, d.Id, d.GetMessage())))
                    .ToList();
            if (errors.Count == 0)
            {
                clean = true;
                break;
            }

            // Each dropped id remembers the first error that named it, and each reverted file
            // the first error nothing could be pinned on: those are the diagnostics the log
            // and the recovery record carry. NOT the file's first error — that is often an
            // attributable one beside the real culprit (on Dekaf a CS0220 inside a Sel arm
            // stood in for the CS0165 that actually reverted the file, and sent the
            // diagnosis the wrong way twice).
            var badIds = new Dictionary<int, Diagnostic>();
            var revertFiles = new Dictionary<string, Diagnostic>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in errors)
            {
                if (TryAttribute(e.Location, out var ids))
                {
                    foreach (var id in ids)
                    {
                        badIds.TryAdd(id, e);
                    }
                }
                else
                {
                    revertFiles.TryAdd(e.Location.SourceTree!.FilePath, e); // unattributable -> revert file
                }
            }

            // Revert whole files whose errors we couldn't pin on a specific mutant.
            foreach (var (f, first) in revertFiles)
            {
                mutated.Remove(f);
                var lost = catalog.RemoveAll(m => string.Equals(m.File, f, StringComparison.OrdinalIgnoreCase));
                ledger?.AddLoss(f, "backstop", lost, reverted: true, first.ToString());
                log(
                    $"[csc-mutato] backstop: reverted {Path.GetFileName(f)} (unattributable: {first.Id} {first.GetMessage()} @ {first.Location.GetLineSpan().StartLinePosition})");
                if (Environment.GetEnvironmentVariable("MUTATO_DEBUG") == "1")
                {
                    var n = first.Location.SourceTree!.GetRoot().FindNode(
                        first.Location.SourceSpan,
                        getInnermostNodeForTie: true);
                    var sc = n.AncestorsAndSelf().FirstOrDefault(
                        a => a is StatementSyntax or MemberDeclarationSyntax) ?? n;
                    log(
                        $"[csc-mutato]   node={n.Kind()} scope={sc.Kind()}: {sc.ToString().ReplaceLineEndings(" ")[..Math.Min(240, sc.ToString().Length)]}");
                }
            }

            if (badIds.Count > 0)
            {
                foreach (var m in catalog)
                {
                    if (badIds.TryGetValue(m.Id, out var why))
                    {
                        ledger?.AddLoss(m.File, "backstop", 1, reverted: false, why.ToString());
                    }
                }

                catalog.RemoveAll(m => badIds.ContainsKey(m.Id));
                var bad = badIds.Keys.ToHashSet();
                foreach (var abs in mutated.Keys.ToList())
                {
                    var pruned = new Pruner(bad).Visit(mutated[abs].GetRoot());
                    mutated[abs] = mutated[abs].WithRootAndOptions(pruned, mutated[abs].Options);
                }
            }
            else if (revertFiles.Count == 0)
            {
                // errors we can neither attribute nor revert — give up pruning
                ledger?.BackstopVerdict = "backstop made no progress";
                return startCount - catalog.Count;
            }
        }

        // Out of passes while still pruning: the last pass's drops were never re-checked.
        // Every revert empties `mutated` of a file, so an empty map is clean by construction.
        if (!clean && mutated.Count > 0)
        {
            ledger?.BackstopVerdict = $"backstop did not converge in {MaxPasses} passes";
        }

        return startCount - catalog.Count;
    }

    // Walk out from the error to the nearest enclosing schema (ternary / if-switch) and
    // read the mutant id from its `Sel(id)` condition. When no ancestor carries one, the
    // error spans the mutated construct itself (argument conversion, CS0161 at the method
    // declaration, ...) — then every schema INSIDE the error node is a candidate and all
    // are dropped: a method-sized blast radius still beats reverting the whole file.
    private static bool TryAttribute(Location loc, out HashSet<int> ids)
    {
        ids = [];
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
                ids.Add(found);
                return true;
            }
        }

        // The schema can also live BESIDE the error node (e.g. "Argument 2: cannot
        // convert" points at the invocation name while the mutated ternary is inside
        // the argument) — widen to the enclosing statement (or member for e.g. CS0161).
        var scope = node.AncestorsAndSelf().FirstOrDefault(
            a => a is StatementSyntax or MemberDeclarationSyntax) ?? node;
        foreach (var d in scope.DescendantNodes())
        {
            var cond = d switch
            {
                ConditionalExpressionSyntax c => c.Condition,
                IfStatementSyntax f => f.Condition,
                _ => null
            };
            if (cond is not null && SelId(cond) is int found)
            {
                ids.Add(found);
            }
        }
        return ids.Count > 0;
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
                return v.WhenFalse.WithTriviaFrom(node); // drop this mutant, keep the rest of the chain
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
