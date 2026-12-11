using System.Diagnostics;
using System.Text.Json;
using Mutato.Cli.Infra;
using Mutato.Cli.Run;
using Mutato.Cli.Setup;

namespace Mutato.Cli.Commands;

/// <summary>
/// `mutato doctor`: checks a repo's test projects for what makes mutation testing slow or untrustworthy, before
/// `mutato init`. First it reads, building nothing: each test project's resolved packages (test framework and version,
/// Verify, browser and container libraries) and its test code (fixed waits, spinning, disk, processes). Then, with
/// --run (or a yes on a terminal), it runs each suite once, unmutated, through mutato's own baseline pass
/// (<see cref="Orchestrator.RunAsync"/> under --baseline-only) and reads what that pass measured: slow tests, a suite
/// that mostly waits, state that leaks into a second run. The checks themselves are <see cref="Doctor"/>.
/// </summary>
internal static class DoctorCommand
{
    public static async Task<int> RunAsync(string cwd, IReadOnlyList<string>? projects, IReadOnlyList<string>? testProjects,
        string? config, bool run, bool noRestore, bool plain, TextWriter output, TimeProvider time)
    {
        string Rel(string p) => Path.GetRelativePath(cwd, p);

        var cfg = MutationConfig.Load(config, cwd, out var configFrom, TextWriter.Null);
        var suites = SuitesToCheck(cwd, testProjects, cfg);
        if (suites.Count == 0)
        {
            Console.Error.WriteLine(
                "doctor: no test project found here; run it from the repository root, or name one with --test-project");
            return ExitCodes.NoResult;
        }

        output.WriteLine($"mutato doctor · {suites.Count} test project{(suites.Count == 1 ? "" : "s")}"
            + (configFrom is not null ? $" (from {Rel(configFrom)})" : ""));
        var counts = new int[Enum.GetValues<DoctorLevel>().Length];
        var passedBy = new List<string>();
        var named = testProjects is { Count: > 0 } || cfg.TestProjects is { Length: > 0 };
        foreach (var suite in suites)
        {
            var packages = ReadPackages(suite, noRestore, out var why);
            // Found by name alone, and its packages say it isn't a suite (an AOT smoke test, a console harness).
            if (!named && packages is not null && !Doctor.HasTestFramework(packages))
            {
                passedBy.Add(Rel(suite));
                continue;
            }
            output.WriteLine();
            output.WriteLine(Rel(suite));
            var findings = new List<DoctorFinding>();
            if (packages is not null)
            {
                findings.AddRange(Doctor.PackageFindings(packages));
            }
            else
            {
                findings.Add(new(DoctorLevel.Warn, $"packages not read: {why}",
                    noRestore ? "restore the project (dotnet restore), or drop --no-restore" : null));
            }
            findings.AddRange(Doctor.SourceFindings(SourceFiles(suite).Select(f => (Rel(f), SafeRead(f)))));
            Print(findings, output, counts);
        }

        if (passedBy.Count > 0)
        {
            output.WriteLine();
            output.WriteLine($"passed by, no test framework among their packages: {string.Join(", ", passedBy)}");
        }

        var runExit = ExitCodes.Completed;
        if (!run && Interactive(plain))
        {
            output.WriteLine();
            output.Write("Run each suite once now, unmutated, to time its tests? This builds the projects. [y/N] ");
            run = Console.ReadLine()?.Trim().ToLowerInvariant() is "y" or "yes";
        }
        if (run)
        {
            output.WriteLine();
            output.WriteLine("running each suite once, unmutated, through mutato's own baseline pass…");
            var digests = new List<BaselineDigest>();
            // Without a config or --project, the targets init would check for these suites: a suite that references
            // several projects (Foo.Core.Tests) derives none on its own.
            var checkedSuites = suites.Where(s => !passedBy.Contains(Rel(s))).ToList();
            if (configFrom is null && projects is not { Count: > 0 })
            {
                projects = ProjectDiscovery.InitLists(cwd, checkedSuites).DefaultTargets;
            }
            runExit = await Orchestrator.RunAsync(
                BaselineOptions(config, projects, testProjects, configFrom, checkedSuites, plain), time, digests.Add);
            foreach (var d in digests)
            {
                output.WriteLine();
                output.WriteLine($"{d.Suite}, timed");
                Print(Doctor.RunFindings(d), output, counts);
            }
            if (digests.Count == 0)
            {
                counts[(int)DoctorLevel.Problem]++;
                output.WriteLine("  ✗ the baseline pass didn't finish (see above), so nothing was timed");
            }
        }

        output.WriteLine();
        output.WriteLine($"{counts[(int)DoctorLevel.Problem]} problem(s), {counts[(int)DoctorLevel.Warn]} warning(s), "
            + $"{counts[(int)DoctorLevel.Note]} note(s). Advice: https://mutato.dev/docs/before-getting-started/");
        output.WriteLine(!run
            ? "next: mutato doctor --run times the suites; then " + (configFrom is null ? "mutato init" : "mutato")
            : "next: " + (configFrom is null ? "mutato init" : "mutato"));
        return counts[(int)DoctorLevel.Problem] > 0 || runExit != ExitCodes.Completed
            ? ExitCodes.NoResult
            : ExitCodes.Completed;
    }

    /// <summary>The test projects to check: those named, else the config's, else every test project here that reaches a
    /// project to mutate (as `mutato init` lists them, benchmarks and samples left out), else every test project here.
    /// </summary>
    internal static IReadOnlyList<string> SuitesToCheck(string cwd, IReadOnlyList<string>? named, MutationConfig cfg)
    {
        if (named is { Count: > 0 })
        {
            return [.. named.Select(p => Path.GetFullPath(p, cwd)).Distinct(PathCanon.Comparer)];
        }
        if (cfg.TestProjects is { Length: > 0 } configured)
        {
            return [.. configured.Select(p => Path.GetFullPath(p, cwd)).Distinct(PathCanon.Comparer)];
        }
        // Wider than init's list: a project named like a suite whose framework comes from an import discovery can't
        // follow (a shared eng/Test.targets) is still checked; one whose restored packages hold no test framework is
        // passed by later (Doctor.HasTestFramework).
        return [.. ProjectDiscovery.FindProjects(cwd)
                .Select(p => Path.GetFullPath(p))
                .Where(p => !ProjectDiscovery.IsHarnessNamed(p)
                    && (ProjectDiscovery.IsTestProject(p) || ProjectDiscovery.HasTestFramework(p)))
                .Distinct(PathCanon.Comparer)
                .Order(StringComparer.Ordinal)];
    }

    static void Print(IEnumerable<DoctorFinding> findings, TextWriter output, int[] counts)
    {
        foreach (var f in findings.OrderByDescending(f => f.Level))
        {
            counts[(int)f.Level]++;
            output.WriteLine($"  {Marker(f.Level)} {f.Message}");
            foreach (var e in f.Evidence ?? [])
            {
                output.WriteLine($"      {e}");
            }
            if (f.Fix is { } fix)
            {
                output.WriteLine($"    → {fix}");
            }
        }
    }

    static string Marker(DoctorLevel level) => level switch
    {
        DoctorLevel.Problem => "✗",
        DoctorLevel.Warn => "!",
        DoctorLevel.Note => "·",
        _ => "✓",
    };

    static bool Interactive(bool plain) =>
        !plain && !Console.IsInputRedirected && !Console.IsOutputRedirected
        && Environment.GetEnvironmentVariable("CI") is null && Environment.GetEnvironmentVariable("NO_COLOR") is null;

    /// <summary>The options for the baseline pass: the user's own project choice when they made one (flags, or the
    /// config the orchestrator reads itself), else the suites doctor checked, each with the target it derives.</summary>
    static MutateOptions BaselineOptions(string? config, IReadOnlyList<string>? projects,
        IReadOnlyList<string>? testProjects, string? configFrom, IReadOnlyList<string> suites, bool plain) =>
        new(
            Config: config,
            Project: projects is { Count: > 0 } ? [.. projects] : null,
            Tests: null,
            TestProject: testProjects is { Count: > 0 } ? [.. testProjects]
                : configFrom is null ? [.. suites] : null,
            Tf: null,
            Configuration: null,
            Filter: null,
            Files: null,
            ExcludeFiles: null,
            Since: null,
            TestClass: null,
            ExcludeTestClass: null,
            Host: null,
            Workers: null,
            Timeout: null,
            Audit: null,
            // The second unmutated pass is what tells a suite whose state carries over between runs: always make it.
            Recheck: true,
            NoRecheck: false,
            NumericLiterals: false,
            DataDetail: false,
            Gated: new HashSet<GatedOperator>(),
            IncludeGenerated: false,
            Plain: plain,
            BaselineOnly: true,
            Json: null,
            Html: null,
            NoHtml: true,
            Wrapper: null,
            SharedOutput: false,
            ThresholdBreak: null);

    /// <summary>The project's resolved packages (id → version, the highest where target frameworks differ), from its
    /// project.assets.json, restoring the project first when it has none (unless <paramref name="noRestore"/>). Null,
    /// with why, when they can't be read.</summary>
    internal static Dictionary<string, Version>? ReadPackages(string project, bool noRestore, out string why)
    {
        why = "";
        // Asked again after a restore: before one, an artifacts-layout repo (UseArtifactsOutput, set by a props file
        // restore brings in) still evaluates the default obj/ path.
        string Assets() =>
            Path.Combine(Path.GetDirectoryName(project)!, "obj", "project.assets.json") is var standard
            && !File.Exists(standard) && MsBuildProperty(project, "ProjectAssetsFile") is { Length: > 0 } elsewhere
                ? elsewhere
                : standard;

        var assets = Assets();
        if (!File.Exists(assets) && !noRestore)
        {
            if (Dotnet(["restore", project, "--verbosity", "quiet"]) is { } failed)
            {
                why = $"dotnet restore failed: {failed}";
                return null;
            }
            assets = Assets();
        }
        if (!File.Exists(assets))
        {
            why = "the project isn't restored (no project.assets.json)";
            return null;
        }
        try
        {
            return PackagesFromAssets(File.ReadAllText(assets));
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            why = $"{Path.GetFileName(assets)} unreadable: {e.Message}";
            return null;
        }
    }

    /// <summary>Every package in a project.assets.json's "libraries", id → version (prerelease and build metadata
    /// dropped; the highest where the target frameworks resolve different ones).</summary>
    internal static Dictionary<string, Version> PackagesFromAssets(string json)
    {
        var packages = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("libraries", out var libraries))
        {
            return packages;
        }
        foreach (var lib in libraries.EnumerateObject())
        {
            if (!lib.Value.TryGetProperty("type", out var type) || type.GetString() != "package")
            {
                continue;
            }
            var slash = lib.Name.IndexOf('/');
            if (slash <= 0)
            {
                continue;
            }
            var core = lib.Name[(slash + 1)..].Split('-', '+')[0];
            if (Version.TryParse(core.Contains('.') ? core : core + ".0", out var v))
            {
                var id = lib.Name[..slash];
                if (!packages.TryGetValue(id, out var prior) || v > prior)
                {
                    packages[id] = v;
                }
            }
        }
        return packages;
    }

    /// <summary>The project's own test code: its .cs and .fs files, leaving out build output, dot-folders and any
    /// folder that holds another project.</summary>
    internal static IEnumerable<string> SourceFiles(string project)
    {
        var root = Path.GetDirectoryName(project)!;
        var options = new EnumerationOptions { IgnoreInaccessible = true };
        var pending = new Stack<string>([root]);
        while (pending.TryPop(out var dir))
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", options))
            {
                if (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".fs", StringComparison.OrdinalIgnoreCase))
                {
                    yield return file;
                }
            }
            foreach (var sub in Directory.EnumerateDirectories(dir, "*", options))
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith('.') || name is "bin" or "obj"
                    || Directory.EnumerateFiles(sub, "*.*proj", options).Any())
                {
                    continue;
                }
                pending.Push(sub);
            }
        }
    }

    static string SafeRead(string file)
    {
        try
        {
            return File.ReadAllText(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    static string? MsBuildProperty(string project, string name)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in new[] { "msbuild", project, $"-getProperty:{name}", "-nologo" })
        {
            psi.ArgumentList.Add(a);
        }
        try
        {
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            p.WaitForExit();
            return p.ExitCode == 0 ? stdout.Result.Trim() : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Runs `dotnet` with <paramref name="args"/>; null on success, else the last line it printed.</summary>
    static string? Dotnet(string[] args)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }
        try
        {
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            p.WaitForExit();
            if (p.ExitCode == 0)
            {
                return null;
            }
            var said = (stderr.Result + "\n" + stdout.Result).Split('\n', StringSplitOptions.RemoveEmptyEntries
                | StringSplitOptions.TrimEntries);
            return said.LastOrDefault() ?? $"exit {p.ExitCode}";
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return e.Message;
        }
    }
}
