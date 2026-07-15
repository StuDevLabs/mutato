using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Mutato.Cli;

// Launches and owns the recipe for warm/coverage worker processes
// (`dotnet exec Mutato.Cli.dll --worker`): each loads the test assembly + instrumented
// target in-process and streams line-oriented commands/results over stdio. SpawnAsync
// hands back a live Worker, or null (having surfaced the worker's stderr) if it dies
// before signalling READY.
public sealed class WorkerPool : IDisposable
{
    readonly string tests;
    readonly string self;
    readonly string? host;
    readonly string? testClass;
    readonly string? workerRuntimeConfig;

    public WorkerPool(string tests, string self, string? host, string? testClass)
    {
        this.tests = tests;
        this.self = self;
        this.host = host;
        this.testClass = testClass;
        workerRuntimeConfig = BuildWorkerRuntimeConfig();
    }

    // The synthesized worker runtimeconfig lives in the system temp dir; delete it when the
    // pool is done so runs don't leave orphaned mutato-worker-*.runtimeconfig.json behind.
    public void Dispose()
    {
        if (workerRuntimeConfig is not null)
        {
            try { File.Delete(workerRuntimeConfig); } catch { }
        }
    }

    public async Task<Worker?> SpawnAsync()
    {
        var wp = Process.Start(WorkerPsi())!;
        var errTask = Task.Run(() => wp.StandardError.ReadToEnd());
        var ready = await Worker.ReadUntil(wp, "READY", 120000);
        if (ready is null)
        {
            // The worker died before signalling READY — surface its stderr (swallowed
            // otherwise) so startup failures aren't just an opaque "worker failed to start".
            try { wp.Kill(entireProcessTree: true); } catch { }
            var err = await errTask;
            if (!string.IsNullOrWhiteSpace(err))
            {
                Console.Error.WriteLine(Worker.StderrDigest(err));
            }
            return null;
        }
        // "READY <cases> PRG" — cases is 0 when the host can't count up front (MTP).
        var parts = ready.Split(' ');
        return new Worker(wp, errTask,
            prg: ready.Contains(" PRG", StringComparison.Ordinal),
            testCount: parts.Length > 1 && int.TryParse(parts[1], out var n) ? n : 0);
    }

    /// <summary>The cold-phase one-shot recipe (VSTest host only): the normal worker spawn
    /// plus --cold-run — run the (class-scoped) suite once and exit with the verdict. Exists
    /// because a VSTest test app's auto-generated Main is empty, so the usual cold
    /// `dotnet exec tests.dll` would run nothing and exit 0. Caller sets MUTANT_ACTIVE_ID.</summary>
    public ProcessStartInfo ColdRunPsi()
    {
        var psi = WorkerPsi();
        psi.RedirectStandardInput = false;   // the one-shot reads no commands
        psi.ArgumentList.Add("--cold-run");
        return psi;
    }

    ProcessStartInfo WorkerPsi()
    {
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("exec");
        if (workerRuntimeConfig is not null)
        {
            psi.ArgumentList.Add("--runtimeconfig");
            psi.ArgumentList.Add(workerRuntimeConfig);
        }
        psi.ArgumentList.Add(self);
        psi.ArgumentList.Add("--worker");
        psi.ArgumentList.Add("--tests");
        psi.ArgumentList.Add(tests);
        if (host is not null)
        {
            psi.ArgumentList.Add("--host");
            psi.ArgumentList.Add(host);
        }
        if (testClass is not null)
        {
            psi.ArgumentList.Add("--test-class");
            psi.ArgumentList.Add(testClass);
        }
        psi.Environment["TESTINGPLATFORM_TELEMETRY_OPTOUT"] = "1";
        // Mutation testing fails tests by design; for Verify-based snapshot tests that would pop a
        // diff tool and write the clipboard on every failure. Suppress both in the test runtime.
        psi.Environment["DiffEngine_Disabled"] = "true";
        psi.Environment["Verify_DisableClipboard"] = "true";
        return psi;
    }

    // The warm worker is `dotnet exec Mutato.Cli.dll`, so it runs under mutato's OWN
    // runtimeconfig — which references only Microsoft.NETCore.App. Test projects that
    // pull in a shared framework (e.g. <FrameworkReference Include="Microsoft.AspNetCore.App"/>)
    // depend on assemblies (DI.Abstractions, ...) that live in that framework and are NOT
    // copied to the test output dir — so the worker can't resolve them and fails to start.
    // Fix: synthesize a worker runtimeconfig that KEEPS mutato's net10 Microsoft.NETCore.App
    // but ADDS every extra shared framework the test references (pinned to the worker's own
    // runtime version, so roll-forward hosts net8 tests too). Written once, reused per Spawn.
    string? BuildWorkerRuntimeConfig()
    {
        try
        {
            var testRc = Path.ChangeExtension(tests, ".runtimeconfig.json");
            var selfRc = Path.ChangeExtension(self, ".runtimeconfig.json");
            if (!File.Exists(testRc) || !File.Exists(selfRc)) { return null; }
            var testFx = JsonNode.Parse(File.ReadAllText(testRc))?["runtimeOptions"]?["frameworks"]?.AsArray();
            var extra = testFx?.Where(f => (string?)f?["name"] is { } n && !n.Equals("Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase)).ToList();
            if (extra is null || extra.Count == 0) { return null; } // nothing beyond the base framework — mutato's own config is fine
            var selfNode = JsonNode.Parse(File.ReadAllText(selfRc))!;
            var ro = selfNode["runtimeOptions"]!.AsObject();
            var baseVersion = (string?)ro["framework"]?["version"] ?? "10.0.0";
            var arr = new JsonArray { new JsonObject { ["name"] = "Microsoft.NETCore.App", ["version"] = baseVersion } };
            foreach (var name in extra.Select(f => (string?)f!["name"]).Where(n => n is not null).Distinct())
            {
                arr.Add(new JsonObject { ["name"] = name, ["version"] = baseVersion });
            }
            ro.Remove("framework");
            ro["frameworks"] = arr;
            var outPath = Path.Combine(Path.GetTempPath(), "mutato-worker-" + Guid.NewGuid().ToString("N") + ".runtimeconfig.json");
            File.WriteAllText(outPath, selfNode.ToJsonString());
            return outPath;
        }
        catch { return null; }
    }
}

// A live worker process: send it a command (COVER/RUN/BYE), read the matching reply line,
// and — if it dies mid-run — tail the stderr this handle drained since spawn. Prg is set
// when the worker streams throttled "PRG <completed>" heartbeats (so a hang shows up as
// silence between lines, not a stalled total budget); TestCount is the up-front case count
// (0 when the host can't count, e.g. MTP).
public sealed class Worker
{
    readonly Process process;
    readonly Task<string> stderr;

    public bool Prg
    {
        get;
    }
    public int TestCount
    {
        get;
    }

    internal Worker(Process process, Task<string> stderr, bool prg, int testCount)
    {
        this.process = process;
        this.stderr = stderr;
        Prg = prg;
        TestCount = testCount;
    }

    public async Task SendAsync(string line)
    {
        await process.StandardInput.WriteLineAsync(line);
        await process.StandardInput.FlushAsync();
    }

    public Task<string?> ReadUntilAsync(string prefix, int timeoutMs) => ReadUntil(process, prefix, timeoutMs);

    public void Kill()
    {
        try { process.Kill(true); } catch { }
    }

    public async Task ByeAsync()
    {
        try
        {
            await SendAsync("BYE");
            process.WaitForExit(2000);
        }
        catch { }
    }

    // Best-effort digest of the (now-dead) worker's stderr, for crash diagnostics.
    public async Task<string?> StderrTailAsync()
    {
        if (await Task.WhenAny(stderr, Task.Delay(2000)) != stderr)
        {
            return null;
        }
        var err = await stderr;
        return string.IsNullOrWhiteSpace(err) ? null : StderrDigest(err);
    }

    // The .NET host prints a fixed banner when a process dies on an unhandled fault; that
    // banner + the innermost frames right after it are the diagnostic core. But it can sit
    // ANYWHERE in a large stderr — a crash mid-suite is preceded by the suite's own logging
    // (FastEndpoints' Debug build stack-overflows in recursive request validation only after
    // ~9 KB of ASP.NET request logs), so a fixed head/tail window elides the one line that
    // names the failure. Anchor the digest on the runtime banner when present and keep the
    // window forward from it. These are HOST markers, not knowledge of any exception type.
    static readonly string[] CrashBanners = { "Unhandled exception", "Stack overflow", "Process terminated", "Fatal error", "Application terminated" };

    internal static string StderrDigest(string err)
    {
        err = err.Trim();
        if (err.Length <= 4000)
        {
            return err;
        }

        var lines = err.Split('\n');
        int hit = Array.FindIndex(lines, l =>
            CrashBanners.Any(m => l.TrimStart().StartsWith(m, StringComparison.OrdinalIgnoreCase)));
        if (hit >= 0)
        {
            // Banner + the frames beneath it (where it actually threw), capped.
            var core = string.Join('\n', lines.Skip(hit).Take(60));
            if (core.Length > 3000)
            {
                core = string.Concat(core.AsSpan(0, 3000), " …");
            }
            return (hit > 0 ? $"  … [{hit} lines of pre-crash output omitted] …\n" : "") + core;
        }

        // No recognizable banner — keep both ends, eliding the middle.
        const int head = 2000, tail = 2000;
        return string.Concat(
            err.AsSpan(0, head),
            $"\n  … [{err.Length - head - tail} chars elided] …\n",
            err.AsSpan(err.Length - tail));
    }

    internal static async Task<string?> ReadUntil(Process p, string prefix, int timeoutMs)
    {
        while (true)
        {
            var read = p.StandardOutput.ReadLineAsync();
            if (await Task.WhenAny(read, Task.Delay(timeoutMs)) != read)
            {
                return null;
            }

            var l = await read;
            if (l is null)
            {
                return null;
            }

            if (l.StartsWith(prefix, StringComparison.Ordinal))
            {
                return l;
            }
        }
    }

    // Like ReadUntilAsync, but with a rolling deadline: the worker streams throttled "PRG"
    // heartbeats on test completion, so a HANG is silence — give up after inactivityMs
    // without a line instead of waiting out the (suite-size-scaled) total budget. totalMs
    // stays the ceiling.
    public async Task<string?> ReadResRollingAsync(string prefix, int totalMs, int inactivityMs)
    {
        long start = Environment.TickCount64, last = start;
        while (true)
        {
            var now = Environment.TickCount64;
            var wait = (int)(Math.Min(start + totalMs, last + inactivityMs) - now);
            if (wait <= 0)
            {
                return null;
            }

            var read = process.StandardOutput.ReadLineAsync();
            if (await Task.WhenAny(read, Task.Delay(wait)) != read)
            {
                return null;
            }

            var l = await read;
            if (l is null)
            {
                return null;
            }

            if (l.StartsWith(prefix, StringComparison.Ordinal))
            {
                return l;
            }

            if (l.StartsWith("PRG ", StringComparison.Ordinal))
            {
                last = Environment.TickCount64;
            }
        }
    }
}
