using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Mutato;

// The rewrite phase distilled to a host-independent core: given a compilation and the
// user documents to mutate, produce the mutated trees + the mutant catalog. Program.cs
// adapts the csc-wrapper environment (rsp parsing, env vars, file I/O) onto this; the
// in-process rewriter test suite (tests/Rewriter.Tests) drives the SAME code over
// in-memory snippet compilations — one implementation, two hosts.

/// <summary>Knobs the wrapper reads from its environment, decoupled from it.</summary>
sealed record RewriteOptions(
    Func<string, bool> TypeMatches,
    IReadOnlySet<GatedOperator> Gated,
    bool NumericLiterals = false,
    bool DataDetail = false,
    bool Guards = true,
    string? FaultFile = null,
    IReadOnlyList<string>? IgnoreMethods = null,
    bool AwaitGuard = true,
    bool TypeInitBrackets = true);

static class RewriteCore
{
    /// <summary>
    /// First pass: rewrite each user file into an in-memory mutated tree.
    /// Untouched files (no mutant and no type initializer to bracket) are absent from the returned map. <paramref name="ledger"/>, when
    /// given, is told what each file offered — and what a faulted file took back with it.
    /// </summary>
    public static (Dictionary<string, SyntaxTree> MutatedTrees, List<CatalogMutant> Catalog) Rewrite(
        CSharpCompilation comp,
        IEnumerable<string> userSources,
        IReadOnlyDictionary<string, SyntaxTree> pathToTree,
        CSharpParseOptions parseOptions,
        RewriteOptions options,
        Action<string> log,
        RecoveryLedger? ledger = null)
    {
        var catalog = new List<CatalogMutant>();
        var nextId = 1;
        var ignoredMethods = new IgnoredMethods(options.IgnoreMethods ?? []);
        var mutatedTrees = new Dictionary<string, SyntaxTree>(StringComparer.OrdinalIgnoreCase);
        // Whole-compilation, computed once: a helper's callers can live in any file. A routing
        // refinement only, so a failure here costs the refinement (everything stays warm, recheck
        // still backstops), never the rewrite.
        var staticInit = StaticInitReach.None;
        try
        {
            staticInit = StaticInitReach.Compute(comp);
        }
        catch (Exception ex)
        {
            log($"[csc-mutato] static-init routing skipped: {ex.GetType().Name} {ex.Message}");
        }
        if (staticInit.Count > 0)
        {
            log($"[csc-mutato] {staticInit.Count} function(s) reached only from static initializers -> cold");
        }
        foreach (var abs in userSources)
        {
            if (!pathToTree.TryGetValue(abs, out var tree))
            {
                continue;
            }

            // Per-file rewrite boundary (mirrors Generators.Run's per-analyzer isolation,
            // Generators.cs:39-45,74-78). This loop is the one place hand-written visitors walk
            // ARBITRARY user syntax, so an unforeseen Roslyn shape that throws here must be
            // contained to THIS file — WARN + leave it unmutated — not unwind to the top-level
            // catch, which drops the WHOLE project to original-source passthrough without writing
            // the catalog (-> the orchestrator turns the empty catalog into exit 1, no report).
            var catalogMark = catalog.Count;
            try
            {
                if (options.FaultFile is not null && string.Equals(
                        Path.GetFileName(abs),
                        options.FaultFile,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("injected rewrite fault (FaultFile)");
                }

                var model = comp.GetSemanticModel(tree);
                var rewriter = new SchemataRewriter(model, abs, () => nextId++, catalog, options, staticInit,
                    ignoredMethods);
                var newRoot = rewriter.Visit(tree.GetRoot())!;
                var mutated = newRoot.ToFullString() != tree.ToString();
                // Second pass: weave loop/recursion guards into the mutated methods (parity
                // with the retired IL weave's hazard hardening). Keys off the IsActive() markers so
                // only scopes that actually contain a mutation are guarded — same blast radius
                // as "woven methods", so the loop budget never fires on an un-mutated hot loop.
                if (mutated && options.Guards)
                {
                    newRoot = new GuardRewriter().Visit(newRoot)!;
                }

                // Last: bracket type initialization, in a file without mutants too, since a static default instance
                // runs initializers that may live anywhere.
                if (options.TypeInitBrackets)
                {
                    var bracketed = TypeInitBrackets.Apply(newRoot);
                    mutated |= !ReferenceEquals(bracketed, newRoot);
                    newRoot = bracketed;
                }

                if (!mutated)
                {
                    continue; // untouched
                }
                mutatedTrees[abs] = CSharpSyntaxTree.Create(
                    (CSharpSyntaxNode)newRoot,
                    parseOptions,
                    abs,
                    Encoding.UTF8);
                ledger?.Collect(abs, catalog.Count - catalogMark);
            }
            catch (Exception ex)
            {
                // Roll back any mutants this file contributed before the throw — otherwise they
                // orphan the catalog as phantom NoCoverage "survivors" (their IsActive() schema never
                // reaches a compiled tree). Leave the file unmutated and carry on; sibling files
                // still populate the catalog and the run reports normally.
                if (catalog.Count > catalogMark)
                {
                    // The count is what the rewriter had offered when it threw, not what the
                    // whole file holds — a floor, but a loss the record must still carry.
                    var lost = catalog.Count - catalogMark;
                    catalog.RemoveRange(catalogMark, lost);
                    ledger?.Collect(abs, lost);
                    ledger?.AddLoss(abs, "rewriter", lost, reverted: true, $"{ex.GetType().Name}: {ex.Message}");
                }

                mutatedTrees.Remove(abs);
                log($"[csc-mutato] rewrite skipped {Path.GetFileName(abs)}: {ex.GetType().Name} {ex.Message}");
            }
        }

        return (mutatedTrees, catalog);
    }
}
