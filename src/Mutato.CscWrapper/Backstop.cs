using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Mutato;

/// <summary>
/// The compile-error backstop — the source-level analog of the engine's ILVerify
/// backstop. Builds the mutated compilation in-process, and for every compile error
/// located in a rewritten file it drops the responsible mutant (or, if the error can't
/// be attributed, reverts that whole file), iterating until the mutated program
/// compiles. This makes the source-rewrite approach robust to ANY operator that emits
/// occasionally-uncompilable code (LINQ return-type changes, target-typing, ...) without
/// hand-proving each one — the real csc invocation that follows then succeeds, unless its
/// compilation differs from this one (<see cref="CscRecovery"/> handles that case).
/// Every arm it drops and every file it reverts is entered in the <see cref="RecoveryLedger"/>,
/// so the losses reach the CLI rather than only MUTATO_LOG.
/// <para>The source generators run again on every pass, over the mutated sources, because the
/// real csc runs them there too: a generator that copies a method body (a sync-twin
/// generator) compiles whatever the rewrite left in that body a second
/// time, in a generated tree. A mutant that breaks only the copy is pinned on its IsActive id there as
/// anywhere. An error the copy can't pin is traced to the source files that declare its type:
/// their await guard goes first (in a sync twin <c>await Guard(x)</c> loses its await and is a type
/// error), then, if the copy still fails with no guard left in any of them, the files are reverted.</para>
/// </summary>
static class Backstop
{
    public static int Prune(CSharpCompilation baseComp, Dictionary<string, SyntaxTree> mutated,
        IReadOnlyList<MetadataReference> refs, CSharpCompilationOptions options,
        SyntaxTree? runtimeTree, List<CatalogMutant> catalog, Action<string> log, RecoveryLedger? ledger = null,
        GeneratorRun? generators = null)
    {
        int startCount = catalog.Count;
        const int MaxPasses = 12;
        var clean = mutated.Count == 0;

        // The analysis compilation carries the generators' output for the UNMUTATED sources.
        // Each pass drops it and reruns the driver over the mutated ones (Compose).
        var generatedBefore = new HashSet<SyntaxTree>(generators?.Trees ?? []);
        var generatedPaths = generatedBefore.Select(t => t.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sourceTrees = baseComp.SyntaxTrees.Where(t => !generatedBefore.Contains(t)).ToList();
        var driver = generators?.Driver;
        var original = new Dictionary<string, OriginalPositions>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in sourceTrees)
        {
            original.TryAdd(t.FilePath, new OriginalPositions(t));
        }

        var generatorClock = new System.Diagnostics.Stopwatch();
        var generatorPasses = 0;

        (CSharpCompilation Comp, HashSet<SyntaxTree> Generated) Compose(IEnumerable<SyntaxTree> trees)
        {
            // Same assembly name as the real compile — InternalsVisibleTo is name-matched.
            var comp = CSharpCompilation.Create(baseComp.AssemblyName, trees, refs, options);
            if (driver is not null)
            {
                try
                {
                    var input = comp.SyntaxTrees.ToHashSet();
                    generatorClock.Start();
                    driver = driver.RunGeneratorsAndUpdateCompilation(comp, out var updated, out _);
                    generatorClock.Stop();
                    generatorPasses++;
                    return ((CSharpCompilation)updated, updated.SyntaxTrees.Where(t => !input.Contains(t)).ToHashSet());
                }
                catch (Exception e)
                {
                    generatorClock.Stop();
                    log(
                        $"[csc-mutato] backstop: generator rerun failed, judging against the unmutated output: {e.Message}");
                    driver = null;
                }
            }

            return (comp.AddSyntaxTrees(generatedBefore), generatedBefore);
        }

        // Warnings are meaningless for the throwaway mutant build, but a project that
        // elevates them (warnaserror / nullable) would fail here on schemata-shaped code:
        // the IsActive() dispatch breaks nullable FLOW analysis, so perfectly-runnable mutants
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
        // them on an IsActive() id, and reverts the whole file — silently dropping every valid
        // mutant in it. Signature-match by (file, id, message) so it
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
                    && d.Location.SourceTree is { } st
                    && (mutated.ContainsKey(st.FilePath) || generatedPaths.Contains(st.FilePath)))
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

        void LogGenerators()
        {
            if (generatorPasses > 0)
            {
                log(
                    $"[csc-mutato] backstop: generators reran in {generatorClock.ElapsedMilliseconds}ms over {generatorPasses} pass(es)");
            }
        }

        var reparsedCache = new System.Collections.Concurrent.ConcurrentDictionary<SyntaxTree, SyntaxTree>();

        for (int iter = 0; iter < MaxPasses && mutated.Count > 0; iter++)
        {
            // Compilation = the base trees with our rewritten versions swapped in, plus
            // the injected runtime tree (inject mode) so MutantContext.IsActive resolves.
            // CRUCIAL: re-PARSE the mutated tree from its serialized text — that is exactly
            // what the real csc will lex, so this catches text-level breakage (e.g. an
            // injected statement fusing with a following #if directive) that validating the
            // in-memory tree would miss.
            var parsedTrees = new SyntaxTree[sourceTrees.Count + (runtimeTree is null ? 0 : 1)];
            Parallel.For(0, sourceTrees.Count, i =>
            {
                var t = sourceTrees[i];
                parsedTrees[i] = mutated.TryGetValue(t.FilePath, out var mt)
                    ? reparsedCache.GetOrAdd(mt, static (m, path) =>
                        CSharpSyntaxTree.ParseText(m.ToString(), (CSharpParseOptions?)m.Options, path), t.FilePath)
                    : t;
            });
            if (runtimeTree is not null)
            {
                parsedTrees[sourceTrees.Count] = runtimeTree;
            }
            var (comp, generated) = Compose(parsedTrees);

            // Only errors located inside a file WE rewrote, or in generator output (which may
            // copy one), are ours to fix. Binding the WHOLE
            // program and filtering beats binding just the rewritten trees, because the compilation-wide bind
            // parallelises across trees and the per-tree walk doesn't. Don't "optimise" this.
            var rawErrors = comp.GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error
                    && d.Location.SourceTree is { } st && (mutated.ContainsKey(st.FilePath) || generated.Contains(st)))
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

            // Positions are read against this pass's trees, before Apply rewrites any of them.
            var passTrees = new Dictionary<string, SyntaxTree>(mutated, mutated.Comparer);

            (string, string) Describe(Diagnostic d) =>
                d.Location.SourceTree is { } st && passTrees.TryGetValue(st.FilePath, out var rewritten)
                    && original.TryGetValue(st.FilePath, out var positions)
                    ? positions.Describe(d, rewritten)
                    : OriginalPositions.Format(d, d.Location.GetLineSpan().StartLinePosition);

            var (badIds, revertFiles, unguardFiles) = Classify(errors, comp, generated, mutated, log);
            if (badIds.Count == 0 && revertFiles.Count == 0 && unguardFiles.Count == 0)
            {
                // errors we can neither attribute nor revert — give up pruning
                ledger?.BackstopVerdict = "backstop made no progress";
                LogGenerators();
                return startCount - catalog.Count;
            }

            Apply(badIds, revertFiles, unguardFiles, mutated, catalog, ledger, log, Describe);
        }

        // Out of passes while still pruning: the last pass's drops were never re-checked.
        // Every revert empties `mutated` of a file, so an empty map is clean by construction.
        if (!clean && mutated.Count > 0)
        {
            ledger?.BackstopVerdict = $"backstop did not converge in {MaxPasses} passes";
        }

        LogGenerators();
        return startCount - catalog.Count;
    }

    // Sorts one pass's errors into the mutants to drop, the files to revert and the files to take the await guard
    // out of.
    private static (Dictionary<int, Diagnostic> BadIds, Dictionary<string, Diagnostic> RevertFiles, Dictionary<string, Diagnostic> UnguardFiles) Classify(List<Diagnostic> errors, CSharpCompilation comp,
        HashSet<SyntaxTree> generated, Dictionary<string, SyntaxTree> mutated, Action<string> log)
    {
        // Each dropped id remembers the first error that named it, and each reverted file
        // the first error nothing could be pinned on: those are the diagnostics the log
        // and the recovery record carry. NOT the file's first error — that is often an
        // attributable one beside the real culprit (on Dekaf a CS0220 inside an IsActive arm
        // stood in for the CS0165 that actually reverted the file, and sent the
        // diagnosis the wrong way twice).
        var badIds = new Dictionary<int, Diagnostic>();
        var revertFiles = new Dictionary<string, Diagnostic>(StringComparer.OrdinalIgnoreCase);
        var unguardFiles = new Dictionary<string, Diagnostic>(StringComparer.OrdinalIgnoreCase);
        // An error in generator output: the culprit is a source file the generator read. Take
        // the await guard out first, since that keeps every mutant; revert only once none of
        // the files it could be has one left. A type the generator emits on its own maps to no file, and then
        // every guarded file goes unguarded: --no-await-guard for this project, which is what
        // the user would otherwise have had to pass.
        void BlameGeneratorInput(Diagnostic e)
        {
            var culprits = DeclaringFiles(comp, e.Location, mutated);
            if (culprits.Count == 0)
            {
                culprits = mutated.Keys.Where(f => HasAwaitGuard(mutated[f])).ToList();
                if (culprits.Count == 0)
                {
                    log(
                        $"[csc-mutato] backstop: unattributable error in generator output {Path.GetFileName(e.Location.SourceTree!.FilePath)}: {e.Id} {e.GetMessage()}");
                }
            }

            // A partial type names every file it is declared in, and only one of them need hold the copied method:
            // while any still has a guard, taking that out may be the whole fix, so the others wait for the next pass.
            var guarded = culprits.Where(f => HasAwaitGuard(mutated[f])).ToList();
            var (blamed, verdict) = guarded.Count > 0 ? (guarded, unguardFiles) : (culprits, revertFiles);
            foreach (var f in blamed)
            {
                verdict.TryAdd(f, e);
            }
        }

        foreach (var e in errors)
        {
            var inGenerated = generated.Contains(e.Location.SourceTree!);
            if (inGenerated && InGuardCall(e.Location))
            {
                // Checked before the IsActive ids: the copied guard sits inside whatever mutant
                // arms enclose the await, and it is not their fault.
                BlameGeneratorInput(e);
            }
            else if (TryAttribute(e.Location, out var ids))
            {
                foreach (var id in ids)
                {
                    badIds.TryAdd(id, e);
                }
            }
            else if (inGenerated)
            {
                BlameGeneratorInput(e);
            }
            else
            {
                revertFiles.TryAdd(e.Location.SourceTree!.FilePath, e); // unattributable -> revert file
            }
        }

        return (badIds, revertFiles, unguardFiles);
    }

    // Applies one pass's verdicts: unguards, then reverts, then prunes the dropped mutants, entering each loss in
    // the ledger.
    private static void Apply(Dictionary<int, Diagnostic> badIds, Dictionary<string, Diagnostic> revertFiles,
        Dictionary<string, Diagnostic> unguardFiles, Dictionary<string, SyntaxTree> mutated, List<CatalogMutant> catalog,
        RecoveryLedger? ledger, Action<string> log, Func<Diagnostic, (string Full, string Where)> describe)
    {
        foreach (var (f, why) in unguardFiles)
        {
            if (revertFiles.ContainsKey(f))
            {
                continue;
            }

            mutated[f] = mutated[f].WithRootAndOptions(
                new GuardStripper().Visit(mutated[f].GetRoot()),
                mutated[f].Options);
            log(
                $"[csc-mutato] backstop: await guard off in {Path.GetFileName(f)} (generator output {Path.GetFileName(why.Location.SourceTree!.FilePath)}: {why.Id} {why.GetMessage()})");
        }

        // Revert whole files whose errors we couldn't pin on a specific mutant.
        foreach (var (f, first) in revertFiles)
        {
            mutated.Remove(f);
            // A mutant a disable comment took out has no arm to revert: it stays, for the report to list.
            var lost = catalog.RemoveAll(m =>
                m.Disabled is null && string.Equals(m.File, f, StringComparison.OrdinalIgnoreCase));
            var (full, where) = describe(first);
            ledger?.AddLoss(f, "backstop", lost, reverted: true, full);
            log(
                $"[csc-mutato] backstop: reverted {Path.GetFileName(f)} (unattributable: {first.Id} {first.GetMessage()} @ {where})");
        }

        if (badIds.Count > 0)
        {
            Drop(
                badIds.ToDictionary(kv => kv.Key, kv => describe(kv.Value).Full),
                "backstop",
                mutated,
                catalog,
                ledger);
        }
    }

    /// <summary>Drops each mutant in <paramref name="badIds"/> (id to the diagnostic that blames it) from the
    /// catalog and collapses its schema in <paramref name="mutated"/> back to the original branch, entering one
    /// <paramref name="reason"/> loss per mutant. Returns how many catalog entries went.</summary>
    internal static int Drop(Dictionary<int, string> badIds, string reason, Dictionary<string, SyntaxTree> mutated,
        List<CatalogMutant> catalog, RecoveryLedger? ledger)
    {
        var badFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in catalog)
        {
            if (badIds.TryGetValue(m.Id, out var why))
            {
                badFiles.Add(m.File);
                ledger?.AddLoss(m.File, reason, 1, reverted: false, why);
            }
        }

        var dropped = catalog.RemoveAll(m => badIds.ContainsKey(m.Id));
        var bad = badIds.Keys.ToHashSet();
        foreach (var abs in mutated.Keys.ToList())
        {
            if (badFiles.Count > 0 && !badFiles.Contains(abs))
            {
                continue;
            }

            var root = mutated[abs].GetRoot();
            var pruned = new Pruner(bad).Visit(root);
            if (!ReferenceEquals(pruned, root))
            {
                mutated[abs] = mutated[abs].WithRootAndOptions(pruned, mutated[abs].Options);
            }
        }

        return dropped;
    }

    // Walk out from the error to the nearest enclosing schema (ternary / if-switch) and
    // read the mutant id from its `IsActive(id)` condition. When no ancestor carries one, the
    // error spans the mutated construct itself (argument conversion, CS0161 at the method
    // declaration, ...) — then every schema INSIDE the error node is a candidate and all
    // are dropped: a method-sized blast radius still beats reverting the whole file.
    // With memberOnly, that widening stops at a statement or a method-sized member: an error
    // outside every member (a type's, a namespace's, the file's) pins nothing.
    internal static bool TryAttribute(Location loc, out HashSet<int> ids, bool memberOnly = false)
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
            if (cond is not null && MutantIdOf(cond) is int found)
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
        if (memberOnly && scope is not (StatementSyntax
                or (MemberDeclarationSyntax and not (BaseTypeDeclarationSyntax or BaseNamespaceDeclarationSyntax))))
        {
            return false;
        }
        foreach (var d in scope.DescendantNodes())
        {
            var cond = d switch
            {
                ConditionalExpressionSyntax c => c.Condition,
                IfStatementSyntax f => f.Condition,
                _ => null
            };
            if (cond is not null && MutantIdOf(cond) is int found)
            {
                ids.Add(found);
            }
        }
        return ids.Count > 0;
    }

    // The source files that declare the type enclosing an error in generator output: a
    // generator that copies a method body emits the copy into a partial of the method's own
    // type. Innermost type first; only files the rewrite touched count.
    private static List<string> DeclaringFiles(CSharpCompilation comp, Location loc,
        Dictionary<string, SyntaxTree> mutated)
    {
        var tree = loc.SourceTree!;
        var node = tree.GetRoot().FindNode(loc.SourceSpan, getInnermostNodeForTie: true);
        var model = comp.GetSemanticModel(tree);
        foreach (var td in node.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(td) is { } type)
            {
                var files = type.DeclaringSyntaxReferences
                    .Select(r => r.SyntaxTree.FilePath)
                    .Where(mutated.ContainsKey)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (files.Count > 0)
                {
                    return files;
                }
            }
        }

        return [];
    }

    private static bool InGuardCall(Location loc) =>
        loc.SourceTree!.GetRoot().FindNode(loc.SourceSpan, getInnermostNodeForTie: true)
            .AncestorsAndSelf().OfType<InvocationExpressionSyntax>().Any(GuardStripper.IsGuard);

    private static bool HasAwaitGuard(SyntaxTree tree) =>
        tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Any(GuardStripper.IsGuard);

    private static int? MutantIdOf(ExpressionSyntax condition)
    {
        foreach (var inv in condition.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            if (LoopWrapper.IsActiveCall(inv)
                && inv.ArgumentList.Arguments.Count == 1
                && inv.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax lit
                && lit.Token.Value is int v)
            {
                return v;
            }
        }

        return null;
    }

    // Takes the await guard (AwaitGuard.cs) back out of a file: `Guard(x)` and `GuardSync(x)`
    // become `x` again. The guard adds no mutant, so this costs none.
    private sealed class GuardStripper : CSharpSyntaxRewriter
    {
        public static bool IsGuard(InvocationExpressionSyntax inv) =>
            inv.ArgumentList.Arguments.Count == 1
            && inv.Expression.ToString() is "global::Mutato.MutantContext.Guard" or "global::Mutato.MutantContext.GuardSync";

        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            var v = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
            if (!IsGuard(v))
            {
                return v;
            }

            // The argument was the guarded expression verbatim, but it now stands where the
            // call did, so anything looser than a primary expression keeps a pair of parentheses.
            var arg = v.ArgumentList.Arguments[0].Expression;
            var bare = arg is ParenthesizedExpressionSyntax or IdentifierNameSyntax or GenericNameSyntax
                or InvocationExpressionSyntax or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax
                ? arg
                : SyntaxFactory.ParenthesizedExpression(arg);
            return bare.WithTriviaFrom(node);
        }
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
            if (MutantIdOf(v.Condition) is int id && _bad.Contains(id))
            {
                return v.WhenFalse.WithTriviaFrom(node); // drop this mutant, keep the rest of the chain
            }

            return v;
        }

        public override SyntaxNode? VisitIfStatement(IfStatementSyntax node)
        {
            var v = (IfStatementSyntax)base.VisitIfStatement(node)!;
            if (MutantIdOf(v.Condition) is int id && _bad.Contains(id))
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

/// <summary>The source generators' pass over the analysis compilation (Generators.Run): the
/// driver, kept so the backstop can rerun it incrementally, and the trees it added.</summary>
sealed record GeneratorRun(GeneratorDriver Driver, IReadOnlyList<SyntaxTree> Trees);

/// <summary>
/// Maps a backstop error in a rewritten file back to the user's source, so the recovery record
/// names a line the user can open, not one of the rewritten file's. The rewrite builds new nodes only where it changes something and carries every other
/// subtree over as it was, so a rewritten token or node that is incrementally identical to exactly
/// one pristine one is that source, at the same offset. Where the error sits in a new node (a
/// mutated copy, injected code), the nearest original code before it anchors the answer: the
/// error's own original node if it is one of several identical ones (an identifier the parser
/// shared), the first of them after the anchor; otherwise as far past the anchor as the error is
/// here, when no line break comes between, or else the anchor itself. An error with no original
/// code before it keeps its rewritten position.
/// </summary>
sealed class OriginalPositions(SyntaxTree pristine)
{
    // The anchor walk stops here: past it the answer would be too far from the error to help.
    private const int MaxTokensBack = 5000;

    // The pristine nodes by kind and length, built on the first error in the file.
    private Dictionary<(int Kind, int Length), List<SyntaxNode>>? _byShape;
    private Dictionary<(int Kind, int Length), List<SyntaxToken>>? _tokensByShape;

    /// <summary>The diagnostic as csc prints it, and a short <c>File.cs(line,col)</c>, both at the
    /// original position when there is one.</summary>
    public (string Full, string Where) Describe(Diagnostic d, SyntaxTree rewritten)
    {
        var at = Map(rewritten.GetRoot(), d.Location.SourceSpan.Start) is { } original
            ? pristine.GetLineSpan(new TextSpan(original, 0)).StartLinePosition
            : d.Location.GetLineSpan().StartLinePosition;
        return Format(d, at);
    }

    /// <summary><paramref name="d"/> as csc prints it, but at <paramref name="at"/>.</summary>
    public static (string Full, string Where) Format(Diagnostic d, LinePosition at)
    {
        var path = d.Location.GetLineSpan().Path;
        var where = $"({at.Line + 1},{at.Character + 1})";
        var severity = d.Severity == DiagnosticSeverity.Error ? "error" : d.Severity.ToString().ToLowerInvariant();
        return ($"{path}{where}: {severity} {d.Id}: {d.GetMessage()}", Path.GetFileName(path) + where);
    }

    /// <summary>The position in the pristine text that <paramref name="position"/> in the rewritten
    /// text stands for, or null when nothing before it survived the rewrite.</summary>
    public int? Map(SyntaxNode rewrittenRoot, int position)
    {
        var token = rewrittenRoot.FindToken(position);
        if (token.Parent is null)
        {
            return null;
        }

        // The error's own token, a node around it, carried over from the source. The parser
        // shares a token's green node only where its trivia is plain, so one with an indent of
        // its own (a statement's first keyword) is unique even where its statement was rebuilt.
        if (SameToken(token) is { Count: 1 } own)
        {
            return own[0].FullSpan.Start + (position - token.FullSpan.Start);
        }

        (SyntaxNode Node, List<SyntaxNode> Same)? shared = null;
        foreach (var n in token.Parent.AncestorsAndSelf())
        {
            var same = Same(n);
            if (same.Count == 1)
            {
                return same[0].FullSpan.Start + (position - n.FullSpan.Start);
            }

            if (same.Count == 0)
            {
                break; // a new node: every node around it is new as well
            }

            shared ??= (n, same);
        }

        // The nearest original code before the error: its end, in the pristine text and here.
        int? anchor = null;
        var anchorHere = 0;
        var prev = token.GetPreviousToken();
        for (var i = 0; anchor is null && i < MaxTokensBack && prev.Parent is not null; i++, prev = prev.GetPreviousToken())
        {
            if (SameToken(prev) is { Count: 1 } kept)
            {
                anchor = kept[0].FullSpan.End;
                anchorHere = prev.FullSpan.End;
                break;
            }

            foreach (var n in prev.Parent.AncestorsAndSelf())
            {
                if (n.FullSpan.End > token.FullSpan.Start)
                {
                    break; // it encloses the error, so it was tried above
                }

                var same = Same(n);
                if (same.Count == 1)
                {
                    anchor = same[0].FullSpan.End;
                    anchorHere = n.FullSpan.End;
                    break;
                }

                if (same.Count == 0)
                {
                    break;
                }
            }
        }

        if (shared is { } s)
        {
            var pick = s.Same.Where(c => c.FullSpan.Start >= (anchor ?? 0)).MinBy(c => c.FullSpan.Start) ?? s.Same[0];
            return pick.FullSpan.Start + (position - s.Node.FullSpan.Start);
        }

        if (anchor is not { } end)
        {
            return null;
        }

        // On the anchor's own line, the error is as far along as it is here, up to that line's end.
        var gap = rewrittenRoot.SyntaxTree.GetText().ToString(TextSpan.FromBounds(anchorHere, position));
        if (gap.Contains('\n') || gap.Contains('\r'))
        {
            return end;
        }

        var line = pristine.GetText().Lines.GetLineFromPosition(end);
        return Math.Min(end + gap.Length, line.End);
    }

    private List<SyntaxToken> SameToken(SyntaxToken rewritten)
    {
        _tokensByShape ??= pristine.GetRoot().DescendantTokens()
            .GroupBy(t => (t.RawKind, t.FullSpan.Length))
            .ToDictionary(g => g.Key, g => g.ToList());
        return _tokensByShape.TryGetValue((rewritten.RawKind, rewritten.FullSpan.Length), out var shaped)
            ? shaped.Where(rewritten.IsIncrementallyIdenticalTo).ToList()
            : [];
    }

    private List<SyntaxNode> Same(SyntaxNode rewritten)
    {
        _byShape ??= pristine.GetRoot().DescendantNodesAndSelf()
            .GroupBy(n => (n.RawKind, n.FullSpan.Length))
            .ToDictionary(g => g.Key, g => g.ToList());
        return _byShape.TryGetValue((rewritten.RawKind, rewritten.FullSpan.Length), out var shaped)
            ? shaped.Where(rewritten.IsIncrementallyIdenticalTo).ToList()
            : [];
    }
}
