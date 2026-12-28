using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;

// The engine's test surface is subprocess orchestration over shared fixture
// directories (csc-mutato builds mutate obj state and delete obj-level assemblies to
// force recompiles) — so tests touching the SAME fixture must never overlap. That is a
// per-fixture constraint, not a global one: every class carries
// [NotInParallel("fixture:<Name>")] naming the tree(s) it mutates, classes on different
// fixtures run concurrently, and the handful of timing-sensitive tests (cold-phase
// budgets/stalls, the coverage-overhead bound) use bare [NotInParallel] to run fully
// exclusively — CPU contention would flake their wall-clock assertions. The limiter
// caps fixture-level concurrency so parallel MSBuild/mutato pipelines don't starve
// each other on CI cores.
[assembly: ParallelLimiter<Engine.Tests.EnginePipelineLimit>]

namespace Engine.Tests;

public record EnginePipelineLimit : TUnit.Core.Interfaces.IParallelLimit
{
    // Each lane is a whole build+mutato pipeline (itself multi-process). Scale to the
    // machine: ~3/4 of the cores keeps them busy without starving any single pipeline
    // (a fixed 6 thrashed Depot's 2-vCPU runner). Correctness lanes only get slower
    // under contention — every wall-clock-asserting test runs exclusively.
    public int Limit => Math.Clamp(Environment.ProcessorCount * 3 / 4, 2, 6);
}

public sealed record ProcResult(int ExitCode, string StdOut, string StdErr, bool TimedOut)
{
    public string Merged => StdOut + Environment.NewLine + StdErr;
}

/// <summary>One mutant as read back from the Stryker JSON report (the machine
/// interface the harness asserts on — never console text).</summary>
public sealed record ReportMutant(string File, int Line, string Mutato, string Replacement, string Status)
{
    public string Key => $"{File}:{Line} {Mutato} `{Replacement}`";
    public override string ToString() => $"{Key} => {Status}";
}

/// <summary>
/// Shared plumbing for the engine regression suite: locates the repo + built CLI,
/// shells out to `mutato` / `dotnet` with deterministic env (plain output, no live
/// UI, no telemetry, Verify hygiene), and parses the Stryker JSON report.
/// </summary>
public static class Harness
{
    public static readonly string RepoRoot = FindRepoRoot();
    public static readonly string FixturesRoot = Path.Combine(RepoRoot, "tests", "fixtures");
    public static readonly string MutateDll = FindMutateDll();

    private static string FindRepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Mutato.slnx")))
        {
            d = d.Parent!;
        }

        return d?.FullName ?? throw new InvalidOperationException(
            $"repo root (Mutato.slnx) not found above {AppContext.BaseDirectory}");
    }

    private static string FindMutateDll()
    {
        // The harness carries a build-order ProjectReference on Mutato.Cli, so the
        // CLI matching our own configuration is always freshly built.
        var config = typeof(Harness).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration ?? "Debug";
        foreach (var c in new[] { config, "Debug", "Release" }.Distinct())
        {
            var p = Path.Combine(RepoRoot, "src", "Mutato.Cli", "bin", c, "net10.0", "Mutato.Cli.dll");
            if (File.Exists(p))
            {
                return p;
            }
        }
        throw new InvalidOperationException(
            "Mutato.Cli.dll not found — build src/Mutato.Cli first (dotnet test does this via the project reference)");
    }

    public static string Fixture(string name) => Path.Combine(FixturesRoot, name);

    /// <summary>The version a fixture's test project references, for asserting what the run reports: most fixtures
    /// float on the latest release, so a literal in a test goes stale with every bump.</summary>
    public static string PackageVersion(string fixtureName, string testsProject, string packageId)
    {
        var csproj = Path.Combine(Fixture(fixtureName), testsProject, testsProject + ".csproj");
        return XDocument.Load(csproj)
            .Descendants("PackageReference")
            .Single(p => (string?)p.Attribute("Include") == packageId)
            .Attribute("Version")!.Value;
    }

    /// <summary>A file in the output of a mutato-driven build. mutato never emits into the
    /// project's real bin/obj — mutants there would be indistinguishable from a normal build
    /// and a later Debug pack/publish would ship them — so it redirects the whole graph into
    /// a private bin/mutato-Debug + obj/mutato tree. Tests that inspect INSTRUMENTED artifacts must
    /// look here; tests inspecting a pristine `dotnet build` still use plain bin/Debug.</summary>
    public static string Instrumented(string fixtureDir, string projectDirName, string fileName) =>
        Path.Combine(fixtureDir, projectDirName, "bin", "mutato-Debug", "net10.0", fileName);

    /// <summary>Delete every bin/obj under the fixture, so each test starts from a known
    /// cold state. (The instrument.stamp already busts a stale catalog beside an up-to-date
    /// target, but tests still want deterministic cold runs.)</summary>
    public static void CleanFixture(string name)
    {
        var root = Fixture(name);
        foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
            .Where(d => Path.GetFileName(d) is "bin" or "obj" or ".mutato")
            .OrderByDescending(d => d.Length))
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (DirectoryNotFoundException) { }
        }
    }

    /// <summary>Run the built mutato CLI against a fixture (cwd = the fixture dir, so no
    /// stray .mutato/config.json is picked up). Plain output is forced two ways
    /// (--plain + NO_COLOR) — the live UI must never engage under the harness.</summary>
    public static ProcResult Mutate(string fixtureName, params string[] args) =>
        Mutate(fixtureName, env: null, args);

    public static ProcResult Mutate(string fixtureName, IReadOnlyDictionary<string, string>? env, params string[] args)
    {
        var argv = new List<string> { "exec", MutateDll };
        argv.AddRange(args);
        if (!args.Contains("--plain"))
        {
            argv.Add("--plain");
        }
        // A run reads the history the last one wrote, and a fixture dir outlives a test run. Off unless a
        // test asks for it with its own --history, so no test depends on which tests ran before it.
        if (!args.Contains("--history") && !args.Contains("--no-history"))
        {
            argv.Add("--no-history");
        }

        return Run("dotnet", argv, Fixture(fixtureName), timeoutSec: 420, env);
    }

    public static ProcResult DotNet(string workDir, params string[] args) =>
        Run("dotnet", args, workDir, timeoutSec: 300);

    /// <param name="started">Called once the process has started, with it: for a test that acts on the run while it is
    /// under way.</param>
    public static ProcResult Run(string exe, IReadOnlyList<string> args, string workDir, int timeoutSec,
        IReadOnlyDictionary<string, string>? env = null, Action<Process>? started = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        // Deterministic, side-effect-free child runs (mirrors what the CLI sets for
        // its own workers — pristine standalone runs need the same hygiene).
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["TESTINGPLATFORM_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["DiffEngine_Disabled"] = "true";
        psi.Environment["Verify_DisableClipboard"] = "true";
        // CI runs this suite in GitHub Actions: a fixture run would write its section into the suite's own job summary,
        // and on a pull request would read the suite's own event as its pull request.
        foreach (var gitHub in (string[])[
            "GITHUB_ACTIONS",
            "GITHUB_STEP_SUMMARY",
            "ACTIONS_RUNTIME_TOKEN",
            "ACTIONS_RESULTS_URL",
            "GITHUB_EVENT_PATH",
            "GITHUB_TOKEN",
            "GH_TOKEN",
            "GITHUB_API_URL"
        ])
        {
            psi.Environment.Remove(gitHub);
        }
        foreach (var (k, v) in env ?? new Dictionary<string, string>())
        {
            psi.Environment[k] = v;
        }

        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        started?.Invoke(p);
        if (!p.WaitForExit(timeoutSec * 1000))
        {
            try
            {
                p.Kill(entireProcessTree: true);
            }
            catch { }
            p.WaitForExit(10_000);
            return new ProcResult(-1, Safe(so), Safe(se), TimedOut: true);
        }
        // WaitForExit(ms) returns at process exit; wait for the streams to drain too.
        return new ProcResult(p.ExitCode, so.Result, se.Result, TimedOut: false);

        static string Safe(Task<string> t) => t.Wait(5000) ? t.Result : "<stream not drained>";
    }

    public static JsonNode HtmlPayload(string html)
    {
        const string marker = "window.REPORT=";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        var end = start < 0 ? -1 : html.IndexOf(";</script>", start, StringComparison.Ordinal);
        if (end <= start + marker.Length)
        {
            throw new InvalidDataException("HTML report payload script block not found");
        }
        return JsonNode.Parse(html[(start + marker.Length)..end])!;
    }

    /// <summary>Flatten the Stryker JSON report to one row per mutant. File paths are
    /// reduced to file names (the report keys are absolute).</summary>
    public static List<ReportMutant> ParseReport(string jsonPath)
    {
        var root = JsonNode.Parse(File.ReadAllText(jsonPath))!;
        var rows = new List<ReportMutant>();
        foreach (var (file, node) in root["files"]!.AsObject())
        {
            foreach (var m in node!["mutants"]!.AsArray())
            {
                rows.Add(new ReportMutant(
                    Path.GetFileName(file),
                    m!["location"]!["start"]!["line"]!.GetValue<int>(),
                    m["mutatorName"]!.GetValue<string>(),
                    m["replacement"]!.GetValue<string>(),
                    m["status"]!.GetValue<string>()));
            }
        }

        return rows.OrderBy(r => r.File, StringComparer.Ordinal)
            .ThenBy(r => r.Line).ThenBy(r => r.Mutato, StringComparer.Ordinal)
            .ThenBy(r => r.Replacement, StringComparer.Ordinal).ToList();
    }

    /// <summary>Every mutant object in a report, raw — for assertions on fields the expectation rows
    /// do not carry (killedBy, statusReason, coveredBy).</summary>
    public static List<JsonNode> ReportMutantNodes(string jsonPath) =>
        JsonNode.Parse(File.ReadAllText(jsonPath))!["files"]!.AsObject()
            .SelectMany(f => f.Value!["mutants"]!.AsArray())
            .Select(m => m!)
            .ToList();

    /// <summary>Render mutant rows in the expectation-file format (one line per mutant,
    /// tab-separated) — used both to compare and to regenerate expectations.</summary>
    public static string RenderRows(IEnumerable<ReportMutant> rows) =>
        string.Join("\n", rows.Select(r => $"{r.File}\t{r.Line}\t{r.Mutato}\t{r.Replacement}\t{r.Status}")) + "\n";

    public static List<ReportMutant> ParseRows(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith('#'))
            .Select(l => l.Split('\t'))
            .Select(f => new ReportMutant(f[0], int.Parse(f[1]), f[2], f[3], f[4]))
            .ToList();

    /// <summary>Copy a fixture into a fresh scratch dir (bin/obj excluded) and return the
    /// new root. Tests that MUTATE fixture state (source edits, cache-stamp churn) work on
    /// a copy so the shared tree stays pristine — a crash can't leave it dirty, and other
    /// tests can run against the original in parallel.</summary>
    public static string CopyFixture(string name, string scratchKey)
    {
        var dir = ScratchDir(scratchKey);
        CopyTree(Fixture(name), dir);
        return dir;
    }

    public static void CopyTree(string from, string to)
    {
        // Recurse per-directory and prune bin/obj by NAME, rather than enumerating
        // AllDirectories and skipping paths after the fact. A top-down walk never descends
        // into bin/obj, so a sibling test cleaning/rebuilding the SHARED fixture's obj tree
        // in parallel can't delete a directory out from under the enumerator mid-copy
        // (which would throw DirectoryNotFoundException/IOException and flake the copy).
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        }

        foreach (var sub in Directory.EnumerateDirectories(from))
        {
            var name = Path.GetFileName(sub);
            if (name is "bin" or "obj")
            {
                continue;
            }

            CopyTree(sub, Path.Combine(to, name));
        }
    }

    /// <summary>Like <see cref="Mutate(string, string[])"/>, but cwd = an arbitrary dir
    /// (a scratch fixture copy) instead of a fixture root.</summary>
    public static ProcResult MutateIn(string workDir, params string[] args) =>
        MutateIn(workDir, env: null, args);

    public static ProcResult MutateIn(string workDir, IReadOnlyDictionary<string, string>? env, params string[] args)
    {
        var argv = new List<string> { "exec", MutateDll };
        argv.AddRange(args);
        if (!args.Contains("--plain"))
        {
            argv.Add("--plain");
        }
        // A run reads the history the last one wrote, and a fixture dir outlives a test run. Off unless a
        // test asks for it with its own --history, so no test depends on which tests ran before it.
        if (!args.Contains("--history") && !args.Contains("--no-history"))
        {
            argv.Add("--no-history");
        }

        return Run("dotnet", argv, workDir, timeoutSec: 420, env);
    }

    // Per-run root: two runs on one machine (two worktrees, or a local run beside an agent's)
    // must not share scratch dirs and delete each other's reports mid-test.
    static readonly string ScratchRoot =
        Path.Combine(Path.GetTempPath(), "engine-tests", Environment.ProcessId.ToString());

    /// <summary>A scratch dir for report files etc, cleaned per test.</summary>
    public static string ScratchDir(string testName)
    {
        var d = Path.Combine(ScratchRoot, testName);
        if (Directory.Exists(d))
        {
            Directory.Delete(d, recursive: true);
        }

        Directory.CreateDirectory(d);
        return d;
    }

    // Drop this run's scratch when every test passed; a failed run keeps it (path in the
    // failing test's output) for post-mortem.
    [After(TestSession)]
    public static void CleanScratchRoot(TestSessionContext session)
    {
        if (!Directory.Exists(ScratchRoot)
            || session.AllTests.Any(t => t.Execution.Result?.State is TestState.Failed or TestState.Timeout))
        {
            return;
        }

        try
        {
            Directory.Delete(ScratchRoot, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
