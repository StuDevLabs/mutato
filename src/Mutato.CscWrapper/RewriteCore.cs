using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

// The rewrite phase distilled to a host-independent core: given a compilation and the
// user documents to mutate, produce the mutated trees + the mutant catalog. Program.cs
// adapts the csc-wrapper environment (rsp parsing, env vars, file I/O) onto this; the
// in-process rewriter test suite (tests/Rewriter.Tests) drives the SAME code over
// in-memory snippet compilations — one implementation, two hosts.

/// <summary>Knobs the wrapper reads from its environment, decoupled from it.</summary>
sealed record RewriteOptions(
    Func<string, bool> TypeMatches,
    bool NumericLiterals = false,
    bool DataDetail = false,
    bool GuardRemoval = false,
    bool AssignmentRemoval = false,
    bool CallRemoval = false,
    bool ForceConditionals = false,
    bool Guards = true,
    bool WrapTimeProviders = false,
    string? FaultFile = null,
    bool PatternConstants = false,
    bool LinqUnwrap = false,
    bool MathMethods = false,
    bool DateTimeUnits = false,
    bool NumericUnary = false,
    IReadOnlyList<string>? IgnoreMethods = null,
    bool ForIncrements = false,
    bool AwaitGuard = true,
    bool InitializerValue = false);

static class RewriteCore
{
    /// <summary>Build the declaring-type predicate for a comma-separated `--filter` list
    /// (empty/null = mutate everything). Both sides are compared with type-parameter
    /// lists stripped, so a bare filter ("Ns.Chunk") matches a generic type
    /// ("Ns.Chunk&lt;TEnumerator, TSource&gt;") — otherwise whole libraries of generic
    /// structs (LINQ operators, etc.) are unfilterable.</summary>
    public static Func<string, bool> TypeFilter(string? csv)
    {
        var filters = (csv ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(StripGenerics).ToArray();
        return filters.Length == 0
            ? _ => true
            : t =>
            {
                var b = StripGenerics(t);
                return filters.Any(f => b == f || b.StartsWith(f + ".", StringComparison.Ordinal));
            };
    }

    // Remove every angle-bracket type-parameter/argument group from a type display string:
    // "Ns.Chunk<TEnumerator, TSource>" -> "Ns.Chunk", "Outer<T>.Inner<U>" -> "Outer.Inner".
    // Depth-counted to survive nested generics.
    public static string StripGenerics(string s)
    {
        if (s.IndexOf('<') < 0)
        {
            return s;
        }
        var sb = new StringBuilder(s.Length);
        int depth = 0;
        foreach (var c in s)
        {
            if (c == '<')
            {
                depth++;
            }
            else if (c == '>')
            {
                if (depth > 0)
                {
                    depth--;
                }
            }
            else if (depth == 0)
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// First pass: rewrite each user file into an in-memory mutated tree (or, in
    /// wrap mode, install the TimeProvider adapter instead of weaving schemata).
    /// Untouched files are absent from the returned map. <paramref name="ledger"/>, when
    /// given, is told what each file offered — and what a faulted file took back with it.
    /// </summary>
    public static (Dictionary<string, SyntaxTree> MutatedTrees, List<Mutant> Catalog) Rewrite(
        CSharpCompilation comp,
        IEnumerable<string> userSources,
        IReadOnlyDictionary<string, SyntaxTree> pathToTree,
        CSharpParseOptions parseOptions,
        RewriteOptions options,
        Action<string> log,
        RecoveryLedger? ledger = null)
    {
        var catalog = new List<Mutant>();
        var nextId = 1;
        var ignoredMethods = new IgnoredMethods(options.IgnoreMethods ?? []);
        var mutatedTrees = new Dictionary<string, SyntaxTree>(StringComparer.OrdinalIgnoreCase);
        // Whole-compilation, computed once: a helper's callers can live in any file. A routing
        // refinement only, so a failure here costs the refinement (everything stays warm, recheck
        // still backstops), never the rewrite.
        var staticInit = StaticInitReach.None;
        if (!options.WrapTimeProviders)
        {
            try
            {
                staticInit = StaticInitReach.Compute(comp);
            }
            catch (Exception ex)
            {
                log($"[csc-mutato] static-init routing skipped: {ex.GetType().Name} {ex.Message}");
            }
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
            // the catalog (-> the orchestrator turns the empty catalog into exit 1, no report). #101.
            var catalogMark = catalog.Count;
            try
            {
                if (options.FaultFile is not null && string.Equals(
                        Path.GetFileName(abs),
                        options.FaultFile,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("injected rewrite fault (MUTATO_FAULT_FILE)");
                }

                var model = comp.GetSemanticModel(tree);
                SyntaxNode newRoot;
                if (options.WrapTimeProviders)
                {
                    // Dedicated TimeProvider auto-wrap pass (no mutation): install the cooperative
                    // budget guard into the assembly without editing its source.
                    var w = new TimeProviderWrapper(model);
                    newRoot = w.Visit(tree.GetRoot())!;
                    if (w.Count == 0)
                    {
                        continue; // nothing flowed into a TimeProvider slot in this file
                    }

                    log($"[csc-mutato] wrapped {w.Count} TimeProvider site(s) in {Path.GetFileName(abs)}");
                }
                else
                {
                    var rewriter = new SchemataRewriter(
                        model,
                        abs,
                        () => nextId++,
                        catalog,
                        options.TypeMatches,
                        options.NumericLiterals,
                        options.DataDetail,
                        options.GuardRemoval,
                        options.AssignmentRemoval,
                        options.CallRemoval,
                        options.ForceConditionals,
                        staticInit,
                        options.PatternConstants,
                        options.LinqUnwrap,
                        options.MathMethods,
                        options.DateTimeUnits,
                        options.NumericUnary,
                        ignoredMethods,
                        options.ForIncrements,
                        options.AwaitGuard,
                        options.InitializerValue);
                    newRoot = rewriter.Visit(tree.GetRoot())!;
                    if (newRoot.ToFullString() == tree.ToString())
                    {
                        continue; // untouched
                    }
                    // Second pass: weave loop/recursion guards into the mutated methods (parity
                    // with the retired IL weave's hazard hardening). Keys off the Sel() markers so
                    // only scopes that actually contain a mutation are guarded — same blast radius
                    // as "woven methods", so the loop budget never fires on an un-mutated hot loop.
                    if (options.Guards)
                    {
                        newRoot = new GuardRewriter().Visit(newRoot)!;
                    }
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
                // orphan the catalog as phantom NoCoverage "survivors" (their Sel() schema never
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
