using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mutato;

namespace Mutato.Cli;

// MSBuild + csc plumbing for the mutate pipeline: locate the running SDK's real csc,
// resolve the bundled csc-mutato wrapper, read project properties, and drive plain /
// instrumented builds. Instrumentation runs the target project's compile through
// csc-mutato — a type-aware Roslyn schemata rewrite, so the real compiler emits the
// mutants and the IL is valid by construction — and returns the emitted mutant catalog.
public sealed class BuildTooling
{
    readonly string dotnet;
    readonly string cscDll;
    readonly string wrapperExe;
    readonly bool numericLiterals;
    readonly bool dataDetail;

    public BuildTooling(string? wrapperOverride, bool numericLiterals, bool dataDetail)
    {
        (dotnet, cscDll) = FindCsc();
        wrapperExe = ResolveWrapper(wrapperOverride);
        this.numericLiterals = numericLiterals;
        this.dataDetail = dataDetail;
    }

    static void Say(string s) => Console.WriteLine(s);

    // Instrumentation: build the target project through the csc wrapper, which does a
    // type-aware Roslyn schemata rewrite and emits a mutant catalog. The produced
    // assembly references the real Mutato.Runtime (shared ActiveId/Hit state), so the
    // coverage / warm / cold / report pipeline all key off the same mutant ids.
    public IReadOnlyList<Mutant> InstrumentFromSource(string proj, string projTf, string? typeFilter, string outTarget, string outFileName)
    {
        var catFile = Path.GetTempFileName();
        Say($"  source-rewrite: building {Path.GetFileName(proj)} ({projTf}) via csc-mutato …");
        var bsw = Stopwatch.StartNew();
        var env = new Dictionary<string, string>
        {
            ["CSC_MUT_CATALOG"] = catFile,
            // Scope the rewrite to the target assembly — MSBuild flows CscToolPath to
            // dependency projects too, and their mutants would be phantoms (baked into
            // assemblies the runner never swaps in).
            ["CSC_MUT_ONLY"] = outFileName,
        };
        if (typeFilter is not null)
        {
            env["CSC_MUT_FILTER"] = typeFilter;
        }

        if (numericLiterals)
        {
            env["CSC_MUT_NUMERIC"] = "1";
        }

        if (dataDetail)
        {
            env["CSC_MUT_DATA_DETAIL"] = "1";
        }

        BuildViaWrapper(proj, projTf, env, noIncremental: true);

        // Copy the freshly-built instrumented assembly over the test dir's copy.
        var built = GetProp(proj, projTf, "TargetPath");
        File.Copy(built, outTarget, overwrite: true);
        var builtPdb = Path.ChangeExtension(built, ".pdb");
        if (File.Exists(builtPdb))
        {
            File.Copy(builtPdb, Path.ChangeExtension(outTarget, ".pdb"), overwrite: true);
        }

        Say($"  instrumented in {bsw.Elapsed.TotalSeconds:F1}s -> {Path.GetFileName(outTarget)}");

        return LoadCatalog(catFile);
    }

    public static IReadOnlyList<Mutant> LoadCatalog(string catFile)
    {
        var raw = JsonSerializer.Deserialize<List<WrapMutant>>(File.ReadAllText(catFile))!;
        return raw.Select(w => new Mutant
        {
            Id = w.Id,
            DeclaringType = w.DeclaringType,
            MethodName = w.MethodName,
            Operator = w.Category,
            Symbol = w.Symbol,
            Replacement = w.Replacement,
            IsData = w.Data,
            Source = new SourceInfo(w.File, w.StartLine, w.StartColumn, w.EndLine, w.EndColumn, w.LineText)
        }).ToList();
    }

    // Plain (incremental) build — used for the TEST project, which is never instrumented.
    public void Build(string proj, string projTf)
    {
        var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "build", proj, "-c", "Debug", "-f", projTf })
        {
            psi.ArgumentList.Add(a);
        }

        var bp = Process.Start(psi)!;
        var bout = bp.StandardOutput.ReadToEndAsync();
        var berr = bp.StandardError.ReadToEndAsync();
        bp.WaitForExit();
        if (bp.ExitCode != 0)
        {
            Console.Error.WriteLine(bout.Result);
            Console.Error.WriteLine(berr.Result);
            Console.Error.WriteLine($"build failed: {proj}");
            Environment.Exit(1);
        }
    }

    // One MSBuild invocation with csc redirected through csc-mutato. The wrapper's
    // behaviour (mutate / passthrough) is controlled entirely by env vars.
    // noIncremental forces every project in the graph to recompile — needed when
    // building the TARGET project alone (its up-to-date obj would skip Csc and yield
    // no mutants); the single-pass tests build instead forces just the target by
    // deleting its obj assembly, keeping the rest of the graph incremental.
    public void BuildViaWrapper(string proj, string projTf, Dictionary<string, string> extraEnv, bool noIncremental)
    {
        var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "build", proj, "-c", "Debug", "-f", projTf,
            $"/p:CscToolPath={Path.GetDirectoryName(wrapperExe)}", "/p:CscToolExe=" + Path.GetFileName(wrapperExe),
            "/p:UseSharedCompilation=false" })
        {
            psi.ArgumentList.Add(a);
        }

        if (noIncremental)
        {
            psi.ArgumentList.Add("--no-incremental");
        }

        psi.Environment["CSC_REAL_HOST"] = dotnet;
        psi.Environment["CSC_REAL_DLL"] = cscDll;
        // No CSC_MUT_RUNTIME: with it unset the wrapper INJECTS the runtime source into the
        // target (self-contained) rather than /reference-ing a shared Mutato.Runtime.dll.
        foreach (var (k, v) in extraEnv)
        {
            psi.Environment[k] = v;
        }

        var bp = Process.Start(psi)!;
        var bout = bp.StandardOutput.ReadToEndAsync();
        var berr = bp.StandardError.ReadToEndAsync();
        bp.WaitForExit();
        if (bp.ExitCode != 0)
        {
            Console.Error.WriteLine(bout.Result);
            Console.Error.WriteLine(berr.Result);
            Console.Error.WriteLine($"build failed: {proj}");
            Environment.Exit(1);
        }
    }

    // A project's TFMs: TargetFramework (single) or TargetFrameworks (multi).
    public string[] DetectTfms(string proj)
    {
        var one = GetProp(proj, null, "TargetFramework");
        if (one.Length > 0)
        {
            return [one];
        }

        var many = GetProp(proj, null, "TargetFrameworks")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (many.Length == 0)
        {
            Console.Error.WriteLine($"could not detect a TargetFramework for {proj}");
            Environment.Exit(1);
        }
        return many;
    }

    // Pick which TFM to build: match the test assembly's runtime major when known,
    // else the newest modern (netN.M) entry, else the first.
    public string PickTf(string[] tfms, string? testsDll)
    {
        if (tfms.Length == 1)
        {
            return tfms[0];
        }

        static (int, int)? Ver(string tfm)
        {
            var m = Regex.Match(tfm, @"^net(\d+)\.(\d+)$");
            return m.Success ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : null;
        }

        // The warm host loads the test assembly AND the instrumented target IN-PROCESS on
        // THIS runtime (mutato is spawned as `dotnet exec Mutato.Cli.dll --worker`). A runtime
        // cannot load an assembly built for a newer major (net10 can't resolve net11's
        // System.Runtime). So never pick a TFM whose major exceeds the host runtime major —
        // e.g. a net11-preview SDK is installed but the picked TFM must stay <= net10.
        var hostMajor = Environment.Version.Major;
        var loadable = tfms.Where(t => Ver(t) is { } v && v.Item1 <= hostMajor).ToArray();
        if (loadable.Length > 0 && loadable.Length != tfms.Count(t => Ver(t) is not null))
        {
            var dropped = tfms.Where(t => Ver(t) is { } v && v.Item1 > hostMajor);
            Say($"  ! skipping TFM(s) newer than the net{hostMajor} host runtime: {string.Join(", ", dropped)}");
        }
        var pool = loadable.Length > 0 ? loadable : tfms;

        if (testsDll is not null && Path.ChangeExtension(testsDll, ".runtimeconfig.json") is { } rc && File.Exists(rc))
        {
            try
            {
                var ro = JsonNode.Parse(File.ReadAllText(rc))?["runtimeOptions"];
                var ver = ro?["framework"]?["version"]?.GetValue<string>()
                    ?? ro?["frameworks"]?[0]?["version"]?.GetValue<string>();
                if (ver is not null && int.TryParse(ver.Split('.')[0], out var major)
                    && pool.Where(t => Ver(t)?.Item1 == major).OrderBy(Ver).LastOrDefault() is { } match)
                {
                    return match;
                }
            }
            catch { /* fall through to newest */ }
        }

        return pool.Where(t => Ver(t) is not null).OrderBy(Ver).LastOrDefault() ?? pool[0];
    }

    public string GetProp(string proj, string? projTf, string name)
    {
        var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[] { "msbuild", proj, $"-getProperty:{name}", "-p:Configuration=Debug", "-nologo" })
        {
            psi.ArgumentList.Add(a);
        }

        if (projTf is not null)
        {
            psi.ArgumentList.Add($"-p:TargetFramework={projTf}");
        }

        var p = Process.Start(psi)!;
        var outp = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        return outp;
    }

    // Several properties in ONE msbuild evaluation (~1s each, so batching matters).
    // With multiple -getProperty names msbuild prints JSON: {"Properties":{"A":"…"}}.
    public string[] GetProps(string proj, string? projTf, params string[] names)
    {
        var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[] { "msbuild", proj, $"-getProperty:{string.Join(',', names)}", "-p:Configuration=Debug", "-nologo" })
        {
            psi.ArgumentList.Add(a);
        }

        if (projTf is not null)
        {
            psi.ArgumentList.Add($"-p:TargetFramework={projTf}");
        }

        var p = Process.Start(psi)!;
        var outp = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        var props = JsonNode.Parse(outp)?["Properties"];
        return names.Select(n => props?[n]?.GetValue<string>() ?? "").ToArray();
    }

    // The csc-mutato wrapper ships beside the CLI (a project reference drops the apphost +
    // runtimeconfig into our output dir); --wrapper overrides for development.
    static string ResolveWrapper(string? overridePath)
    {
        var exe = OperatingSystem.IsWindows() ? "csc-mutato.exe" : "csc-mutato";
        var p = overridePath is null ? Path.Combine(AppContext.BaseDirectory, exe)
            : Directory.Exists(overridePath) ? Path.Combine(overridePath, exe) : overridePath;
        if (!File.Exists(p))
        {
            Console.Error.WriteLine($"csc-mutato not found: {p}");
            Environment.Exit(1);
        }
        return p;
    }

    // Locate the running SDK's real csc: <dotnet root>/sdk/<newest>/Roslyn/bincore/csc.dll.
    static (string dotnet, string cscDll) FindCsc()
    {
        var roots = new[] { Environment.GetEnvironmentVariable("DOTNET_ROOT"), "/usr/local/share/dotnet", "/usr/share/dotnet" }
            .Where(r => r is not null && Directory.Exists(r)).Select(r => r!);
        foreach (var root in roots)
        {
            var sdks = Path.Combine(root, "sdk");
            if (!Directory.Exists(sdks))
            {
                continue;
            }

            var csc = Directory.GetDirectories(sdks)
                .OrderBy(d => Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : new Version(0, 0))
                .Select(d => Path.Combine(d, "Roslyn", "bincore", "csc.dll")).LastOrDefault(File.Exists);
            var dn = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (csc is not null && File.Exists(dn))
            {
                return (dn, csc);
            }
        }
        throw new InvalidOperationException("could not locate real csc.dll under the .NET SDK");
    }
}

record WrapMutant(int Id, string DeclaringType, string MethodName, string Category, string Symbol, string Replacement,
    string File, int StartLine, int StartColumn, int EndLine, int EndColumn, string LineText, bool Data = false);
