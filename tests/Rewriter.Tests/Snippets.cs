using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// One snippet run through the real rewrite core: the pristine in-memory compilation,
/// the mutated compilation (schemata + injected MutantContext), the mutant catalog,
/// the per-file rewrite log, and the recovery record csc-mutato would write beside the
/// catalog. Assertions key on the catalog's DeclaringType / MethodName / Category /
/// Replacement — never on line numbers or console text.
/// </summary>
internal sealed record Rewritten(
    IReadOnlyList<CatalogMutant> Catalog,
    CSharpCompilation Pristine,
    CSharpCompilation Mutated,
    IReadOnlyList<string> Log,
    RecoveryRecord Recovery)
{
    /// <summary>Catalog rows in a given method, by simple method name.</summary>
    public IEnumerable<CatalogMutant> In(string methodName) => Catalog.Where(m => m.MethodName == methodName);

    /// <summary>Human-readable catalog dump for assertion failure messages.</summary>
    public string Dump() => string.Join("\n", Catalog.Select(m =>
        $"  #{m.Id} {m.DeclaringType}.{m.MethodName} {m.Category} `{m.Symbol}` -> `{m.Replacement}` ({m.File}:{m.StartLine})"));

    /// <summary>
    /// Emit + load an assembly. Each call gets its own ALC; the injected MutantContext
    /// copy inside aliases the test host's Mutato.Runtime state cells, so
    /// <see cref="Activation"/> drives it directly.
    /// </summary>
    public Assembly LoadMutated() => Snippets.Load(Mutated);

    public Assembly LoadPristine() => Snippets.Load(Pristine);
}

internal static class Snippets
{
    // The engine parses fixture sources with the project's LangVersion; snippets get
    // Preview so corpus files can pin new syntax shapes before targets adopt them.
    // The TFM symbols of a modern target, which the SDK defines: the injected runtime and the
    // await guard key their ValueTask and WaitAsync paths off them, and the recursion guard its stack probe.
    internal static readonly CSharpParseOptions ParseOpts = new(LanguageVersion.Preview,
        preprocessorSymbols: [
            "NET",
            "NET5_0_OR_GREATER",
            "NET6_0_OR_GREATER",
            "NETCOREAPP2_1_OR_GREATER"
        ]);

    internal static readonly IReadOnlyList<MetadataReference> Refs = BuildRefs();

    private static IReadOnlyList<MetadataReference> BuildRefs()
    {
        // The running runtime's assembly closure compiles AND executes fine for snippet
        // purposes — no reference-assembly hunt required.
        var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var refs = tpa.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();
        refs.Add(MetadataReference.CreateFromFile(typeof(Microsoft.Extensions.Logging.ILogger).Assembly.Location));
        return refs;
    }

    // The SDK's ImplicitUsings set: fixture-derived corpus sources rely on it exactly
    // like real project sources do. Compiled in as a separate generated-style document
    // that is never offered to the rewriter (mirrors obj/*.GlobalUsings.g.cs).
    private static readonly SyntaxTree GlobalUsings = CSharpSyntaxTree.ParseText("""
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Threading;
        global using System.Threading.Tasks;
        """, ParseOpts, "/snippets/obj/GlobalUsings.g.cs");

    private static readonly CSharpCompilationOptions CompileOpts = new(
        OutputKind.DynamicallyLinkedLibrary,
        nullableContextOptions: NullableContextOptions.Enable,
        // Unsafe shapes (`++*p`) are rewriter input like any other.
        allowUnsafe: true,
        // Determinism keeps repeated emits comparable; concurrent build off avoids
        // thread churn for compilations this small.
        deterministic: true, concurrentBuild: false);

    /// <summary>Run one source file through the rewrite core. See the multi-file overload.</summary>
    internal static Rewritten Rewrite(string source,
        Func<string, bool>? typeFilter = null, bool numericLiterals = false, bool dataDetail = false,
        bool backstop = false, string? faultFile = null, IEnumerable<GatedOperator>? gated = null,
        Func<SyntaxTree, SyntaxTree>? damage = null, IReadOnlyList<string>? ignoreMethods = null,
        bool awaitGuard = true, CSharpParseOptions? parseOptions = null,
        IReadOnlyCollection<string>? excludeOperators = null)
        => Rewrite(new Dictionary<string, string> { ["Snippet.cs"] = source },
            typeFilter, numericLiterals, dataDetail, backstop, faultFile, gated, damage, ignoreMethods, awaitGuard,
            parseOptions, excludeOperators: excludeOperators);

    internal static readonly IReadOnlyList<GatedOperator> CscGatedOperators =
        GatedOperators.All.Where(op => GatedOperators.HonouredBy(op, InstrumentationFrontEnd.Csc)).ToList();

    /// <summary>Run one source file through the rewrite core with every opt-in operator on:
    /// numeric literals and each row of <see cref="GatedOperators.All"/> that csc honours.
    /// Backstop stays off.</summary>
    internal static Rewritten RewriteWithEveryOperator(string source, bool numericLiterals = true) =>
        Rewrite(source, numericLiterals: numericLiterals, backstop: false,
            gated: CscGatedOperators);

    /// <summary>
    /// The in-process analog of a csc-mutato invocation: build the pristine compilation
    /// (must be error-free — a broken snippet is a broken test), run
    /// <see cref="RewriteCore.Rewrite"/> over every document, inject the visibility-demoted
    /// MutantContext runtime, and (optionally) run the compile-error backstop. Backstop
    /// defaults OFF, mirroring the E2E fixtures' MUTATO_NO_BACKSTOP stance: the rewriter
    /// must not OFFER an invalid mutant, and <see cref="AssertMutatedCompiles"/> is the
    /// loud net that proves it.
    /// <para><paramref name="damage"/> is fault injection for the backstop: it rewrites each
    /// mutated tree before the backstop sees it, so a test can plant exactly the error it
    /// needs (an attributable arm, an unattributable member) without depending on a rewriter
    /// bug that a later fix would take away.</para>
    /// <para><paramref name="generatorOptions"/> are the analyzer config options csc hands the
    /// generators; with <paramref name="blindBackstop"/> the wrapper's own generator pass (the
    /// rewrite's and the backstop's) runs without them, so its compilation differs from csc's.
    /// <paramref name="cscRecovery"/> then plays Program.cs's retries: the mutated
    /// program compiles with the sources at their mutants/ paths, and csc's errors go through
    /// <see cref="CscRecovery.DropRejected"/> until it compiles or the retries run out.</para>
    /// </summary>
    internal static Rewritten Rewrite(IReadOnlyDictionary<string, string> sources,
        Func<string, bool>? typeFilter = null, bool numericLiterals = false, bool dataDetail = false,
        bool backstop = false, string? faultFile = null, IEnumerable<GatedOperator>? gated = null,
        Func<SyntaxTree, SyntaxTree>? damage = null, IReadOnlyList<string>? ignoreMethods = null,
        bool awaitGuard = true, CSharpParseOptions? parseOptions = null,
        IReadOnlyList<IIncrementalGenerator>? generators = null,
        IEnumerable<string>? scopeFiles = null, AnalyzerConfigOptionsProvider? generatorOptions = null,
        bool blindBackstop = false, bool cscRecovery = false, IReadOnlyCollection<string>? excludeOperators = null)
    {
        // parseOptions stands in for a target's own: an older LangVersion, or a TFM without
        // the symbols a modern one defines (netstandard2.0 has no ValueTask in the BCL).
        var parseOpts = parseOptions ?? ParseOpts;
        var log = new List<string>();
        var ledger = new RecoveryLedger();
        var pathToTree = sources.ToDictionary(
            kv => "/snippets/" + kv.Key,
            kv => CSharpSyntaxTree.ParseText(SourceText.From(kv.Value, Encoding.UTF8), parseOpts, "/snippets/" + kv.Key),
            StringComparer.OrdinalIgnoreCase);

        var globalUsings = parseOptions is null
            ? GlobalUsings
            : GlobalUsings.WithRootAndOptions(GlobalUsings.GetRoot(), parseOpts);
        var pristine = CSharpCompilation.Create("Snippet", pathToTree.Values.Append(globalUsings), Refs, CompileOpts);
        // Source generators run as csc-mutato's Generators.Run does: over the pristine
        // compilation, whose output the rewrite's semantic model then sees, with the driver and
        // its trees handed on to the backstop.
        GeneratorRun? generatorRun = null;
        if (generators is { Count: > 0 })
        {
            var sourceTrees = pristine.SyntaxTrees.ToHashSet();
            var driver = CSharpGeneratorDriver.Create(
                    generators.Select(g => g.AsSourceGenerator()),
                    parseOptions: parseOpts,
                    optionsProvider: blindBackstop ? null : generatorOptions)
                .RunGeneratorsAndUpdateCompilation(pristine, out var withGenerated, out _);
            pristine = (CSharpCompilation)withGenerated;
            generatorRun = new GeneratorRun(driver, pristine.SyntaxTrees.Where(t => !sourceTrees.Contains(t)).ToList());
        }

        if (!blindBackstop)
        {
            AssertClean(pristine, "pristine snippet must compile — fix the test corpus");
        }

        var userSources = scopeFiles is null
            ? (IEnumerable<string>)pathToTree.Keys
            : scopeFiles.Select(f => "/snippets/" + f);
        var (mutatedTrees, catalog) = RewriteCore.Rewrite(
            pristine, userSources, pathToTree, parseOpts,
            new RewriteOptions(
                typeFilter ?? (_ => true),
                (gated ?? []).ToHashSet(),
                numericLiterals,
                dataDetail,
                FaultFile: faultFile,
                IgnoreMethods: ignoreMethods,
                AwaitGuard: awaitGuard,
                ExcludeOperators: (excludeOperators ?? []).ToHashSet(),
                WarnUnusedComments: typeFilter is null),
            log.Add, ledger);

        if (damage is not null)
        {
            foreach (var path in mutatedTrees.Keys.ToList())
            {
                mutatedTrees[path] = damage(mutatedTrees[path]);
            }
        }

        // Hand the mutated program the same runtime source csc-mutato injects.
        var runtimeTree = CSharpSyntaxTree.ParseText(Injected.For(parseOpts), parseOpts);

        if (backstop)
        {
            Backstop.Prune(
                pristine,
                mutatedTrees,
                Refs,
                CompileOpts,
                runtimeTree,
                catalog,
                log.Add,
                ledger,
                generatorRun);
        }

        // The real csc's compile. Re-parse each mutated tree from its TEXT, as the backstop
        // does: that text is what the real csc lexes, so a schema that is a valid tree but not
        // valid text (a preprocessor directive repeated inside a duplicated operand) must fail here too.
        CSharpCompilation Real(Func<string, string> pathOf)
        {
            var real = pristine;
            foreach (var (path, tree) in mutatedTrees)
            {
                real = real.ReplaceSyntaxTree(
                    pathToTree[path],
                    CSharpSyntaxTree.ParseText(tree.ToString(), parseOpts, pathOf(path)));
            }

            real = real.AddSyntaxTrees(runtimeTree);

            // The real csc runs the generators over the MUTATED sources: drop the pristine
            // run's output and generate afresh, so a generator that copies a rewritten body is
            // judged on the copy csc would compile.
            if (generators is { Count: > 0 })
            {
                real = real.RemoveSyntaxTrees(generatorRun?.Trees ?? []);
                CSharpGeneratorDriver.Create(generators.Select(g => g.AsSourceGenerator()), parseOptions: parseOpts,
                        optionsProvider: generatorOptions)
                    .RunGeneratorsAndUpdateCompilation(real, out var regenerated, out _);
                real = (CSharpCompilation)regenerated;
            }

            return real;
        }

        if (cscRecovery)
        {
            for (var retry = 1; retry <= CscRecovery.MaxRetries; retry++)
            {
                var written = mutatedTrees.Keys.ToDictionary(
                    p => p,
                    p => p.Replace("/snippets/", "/snippets/mutants/"));
                var output = string.Join("\n", Real(p => written[p]).GetDiagnostics()
                    .Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(d => d.ToString()));
                if (output.Length == 0
                    || CscRecovery.DropRejected(output, written, mutatedTrees, pathToTree, catalog, ledger, "/",
                        log.Add) == 0)
                {
                    break;
                }
            }
        }

        return new Rewritten(catalog, pristine, Real(p => p), log, ledger.Build(catalog));
    }

    /// <summary>
    /// The snippet-scale "no backstop needed" invariant: every mutant the rewriter offered
    /// must produce a compiling program. Emits the mutated compilation and fails with the
    /// full error list + catalog when any offered mutant is a compile error.
    /// </summary>
    internal static async Task AssertMutatedCompiles(Rewritten r)
    {
        var errors = r.Mutated.Emit(Stream.Null).Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        await Assert.That(errors).IsEmpty().Because(
            "the rewriter offered a compile-error mutant (backstop is OFF here by design):\n"
            + string.Join("\n", errors.Select(e => "  " + e)) + "\ncatalog:\n" + r.Dump());
    }

    private static void AssertClean(CSharpCompilation comp, string what)
    {
        var errors = comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(what + ":\n" + string.Join("\n", errors.Select(e => "  " + e)));
        }
    }

    internal static Assembly Load(CSharpCompilation comp)
    {
        using var ms = new MemoryStream();
        var result = comp.Emit(ms);
        if (!result.Success)
        {
            throw new InvalidOperationException("emit failed:\n" + string.Join("\n",
                result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => "  " + d)));
        }

        ms.Position = 0;
        // One ALC per load: snippet assemblies all carry the name "Snippet", and isolated
        // contexts keep the copies from colliding. Not collectible — the suite is one
        // short-lived process and unload bookkeeping would buy nothing.
        return new AssemblyLoadContext(Guid.NewGuid().ToString("N"), isCollectible: false)
            .LoadFromStream(ms);
    }

    /// <summary>Invoke a static method on a type inside an emitted snippet assembly.</summary>
    internal static object? Call(Assembly asm, string typeName, string method, params object?[] args)
    {
        var t = asm.GetType(typeName, throwOnError: true)!;
        var m = t.GetMethod(method, BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMethodException(typeName, method);
        return m.Invoke(null, args);
    }
}

/// <summary>
/// Activates a mutant for the duration of a delegate. MutantContext state is process-global
/// (all copies alias the same cells — that's the aliasing under test), so every test that
/// activates a mutant must join this NotInParallel group.
/// </summary>
internal static class Activation
{
    public const string NotInParallelGroup = "MutantContext.ActiveId";

    internal static T With<T>(int mutantId, Func<T> body)
    {
        Mutato.MutantContext.ActiveId = mutantId;
        try
        {
            return body();
        }
        finally
        {
            Mutato.MutantContext.ActiveId = 0;
        }
    }
}
