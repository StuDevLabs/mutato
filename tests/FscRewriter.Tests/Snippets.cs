using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

namespace FscRewriter.Tests;

internal sealed record FsMutant(
    int Id, string DeclaringType, string MethodName, string Category, string Symbol,
    string Replacement, string File, int StartLine, int StartColumn, int EndLine, int EndColumn,
    string LineText, bool Data)
{
    /// <summary>The original operator token ("+", "&amp;&amp;", …) or literal from the
    /// "a  ->  b" symbol. Split on the LAST delimiter: a String literal on the left can
    /// itself contain "  ->  ", but the replacement on the right never does.</summary>
    public string Op => Symbol[..Symbol.LastIndexOf("  ->  ", StringComparison.Ordinal)];
    public string To => Symbol[(Symbol.LastIndexOf("  ->  ", StringComparison.Ordinal) + 6)..];
}

/// <summary>
/// One snippet run through the real F# rewrite core: mutant catalog, the pristine and
/// mutated dlls (both emitted by the REAL fsc — the mutated one via the argv
/// RewriteCore.Run returned, parse gate + backstop included), and the rewrite log.
/// Assertions key on the catalog columns, never on console text.
/// </summary>
internal sealed record FsRecoveryLoss(string Reason, int Dropped, bool Reverted, string Diagnostic);

internal sealed record FsRecoveryFile(string File, int Collected, int Kept, FsRecoveryLoss[] Losses);

/// <summary>The recovery sidecar (#238) — what the run collected against what it kept, and
/// which gate took the difference.</summary>
internal sealed record FsRecovery(string Outcome, string Reason, int Collected, int Kept, FsRecoveryFile[] Files)
{
    public FsRecoveryFile For(string fileName) =>
        Array.Find(Files, f => Path.GetFileName(f.File) == fileName)
        ?? throw new InvalidOperationException(
            $"no recovery row for {fileName} in [{string.Join(", ", Files.Select(f => Path.GetFileName(f.File)))}]");
}

internal sealed record Rewritten(
    IReadOnlyList<FsMutant> Catalog,
    string PristineDll,
    string MutatedDll,
    IReadOnlyList<string> Log,
    FsRecovery? Recovery)
{
    public string Dump() => string.Join("\n",
        Catalog.Select(
                m => $"  #{m.Id} {m.DeclaringType}.{m.MethodName} {m.Category} `{m.Symbol}` ({Path.GetFileName(m.File)}:{m.StartLine})")
            .Concat(Log.Select(l => $"  log: {l}")));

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
    /// <para>The front-run (#240) belongs here for the same reason it belongs anywhere:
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
    /// basename, so this is what exercises the mirroring in <c>buildArgv</c> (#210).
    /// </param>
    /// <param name="extraSources">
    /// Additional source files compiled BEFORE `Snippet.fs` (F# compile order — an extra
    /// module cannot reference the snippet). What multi-file scoping tests (#230) key on.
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
    internal static Rewritten Rewrite(string source, string typeFilter = "", string? signature = null,
        string gatedOps = "", string fileGlobs = "", bool typedTier = false,
        params (string Name, string Source)[] extraSources)
    {
        // The prefix carries a SPACE on purpose: every snippet then compiles, probes and
        // backstops out of a spaced directory, which is what `C:\Users\First Last\…` and
        // `C:\Program Files\…` look like on Windows. Locks the rsp contract in place.
        var dir = TempDirs.Create("fsrw tests ");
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

        var baseArgs = new List<string> { "--target:library", "--targetprofile:netcore", "--noframework", "--debug-" };
        baseArgs.AddRange(sources);
        baseArgs.AddRange(Tpa.Select(r => "-r:" + r));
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
            onlyFileName: "", typeFilter: typeFilter, fileGlobs: fileGlobs, gatedOps: gatedOps, noBackstop: false,
            typedTier: typedTier, log.Add);
        Compile(dotnet, fscDll, dir, "mutated.rsp", mutArgv,
            "mutated snippet failed to compile — the backstop let an invalid schemata through");

        var catalog = !File.Exists(catalogPath) ? (IReadOnlyList<FsMutant>)[]
            : JsonSerializer.Deserialize<List<FsMutant>>(File.ReadAllText(catalogPath))!;
        var recoveryPath = catalogPath + ".recovery";
        var recovery = !File.Exists(recoveryPath) ? null
            : JsonSerializer.Deserialize<FsRecovery>(File.ReadAllText(recoveryPath));
        return new Rewritten(catalog, pristineDll, mutatedDll, log, recovery);
    }

    /// <summary>
    /// One snippet through the fsc-mutato BINARY, as the SDK's Fsc task would launch it —
    /// which is the only way to exercise what the wrapper does with the real compiler's
    /// exit code. <see cref="Rewrite"/> calls RewriteCore directly and so can never see it.
    /// </summary>
    internal static (int ExitCode, string Output, IReadOnlyList<string> Log, string Catalog, FsRecovery? Recovery) RunWrapper(
        string source, Dictionary<string, string>? extraEnv = null, string? fileGlobs = null,
        params (string Name, string Source)[] extraSources)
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
        { CatalogPath = catFile, OnlyAssembly = "wrapped.dll", FileGlobs = fileGlobs }.ToEnvironment())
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
}
