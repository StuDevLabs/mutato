using System.Collections.Concurrent;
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
    bool TypeInitBrackets = true,
    IReadOnlySet<string>? ExcludeOperators = null,
    bool WarnUnusedComments = true);

static class RewriteCore
{
    private sealed class FileRewriteResult
    {
        public SyntaxNode? NewRoot;
        public List<CatalogMutant>? Catalog;
        public List<ExcludedSite> Excluded = [];
        public List<string> Warnings = [];
        public Exception? Error;
    }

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
        var mutatedTrees = new Dictionary<string, SyntaxTree>(StringComparer.OrdinalIgnoreCase);
        var files = new List<(string Path, SyntaxTree Tree)>();
        foreach (var abs in userSources)
        {
            if (pathToTree.TryGetValue(abs, out var tree))
            {
                files.Add((abs, tree));
            }
        }

        if (files.Count == 0)
        {
            return (mutatedTrees, catalog);
        }

        var ignoredMethods = new IgnoredMethods(options.IgnoreMethods ?? []);
        var modelCache = new ConcurrentDictionary<SyntaxTree, SemanticModel>();
        var scopeTrees = files.Select(f => f.Tree).ToHashSet();

        // Whole-compilation, computed once: a helper's callers can live in any file. A routing
        // refinement only, so a failure here costs the refinement (everything stays warm, recheck
        // still backstops), never the rewrite.
        var staticInit = StaticInitReach.None;
        try
        {
            staticInit = StaticInitReach.Compute(comp, scopeTrees, modelCache);
        }
        catch (Exception ex)
        {
            log($"[csc-mutato] static-init routing skipped: {ex.GetType().Name} {ex.Message}");
        }
        if (staticInit.Count > 0)
        {
            log($"[csc-mutato] {staticInit.Count} function(s) reached only from static initializers -> cold");
        }

        // Per-file rewrite boundary: each file rewrites independently with local IDs starting at 1,
        // then IDs are shifted sequentially in userSources order so the catalog and trees remain
        // byte-identical regardless of thread scheduling. An unforeseen Roslyn shape that throws
        // is contained to its file — WARN + leave it unmutated — rather than dropping the project.
        var results = new FileRewriteResult?[files.Count];

        void RewriteFile(int i)
        {
            AttemptFile(i);
            if (DeepStack.Available && results[i]!.Error is InsufficientExecutionStackException)
            {
                DeepStack.Run(() => AttemptFile(i));
            }
        }

        void AttemptFile(int i)
        {
            var (abs, tree) = files[i];
            var localCatalog = new List<CatalogMutant>();
            var localNextId = 1;
            try
            {
                if (options.FaultFile is not null && string.Equals(
                        Path.GetFileName(abs),
                        options.FaultFile,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("injected rewrite fault (FaultFile)");
                }

                var model = modelCache.GetOrAdd(tree, static (t, c) => c.GetSemanticModel(t), comp);
                var origRoot = tree.GetRoot();
                var comments = DisableComments.Read(tree, abs);
                var rewriter = new SchemataRewriter(model, abs, () => localNextId++, localCatalog, options, staticInit,
                    ignoredMethods, comments);
                var newRoot = rewriter.Visit(origRoot)!;
                var woven = localCatalog.Any(m => m.Disabled is null);
                var mutated = woven || !ReferenceEquals(newRoot, origRoot);
                // Second pass: weave loop/recursion guards into the mutated methods. Keys off the
                // IsActive() markers so only scopes that actually contain a mutation are guarded.
                if (woven && options.Guards)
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

                // A file with nothing rewritten still reports what it left out on purpose.
                results[i] = new FileRewriteResult
                {
                    NewRoot = mutated ? newRoot : null,
                    Catalog = localCatalog,
                    Excluded = rewriter.Excluded,
                    Warnings = [.. comments.Warnings(options.WarnUnusedComments)],
                };
            }
            catch (Exception ex)
            {
                results[i] = new FileRewriteResult { Catalog = localCatalog, Error = ex };
            }
        }

        if (files.Count == 1)
        {
            RewriteFile(0);
        }
        else
        {
            Parallel.For(0, files.Count, RewriteFile);
        }

        var nextId = 1;
        var offsets = new int[files.Count];
        for (var i = 0; i < files.Count; i++)
        {
            var r = results[i];
            if (r is null)
            {
                continue;
            }

            var abs = files[i].Path;
            if (r.Error is { } ex)
            {
                // Roll back any mutants this file contributed before the throw so they never
                // orphan the catalog as phantom NoCoverage survivors.
                var lost = r.Catalog?.Count(m => m.Disabled is null) ?? 0;
                if (lost > 0)
                {
                    ledger?.Collect(abs, lost);
                    ledger?.AddLoss(abs, "rewriter", lost, reverted: true, $"{ex.GetType().Name}: {ex.Message}");
                }

                log($"[csc-mutato] rewrite skipped {Path.GetFileName(abs)}: {ex.GetType().Name} {ex.Message}");
                continue;
            }

            ledger?.Exclude(r.Excluded);
            ledger?.Warn(r.Warnings);
            foreach (var warning in r.Warnings)
            {
                log($"[csc-mutato] {warning}");
            }
            var localCatalog = r.Catalog!;
            var offset = nextId - 1;
            offsets[i] = offset;
            nextId += localCatalog.Count;
            foreach (var m in localCatalog)
            {
                catalog.Add(offset == 0 ? m : m with { Id = m.Id + offset });
            }

            ledger?.Collect(abs, localCatalog.Count(m => m.Disabled is null));
        }

        var finalTrees = new SyntaxTree?[files.Count];

        void FinalizeFile(int i)
        {
            var r = results[i];
            if (r is null || r.Error is not null || r.NewRoot is not { } root)
            {
                return;
            }

            var finalRoot = root;
            if (offsets[i] > 0 && r.Catalog!.Count > 0)
            {
                DeepStack.RunIfNeeded(() => finalRoot = SchemataRewriter.OffsetMutantIds(root, offsets[i]));
            }

            finalTrees[i] = CSharpSyntaxTree.Create(
                (CSharpSyntaxNode)finalRoot,
                parseOptions,
                files[i].Path,
                Encoding.UTF8);
        }

        if (files.Count == 1)
        {
            FinalizeFile(0);
        }
        else
        {
            Parallel.For(0, files.Count, FinalizeFile);
        }

        for (var i = 0; i < files.Count; i++)
        {
            if (finalTrees[i] is { } tree)
            {
                mutatedTrees[files[i].Path] = tree;
            }
        }

        return (mutatedTrees, catalog);
    }
}
