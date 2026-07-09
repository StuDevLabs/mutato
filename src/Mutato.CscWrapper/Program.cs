using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

// csc-mutato: a transparent csc wrapper that source-rewrites the documents csc was
// about to compile (schemata mutation) and hands the modified sources to the real
// csc. MSBuild invokes us via CscToolPath/CscToolExe with the SAME argv it would
// pass csc: "/noconfig @<responsefile>". We inherit the exact compilation (refs,
// defines, langversion, nullable, analyzers) for free by parsing that rsp with
// Roslyn's own command-line parser.

static string RealHost() => Environment.GetEnvironmentVariable("CSC_REAL_HOST") ?? "/usr/local/share/dotnet/dotnet";
static string RealDll() => Environment.GetEnvironmentVariable("CSC_REAL_DLL") ?? throw new("CSC_REAL_DLL not set");

var argv = args;                                   // e.g. [ "/noconfig", "@/tmp/x.rsp" ]
var log = new StringBuilder();
void Log(string s) { log.AppendLine(s); }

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

    // Scope to the intended output only: MSBuild flows CscToolPath down to project
    // REFERENCES, so without this a dependency project would be rewritten too —
    // baking mutants into an assembly the runner never swaps in (phantom survivors).
    // The CLI sets CSC_MUT_ONLY=<TargetFileName>; other compilations pass through.
    var onlyOutput = Environment.GetEnvironmentVariable("CSC_MUT_ONLY");
    if (!string.IsNullOrEmpty(onlyOutput)
        && !string.Equals(parsed.OutputFileName, onlyOutput, StringComparison.OrdinalIgnoreCase))
    {
        return Passthrough(argv);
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

    var allSources = parsed.SourceFiles.Select(s => Path.GetFullPath(s.Path, baseDir)).ToList();
    var userSources = allSources.Where(IsUserSource).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Optional file-glob scope (--files, e.g. "Window*.cs" or "**/Retry/*.cs"): restrict
    // mutation to source files whose name or path matches. Complements CSC_MUT_FILTER for
    // libraries that put everything in one partial type (LINQ/Humanizer-shape) where a
    // type-prefix can't sub-scope. Comma-separated; empty = every user source.
    var fileGlobs = (Environment.GetEnvironmentVariable("CSC_MUT_FILES") ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (fileGlobs.Length > 0)
    {
        userSources = userSources.Where(p => fileGlobs.Any(g => FileGlobMatches(g, p)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    if (userSources.Count == 0)
    {
        return Passthrough(argv);
    }

    // Build a real compilation so the rewriter has a semantic model — that is the
    // whole point: operand types are KNOWN, so `x != null` is never confused with
    // `x < 0`, and string `+` is not mutated as arithmetic.
    var parseOptions = parsed.ParseOptions;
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
        .Select(r => { try { return MetadataReference.CreateFromFile(r.Reference); } catch { return null; } })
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
    // Add generator output (LoggerMessage partials etc.) so the semantic model and the
    // backstop see the same program csc will compile — see Generators for the failure mode.
    comp = Generators.Run(comp, parsed, baseDir, (CSharpParseOptions)parseOptions, Log);

    var tempDir = Path.Combine(Path.GetTempPath(), "cscmut", Path.GetRandomFileName());
    Directory.CreateDirectory(tempDir);

    // Optional type filter (e.g. "Polly.Retry.RetryHelper") — only mutate matching
    // declaring types. Comma-separated prefixes; empty = mutate everything. The declaring
    // type name we match against is a Roslyn display string, so a GENERIC type reads as
    // "Ns.Chunk<TEnumerator, TSource>". Strip the type-parameter list from both sides
    // before comparing so the natural bare filter ("Ns.Chunk") matches a generic type —
    // otherwise whole libraries of generic structs (LINQ operators, etc.) are unfilterable.
    var filters = (Environment.GetEnvironmentVariable("CSC_MUT_FILTER") ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(StripGenerics).ToArray();
    Func<string, bool> typeMatches = filters.Length == 0
        ? _ => true
        : t => { var b = StripGenerics(t); return filters.Any(f => b == f || b.StartsWith(f + ".", StringComparison.Ordinal)); };
    var numericLiterals = Environment.GetEnvironmentVariable("CSC_MUT_NUMERIC") == "1";
    // Emit the per-element mutants of large static data tables (scored as "data
    // coverage", not adequacy). Off by default — see docs/DATA-TABLE-MUTANTS.md.
    var dataDetail = Environment.GetEnvironmentVariable("CSC_MUT_DATA_DETAIL") == "1";

    // Wire the runtime the mutated code calls into. Default (and the CLI path): INJECT a
    // self-contained MutantContext source, so the produced assembly is standalone. Any
    // number of MutantContext copies coexist safely — they all alias the same corlib
    // state cells (see MutantContext's class doc) — so the host and the opt-in hooks just
    // use their own copies. The reference mode (CSC_MUT_RUNTIME set -> /reference a
    // shared Mutato.Runtime.dll) is kept as an escape hatch; the CLI no longer sets it.
    // Decided up-front so the compile backstop can resolve MutantContext.Sel too.
    var runtimeDll = Environment.GetEnvironmentVariable("CSC_MUT_RUNTIME");
    string? injectedRuntimePath = null;
    SyntaxTree? runtimeTree = null;
    var backstopRefs = new List<MetadataReference>(refs);
    if (string.IsNullOrEmpty(runtimeDll))
    {
        injectedRuntimePath = Path.Combine(tempDir, "__MutantContext.g.cs");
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
    var testingDll = Environment.GetEnvironmentVariable("CSC_MUT_TESTING");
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
    var wrapProviders = Environment.GetEnvironmentVariable("CSC_MUT_WRAP_TIMEPROVIDER") == "1";

    var catalog = new List<Mutant>();
    var nextId = 1;

    // First pass: rewrite each user file into an in-memory mutated tree.
    var mutatedTrees = new Dictionary<string, SyntaxTree>(StringComparer.OrdinalIgnoreCase);
    foreach (var abs in userSources)
    {
        if (!pathToTree.TryGetValue(abs, out var tree))
        {
            continue;
        }

        var model = comp.GetSemanticModel(tree);
        SyntaxNode newRoot;
        if (wrapProviders)
        {
            // Dedicated TimeProvider auto-wrap pass (no mutation): install the cooperative
            // budget guard into the assembly without editing its source.
            var w = new TimeProviderWrapper(model);
            newRoot = w.Visit(tree.GetRoot())!;
            if (w.Count == 0)
            {
                continue;   // nothing flowed into a TimeProvider slot in this file
            }

            Log($"[csc-mutato] wrapped {w.Count} TimeProvider site(s) in {Path.GetFileName(abs)}");
        }
        else
        {
            var rewriter = new SchemataRewriter(model, abs, () => nextId++, catalog, typeMatches, numericLiterals, dataDetail);
            newRoot = rewriter.Visit(tree.GetRoot());
            if (newRoot.ToFullString() == tree.ToString())
            {
                continue;   // untouched
            }
            // Second pass: weave loop/recursion guards into the mutated methods (parity
            // with the retired IL weave's hazard hardening). Keys off the Sel() markers so
            // only scopes that actually contain a mutation are guarded — same blast radius
            // as "woven methods", so the loop budget never fires on an un-mutated hot loop.
            if (Environment.GetEnvironmentVariable("CSC_MUT_NO_GUARDS") != "1")
            {
                newRoot = new GuardRewriter().Visit(newRoot)!;
            }
        }
        mutatedTrees[abs] = CSharpSyntaxTree.Create((CSharpSyntaxNode)newRoot, parseOptions, abs, Encoding.UTF8);
    }

    // Compile-error backstop (source analog of the ILVerify backstop): build the
    // mutated compilation, drop any mutant whose rewrite doesn't compile (return-type
    // changes, target-typing, etc), and only then hand valid sources to the real csc.
    if (mutatedTrees.Count > 0 && Environment.GetEnvironmentVariable("CSC_MUT_NO_BACKSTOP") != "1")
    {
        var dropped = Backstop.Prune(comp, mutatedTrees, backstopRefs, compOptions,
            runtimeTree, catalog, Log);
        if (dropped > 0)
        {
            Log($"[csc-mutato] backstop dropped {dropped} uncompilable mutant(s)");
        }
    }

    // Write the cleaned mutated files.
    var rewrittenMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // original abs -> mutated abs
    foreach (var (abs, mt) in mutatedTrees)
    {
        var newText = mt.ToString();
        if (newText == File.ReadAllText(abs))
        {
            continue;   // fully pruned -> keep original
        }

        var outPath = Path.Combine(tempDir, Path.GetFileName(abs));
        if (File.Exists(outPath))
        {
            outPath = Path.Combine(tempDir, Path.GetFileNameWithoutExtension(abs) + "_" + Math.Abs(abs.GetHashCode()) + ".cs");
        }

        File.WriteAllText(outPath, newText);
        rewrittenMap[abs] = outPath;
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
            newTokens.Add(Quote(mutated));       // rewrite ONLY user-source tokens
        }
        else
        {
            newTokens.Add(rawTok);               // everything else verbatim (preserve original quoting)
        }
    }
    if (injectedRuntimePath is not null)
    {
        newTokens.Add(Quote(injectedRuntimePath));   // inject-mode: extra source file
    }
    else
    {
        newTokens.Insert(0, Quote("/reference:" + runtimeDll));   // reference-mode: real runtime
    }

    if (!string.IsNullOrEmpty(testingDll))
    {
        newTokens.Insert(0, Quote("/reference:" + testingDll));   // wrap-mode: TimeProvider adapter
    }

    // The mutated target never needs to satisfy warnings — and warnaserror/nullable
    // projects would otherwise fail on schemata-shaped code the backstop (which judges
    // real errors only, see Backstop.Prune) deliberately let through. Appended last so
    // these win over any earlier /warn or /warnaserror tokens from the original rsp.
    newTokens.Add("/warn:0");
    newTokens.Add("/warnaserror-");

    // /warn:0 only governs COMPILER warnings; third-party ANALYZER diagnostics (CAxxxx,
    // MAxxxx, IDExxxx, xUnit…) keep their own effective severity. And because the rewritten
    // sources live under tempDir — OUTSIDE the project tree — the project's path-scoped
    // .editorconfig (which may set/suppress those severities) no longer matches them, so an
    // analyzer can fire at its descriptor default and FAIL the instrument build on machine-
    // rewritten code the user's real build never flags (SuperLinq: Meziantou MA0037 on a
    // guard-wrapped empty statement, despite `MA0037.severity = none` in .editorconfig). The
    // mutated assembly only has to compile to valid IL and run; analyzer style/quality
    // feedback on rewritten code is meaningless, and the backstop already judges REAL
    // compiler errors. A global AnalyzerConfig disables all analyzer DIAGNOSTICS — source
    // GENERATORS still run (they aren't gated by diagnostic severity), so generated symbols
    // the compile depends on are unaffected.
    var globalCfg = Path.Combine(tempDir, "cscmut.globalconfig");
    File.WriteAllText(globalCfg, "is_global = true\ndotnet_analyzer_diagnostic.severity = none\n");
    newTokens.Add(Quote("/analyzerconfig:" + globalCfg));

    var newRsp = Path.Combine(tempDir, "mutated.rsp");
    File.WriteAllText(newRsp, string.Join(Environment.NewLine, newTokens), new UTF8Encoding(false));

    // Emit the mutant catalog. CSC_MUT_CATALOG wins (CLI integration); else next to
    // the compiler output. In reference-mode the CLI passes an ABSOLUTE catalog path.
    var outDll = parsed.OutputFileName is { } o ? Path.GetFullPath(Path.Combine(parsed.OutputDirectory, o)) : null;
    var catPath = Environment.GetEnvironmentVariable("CSC_MUT_CATALOG")
        ?? (outDll is not null ? Path.ChangeExtension(outDll, ".mutants.json") : null);
    if (catPath is not null)
    {
        File.WriteAllText(catPath, JsonSerializer.Serialize(catalog, new JsonSerializerOptions { WriteIndented = true }));
        Log($"[csc-mutato] {catalog.Count} mutants -> {catPath}");
    }

    Log($"[csc-mutato] rsp={newRsp}");
    // Invoke the real csc with the rewritten response file.
    var newArgv = argv.Select(a => a == rspToken ? "@" + newRsp : a).ToArray();
    var code = Passthrough(newArgv);

    Log($"[csc-mutato] rewrote {rewrittenMap.Count} files, {catalog.Count} mutants, real csc exit={code}");
    return code;
}
catch (Exception ex)
{
    // NEVER break the build: on any wrapper failure, compile the ORIGINAL sources.
    Log($"[csc-mutato] ERROR {ex}");
    return Passthrough(argv);
}
finally
{
    var logFile = Environment.GetEnvironmentVariable("CSC_MUT_LOG");
    if (logFile is not null)
    {
        File.AppendAllText(logFile, log.ToString());
    }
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
    catch { return null; }
}

static string Quote(string s) => "\"" + s + "\"";

// Remove every angle-bracket type-parameter/argument group from a type display string so
// generic names match a bare filter: "Ns.Chunk<TEnumerator, TSource>" -> "Ns.Chunk",
// "Outer<T>.Inner<U>" -> "Outer.Inner". Depth-counted to survive nested generics.
static string StripGenerics(string s)
{
    if (s.IndexOf('<') < 0) return s;
    var sb = new System.Text.StringBuilder(s.Length);
    int depth = 0;
    foreach (var c in s)
    {
        if (c == '<') depth++;
        else if (c == '>') { if (depth > 0) depth--; }
        else if (depth == 0) sb.Append(c);
    }
    return sb.ToString();
}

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
