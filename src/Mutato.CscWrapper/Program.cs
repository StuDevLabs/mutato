using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Mutato;

// csc-mutato: a transparent csc wrapper that source-rewrites the documents csc was
// about to compile (schemata mutation) and hands the modified sources to the real
// csc. MSBuild invokes us via CscToolPath/CscToolExe with the SAME argv it would
// pass csc: "/noconfig @<responsefile>". We inherit the exact compilation (refs,
// defines, langversion, nullable, analyzers) for free by parsing that rsp with
// Roslyn's own command-line parser.

static string RealHost() => EnvKnobs.DotnetHost.Value ?? "/usr/local/share/dotnet/dotnet";
static string RealDll() => EnvKnobs.RealCsc.Value ?? throw new($"{EnvKnobs.RealCsc.Name} not set");

var argv = args; // e.g. [ "/noconfig", "@/tmp/x.rsp" ]
var log = new StringBuilder();
void Log(string s) => log.AppendLine(s);

// What this compile did, for the run trace (MUTATO_TRACE_BUILD_DIR). Written beside MUTATO_LOG's text,
// from the same timers; unset, it's only these few dictionary writes.
var traceStarted = DateTime.UtcNow;
var traceClock = Stopwatch.StartNew();
var trace = new Dictionary<string, object> { ["wrapper"] = "csc", ["instrumented"] = false };

// The recovery record: set once this compile is known to be the target's, so every
// exit from then on — instrumented, nothing in scope, or failed open — leaves one behind.
string? catPath = null;
RecoveryLedger? ledger = null;

try
{
    var rspToken = argv.FirstOrDefault(a => a.StartsWith('@'));
    if (rspToken is null)
    {
        // Nothing to rewrite (defensive) — forward verbatim.
        return Passthrough(argv);
    }

    var baseDir = Directory.GetCurrentDirectory();
    var sdkDir = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();

    // Roslyn expands @rsp itself and parses csc's own switches.
    var parsed = CSharpCommandLineParser.Default.Parse(argv, baseDir, sdkDir);
    trace["assembly"] = parsed.OutputFileName ?? "";

    if (RequestFor(parsed, baseDir) is not { } request)
    {
        return Passthrough(argv);
    }

    // Where the mutant catalog goes. MUTATO_CATALOG wins (CLI integration); else next to
    // the compiler output. In reference-mode the CLI passes an ABSOLUTE catalog path.
    var outDll = parsed.OutputFileName is { } o ? Path.GetFullPath(Path.Combine(parsed.OutputDirectory, o)) : null;
    catPath = request.CatalogPath.Length > 0
        ? request.CatalogPath
        : outDll is not null ? Path.ChangeExtension(outDll, ".mutants.json") : null;
    ledger = new RecoveryLedger();
    // Like the `.generated` sidecar below, the record persists beside the cross-run catalog
    // (a reusing run re-reports it), so it is reset on every rewrite: no exit path may leave
    // a previous compile's losses to be read as this one's.
    if (catPath is not null)
    {
        try
        {
            File.Delete(RecoveryLedger.PathFor(catPath));
        }
        catch { }
    }

    var (allSources, declaredSources, userSources) = SourcesInScope(parsed, request, baseDir, ledger);
    if (userSources.Count == 0)
    {
        if (request.CatalogPath.Length > 0)
        {
            // The compile, its references and the SDK's global usings included, so a member is named as it is when
            // the scope holds code: an explicit implementation's interface in full, a parameter's type resolved.
            WriteDeclared(request, declaredSources,
                string.IsNullOrEmpty(request.TypeFilter)
                    ? null
                    : LoadCompilation(parsed, allSources, baseDir, null, runGenerators: false).Comp);
        }

        // "Nothing in scope" is a legitimate outcome of EVERY narrowing input — a --files
        // glob matching no file, a --since diff touching none, a project whose only sources
        // are generated — and the CLI must be able to tell it apart from "the compile never
        // ran", which is what a MISSING catalog means (its stale-build error). Reaching this
        // line at all means the wrapper ran, so the empty catalog is the honest answer.
        if (request.CatalogPath.Length > 0)
        {
            try
            {
                MutantCatalog.Write(request.CatalogPath, []);
                RecoveryLedger.Write(request.CatalogPath, ledger.Build([]));
            }
            catch { }
        }

        return Passthrough(argv);
    }

    // The options csc hands the generators, for the in-process compilation's generator pass, and
    // again for the rewritten files at the paths csc compiles them from (WriteResponseFile).
    var analyzerOptions = AnalyzerConfigs.Load(
        parsed.AnalyzerConfigPaths.Select(p => Path.GetFullPath(p, baseDir)),
        Log);
    var (comp, compOptions, refs, pathToTree, generatorRun) =
        LoadCompilation(parsed, allSources, baseDir, analyzerOptions);
    if (request.CatalogPath.Length > 0)
    {
        WriteDeclared(request, declaredSources, string.IsNullOrEmpty(request.TypeFilter) ? null : comp);
    }

    // Where the rewritten sources (plus the injected runtime, the analyzer config and the
    // rewritten rsp) land: a `mutants/` folder inside csc's OWN intermediate output directory
    // — i.e. `obj/mutato/<config>/<tfm>/mutants/` under isolation, the project's normal
    // `obj/<config>/<tfm>/` under --shared-output. Self-contained (the run leaves nothing in
    // /tmp to leak or garbage-collect), discoverable (`ls obj/mutato/**/mutants` shows exactly
    // what was compiled), and in-tree — which keeps SourceLink/deterministic-path tooling from
    // tripping over compile inputs that live outside the repository root. Derived from the rsp
    // rather than passed in, so every entry point (CLI, /t:Mutate, a bare csc invocation) gets
    // it. Per-TFM by construction, so a multi-targeting build can't have two compiles racing
    // on one directory. Falls back to a temp dir if that path is unusable for any reason.
    var mutantDir = MutantSourceDir(parsed.OutputDirectory);

    // Optional type filter (e.g. "MyLib.Retry.RetryHelper") — only mutate matching
    // declaring types. Comma-separated prefixes; empty = mutate everything (see
    // TypeFilter for the generic-type stripping).
    var typeMatches = TypeFilter.For(request.TypeFilter);
    var numericLiterals = request.NumericLiterals;
    // Emit the per-element mutants of large static data tables (scored as "data
    // coverage", not adequacy). Off by default — see docs/DATA-TABLE-MUTANTS.md.
    var dataDetail = request.DataDetail;

    var runtime = WireRuntime(parsed.ParseOptions, mutantDir, refs);

    // First pass: rewrite each user file into an in-memory mutated tree. The loop itself
    // (per-file boundary, guard weaving) lives in RewriteCore so the in-process
    // rewriter tests drive the exact code this wrapper ships.
    var phase = Stopwatch.StartNew();
    var (mutatedTrees, catalog) = RewriteCore.Rewrite(comp, userSources, pathToTree,
        parsed.ParseOptions,
        // The gated rows csc-mutato reads (GatedOperators.HonouredBy); the rewriter ignores the fsc-only ones.
        new RewriteOptions(typeMatches, request.Gated, numericLiterals, dataDetail,
            IgnoreMethods: request.IgnoreMethods,
            AwaitGuard: request.AwaitGuard,
            Guards: EnvKnobs.NoGuards.Value != "1",
            ExcludeOperators: request.ExcludeOperators.ToHashSet(StringComparer.Ordinal),
            // A rewrite the type filter narrowed didn't visit every mutant a comment might cover.
            WarnUnusedComments: string.IsNullOrEmpty(request.TypeFilter)),
        Log, ledger);
    Log(
        $"[csc-mutato] phase rewrite {phase.ElapsedMilliseconds}ms ({userSources.Count} files in scope, {mutatedTrees.Count} touched)");
    trace["rewrite_ms"] = phase.ElapsedMilliseconds;
    trace["files"] = userSources.Count;
    trace["files_touched"] = mutatedTrees.Count;

    // Compile-error backstop (source analog of the ILVerify backstop): build the
    // mutated compilation, drop any mutant whose rewrite doesn't compile (return-type
    // changes, target-typing, etc), and only then hand valid sources to the real csc.
    if (mutatedTrees.Count > 0 && EnvKnobs.NoBackstop.Value != "1")
    {
        phase.Restart();
        var dropped = Backstop.Prune(comp, mutatedTrees, runtime.BackstopRefs, compOptions,
            runtime.Tree, catalog, Log, ledger, generatorRun);
        if (dropped > 0)
        {
            Log($"[csc-mutato] backstop dropped {dropped} uncompilable mutant(s)");
        }

        Log($"[csc-mutato] phase backstop {phase.ElapsedMilliseconds}ms");
        trace["backstop_ms"] = phase.ElapsedMilliseconds;
    }

    var rewrittenMap = WriteMutatedSources(mutatedTrees, pathToTree, mutantDir, baseDir);

    // MUTATO_FAULT_BAIL is test-only fault injection (never set in normal runs) for the two
    // bail paths below, which the backstop otherwise keeps out of reach: `compile` plants an
    // error the real csc rejects, `throw` fails the wrapper once the catalog is on disk.
    var faultBail = EnvKnobs.FaultBail.Value;
    if (faultBail == "compile" && rewrittenMap.Count > 0)
    {
        File.AppendAllText(rewrittenMap.Values.First(), "\n#error injected compile fault (MUTATO_FAULT_BAIL)\n");
    }

    var newRsp = WriteResponseFile(rspToken, rewrittenMap, runtime.InjectedPath, runtime.Dll, mutantDir, baseDir,
        request.Optimize, analyzerOptions);
    // Read before the retries below, which may take every file back to its original text: the
    // compile they make still carries the injected runtime, so a failure there is still a bail.
    var rewroteAny = rewrittenMap.Count > 0;

    // Emit the mutant catalog (path resolved above) and its recovery record.
    if (catPath is not null)
    {
        MutantCatalog.Write(catPath, catalog);
        RecoveryLedger.Write(catPath, ledger.Build(catalog));
        Log($"[csc-mutato] {catalog.Count} mutants -> {catPath}");
    }

    if (faultBail == "throw")
    {
        throw new InvalidOperationException("injected wrapper fault (MUTATO_FAULT_BAIL)");
    }

    Log($"[csc-mutato] rsp={newRsp}");
    // Invoke the real csc with the rewritten response file.
    phase.Restart();
    var newArgv = argv.Select(a => a == rspToken ? "@" + newRsp : a).ToArray();
    var (code, output) = RunCapturing(newArgv);

    // An error in the injected runtime is mutato's own, never a mutant's or the target's
    // (a target pinned below the runtime's language version). Named first, ahead of
    // whatever else failed, so the bail says whose fault it was.
    string? InjectedError() => code == 0 || runtime.InjectedPath is null
        ? null
        : Injected.FirstErrorIn(output, runtime.InjectedPath);

    var injectedError = InjectedError();

    // csc rejected mutants the backstop passed (its compilation lacked something csc's had):
    // drop just those, write the sources again and recompile. The catalog and its record go
    // out again too, since they no longer match the sources.
    for (var retry = 1; code != 0 && injectedError is null && retry <= CscRecovery.MaxRetries
         && CscRecovery.DropRejected(output, rewrittenMap, mutatedTrees, pathToTree, catalog, ledger, baseDir, Log) > 0; retry++)
    {
        rewrittenMap = WriteMutatedSources(mutatedTrees, pathToTree, mutantDir, baseDir);
        newRsp = WriteResponseFile(rspToken, rewrittenMap, runtime.InjectedPath, runtime.Dll, mutantDir, baseDir,
            request.Optimize, analyzerOptions);
        if (catPath is not null)
        {
            MutantCatalog.Write(catPath, catalog);
            RecoveryLedger.Write(catPath, ledger.Build(catalog));
        }

        newArgv = argv.Select(a => a == rspToken ? "@" + newRsp : a).ToArray();
        (code, output) = RunCapturing(newArgv);
        injectedError = InjectedError();
        trace["csc_retries"] = retry;
    }

    Log($"[csc-mutato] phase real-csc {phase.ElapsedMilliseconds}ms");
    trace["real_compile_ms"] = phase.ElapsedMilliseconds;

    // The LAST fail-open. Everything upstream — the backstop above all — exists to
    // guarantee the rewritten compile succeeds; if that is ever wrong, a failed mutated
    // compile is a slow pass-through rather than a broken build.

    // Guarded on having actually rewritten something: with nothing rewritten the retry
    // would fail identically, and the user's own diagnostics must reach them. Unless the
    // injected runtime is what failed: the original sources don't carry it.
    if (code != 0 && (rewroteAny || injectedError is not null))
    {
        // Deliberately NOT replayed: csc's task scrapes tool output for error-shaped
        // lines, so replaying a failed attempt would fail the build we just rescued.
        Log($"[csc-mutato] mutated compile FAILED (exit {code}) — recompiling the ORIGINAL sources");
        Log(output);

        // The rescued assembly is built from the ORIGINAL sources, so it carries none of
        // the schemata the catalog just described — this is a bail, and is recorded as
        // one. A backstop that stopped unclean is the explanation; a clean one means csc
        // rejected what the in-process compile accepted, and its first error says why.
        var firstError = output
            .Split('\n')
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.Contains(": error ")) ?? $"exit {code}";
        Bail(
            injectedError is not null ? $"injected runtime failed to compile: {injectedError}"
                : ledger.BackstopVerdict is { } verdict ? $"{verdict}: {firstError}"
                    : $"mutated compile failed: {firstError}");
        return Passthrough(argv);
    }

    Console.Out.Write(output);
    Log($"[csc-mutato] rewrote {rewrittenMap.Count} files, {catalog.Count} mutants, real csc exit={code}");
    trace["instrumented"] = rewrittenMap.Count > 0;
    trace["mutants"] = catalog.Count;
    return code;
}
catch (Exception ex)
{
    // NEVER break the build: on any wrapper failure, compile the ORIGINAL sources.
    Log($"[csc-mutato] ERROR {ex}");
    if (ledger is not null)
    {
        Bail($"wrapper error: {ex.GetType().Name}: {ex.Message}");
    }

    return Passthrough(argv);
}
finally
{
    var logFile = EnvKnobs.Log.Value;
    if (logFile is not null)
    {
        File.AppendAllText(logFile, log.ToString());
    }

    if (EnvKnobs.TraceBuildDir.Value is { Length: > 0 } traceDir)
    {
        trace["start_utc"] = traceStarted.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        trace["total_ms"] = traceClock.Elapsed.TotalMilliseconds;
        try
        {
            File.WriteAllText(
                Path.Combine(traceDir, Guid.NewGuid().ToString("N") + ".json"),
                JsonSerializer.Serialize(trace));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A diagnostic, in the one program that must never break the build.
        }
    }
}

// Decides whether this compile is the one to instrument, and returns its request; null passes it through.
InstrumentationRequest? RequestFor(CSharpCommandLineArguments parsed, string baseDir)
{
    // The instrumentation payload, read back through the same record the CLI writes it
    // with — see InstrumentationRequest (source-linked from src/Shared).
    var request = InstrumentationRequest.FromEnvironment(Environment.GetEnvironmentVariable);

    // A run that names its targets in a list (ADR 0002): this compile's own entry, in the single-target keys the rest
    // reads; a compile the list doesn't name passes through, as one MUTATO_ONLY doesn't name does.
    if (request.ForCompile(parsed.OutputFileName) is not { } scoped)
    {
        return null;
    }

    request = scoped;

    // Scope to the intended output only: MSBuild flows CscToolPath down to project
    // REFERENCES, so without this a dependency project would be rewritten too —
    // baking mutants into an assembly the runner never swaps in (phantom survivors).
    // The CLI sets MUTATO_ONLY=<TargetFileName>; other compilations pass through.
    if (request.OnlyAssembly.Length > 0
        && !string.Equals(parsed.OutputFileName, request.OnlyAssembly, StringComparison.OrdinalIgnoreCase))
    {
        return null;
    }

    // The same assembly compiled for another framework passes through too: a test project can reach a
    // multi-targeted target twice (through a netstandard2.0 source generator, say), and that second compile's
    // mutant ids diverge from the first #if on, so instrumented it would overwrite the catalog of the build the
    // tests load. Matched on the compile's own TargetFrameworkAttribute, not its output path. Either
    // way the compile goes in the ledger the CLI reads after the build. A compile with no attribute to read is
    // instrumented; the ledger still shows the CLI if a second one shared its catalog.
    var framework = TargetCompiles.FrameworkOf(parsed.SourceFiles.Select(sf => Path.GetFullPath(sf.Path, baseDir)));
    trace["framework"] = framework;
    var compiledDll = parsed.OutputFileName is { } built
        ? Path.GetFullPath(Path.Combine(parsed.OutputDirectory, built))
        : parsed.OutputDirectory;
    var otherFramework = request.OnlyTargetFramework.Length > 0 && framework.Length > 0
        && !string.Equals(framework, request.OnlyTargetFramework, StringComparison.OrdinalIgnoreCase);
    if (request.CatalogPath.Length > 0)
    {
        TargetCompiles.Record(request.CatalogPath, new TargetCompile(!otherFramework, framework, compiledDll));
        if (!otherFramework)
        {
            // Persisted with the catalog this compile is about to write, so a run that reuses both can still
            // check it against the assembly the tests load.
            TargetCompiles.WriteCatalogFramework(request.CatalogPath, framework);
        }
    }

    if (otherFramework)
    {
        Log(
            $"[csc-mutato] {parsed.OutputFileName} for {framework}: not {request.OnlyTargetFramework}, passing through");
        return null;
    }

    return request;
}

// What the compile declares, for the CLI to check the run's selectors against: its types and the members of those the
// filter reaches only when there is a filter, read from comp.
void WriteDeclared(InstrumentationRequest request, IReadOnlyList<string> declaredSources, Compilation? comp) =>
    DeclaredCode.Write(request.CatalogPath, declaredSources,
        comp is null ? null : Declarations.TypesIn(comp, declaredSources),
        comp is null ? null : Declarations.MembersIn(comp, declaredSources, TypeFilter.For(request.TypeFilter)));

// The user sources this compile mutates, narrowed by every scoping input; allSources is everything csc compiles, and
// declaredSources the user sources before any scope narrowed them, which every selector is checked against.
(List<string> AllSources, IReadOnlyList<string> DeclaredSources, HashSet<string> UserSources) SourcesInScope(
    CSharpCommandLineArguments parsed, InstrumentationRequest request, string baseDir, RecoveryLedger ledger)
{
    // Which source files are real user code we should mutate? Skip anything the
    // SDK generated under obj/ (GlobalUsings, AssemblyInfo, AssemblyAttributes...).
    bool IsUserSource(string path)
    {
        var p = path.Replace('\\', '/');
        if (p.Contains("/obj/") || p.Contains("/bin/"))
        {
            return false;
        }

        return p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
    }

    var allSources = parsed.SourceFiles.Select(sf => Path.GetFullPath(sf.Path, baseDir)).ToList();
    var userSources = allSources.Where(IsUserSource).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var declaredSources = userSources.ToList();

    // Files from NuGet packages (a source-only package's contentFiles) are compiled but never mutated: the code
    // is the package's, nobody in the repo can act on its survivors. Recorded beside the catalog for the CLI's one-line
    // note; the record is rewritten (or cleared) on every compile, like the generated-files sidecar below.
    var packageSources = PackageSources.Find(userSources);
    userSources.ExceptWith(packageSources.Select(p => p.File));
    if (PackageSources.Summary(packageSources) is { } skippedPackages)
    {
        Log($"[csc-mutato] {skippedPackages}");
    }
    if (request.CatalogPath.Length > 0)
    {
        PackageSources.Write(request.CatalogPath, packageSources);
    }

    // Drop generated files unless the caller opts back in (--include-generated). Done before
    // the --files glob so re-inclusion composes: --include-generated brings them back, then
    // --files can still sub-scope. A sidecar next to the catalog carries the count/list to
    // the CLI for the run-summary one-liner (the per-file names also go to the verbose log).
    if (!request.IncludeGenerated)
    {
        // Out of how many sources: the CLI warns when the skip takes most or all of the target.
        var sources = userSources.Count;
        var skippedGenerated = userSources.Where(GeneratedSources.IsGenerated).ToList();
        userSources.ExceptWith(skippedGenerated);
        foreach (var g in skippedGenerated)
        {
            Log($"[csc-mutato] skipping generated file {Path.GetFileName(g)}");
        }

        if (skippedGenerated.Count > 0)
        {
            Log(
                $"[csc-mutato] skipped {skippedGenerated.Count} of {sources} source file(s) as generated (--include-generated to mutate)");
        }

        // The sidecar persists beside the cross-run catalog (a reusing run re-reports it), so it is rewritten or
        // cleared on every rewrite: a source change that removes the last generated file must not leave a stale count.
        if (request.CatalogPath.Length > 0)
        {
            GeneratedSources.Write(request.CatalogPath, skippedGenerated, sources);
        }
    }

    // Optional file-glob scope (--files, e.g. "Window*.cs" or "**/Retry/*.cs"): restrict
    // mutation to source files whose name or path matches. Complements MUTATO_FILTER for
    // libraries that put everything in one partial type (LINQ-shape) where a
    // type-prefix can't sub-scope. Comma-separated; empty = every user source.
    var fileGlobs = FileGlob.Split(request.FileGlobs);
    if (fileGlobs.Length > 0)
    {
        userSources = userSources.Where(p => fileGlobs.Any(g => FileGlob.Matches(g, p)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // --since scope: an exact-path set (FromEnvironment already loaded the list file —
    // exact paths, not globs: a git diff yields exact paths, and suffix-glob matching
    // would over-match same-named files elsewhere). ANDs with the --files narrowing above.
    if (request.SinceFiles is { } sinceFiles)
    {
        userSources.IntersectWith(sinceFiles);
    }

    // --exclude-files goes last, so it counts only the files the run would otherwise have mutated.
    var excludeGlobs = FileGlob.Split(request.ExcludeFileGlobs);
    var excluded = userSources.Where(p => !FileGlob.InScope(p, [], excludeGlobs)).ToList();
    userSources.ExceptWith(excluded);
    ledger.Exclude(excluded.Select(f => new ExcludedSite(Exclusions.ExcludeFiles, Exclusions.File, f)));
    if (excluded.Count > 0)
    {
        Log($"[csc-mutato] left out {excluded.Count} source file(s) matching --exclude-files");
    }

    return (allSources, declaredSources, userSources);
}

// Build a real compilation so the rewriter has a semantic model — that is the
// whole point: operand types are KNOWN, so `x != null` is never confused with
// `x < 0`, and string `+` is not mutated as arithmetic.
(CSharpCompilation Comp, CSharpCompilationOptions Options, List<MetadataReference> Refs, Dictionary<string, SyntaxTree> PathToTree, GeneratorRun? GeneratorRun) LoadCompilation(
    CSharpCommandLineArguments parsed, List<string> allSources, string baseDir,
    Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptionsProvider? analyzerOptions, bool runGenerators = true)
{
    var parseOptions = parsed.ParseOptions;
    var phase = Stopwatch.StartNew();
    var parsedTrees = new SyntaxTree?[allSources.Count];
    Parallel.For(0, allSources.Count, i =>
    {
        var abs = allSources[i];
        if (!File.Exists(abs))
        {
            return;
        }

        var text = Microsoft.CodeAnalysis.Text.SourceText.From(File.ReadAllText(abs), Encoding.UTF8);
        parsedTrees[i] = CSharpSyntaxTree.ParseText(text, parseOptions, abs);
    });

    var trees = new List<SyntaxTree>(allSources.Count);
    var pathToTree = new Dictionary<string, SyntaxTree>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i < allSources.Count; i++)
    {
        if (parsedTrees[i] is { } tree)
        {
            trees.Add(tree);
            pathToTree[allSources[i]] = tree;
        }
    }

    var rawRefs = parsed.MetadataReferences;
    var loadedRefs = new MetadataReference?[rawRefs.Length];
    Parallel.For(0, rawRefs.Length, i =>
    {
        try
        {
            loadedRefs[i] = MetadataReference.CreateFromFile(rawRefs[i].Reference);
        }
        catch { }
    });
    var refs = new List<MetadataReference>(rawRefs.Length);
    foreach (var r in loadedRefs)
    {
        if (r is not null)
        {
            refs.Add(r);
        }
    }

    // CRUCIAL: compile under the REAL assembly name AND with the real signing key
    // resolvable (the parsed options carry /keyfile, but reading it needs a strong-name
    // provider, which csc normally wires up itself). InternalsVisibleTo grants are
    // name+key-matched — get either wrong and a test assembly loses access to the
    // target's internals, so the semantic model degrades to error types and the
    // backstop sees phantom CS0122/CS0281s and reverts every file.
    var asmName = parsed.OutputFileName is { } outName ? Path.GetFileNameWithoutExtension(outName) : "mut";
    var compOptions = (CSharpCompilationOptions)parsed.CompilationOptions
        .WithStrongNameProvider(new DesktopStrongNameProvider());
    var comp = CSharpCompilation.Create(asmName, trees, refs, compOptions);
    Log($"[csc-mutato] phase parse+refs {phase.ElapsedMilliseconds}ms ({trees.Count} trees)");
    if (!runGenerators)
    {
        return (comp, compOptions, refs, pathToTree, null);
    }
    trace["parse_ms"] = phase.ElapsedMilliseconds;
    phase.Restart();
    // Add generator output (LoggerMessage partials etc.) so the semantic model and the
    // backstop see the same program csc will compile — see Generators for the failure mode.
    (comp, var generatorRun) = Generators.Run(
        comp,
        parsed,
        baseDir,
        (CSharpParseOptions)parseOptions,
        analyzerOptions,
        Log);
    Log($"[csc-mutato] phase generators {phase.ElapsedMilliseconds}ms");
    trace["generators_ms"] = phase.ElapsedMilliseconds;

    return (comp, compOptions, refs, pathToTree, generatorRun);
}

// Wire the runtime the mutated code calls into. Default (and the CLI path): INJECT a
// self-contained MutantContext source, so the produced assembly is standalone. Any
// number of MutantContext copies coexist safely — they all alias the same corlib
// state cells (see MutantContext's class doc) — so the host and the opt-in hooks just
// use their own copies. The reference mode (MUTATO_RUNTIME set -> /reference a
// shared Mutato.Runtime.dll) is kept as an escape hatch; the CLI doesn't set it.
// Decided up-front so the compile backstop can resolve MutantContext.IsActive too.
(string? InjectedPath, string? Dll, SyntaxTree? Tree, List<MetadataReference> BackstopRefs) WireRuntime(
    CSharpParseOptions parseOptions, string mutantDir, List<MetadataReference> refs)
{
    var runtimeDll = EnvKnobs.Runtime.Value;
    string? injectedRuntimePath = null;
    SyntaxTree? runtimeTree = null;
    var backstopRefs = new List<MetadataReference>(refs);
    if (string.IsNullOrEmpty(runtimeDll))
    {
        injectedRuntimePath = Path.Combine(mutantDir, "__MutantContext.g.cs");
        var injectedSource = Injected.For(parseOptions);
        File.WriteAllText(injectedRuntimePath, injectedSource);
        runtimeTree = CSharpSyntaxTree.ParseText(injectedSource, parseOptions);
    }
    else
    {
        try
        {
            backstopRefs.Add(MetadataReference.CreateFromFile(runtimeDll));
        }
        catch { }
    }

    return (injectedRuntimePath, runtimeDll, runtimeTree, backstopRefs);
}

// Write the cleaned mutated files; returns original abs -> mutated abs.
Dictionary<string, string> WriteMutatedSources(Dictionary<string, SyntaxTree> mutatedTrees,
    IReadOnlyDictionary<string, SyntaxTree> pathToTree, string mutantDir, string baseDir)
{
    var rewrittenMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var (abs, mt) in mutatedTrees)
    {
        var newText = mt.ToString();
        var origText = pathToTree.TryGetValue(abs, out var origTree) ? origTree.ToString() : File.ReadAllText(abs);
        if (newText == origText)
        {
            continue; // fully pruned -> keep original
        }

        var outPath = MutantPath(mutantDir, baseDir, abs);
        File.WriteAllText(outPath, newText);
        rewrittenMap[abs] = outPath;
    }

    return rewrittenMap;
}

// Rebuild the response file: swap each user source token for its mutated copy,
// append the injected runtime. Everything else (refs/options) stays byte-identical.
string WriteResponseFile(string rspToken, Dictionary<string, string> rewrittenMap, string? injectedRuntimePath,
    string? runtimeDll, string mutantDir, string baseDir, bool optimize,
    Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptionsProvider? analyzerOptions)
{
    var rspPath = rspToken.Substring(1);
    var rspText = File.ReadAllText(rspPath).TrimStart('﻿');
    var tokens = ResponseFile.Tokenize(rspText);
    var newTokens = new List<string>();
    foreach (var (rawTok, value) in tokens)
    {
        var full = SafeFullPath(value, baseDir);
        if (full is not null && rewrittenMap.TryGetValue(full, out var mutated))
        {
            newTokens.Add(Quote(mutated)); // rewrite ONLY user-source tokens
        }
        else
        {
            newTokens.Add(rawTok); // everything else verbatim (preserve original quoting)
        }
    }
    if (injectedRuntimePath is not null)
    {
        newTokens.Add(Quote(injectedRuntimePath)); // inject-mode: extra source file
    }
    else
    {
        newTokens.Insert(0, Quote("/reference:" + runtimeDll)); // reference-mode: real runtime
    }

    // The mutated target never needs to satisfy warnings — and warnaserror/nullable
    // projects would otherwise fail on schemata-shaped code the backstop (which judges
    // real errors only, see Backstop.Prune) deliberately let through. Appended last so
    // these win over any earlier /warn or /warnaserror tokens from the original rsp.
    newTokens.Add("/warn:0");
    newTokens.Add("/warnaserror-");
    // Last /optimize wins: optimized code, the configuration's defines (DEBUG) untouched.
    if (optimize)
    {
        newTokens.Add("/optimize+");
    }

    // /warn:0 only governs COMPILER warnings; third-party ANALYZER diagnostics (CAxxxx,
    // MAxxxx, IDExxxx, xUnit…) keep their own effective severity, and an analyzer firing at
    // its descriptor default can FAIL the instrument build on machine-rewritten code the
    // user's real build never flags (SuperLinq: Meziantou MA0037 on a guard-wrapped empty
    // statement, despite `MA0037.severity = none` in .editorconfig). The mutated assembly
    // only has to compile to valid IL and run; analyzer style/quality feedback on rewritten
    // code is meaningless, and the backstop already judges REAL compiler errors. A global
    // AnalyzerConfig disables all analyzer DIAGNOSTICS — source GENERATORS still run (they
    // aren't gated by diagnostic severity), so generated symbols the compile depends on are
    // unaffected.
    var globalCfg = Path.Combine(mutantDir, "cscmut.globalconfig");
    // Each rewritten file also gets back, at its mutants/ path, the options its own path has, so the
    // generators see the same per-file options here as in the in-process compilation.
    File.WriteAllText(globalCfg, "is_global = true\ndotnet_analyzer_diagnostic.severity = none\n"
        + AnalyzerConfigs.Sections(analyzerOptions, rewrittenMap));
    newTokens.Add(Quote("/analyzerconfig:" + globalCfg));

    // The rewritten sources now live INSIDE the project tree (obj/…/mutants), so the
    // project's path-scoped .editorconfig files match them again — and a `severity = error`
    // entry BEATS the global config above (file-scoped config wins), reopening exactly the
    // class of failure that config closed. Cut the chain: an empty `root = true` config in
    // the mutant directory stops Roslyn walking up to the repo's .editorconfig for these
    // files, so the effective severity set is identical to the old out-of-tree location.
    // Passed explicitly because MSBuild's EditorConfigFiles glob won't see a file in obj.
    var rootCfg = Path.Combine(mutantDir, ".editorconfig");
    File.WriteAllText(rootCfg, "root = true\n");
    newTokens.Add(Quote("/analyzerconfig:" + rootCfg));

    var newRsp = Path.Combine(mutantDir, "mutated.rsp");
    File.WriteAllText(newRsp, string.Join(Environment.NewLine, newTokens), new UTF8Encoding(false));
    return newRsp;
}

// A bail forwards the original argv, so any catalog on disk describes a DIFFERENT assembly
// than the one about to be built — this run's, or a previous run's, since MSBuild may
// recompile a target whose cache stamp still matched. Deleting it is what keeps the
// recovery record's word good: the sidecar says "bail", and there is no survivor
// list beside it to contradict that. Best-effort throughout — a bail is already the
// fail-open path, and nothing here may break the build it is rescuing.
void Bail(string reason)
{
    Log($"[csc-mutato] BAIL to pass-through — {reason}");
    if (catPath is null || ledger is null)
    {
        return;
    }

    try
    {
        File.Delete(catPath);
    }
    catch { }
    try
    {
        RecoveryLedger.Write(catPath, ledger.Build([], reason));
    }
    catch { }
}

int Passthrough(string[] a)
{
    var psi = new ProcessStartInfo(RealHost()) { UseShellExecute = false };
    psi.ArgumentList.Add(RealDll());
    foreach (var x in a)
    {
        psi.ArgumentList.Add(x);
    }

    var p = Process.Start(psi)!;
    p.WaitForExit();
    return p.ExitCode;
}

/// <summary>
/// Passthrough with the compiler's output captured rather than inherited, so a failed
/// mutated compile can be retried without its diagnostics reaching MSBuild — the Csc
/// task scrapes tool output for error-shaped lines and would fail the build on them even
/// after a successful retry. Both streams are drained concurrently: csc can fill either
/// pipe and block on the other.
/// </summary>
(int Code, string Output) RunCapturing(string[] a)
{
    var psi = new ProcessStartInfo(RealHost())
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    psi.ArgumentList.Add(RealDll());
    foreach (var x in a)
    {
        psi.ArgumentList.Add(x);
    }

    var p = Process.Start(psi)!;
    var stdout = p.StandardOutput.ReadToEndAsync();
    var stderr = p.StandardError.ReadToEndAsync();
    p.WaitForExit();
    return (p.ExitCode, stdout.Result + stderr.Result);
}

// Prepare the directory the rewritten sources go into: `mutants/` beside the compiler's
// intermediate output. Emptied on every rewrite so a file that leaves scope (renamed,
// deleted, filtered out by --filter/--files/--since) can't leave an orphan .cs behind for
// someone reading the folder to mistake for live input — nothing carries these paths across
// runs, the rsp is rebuilt from scratch each compile. Where the scratch dir lives is an
// implementation detail, never a reason to fail a compile: every way the path can be refused
// — unwritable (UnauthorizedAccessException), locked or too long (IOException), malformed or
// carrying a stray colon (ArgumentException / NotSupportedException) — falls back to the
// historical temp location instead of breaking the build.
static string MutantSourceDir(string outputDirectory)
{
    if (!string.IsNullOrEmpty(outputDirectory))
    {
        try
        {
            var dir = Path.Combine(Path.GetFullPath(outputDirectory), "mutants");
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }

            Directory.CreateDirectory(dir);
            return dir;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException) { }
    }

    var fallback = Path.Combine(Path.GetTempPath(), "cscmut", Path.GetRandomFileName());
    Directory.CreateDirectory(fallback);
    return fallback;
}

// Where one rewritten source lands: mirror its path relative to the project directory, so
// `mutants/Retry/RetryHelper.cs` sits where a reader expects and two same-named files in
// different folders cannot collide. Linked/shared sources from outside the project dir go
// under `_external/<hash of their directory>`, keeping their file name. Deterministic on
// purpose — the old collision fallback hashed with string.GetHashCode, which is randomised
// per process, so the same input produced different file names run to run.
static string MutantPath(string mutantDir, string baseDir, string abs)
{
    var rel = Path.GetRelativePath(baseDir, abs);
    if (Path.IsPathRooted(rel) || rel.StartsWith("..", StringComparison.Ordinal))
    {
        var dir = (Path.GetDirectoryName(abs) ?? "").Replace('\\', '/');
        var tag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dir)))[..8];
        rel = Path.Combine("_external", tag, Path.GetFileName(abs));
    }

    var path = Path.Combine(mutantDir, rel);
    try
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }
    catch (PathTooLongException)
    {
        // Mirroring adds the mutants/ prefix to an already-deep path, so a repo near the
        // Windows MAX_PATH limit can tip over it. Readability is worth losing before the
        // rewrite is: flatten into the root under a still-deterministic name.
        var flat = Path.Combine(mutantDir, Path.GetFileNameWithoutExtension(abs) + "_"
            + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rel.Replace('\\', '/'))))[..8] + ".cs");
        return flat;
    }
}

static string? SafeFullPath(string tok, string baseDir)
{
    var t = tok.Trim('"');
    if (t.Length == 0 || t.StartsWith('/') && t.Length < 3)
    {
        return null;
    }

    if (t.StartsWith('@') || t.StartsWith('-'))
    {
        return null;
    }

    try
    {
        return Path.GetFullPath(t, baseDir);
    }
    catch
    {
        return null;
    }
}

static string Quote(string s) => "\"" + s + "\"";

static class ResponseFile
{
    // Minimal csc response-file tokenizer. Returns each token's RAW text (quotes
    // intact) plus its unquoted value. We must preserve raw text verbatim: csc's
    // comma-list switches (/embed:"a,b" /analyzer:...) rely on the quotes staying
    // exactly where they were, so we only rewrite the tokens we actually change.
    public static List<(string Raw, string Value)> Tokenize(string text)
    {
        var toks = new List<(string, string)>();
        var raw = new System.Text.StringBuilder();
        var val = new System.Text.StringBuilder();
        bool inQuote = false, has = false;

        void Flush()
        {
            if (has)
            {
                toks.Add((raw.ToString(), val.ToString()));
                raw.Clear();
                val.Clear();
                has = false;
            }
        }

        foreach (var c in text)
        {
            if (c == '"')
            {
                raw.Append(c);
                inQuote = !inQuote;
                has = true;
            }
            else if (!inQuote && (c == ' ' || c == '\t' || c == '\r' || c == '\n'))
            {
                Flush();
            }
            else
            {
                raw.Append(c);
                val.Append(c);
                has = true;
            }
        }
        Flush();
        return toks;
    }
}
