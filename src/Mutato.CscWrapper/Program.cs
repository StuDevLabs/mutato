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

static string RealHost() => Environment.GetEnvironmentVariable("MUTATO_DOTNET_HOST") ?? "/usr/local/share/dotnet/dotnet";
static string RealDll() => Environment.GetEnvironmentVariable("MUTATO_REAL_CSC") ?? throw new("MUTATO_REAL_CSC not set");

var argv = args; // e.g. [ "/noconfig", "@/tmp/x.rsp" ]
var log = new StringBuilder();
void Log(string s) => log.AppendLine(s);

// What this compile did, for the run trace (MUTATO_TRACE_BUILD_DIR). Written beside MUTATO_LOG's text,
// from the same timers; unset, it's only these few dictionary writes.
var traceStarted = DateTime.UtcNow;
var traceClock = Stopwatch.StartNew();
var trace = new Dictionary<string, object> { ["wrapper"] = "csc", ["instrumented"] = false };

// The recovery record (#430): set once this compile is known to be the target's, so every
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

    // The instrumentation payload, read back through the same record the CLI writes it
    // with — see InstrumentationRequest (source-linked from src/Shared).
    var request = InstrumentationRequest.FromEnvironment(Environment.GetEnvironmentVariable);

    // A run that names its targets in a list (ADR 0002): this compile's own entry, in the single-target keys the rest
    // reads; a compile the list doesn't name passes through, as one MUTATO_ONLY doesn't name does.
    if (request.ForCompile(parsed.OutputFileName) is not { } scoped)
    {
        return Passthrough(argv);
    }
    request = scoped;

    // Scope to the intended output only: MSBuild flows CscToolPath down to project
    // REFERENCES, so without this a dependency project would be rewritten too —
    // baking mutants into an assembly the runner never swaps in (phantom survivors).
    // The CLI sets MUTATO_ONLY=<TargetFileName>; other compilations pass through.
    if (request.OnlyAssembly.Length > 0
        && !string.Equals(parsed.OutputFileName, request.OnlyAssembly, StringComparison.OrdinalIgnoreCase))
    {
        return Passthrough(argv);
    }

    // The same assembly compiled for another framework passes through too (#605): a test project can reach a
    // multi-targeted target twice (Parlot.Tests -> a netstandard2.0 source generator -> Parlot), and that
    // second compile's mutant ids diverge from the first #if on — instrumented, it overwrote the catalog of the
    // build the tests load. Matched on the compile's own TargetFrameworkAttribute, not its output path. Either
    // way the compile goes in the ledger the CLI reads after the build. A compile with no attribute to read is
    // instrumented as before; the ledger still shows the CLI if a second one shared its catalog.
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

    // Generated source is skipped by default: it's third-party-like — emitted by a tool,
    // its intricacies belong to the generator's own suite, not the consuming repo — and
    // skipping it is the consistent stance with mutating source-you-own (we don't mutate
    // third-party IL either). LocalSqsSnsMessaging showed 91% of mutants landing in `.g.cs`,
    // drowning the score for a signal nobody acts on. Detection is file-level: a generated
    // filename suffix OR a leading <auto-generated> header comment (the canonical marker
    // Roslyn and Stryker key off). Policy: #48 / #49.
    bool IsGeneratedSource(string path)
    {
        var name = Path.GetFileName(path);
        if (name.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return HasAutoGeneratedHeader(path);
    }

    // The <auto-generated> marker convention: a comment before the first real token. Scan
    // only the leading comment block (whitespace + // and /* */ comments) so a mid-file
    // mention in code never trips detection.
    static bool HasAutoGeneratedHeader(string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch
        {
            return false;
        }

        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c) || c == '﻿')
            {
                i++;
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                var nl = text.IndexOf('\n', i);
                var end = nl < 0 ? text.Length : nl;
                if (text.AsSpan(i, end - i).Contains("<auto-generated", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                i = end + 1;
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var close = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                var end = close < 0 ? text.Length : close + 2;
                if (text.AsSpan(i, end - i).Contains("<auto-generated", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                i = end;
                continue;
            }

            break; // first real (non-comment, non-whitespace) content — no generated header
        }

        return false;
    }

    var allSources = parsed.SourceFiles.Select(sf => Path.GetFullPath(sf.Path, baseDir)).ToList();
    var userSources = allSources.Where(IsUserSource).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Files from NuGet packages (a source-only package's contentFiles, #645) are compiled but never mutated: the code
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
        var skippedGenerated = userSources.Where(IsGeneratedSource).ToList();
        var catForSkip = request.CatalogPath;
        // The sidecar persists beside the cross-run catalog (a reusing run re-reports it),
        // so reset it on every rewrite — a source change that removes the last generated
        // file must not leave a stale count behind.
        if (!string.IsNullOrEmpty(catForSkip))
        {
            try
            {
                File.Delete(catForSkip + ".generated");
            }
            catch { }
        }

        if (skippedGenerated.Count > 0)
        {
            userSources.ExceptWith(skippedGenerated);
            foreach (var g in skippedGenerated)
            {
                Log($"[csc-mutato] skipping generated file {Path.GetFileName(g)}");
            }

            Log($"[csc-mutato] skipped {skippedGenerated.Count} generated file(s) (--include-generated to mutate)");
            if (!string.IsNullOrEmpty(catForSkip))
            {
                try
                {
                    File.WriteAllText(catForSkip + ".generated", string.Join("\n", skippedGenerated));
                }
                catch { }
            }
        }
    }

    // Optional file-glob scope (--files, e.g. "Window*.cs" or "**/Retry/*.cs"): restrict
    // mutation to source files whose name or path matches. Complements MUTATO_FILTER for
    // libraries that put everything in one partial type (LINQ/Humanizer-shape) where a
    // type-prefix can't sub-scope. Comma-separated; empty = every user source.
    var fileGlobs = (request.FileGlobs ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (fileGlobs.Length > 0)
    {
        userSources = userSources.Where(p => fileGlobs.Any(g => FileGlobMatches(g, p)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // --since scope: an exact-path set (FromEnvironment already loaded the list file —
    // exact paths, not globs: a git diff yields exact paths, and suffix-glob matching
    // would over-match same-named files elsewhere). ANDs with the --files narrowing above.
    if (request.SinceFiles is { } sinceFiles)
    {
        userSources.IntersectWith(sinceFiles);
    }

    if (userSources.Count == 0)
    {
        // "Nothing in scope" is a legitimate outcome of EVERY narrowing input — a --files
        // glob matching no file, a --since diff touching none, a project whose only sources
        // are generated — and the CLI must be able to tell it apart from "the compile never
        // ran", which is what a MISSING catalog means (its stale-build error). Reaching this
        // line at all means the wrapper ran, so the empty catalog is the honest answer;
        // gating it on --since alone made an over-narrow --files report as an engine failure,
        // under a message blaming obj state that no rerun could fix (#352).
        if (request.CatalogPath.Length > 0)
        {
            try
            {
                File.WriteAllText(request.CatalogPath, "[]");
                RecoveryLedger.Write(request.CatalogPath, ledger.Build([]));
            }
            catch { }
        }

        return Passthrough(argv);
    }

    // Build a real compilation so the rewriter has a semantic model — that is the
    // whole point: operand types are KNOWN, so `x != null` is never confused with
    // `x < 0`, and string `+` is not mutated as arithmetic.
    var parseOptions = parsed.ParseOptions;
    var phase = Stopwatch.StartNew();
    var trees = new List<SyntaxTree>();
    var pathToTree = new Dictionary<string, SyntaxTree>(StringComparer.OrdinalIgnoreCase);
    foreach (var abs in allSources)
    {
        if (!File.Exists(abs))
        {
            continue;
        }

        var text = Microsoft.CodeAnalysis.Text.SourceText.From(File.ReadAllText(abs), Encoding.UTF8);
        var tree = CSharpSyntaxTree.ParseText(text, parseOptions, abs);
        trees.Add(tree);
        pathToTree[abs] = tree;
    }

    var refs = parsed.MetadataReferences
        .Select(r =>
        {
            try
            {
                return MetadataReference.CreateFromFile(r.Reference);
            }
            catch
            {
                return null;
            }
        })
        .Where(r => r is not null)!.Cast<MetadataReference>().ToList();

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
    trace["parse_ms"] = phase.ElapsedMilliseconds;
    phase.Restart();
    // Add generator output (LoggerMessage partials etc.) so the semantic model and the
    // backstop see the same program csc will compile — see Generators for the failure mode.
    (comp, var generatorRun) = Generators.Run(comp, parsed, baseDir, (CSharpParseOptions)parseOptions, Log);
    Log($"[csc-mutato] phase generators {phase.ElapsedMilliseconds}ms");
    trace["generators_ms"] = phase.ElapsedMilliseconds;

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

    // Optional type filter (e.g. "Polly.Retry.RetryHelper") — only mutate matching
    // declaring types. Comma-separated prefixes; empty = mutate everything (see
    // RewriteCore.TypeFilter for the generic-type stripping).
    var typeMatches = RewriteCore.TypeFilter(request.TypeFilter);
    var numericLiterals = request.NumericLiterals;
    // Emit the per-element mutants of large static data tables (scored as "data
    // coverage", not adequacy). Off by default — see docs/DATA-TABLE-MUTANTS.md.
    var dataDetail = request.DataDetail;
    // --guard-removal (#357), --assignment-removal (#361) and --call-removal (#418): delete a
    // guard clause / a simple assignment statement / a discarded-result call outright.
    // --force-conditionals (#453): force a condition to true / false. --pattern-constants:
    // mutate the constants inside patterns (the C# half of the F# row). Those two are the
    // gated rows both front-ends honour. --math-methods (#419) and --date-time-units (#420):
    // the Math and DateTime/TimeSpan sibling-swap tables. The gated rows csc-mutato reads;
    // the rest are fsc-only (GatedOperators.HonouredBy).
    var guardRemoval = request.Gated.Contains(GatedOperator.GuardRemoval);
    var assignmentRemoval = request.Gated.Contains(GatedOperator.AssignmentRemoval);
    var callRemoval = request.Gated.Contains(GatedOperator.CallRemoval);
    var forceConditionals = request.Gated.Contains(GatedOperator.ForceConditionals);
    var patternConstants = request.Gated.Contains(GatedOperator.PatternConstants);
    // --linq-unwrap (#415): Where / Distinct / Reverse unwrapped to the receiver.
    var linqUnwrap = request.Gated.Contains(GatedOperator.LinqUnwrap);
    var mathMethods = request.Gated.Contains(GatedOperator.MathMethods);
    var dateTimeUnits = request.Gated.Contains(GatedOperator.DateTimeUnits);
    // --numeric-unary (#417): -x <-> +x, ~x -> x.
    var numericUnary = request.Gated.Contains(GatedOperator.NumericUnary);
    // --for-increments (#527): ++ <-> -- in a for loop's incrementor.
    var forIncrements = request.Gated.Contains(GatedOperator.ForIncrements);

    // Wire the runtime the mutated code calls into. Default (and the CLI path): INJECT a
    // self-contained MutantContext source, so the produced assembly is standalone. Any
    // number of MutantContext copies coexist safely — they all alias the same corlib
    // state cells (see MutantContext's class doc) — so the host and the opt-in hooks just
    // use their own copies. The reference mode (MUTATO_RUNTIME set -> /reference a
    // shared Mutato.Runtime.dll) is kept as an escape hatch; the CLI no longer sets it.
    // Decided up-front so the compile backstop can resolve MutantContext.Sel too.
    var runtimeDll = Environment.GetEnvironmentVariable("MUTATO_RUNTIME");
    string? injectedRuntimePath = null;
    SyntaxTree? runtimeTree = null;
    var backstopRefs = new List<MetadataReference>(refs);
    if (string.IsNullOrEmpty(runtimeDll))
    {
        injectedRuntimePath = Path.Combine(mutantDir, "__MutantContext.g.cs");
        // Demote the injected runtime's top-level types to `internal` so they don't
        // pollute the target's PUBLIC API surface (see RuntimeVisibilityRewriter).
        var runtimeRoot = new RuntimeVisibilityRewriter()
            .Visit(CSharpSyntaxTree.ParseText(Injected.Source, parseOptions).GetRoot());
        var injectedSource = runtimeRoot.ToFullString();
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

    // Mutato.Testing (net8) carries the TimeProvider adapter that the auto-wrap injects. It
    // is referenced only for a wrap build; the runtime stays TimeProvider-free.
    var testingDll = Environment.GetEnvironmentVariable("MUTATO_TESTING");
    if (!string.IsNullOrEmpty(testingDll))
    {
        try
        {
            backstopRefs.Add(MetadataReference.CreateFromFile(testingDll));
        }
        catch { }
    }

    // Opt-in: auto-wrap TimeProvider values (route them through the cooperative guard) instead
    // of weaving mutation schemata. Used to prepare an unmodified TEST assembly — no mutants.
    var wrapProviders = Environment.GetEnvironmentVariable("MUTATO_WRAP_TIMEPROVIDER") == "1";

    // First pass: rewrite each user file into an in-memory mutated tree. The loop itself
    // (per-file boundary, guard weaving, wrap mode) lives in RewriteCore so the in-process
    // rewriter tests drive the exact code this wrapper ships. MUTATO_FAULT_FILE is
    // test-only fault injection (never set in normal runs) exercising the per-file
    // boundary — the direct regression for #101/G-101.
    phase.Restart();
    var (mutatedTrees, catalog) = RewriteCore.Rewrite(comp, userSources, pathToTree,
        (CSharpParseOptions)parseOptions,
        new RewriteOptions(typeMatches, numericLiterals, dataDetail, guardRemoval, assignmentRemoval, callRemoval,
            forceConditionals,
            PatternConstants: patternConstants,
            LinqUnwrap: linqUnwrap,
            MathMethods: mathMethods,
            DateTimeUnits: dateTimeUnits,
            NumericUnary: numericUnary,
            ForIncrements: forIncrements,
            IgnoreMethods: request.IgnoreMethods,
            AwaitGuard: request.AwaitGuard,
            Guards: Environment.GetEnvironmentVariable("MUTATO_NO_GUARDS") != "1",
            WrapTimeProviders: wrapProviders,
            FaultFile: Environment.GetEnvironmentVariable("MUTATO_FAULT_FILE")),
        Log, ledger);
    Log(
        $"[csc-mutato] phase rewrite {phase.ElapsedMilliseconds}ms ({userSources.Count} files in scope, {mutatedTrees.Count} touched)");
    trace["rewrite_ms"] = phase.ElapsedMilliseconds;
    trace["files"] = userSources.Count;
    trace["files_touched"] = mutatedTrees.Count;

    // Compile-error backstop (source analog of the ILVerify backstop): build the
    // mutated compilation, drop any mutant whose rewrite doesn't compile (return-type
    // changes, target-typing, etc), and only then hand valid sources to the real csc.
    if (mutatedTrees.Count > 0 && Environment.GetEnvironmentVariable("MUTATO_NO_BACKSTOP") != "1")
    {
        phase.Restart();
        var dropped = Backstop.Prune(comp, mutatedTrees, backstopRefs, compOptions,
            runtimeTree, catalog, Log, ledger, generatorRun);
        if (dropped > 0)
        {
            Log($"[csc-mutato] backstop dropped {dropped} uncompilable mutant(s)");
        }

        Log($"[csc-mutato] phase backstop {phase.ElapsedMilliseconds}ms");
        trace["backstop_ms"] = phase.ElapsedMilliseconds;
    }

    // Write the cleaned mutated files.
    var rewrittenMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // original abs -> mutated abs
    foreach (var (abs, mt) in mutatedTrees)
    {
        var newText = mt.ToString();
        if (newText == File.ReadAllText(abs))
        {
            continue; // fully pruned -> keep original
        }

        var outPath = MutantPath(mutantDir, baseDir, abs);
        File.WriteAllText(outPath, newText);
        rewrittenMap[abs] = outPath;
    }

    // MUTATO_FAULT_BAIL is test-only fault injection (never set in normal runs) for the two
    // bail paths below, which the backstop otherwise keeps out of reach: `compile` plants an
    // error the real csc rejects, `throw` fails the wrapper once the catalog is on disk.
    var faultBail = Environment.GetEnvironmentVariable("MUTATO_FAULT_BAIL");
    if (faultBail == "compile" && rewrittenMap.Count > 0)
    {
        File.AppendAllText(rewrittenMap.Values.First(), "\n#error injected compile fault (MUTATO_FAULT_BAIL)\n");
    }

    // Rebuild the response file: swap each user source token for its mutated copy,
    // append the injected runtime. Everything else (refs/options) stays byte-identical.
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

    if (!string.IsNullOrEmpty(testingDll))
    {
        newTokens.Insert(0, Quote("/reference:" + testingDll)); // wrap-mode: TimeProvider adapter
    }

    // The mutated target never needs to satisfy warnings — and warnaserror/nullable
    // projects would otherwise fail on schemata-shaped code the backstop (which judges
    // real errors only, see Backstop.Prune) deliberately let through. Appended last so
    // these win over any earlier /warn or /warnaserror tokens from the original rsp.
    newTokens.Add("/warn:0");
    newTokens.Add("/warnaserror-");
    // Last /optimize wins: optimized code, the configuration's defines (DEBUG) untouched.
    if (request.Optimize)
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
    File.WriteAllText(globalCfg, "is_global = true\ndotnet_analyzer_diagnostic.severity = none\n");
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

    // Emit the mutant catalog (path resolved above) and its recovery record.
    if (catPath is not null)
    {
        File.WriteAllText(
            catPath,
            JsonSerializer.Serialize(catalog, new JsonSerializerOptions { WriteIndented = true }));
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
    Log($"[csc-mutato] phase real-csc {phase.ElapsedMilliseconds}ms");
    trace["real_compile_ms"] = phase.ElapsedMilliseconds;

    // The LAST fail-open. Everything upstream — the backstop above all — exists to
    // guarantee the rewritten compile succeeds, and until now that guarantee had no net
    // under it: if it was ever wrong the build simply broke, because the wrapper had
    // already returned. A failed mutated compile is now a slow pass-through instead.
    //
    // An error in the injected runtime is mutato's own, never a mutant's or the target's
    // (#607: a target pinned below the runtime's language version). Named first, ahead of
    // whatever else failed, so the bail says whose fault it was.
    var injectedError = code == 0 || injectedRuntimePath is null
        ? null
        : Injected.FirstErrorIn(output, injectedRuntimePath);

    // Guarded on having actually rewritten something: with nothing rewritten the retry
    // would fail identically, and the user's own diagnostics must reach them. Unless the
    // injected runtime is what failed: the original sources don't carry it.
    if (code != 0 && (rewrittenMap.Count > 0 || injectedError is not null))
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
    var logFile = Environment.GetEnvironmentVariable("MUTATO_LOG");
    if (logFile is not null)
    {
        File.AppendAllText(logFile, log.ToString());
    }

    if (Environment.GetEnvironmentVariable("MUTATO_TRACE_BUILD_DIR") is { Length: > 0 } traceDir)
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

// A bail forwards the original argv, so any catalog on disk describes a DIFFERENT assembly
// than the one about to be built — this run's, or a previous run's, since MSBuild may
// recompile a target whose cache stamp still matched. Deleting it is what keeps the
// recovery record's word good (#238): the sidecar says "bail", and there is no survivor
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

// Does source file `path` match user glob `g`? `*` = any run within a path segment,
// `**` = across segments, `?` = one char. Matches against the bare file name AND as a
// path suffix, so "Window*.cs" hits ".../WindowLeft.cs" and "Retry/*.cs" hits a nested
// dir — without the caller needing to know the absolute layout.
static bool FileGlobMatches(string g, string path)
{
    var norm = path.Replace('\\', '/');
    var name = norm[(norm.LastIndexOf('/') + 1)..];
    var body = Regex.Escape(g.Replace('\\', '/'))
        .Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", ".");
    return Regex.IsMatch(name, "^" + body + "$", RegexOptions.IgnoreCase)
        || Regex.IsMatch(norm, "(^|/)" + body + "$", RegexOptions.IgnoreCase);
}

static class ResponseFileExtensions
{
}
