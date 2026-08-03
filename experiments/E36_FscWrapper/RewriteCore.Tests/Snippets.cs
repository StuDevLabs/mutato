using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

namespace RewriteCore.Tests;

internal sealed record FsMutant(int Id, string File, int Line, int Col, string Op, string To);

/// <summary>
/// One snippet run through the real F# rewrite core: mutant catalog, the pristine and
/// mutated dlls (both emitted by the REAL fsc — the mutated one via the argv
/// RewriteCore.Run returned, backstop included), and the rewrite log. Assertions key
/// on the catalog's operator/replacement pairs, never on console text.
/// </summary>
internal sealed record Rewritten(
    IReadOnlyList<FsMutant> Catalog,
    string PristineDll,
    string MutatedDll,
    IReadOnlyList<string> Log)
{
    public string Dump() => string.Join("\n",
        Catalog.Select(m => $"  #{m.Id} {Path.GetFileName(m.File)}:{m.Line},{m.Col} `{m.Op}` -> `{m.To}`")
        .Concat(Log.Select(l => $"  log: {l}")));

    public Assembly LoadPristine() => Snippets.Load(PristineDll);

    /// <summary>
    /// Load the mutated assembly in a fresh ALC with the given mutant selected. The
    /// injected runtime reads MUTATO_ACTIVE at module init, so init is forced (via the
    /// internal MutantControl type) while the env var is still set — each load gets an
    /// isolated static-state copy, which is what makes per-mutant activation work
    /// in-process at all.
    /// </summary>
    public Assembly LoadMutated(int activeId = 0)
    {
        Environment.SetEnvironmentVariable("MUTATO_ACTIVE", activeId == 0 ? null : activeId.ToString());
        try
        {
            var asm = Snippets.Load(MutatedDll);
            var mc = asm.GetType("Mutato.FSharp.MutantControl", throwOnError: activeId != 0);
            mc?.GetMethod("IsActive", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!
               .Invoke(null, [0]);
            return asm;
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUTATO_ACTIVE", null);
        }
    }
}

internal static class Snippets
{
    /// <summary>Env-var activation is process-global — activation-style tests share this group.</summary>
    public const string NotInParallelGroup = "mutato-active-env";

    private static readonly Lazy<(string Dotnet, string FscDll)> Fsc = new(FindFsc);

    // dotnet root from the runtime we're on; SDK version resolved for this repo (its
    // global.json applies), mirroring the wrapper's FSC_REAL_DLL contract.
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

    // The running host's assembly closure both compiles and executes snippets —
    // no reference-assembly hunt (same trick as the C# harness's TPA refs). It
    // includes FSharp.Core because the rewrite core is an F# project reference.
    private static readonly string[] Tpa =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// The in-process analog of an fsc-mutato invocation: emit the pristine dll with the
    /// real fsc (must compile — a broken snippet is a broken test), run RewriteCore.Run
    /// over the same argv (parse gate + backstop run for real, spawning their own fsc
    /// probes), then emit the mutated dll from the returned argv.
    /// </summary>
    internal static Rewritten Rewrite(string source)
    {
        var dir = Directory.CreateTempSubdirectory("fsrw-tests-").FullName;
        var src = Path.Combine(dir, "Snippet.fs");
        File.WriteAllText(src, source);

        var baseArgs = new List<string> { "--target:library", "--targetprofile:netcore", "--noframework", "--debug-", src };
        baseArgs.AddRange(Tpa.Select(r => "-r:" + r));
        var (dotnet, fscDll) = Fsc.Value;

        var pristineDll = Path.Combine(dir, "pristine.dll");
        Compile(dotnet, fscDll, dir, "pristine.rsp", [$"-o:{pristineDll}", .. baseArgs],
            "pristine snippet failed to compile");

        var log = new List<string>();
        var catalogPath = Path.Combine(dir, "catalog.jsonl");
        var mutatedDll = Path.Combine(dir, "mutated.dll");
        var mutArgv = Mutato.FscRewrite.RewriteCore.Run(
            [$"-o:{mutatedDll}", .. baseArgs],
            Directory.CreateDirectory(Path.Combine(dir, "rw")).FullName,
            catalogPath, dotnet, fscDll, only: "", log.Add);
        Compile(dotnet, fscDll, dir, "mutated.rsp", mutArgv,
            "mutated snippet failed to compile — the backstop let an invalid schemata through");

        var catalog = !File.Exists(catalogPath) ? []
            : File.ReadAllLines(catalogPath).Where(l => l.Length > 0).Select(l =>
              {
                  using var d = JsonDocument.Parse(l);
                  var r = d.RootElement;
                  return new FsMutant(
                      r.GetProperty("id").GetInt32(), r.GetProperty("file").GetString()!,
                      r.GetProperty("line").GetInt32(), r.GetProperty("col").GetInt32(),
                      r.GetProperty("op").GetString()!, r.GetProperty("to").GetString()!);
              }).ToList();
        return new Rewritten(catalog, pristineDll, mutatedDll, log);
    }

    private static void Compile(string dotnet, string fscDll, string dir, string rspName, IEnumerable<string> args, string why)
    {
        var rsp = Path.Combine(dir, rspName);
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

    internal static Assembly Load(string dll) =>
        new AssemblyLoadContext($"snippet-{Guid.NewGuid():N}", isCollectible: false)
            .LoadFromAssemblyPath(dll);

    internal static object? Call(Assembly asm, string typeName, string method, object?[] args) =>
        asm.GetType(typeName, throwOnError: true)!
           .GetMethod(method, BindingFlags.Public | BindingFlags.Static)!
           .Invoke(null, args);
}
