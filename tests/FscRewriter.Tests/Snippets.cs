using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Mutato;

namespace FscRewriter.Tests;

internal static class CatalogSymbol
{
    extension(CatalogMutant m)
    {
        /// <summary>The original operator token ("+", "&amp;&amp;", …) or literal from the
        /// "a  ->  b" symbol. Split on the LAST delimiter: a String literal on the left can
        /// itself contain "  ->  ", but the replacement on the right never does.</summary>
        public string Op => m.Symbol[..m.Symbol.LastIndexOf("  ->  ", StringComparison.Ordinal)];

        public string To => m.Symbol[(m.Symbol.LastIndexOf("  ->  ", StringComparison.Ordinal) + 6)..];
    }
}

/// <summary>
/// One snippet run through the real F# rewrite core: mutant catalog, the pristine and
/// mutated dlls (both emitted by the REAL fsc — the mutated one via the argv
/// RewriteCore.Run returned, parse gate + backstop included), and the rewrite log.
/// Assertions key on the catalog columns, never on console text.
/// </summary>
internal sealed record FsRecoveryLoss(string Reason, int Dropped, bool Reverted, string Diagnostic);

internal sealed record FsRecoveryFile(string File, int Collected, int Kept, FsRecoveryLoss[] Losses);

/// <summary>The recovery sidecar — what the run collected against what it kept, which gate took
/// the difference, and what collection left out on purpose.</summary>
internal sealed record FsRecovery(
    string Outcome,
    string Reason,
    int Collected,
    int Kept,
    FsRecoveryFile[] Files,
    RecoveryExclusion[]? Excluded = null)
{
    /// <summary>How many sites of <paramref name="kind"/> <paramref name="reason"/> left out; 0 for none.</summary>
    public int ExcludedCount(string reason, string kind) =>
        (Excluded ?? []).Where(x => x.Reason == reason && x.Kind == kind).Sum(x => x.Count);

    public FsRecoveryFile For(string fileName) =>
        Array.Find(Files, f => Path.GetFileName(f.File) == fileName)
        ?? throw new InvalidOperationException(
            $"no recovery row for {fileName} in [{string.Join(", ", Files.Select(f => Path.GetFileName(f.File)))}]");
}

/// <summary>A catalog and the rewrite log that produced it — everything a test needs when its
/// claim is about which sites carry which mutants and nothing else. <see cref="Snippets.Collect"/>
/// returns one directly; <see cref="Rewritten"/> extends it with the dlls.</summary>
internal record Catalogued(IReadOnlyList<CatalogMutant> Catalog, IReadOnlyList<string> Log)
{
    /// <summary>The snippet's scratch directory: its rewritten sources sit in <c>mutants/</c> under it.</summary>
    public string Dir
    {
        get; init;
    } = "";

    /// <summary>The rewritten text of the snippet's own source, as the mutated compile reads it.</summary>
    public string RenderedSnippet() =>
        File.ReadAllText(Directory.EnumerateFiles(
                Path.Combine(Dir, "mutants"),
                "Snippet.fs",
                SearchOption.AllDirectories)
                .Single());

    /// <summary>The recovery sidecar the run wrote beside the catalog, or null when it wrote none.</summary>
    public FsRecovery? Recovery
    {
        get; init;
    }

    public string Dump() => string.Join("\n",
        Catalog.Select(
                m => $"  #{m.Id} {m.DeclaringType}.{m.MethodName} {m.Category} `{m.Symbol}` ({Path.GetFileName(m.File)}:{m.StartLine})")
            .Concat(Log.Select(l => $"  log: {l}")));
}

internal sealed record Rewritten(
    IReadOnlyList<CatalogMutant> Catalog,
    string PristineDll,
    string MutatedDll,
    IReadOnlyList<string> Log) : Catalogued(Catalog, Log)
{
    public Assembly LoadPristine() => Snippets.Load(PristineDll);
    public Assembly LoadMutated() => Snippets.Load(MutatedDll);
}

/// <summary>
/// Per-mutant activation through the HOST's C# runtime copy: the injected F# module in
/// the loaded snippet assembly aliases the same corlib state cells, so flipping
/// ActiveId here selects the mutant there — no reload, no env vars. Scope-disposed so
/// a failing assertion can't leak an active mutant into the next test.
/// </summary>
internal sealed class Activation : IDisposable
{
    public Activation(int id)
    {
        ExecutionGate.Enter();
        global::Mutato.MutantContext.ActiveId = id;
    }

    public void Dispose() => global::Mutato.MutantContext.ActiveId = 0;
}

internal static class Snippets
{
    /// <summary>
    /// A rewrite-log line that means a mutant was thrown away downstream of collection —
    /// the parse gate, the in-process blame front-run, or the fsc backstop. Deliberately
    /// NOT a bare "dropped" search: the per-file summary line always carries a
    /// `(dropped N, …)` tally, so the obvious substring is true even on a perfectly clean
    /// run.
    ///
    /// <para>The front-run belongs here for the same reason it belongs anywhere:
    /// most uses of this predicate are NEGATIVE — "this row is screened at collection, so
    /// nothing reached a gate" — and a type gate this list did not know about would let
    /// every one of them pass while arms were being dropped.</para>
    /// </summary>
    internal static bool IsGateDrop(string line) =>
        line.Contains("parse gate dropped") || line.Contains("backstop dropped")
        || line.Contains("blame front-run dropped") || line.Contains("reverted");

    /// <summary>Stands in for the compilation's own directory inside a snippet — see the
    /// remarks on <see cref="Rewrite"/>.</summary>
    internal const string DirToken = "$DIR$";

    private static readonly Lazy<(string Dotnet, string FscDll)> Fsc = new(FindFsc);

    // dotnet root from the runtime we're on; SDK version resolved for this repo (its
    // global.json applies), mirroring BuildTooling's csc→fsc derivation.
    private static (string, string) FindFsc()
    {
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var root = Path.GetFullPath(Path.Combine(runtimeDir, "..", "..", ".."));
        var dotnet = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var psi = new ProcessStartInfo(dotnet, "--version")
        {
            RedirectStandardOutput = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        using var p = Process.Start(psi)!;
        var version = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        var fsc = Path.Combine(root, "sdk", version, "FSharp", "fsc.dll");
        return File.Exists(fsc) ? (dotnet, fsc)
            : throw new InvalidOperationException($"fsc.dll not found for SDK {version}: {fsc}");
    }

    // The running host's shared framework plus its FSharp.Core both compile and execute
    // snippets — no reference-assembly hunt (same trick as Rewriter.Tests' TPA refs). NOT the
    // whole TPA: that also carries this host's own closure (FSharp.Compiler.Service at ~20 MB,
    // TUnit, Testing.Platform), which no snippet references and every fsc launch — the
    // pristine and mutated compiles, each backstop probe — would import, at ~45% more CPU per
    // compile. FSharp.Core comes from the host so the snippet binds to the copy already loaded.
    private static readonly string[] Tpa = SnippetRefs();

    private static string[] SnippetRefs()
    {
        var framework = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(p => Path.GetDirectoryName(p) == framework || Path.GetFileName(p) == "FSharp.Core.dll")
            .ToArray();
    }

    /// <summary>
    /// The in-process analog of an fsc-mutato invocation: emit the pristine dll with the
    /// real fsc (must compile — a broken snippet is a broken test), run RewriteCore.Run
    /// over the same argv (parse gate + backstop run for real, spawning their own fsc
    /// probes), then emit the mutated dll from the returned argv.
    /// </summary>
    /// <param name="signature">
    /// Optional `Snippet.fsi`, placed immediately before the implementation in argv exactly
    /// as MSBuild orders a signature/implementation pair. fsc pairs the two by directory +
    /// basename, so this is what exercises the mirroring in <c>buildArgv</c>.
    /// </param>
    /// <param name="extraSources">
    /// Additional source files compiled BEFORE `Snippet.fs` (F# compile order — an extra
    /// module cannot reference the snippet). What multi-file scoping tests key on.
    /// </param>
    /// <remarks>
    /// Every source — the snippet, its signature, and every extra — may spell
    /// <see cref="DirToken"/> where it needs the compilation's own directory, forward slashes
    /// and all. One fixture needs it: a <c>#line</c> redirect can
    /// only land on a SIBLING source if it names that source by the same absolute path the
    /// argv carries, since a relative name resolves against the compiler's working directory —
    /// which is the test host's bin folder here, and on macOS not even spelled the same as the
    /// temp directory (`/private/var/…` against `/var/…`).
    /// </remarks>
    /// <param name="typedTier">
    /// The opt-in typed tier (what <c>MUTATO_FSHARP_TYPES=1</c> turns on in the wrapper). A
    /// parameter, not the env var, so a typed test cannot leak the tier into a concurrent one.
    /// </param>
    /// <param name="debugInfo">
    /// Compile every step as a Debug build does (<c>--debug:portable --optimize-</c>) instead of
    /// without debug info.
    /// </param>
    internal static Rewritten Rewrite(string source, string typeFilter = "", string? signature = null,
        string gatedOps = "", string fileGlobs = "", bool typedTier = false, string excludeFileGlobs = "",
        bool includeGenerated = false, bool debugInfo = false, params (string Name, string Source)[] extraSources)
    {
        // The prefix carries a SPACE on purpose: every snippet then compiles, probes and
        // backstops out of a spaced directory, which is what `C:\Users\First Last\…` and
        // `C:\Program Files\…` look like on Windows. Locks the rsp contract in place.
        var dir = TempDirs.Create("fsrw tests ");
        var baseArgs = BaseArgs(dir, source, signature, extraSources, debugInfo);
        var (dotnet, fscDll) = Fsc.Value;

        var pristineDll = Path.Combine(dir, "pristine.dll");
        Compile(dotnet, fscDll, dir, "pristine.rsp", [$"-o:{pristineDll}", .. baseArgs],
            "pristine snippet failed to compile");

        var log = new List<string>();
        var catalogPath = Path.Combine(dir, "catalog.json");
        var mutatedDll = Path.Combine(dir, "mutated.dll");
        var mutArgv = global::Mutato.FscWrapper.RewriteCore.Run(
            [$"-o:{mutatedDll}", .. baseArgs],
            Directory.CreateDirectory(Path.Combine(dir, "rw")).FullName,
            catalogPath, dotnet, fscDll,
            onlyFileName: "", typeFilter: typeFilter, fileGlobs: fileGlobs, excludeFileGlobs: excludeFileGlobs,
            includeGenerated: includeGenerated, gatedOps: gatedOps, noBackstop: false,
            typedTier: typedTier, log.Add);
        Compile(dotnet, fscDll, dir, "mutated.rsp", mutArgv,
            "mutated snippet failed to compile — the backstop let an invalid schemata through");

        var catalog = !File.Exists(catalogPath) ? (IReadOnlyList<CatalogMutant>)[] : MutantCatalog.Read(catalogPath);
        var recoveryPath = catalogPath + ".recovery";
        var recovery = !File.Exists(recoveryPath) ? null
            : JsonSerializer.Deserialize<FsRecovery>(File.ReadAllText(recoveryPath));
        return new Rewritten(catalog, pristineDll, mutatedDll, log) { Dir = dir, Recovery = recovery };
    }

    /// <summary>
    /// What collection offers for one snippet, with no compiler anywhere in the loop: the same
    /// <c>RewriteCore.Run</c> over the same argv as <see cref="Rewrite"/>, but with the backstop
    /// off (what <c>MUTATO_NO_BACKSTOP=1</c> does in the wrapper), and with no pristine or
    /// mutated compile around it. The in-process parse, collection, splice and parse gate all
    /// still run; the blame front-run and every fsc probe do not.
    /// </summary>
    /// <remarks>
    /// <para>For a test whose claim is about COLLECTION: which sites carry which arms, what a
    /// carve-out, a gate, a type filter or a file scope leaves out. Such a claim is stronger
    /// here than through <see cref="Rewrite"/>, where the backstop silently drops an arm that
    /// collection should have screened, so "screened at collection, not left to the backstop"
    /// can only fail here.</para>
    /// <para>A test that claims an arm COMPILES, runs, or survives the gates belongs on
    /// <see cref="Rewrite"/>, because the F# front-end proves validity by compiling, never by a
    /// semantic model.</para>
    /// <para>Nothing compiles the pristine snippet, so a snippet that does not parse is
    /// rejected here instead: an unparsed file is left unmutated, and every "this is not
    /// offered" assertion against it would pass vacuously. A type error in the snippet is not
    /// caught, and does not matter to untyped collection, which reads syntax only.</para>
    /// </remarks>
    internal static Catalogued Collect(string source, string typeFilter = "", string gatedOps = "",
        string fileGlobs = "", string excludeFileGlobs = "", bool includeGenerated = false, string? signature = null,
        params (string Name, string Source)[] extraSources)
    {
        var dir = TempDirs.Create("fsrw collect ");
        var log = new List<string>();
        var catalogPath = Path.Combine(dir, "catalog.json");
        global::Mutato.FscWrapper.RewriteCore.Run(
            [$"-o:{Path.Combine(dir, "collected.dll")}", .. BaseArgs(dir, source, signature, extraSources)],
            Directory.CreateDirectory(Path.Combine(dir, "rw")).FullName,
            catalogPath, hostExe: "", realFscDll: "",
            onlyFileName: "", typeFilter: typeFilter, fileGlobs: fileGlobs, excludeFileGlobs: excludeFileGlobs,
            includeGenerated: includeGenerated, gatedOps: gatedOps, noBackstop: true,
            typedTier: false, log.Add);

        var unparsed = log.Where(l => l.Contains("parse errors, left unmutated")).ToList();
        if (unparsed.Count > 0)
        {
            throw new InvalidOperationException(
                $"snippet does not parse, so nothing was collected from it:\n{string.Join("\n", unparsed)}");
        }

        var catalog = !File.Exists(catalogPath) ? (IReadOnlyList<CatalogMutant>)[] : MutantCatalog.Read(catalogPath);
        var recoveryPath = catalogPath + ".recovery";
        var recovery = !File.Exists(recoveryPath) ? null
            : JsonSerializer.Deserialize<FsRecovery>(File.ReadAllText(recoveryPath));
        return new Catalogued(catalog, log) { Dir = dir, Recovery = recovery };
    }

    /// <summary>
    /// Writes the snippet, its signature and its extra sources into <paramref name="dir"/> in
    /// F# compile order, and returns the argv every compile of them shares (no <c>-o:</c>).
    /// </summary>
    private static List<string> BaseArgs(string dir, string source, string? signature,
        (string Name, string Source)[] extraSources, bool debugInfo = false)
    {
        // Forward slashes because the substitution lands inside an F# string literal, where a
        // Windows separator would read as an escape. Both compilers normalise them back.
        var dirText = dir.Replace('\\', '/');
        var src = Path.Combine(dir, "Snippet.fs");
        File.WriteAllText(src, source.Replace(DirToken, dirText));

        var sources = new List<string>();
        foreach (var (name, text) in extraSources)
        {
            var extra = Path.Combine(dir, name);
            File.WriteAllText(extra, text.Replace(DirToken, dirText));
            sources.Add(extra);
        }

        if (signature is not null)
        {
            var sig = Path.Combine(dir, "Snippet.fsi");
            File.WriteAllText(sig, signature.Replace(DirToken, dirText));
            sources.Add(sig);
        }

        sources.Add(src);

        // Debug info is what a Debug or Release build asks for, and it changes the IL fsc emits around a schema.
        List<string> baseArgs = debugInfo
            ? ["--target:library", "--targetprofile:netcore", "--noframework", "--debug:portable", "--optimize-"]
            : ["--target:library", "--targetprofile:netcore", "--noframework", "--debug-"];
        baseArgs.AddRange(sources);
        baseArgs.AddRange(Tpa.Select(r => "-r:" + r));
        return baseArgs;
    }

    /// <summary>
    /// One snippet through the fsc-mutato BINARY, as the SDK's Fsc task would launch it —
    /// which is the only way to exercise what the wrapper does with the real compiler's
    /// exit code. <see cref="Rewrite"/> calls RewriteCore directly and so can never see it.
    /// </summary>
    internal static (int ExitCode, string Output, IReadOnlyList<string> Log, string Catalog, FsRecovery? Recovery) RunWrapper(
        string source, Dictionary<string, string>? extraEnv = null, string? fileGlobs = null,
        string? excludeFileGlobs = null, params (string Name, string Source)[] extraSources)
    {
        var dir = TempDirs.Create("fsrw wrapper ");
        var dirText = dir.Replace('\\', '/'); // see the remarks on Rewrite
        var src = Path.Combine(dir, "Snippet.fs");
        File.WriteAllText(src, source.Replace(DirToken, dirText));
        var outDll = Path.Combine(dir, "wrapped.dll");
        var logFile = Path.Combine(dir, "mutato.log");
        var catFile = Path.Combine(dir, "catalog.json");
        var (dotnet, fscDll) = Fsc.Value;

        var wrapper = Path.Combine(AppContext.BaseDirectory, "fsc-mutato.dll");
        var psi = new ProcessStartInfo(dotnet)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = dir,
        };
        psi.ArgumentList.Add(wrapper);
        psi.ArgumentList.Add($"-o:{outDll}");
        psi.ArgumentList.Add("--target:library");
        psi.ArgumentList.Add("--targetprofile:netcore");
        psi.ArgumentList.Add("--noframework");
        psi.ArgumentList.Add("--debug-");
        foreach (var r in Tpa)
        {
            psi.ArgumentList.Add("-r:" + r);
        }

        foreach (var (name, text) in extraSources)
        {
            var extra = Path.Combine(dir, name);
            File.WriteAllText(extra, text.Replace(DirToken, dirText));
            psi.ArgumentList.Add(extra);
        }

        psi.ArgumentList.Add(src);

        psi.Environment["MUTATO_DOTNET_HOST"] = dotnet;
        psi.Environment["MUTATO_REAL_FSC"] = fscDll;
        // The instrumentation payload goes through the CLI's own writer, so this replay
        // exercises the same env encoding a real run produces.
        foreach (var (k, v) in new Mutato.InstrumentationRequest
        {
            CatalogPath = catFile,
            OnlyAssembly = "wrapped.dll",
            FileGlobs = fileGlobs,
            ExcludeFileGlobs = excludeFileGlobs,
        }.ToEnvironment())
        {
            psi.Environment[k] = v;
        }

        psi.Environment["MUTATO_LOG"] = logFile;
        foreach (var (k, v) in extraEnv ?? [])
        {
            psi.Environment[k] = v;
        }

        var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        var log = File.Exists(logFile) ? File.ReadAllLines(logFile) : [];
        var catalog = File.Exists(catFile) ? File.ReadAllText(catFile) : "";
        var recoveryPath = catFile + ".recovery";
        var recovery = !File.Exists(recoveryPath) ? null
            : JsonSerializer.Deserialize<FsRecovery>(File.ReadAllText(recoveryPath));
        return (p.ExitCode, stdout.Result + stderr.Result, log, catalog, recovery);
    }

    /// <summary>The toolchain these fixtures compile with: the `dotnet` muxer of the running
    /// runtime and the `fsc.dll` of the SDK this repo pins.</summary>
    internal static (string Dotnet, string FscDll) Toolchain => Fsc.Value;

    /// <summary>The shared framework plus FSharp.Core — what every snippet compiles against.</summary>
    internal static IReadOnlyList<string> PlatformRefs => Tpa;

    internal static void Compile(
        string dotnet,
        string fscDll,
        string dir,
        string rspName,
        IEnumerable<string> args,
        string why)
    {
        var rsp = Path.Combine(dir, rspName);
        // One arg per line, VERBATIM — fsc's rsp reader takes each line as a whole argument
        // and never splits on whitespace, so a `-r:C:\Program Files\…` TPA entry needs no
        // quoting. Quoting it would BREAK it: fsc strips the outer quotes and the result no
        // longer starts with '-', so the switch is read as a bare assembly (error FS2020).
        File.WriteAllLines(rsp, args);
        var psi = new ProcessStartInfo(dotnet)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(fscDll);
        psi.ArgumentList.Add("@" + rsp);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"{why} (exit {p.ExitCode}):\n{stdout.Result}\n{stderr.Result}");
        }
    }

    internal static Assembly Load(string dll)
    {
        ExecutionGate.Enter();
        return new AssemblyLoadContext($"snippet-{Guid.NewGuid():N}", isCollectible: false)
            .LoadFromAssemblyPath(dll);
    }

    internal static object? Call(Assembly asm, string typeName, string method, object?[] args) =>
        asm.GetType(typeName, throwOnError: true)!
            .GetMethod(method, BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, args);

    /// <summary>
    /// A stand-in fsc: instant and clean for every argv, except one that lists a SPLICED copy
    /// of <paramref name="splicedFile"/> (spliced = the schemata's own
    /// <c>Mutato.MutantContext.IsActive</c> is in the text, which is what tells a rewritten source
    /// from the original a revert restores). Then it evaluates <paramref name="onSpliced"/>, an
    /// F# expression whose <c>int</c> is the exit code.
    /// </summary>
    /// <remarks>
    /// It is a real compiler process — <c>dotnet stub-fsc.dll @rsp</c>, launched through the
    /// wrapper's own <c>MUTATO_REAL_FSC</c> hook. Compiled here rather than shipped as a project
    /// because the fixtures that need it are the only things that will ever run it.
    ///
    /// <para>No deps.json is written on purpose: without one the host probes the app directory,
    /// which is how the copied FSharp.Core resolves.</para>
    /// </remarks>
    internal static string StubFsc(string splicedFile, string onSpliced)
    {
        var dir = TempDirs.Create("fsrw stub ");
        var src = Path.Combine(dir, "StubFsc.fs");
        File.WriteAllText(src, $$"""
            module Mutato.Tests.StubFsc

            open System.IO
            open System.Threading

            [<EntryPoint>]
            let main argv =
                let lines =
                    argv |> Array.collect (fun (a: string) ->
                        if a.StartsWith "@" then File.ReadAllLines(a.Substring 1) else [| a |])
                let isSpliced (l: string) =
                    not (l.StartsWith "-")
                    && Path.GetFileName l = "{{splicedFile}}"
                    && (try (File.ReadAllText l).Contains "Mutato.MutantContext.IsActive" with _ -> false)
                if Array.exists isSpliced lines then {{onSpliced}} else 0
            """);

        var (dotnet, fscDll) = Toolchain;
        var dll = Path.Combine(dir, "stub-fsc.dll");
        Compile(dotnet, fscDll, dir, "stub.rsp",
            ["--target:exe", "--targetprofile:netcore", "--noframework", "--debug-", $"-o:{dll}", src,
             .. PlatformRefs.Select(p => "-r:" + p)],
            "the stub fsc failed to compile");

        var runtimeDir = new DirectoryInfo(Path.GetDirectoryName(typeof(object).Assembly.Location)!);
        File.WriteAllText(Path.ChangeExtension(dll, ".runtimeconfig.json"), """
            {"runtimeOptions":{"tfm":"$TFM$","rollForward":"latestMinor","framework":{"name":"Microsoft.NETCore.App","version":"$VER$"}}}
            """.Replace(
            "$TFM$",
            $"net{Environment.Version.Major}.0").Replace("$VER$", runtimeDir.Name));
        var fsharpCore = PlatformRefs.First(p => Path.GetFileName(p) == "FSharp.Core.dll");
        File.Copy(fsharpCore, Path.Combine(dir, "FSharp.Core.dll"), overwrite: true);
        return dll;
    }
}
