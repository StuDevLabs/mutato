using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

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
    readonly string? spawnHost;
    readonly TestSelection? selection;
    readonly string? workerRuntimeConfig;
    /// <summary>The host the test-owned agent serves for this pool (MUTATO_AGENT=1), or null: the classic
    /// `dotnet exec Mutato.Cli.dll --worker`.</summary>
    readonly string? agentHost;

    string AgentDll => Path.Combine(Path.GetDirectoryName(self)!, "agent", "mutato-agent.dll");

    /// <param name="host">The host the run asked for (null: auto), as traces report it.</param>
    /// <param name="effectiveHost">The host the parent's gate settled on, passed to every worker so none
    /// re-derives it: auto-selection reads the suite's assemblies (#565), which is not free per spawn, and one
    /// decision cannot drift between parent and child. Null: workers get <paramref name="host"/>.</param>
    public WorkerPool(string tests, string self, string? host, TestSelection? selection, string? effectiveHost = null,
        IdBases? idBases = null)
    {
        IdBases = idBases;
        this.tests = tests;
        this.self = self;
        this.host = host;
        spawnHost = effectiveHost ?? host;
        this.selection = selection;
        agentHost = EnvKnobs.Agent.Value == "1" && File.Exists(AgentDll) ? AgentHostFor(tests, spawnHost) : null;
        (workerRuntimeConfig, RuntimeSetup) = BuildWorkerRuntimeConfig();
        if (agentHost is not null)
        {
            // The suite's own runtime and startup switches, which differ from the classic worker's for a suite older
            // than mutato's runtime: no verdict crosses between the two.
            RuntimeSetup = "agent;" + RuntimeSetup;
        }
    }

    /// <summary>The host the test-owned agent runs a suite under, or null when the agent can't serve it and the
    /// classic worker must: the agent carries no copy of a test framework, so it serves only the hosts whose
    /// framework code is a driver binding the suite's own copy (MTP, TUnit, NUnit, the xUnit 4.x driver). An xUnit
    /// 3.x suite that deploys the MTP adapter runs through MTP.</summary>
    internal static string? AgentHostFor(string tests, string? requested)
    {
        var testDir = Path.GetDirectoryName(Path.GetFullPath(tests))!;
        var resolved = TestHostRegistry.Resolve(testDir, requested);
        return resolved switch
        {
            "mtp" or "tunit" or "nunit" => resolved,
            "xunit" when TestHostRegistry.UsesXunitDriver(TestHostRegistry.DeployedXunitV3Core(testDir)) => resolved,
            "xunit" when requested is null && TestHostRegistry.MtpCanServeXunit(testDir) => "mtp",
            _ => null,
        };
    }

    /// <summary>The runtime every process that runs the suite starts on, as the run history's setup names it
    /// (<see cref="RunHistory.SetupOf"/>): <see cref="RuntimeKey"/> of the synthesized runtimeconfig, so a verdict is
    /// reused only on the same runtime under the same startup properties, and an edit to the tests' runtimeconfig alone
    /// (InvariantGlobalization turned on) stops reuse. Empty when the tests have no runtimeconfig and mutato's own config
    /// stands, as it always has. When the tests have one that couldn't be carried over (unreadable, or the synthesized
    /// copy couldn't be written), the workers fall back to mutato's own config, and this is a key no other run has, so
    /// those verdicts are never reused and none is reused into this run.</summary>
    public string RuntimeSetup
    {
        get;
    }

    /// <summary>The synthesized runtimeconfig every worker starts under, or null when mutato's own config stands.
    /// </summary>
    internal string? RuntimeConfigPath => workerRuntimeConfig;

    /// <summary>The id base of each instrumented assembly the tests load (ADR 0002), handed to every process that runs
    /// the suite, the pool's and the cold phase's bare execs alike. Null: none, every base 0.</summary>
    public IdBases? IdBases
    {
        get;
    }

    // The run-wide tally of unsolicited BIND notices (#334). It lives on the POOL rather than on
    // the sweep because every worker a run spawns comes from here — the coverage pass, both warm
    // sweeps, every respawn — and a worker that was recycled or crashed is exactly the one whose
    // number must not be lost. Guarded by a plain lock: notices arrive on whichever lane's reader
    // happened to see the line, at most a handful per worker.
    private readonly object bindLock = new();
    // Keyed on the SPAWN, not on the Worker handle: a worker that dies before READY never gets a
    // handle, and discovery — one of the places the failed binds come from — runs before READY.
    // The identity is minted with the process so a crossing on the way to a crash still lands.
    private readonly HashSet<object> bindWorkers = new();
    private int bindWorstCount;
    private string? bindWorstName;

    /// <summary>What this run's workers reported about assembly names they could not bind. All
    /// zeros on a healthy run — the notice only exists above
    /// <see cref="LastChanceResolver.RecurringMissThreshold"/>.</summary>
    internal BindRecurrence Binds
    {
        get
        {
            lock (bindLock)
            {
                return new BindRecurrence(bindWorkers.Count, bindWorstName, bindWorstCount);
            }
        }
    }

    /// <summary>Called once per RUN, on the first worker to cross the threshold — the
    /// live console note. Later crossings move the counters above and say nothing more, the same
    /// "one line per run, not per event" rule the drift watch's recycle warning follows.</summary>
    internal Action<BindNotice>? OnFirstRecurringBind
    {
        get; set;
    }

    private void RecordBind(object spawn, BindNotice notice)
    {
        bool first;
        lock (bindLock)
        {
            first = bindWorkers.Count == 0;
            bindWorkers.Add(spawn);
            if (notice.Count > bindWorstCount)
            {
                (bindWorstCount, bindWorstName) = (notice.Count, notice.Assembly);
            }
        }

        if (first)
        {
            OnFirstRecurringBind?.Invoke(notice);
        }
    }

    /// <summary>CPU used by every test process this run starts: warm workers here, and the cold
    /// one-shots <see cref="Orchestrator"/> launches.</summary>
    internal ProcessCpuMeter Cpu
    {
        get;
    } = new();

    // The synthesized worker runtimeconfig lives in the run's own directory (RunTemp), which the run deletes when it
    // ends; delete it as soon as the pool is done, too.
    public void Dispose()
    {
        if (workerRuntimeConfig is not null)
        {
            try
            {
                File.Delete(workerRuntimeConfig);
            }
            catch { }
        }
    }

    /// <summary>The stderr of the last worker that died before READY, already printed as a digest: what
    /// <see cref="StartFailure"/> reads to say why. Null until one has.</summary>
    public string? LastStartStderr
    {
        get; private set;
    }

    /// <summary>The line that follows a worker's stderr digest when it never started, or stands alone when the host
    /// couldn't find the runtime to start it on (<see cref="MissingFramework"/>). A suite whose
    /// discovery came back empty is the suite's own problem, not the worker's (#614: semver's xunit
    /// adapter package has no asset for its TFMs, so NuGet hands it the .NET Framework build, which
    /// throws in discovery on .NET), and plain <c>dotnet test</c> shows the same thing.</summary>
    internal static string StartFailure(string? workerStderr, string? testsProject, TestSelection? selection,
        string relativeTo)
    {
        if (MissingFramework(workerStderr) is var (name, version, location))
        {
            var where = location is null ? "" : $" in {location.TrimEnd('/', '\\')}";
            return $"can't start a worker: {name} {version} isn't installed{where}. Workers run the tests on the newer "
                + "of their runtime and mutato's; install that .NET runtime (`dotnet --list-runtimes` lists what is).";
        }
        if (workerStderr?.Contains(WarmHostLoop.DiscoveredNoTests, StringComparison.Ordinal) != true)
        {
            return "worker failed to start";
        }
        if (selection is not null)
        {
            return $"the suite discovers no tests for {selection.Describe()} — nothing to measure mutants against. "
                + "check that --test-class and --exclude-test-class leave a class with tests.";
        }
        var project = testsProject is null ? null : Path.GetRelativePath(relativeTo, testsProject);
        var dotnetTest = project is null ? "dotnet test"
            : project.Any(char.IsWhiteSpace) ? $"dotnet test \"{project}\""
                : $"dotnet test {project}";
        return "the suite discovers no tests — nothing to measure mutants against.\n"
            + $"check plain `{dotnetTest}`: when it runs no tests either, the cause is the suite's setup, not mutato "
            + "(often a test adapter package with no build for this target framework, so NuGet picks its .NET Framework one).";
    }

    /// <summary>The run trace's root, under which every worker's span goes: a worker can outlive any one
    /// phase. Null when nothing is tracing.</summary>
    internal Activity? TraceRun
    {
        get; set;
    }

    private int workerIds;
    private int fallbackReported;

    /// <summary>How long the run's first worker took from spawn to READY: what starting one costs on this machine,
    /// for sizing work that pays a fresh worker per mutant. 0 until a worker has started.</summary>
    public double FirstReadyMs
    {
        get; private set;
    }

    /// <param name="activeMutant">Active from the moment the process starts, as in a cold run, so that
    /// whatever the suite's startup and discovery build, they build under it.</param>
    /// <param name="why">Why this worker exists, for the run trace.</param>
    /// <param name="readyTimeoutMs">How long startup and discovery may take, in all, before the worker counts as not
    /// started.</param>
    /// <param name="deadlineMs">A cooperative deadline armed from process start, as a cold one-shot's is, so a mutant
    /// that hangs static initialization stops at its checkpoints instead of running out the READY wait (0: none).
    /// The first run re-arms it with its own budget.</param>
    /// <param name="freshTry">A fresh worker's try ahead of a cold run, which cold admission counts apart (#626).
    /// </param>
    public async Task<Worker?> SpawnAsync(int? activeMutant = null, string why = "lane", int readyTimeoutMs = 120000,
        int deadlineMs = 0, bool freshTry = false)
    {
        var traceId = Interlocked.Increment(ref workerIds);
        var span = RunTrace.Worker(TraceRun, traceId, why, activeMutant, host);
        var spawned = Stopwatch.GetTimestamp();
        var psi = WorkerPsi();
        if (activeMutant is { } id)
        {
            psi.Environment["MUTANT_ACTIVE_ID"] = id.ToString();
            if (deadlineMs > 0)
            {
                psi.Environment["MUTANT_DEADLINE_MS"] = deadlineMs.ToString();
            }
        }

        var wp = Process.Start(psi)!;
        span?.SetTag("pid", wp.Id);
        Cpu.Track(wp, freshTry: freshTry);
        var errTask = Task.Run(() => wp.StandardError.ReadToEnd());
        // Discovery runs before READY and is one of the places the failed binds come from, so a
        // worker can cross the threshold before there is a Worker to attribute it to — and a
        // worker that then dies on the way to READY is exactly the one whose number must not be
        // lost (push-on-crash is the whole point). So the tally counts this token, minted here,
        // and the Worker built below records against the same one.
        var identity = new object();
        // The whole of startup, not the silence between lines: a worker that prints through a stalled discovery
        // must not outlast the bound a fresh-worker try sets.
        string? ready;
        try
        {
            ready = await Worker.ReadUntil(wp, "READY", readyTimeoutMs, b => RecordBind(identity, b), overall: true);
        }
        catch
        {
            // A fault here unwinds past the kill below, and a worker left tagged would stand for another try (#626).
            Cpu.Retire(wp);
            throw;
        }

        if (ready is null)
        {
            // The worker died before signalling READY — surface its stderr (swallowed
            // otherwise) so startup failures aren't just an opaque "worker failed to start".
            Cpu.Retire(wp);
            try
            {
                wp.Kill(entireProcessTree: true);
            }
            catch { }
            var err = await errTask;
            LastStartStderr = err;
            // A runtime the host can't find is said in one line by StartFailure: the host's own message lists every
            // installed runtime, which buries it.
            if (!string.IsNullOrWhiteSpace(err) && MissingFramework(err) is null)
            {
                Console.Error.WriteLine(Worker.StderrDigest(err));
            }
            span?.SetTag("ended", "no-ready");
            span?.Stop();
            return null;
        }

        var line = ReadyLine.Parse(ready);
        var worker = new Worker(wp, errTask, line.Prg, line.Cases, traceId, span)
        {
            ReportedHost = line.Host,
            OnBindNotice = b => RecordBind(identity, b),
            OnKill = freshTry ? () => Cpu.Retire(wp) : null,
        };
        var readyMs = Stopwatch.GetElapsedTime(spawned).TotalMilliseconds;
        // The first one is the coverage worker, started on a machine nothing else is using yet.
        if (FirstReadyMs == 0)
        {
            FirstReadyMs = readyMs;
        }
        span?.SetTag("ready_ms", readyMs);
        span?.SetTag("host", line.Host);
        span?.SetTag("test_count", line.Cases);
        // Every worker in a run decides the same way, so one event says it.
        if (span is not null && line.FallbackReason is not null && Interlocked.Exchange(ref fallbackReported, 1) == 0)
        {
            RunTrace.HostFallback(TraceRun, host ?? "auto", line.Host ?? "?", "discovery", line.FallbackReason);
        }

        return worker;
    }

    /// <summary>The cold-phase one-shot recipe (VSTest host only): the normal worker spawn
    /// plus --cold-run — run the (class-scoped) suite once and exit with the verdict. Exists
    /// because a VSTest test app's auto-generated Main is empty, so the usual cold
    /// `dotnet exec tests.dll` would run nothing and exit 0. Caller sets MUTANT_ACTIVE_ID.</summary>
    public ProcessStartInfo ColdRunPsi()
    {
        var psi = WorkerPsi(cold: true);
        psi.RedirectStandardInput = false; // the one-shot reads no commands
        return psi;
    }

    ProcessStartInfo WorkerPsi(bool cold = false)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        var args = new List<string> { "--test-assembly", tests };
        if ((agentHost ?? spawnHost) is { } h)
        {
            args.Add("--host");
            args.Add(h);
        }
        args.AddRange(selection?.WorkerArgs() ?? []);
        if (cold)
        {
            args.Add("--cold-run");
        }

        psi.ArgumentList.Add("exec");
        if (agentHost is not null)
        {
            // The test-owned agent: the suite's own app, under its own runtimeconfig and deps.json, with the agent
            // as a startup hook that takes the process over before Main. A hook the user set runs first, as it would
            // under `dotnet test`.
            psi.ArgumentList.Add(tests);
            psi.WorkingDirectory = Path.GetDirectoryName(tests)!;
            var hooks = Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS");
            psi.Environment["DOTNET_STARTUP_HOOKS"] = string.IsNullOrEmpty(hooks)
                ? AgentDll
                : hooks + Path.PathSeparator + AgentDll;
            psi.Environment[EnvKnobs.AgentArgs.Name] = string.Join('\n', args);
        }
        else
        {
            if (workerRuntimeConfig is not null)
            {
                psi.ArgumentList.Add("--runtimeconfig");
                psi.ArgumentList.Add(workerRuntimeConfig);
            }
            psi.ArgumentList.Add(self);
            psi.ArgumentList.Add("--worker");
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }
        }
        psi.Environment["TESTINGPLATFORM_TELEMETRY_OPTOUT"] = "1";
        TestHostEnv.Scrub(psi);
        IdBases.ApplyTo(psi, IdBases);
        return psi;
    }

    // The warm worker is `dotnet exec Mutato.Cli.dll`, so left alone it runs under mutato's OWN runtimeconfig, and
    // every process that runs the suite starts from this recipe: coverage, warm lanes, fresh tries, rechecks and the
    // cold one-shots (ColdRunPsi). Synthesized once per pool from both runtimeconfigs (WorkerRuntimeConfig), reused
    // per spawn. Path null: mutato's own config stands; see RuntimeSetup for what the history keys each case by.
    (string? Path, string Setup) BuildWorkerRuntimeConfig()
    {
        var testRc = Path.ChangeExtension(tests, ".runtimeconfig.json");
        var selfRc = Path.ChangeExtension(self, ".runtimeconfig.json");
        if (!File.Exists(testRc))
        {
            return (null, "");
        }
        try
        {
            var options = new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            };
            if (JsonNode.Parse(File.ReadAllText(selfRc), documentOptions: options) is JsonObject selfNode
                && JsonNode.Parse(File.ReadAllText(testRc), documentOptions: options) is JsonObject testNode
                && WorkerRuntimeConfig(selfNode, testNode) is { } config)
            {
                // It carries the suite's property values: in the run's own directory, owner-only (#806), and readable
                // by the user alone where the run had to fall back to the shared temp dir.
                var outPath = Path.Combine(
                    RunTemp.Current.Dir,
                    "mutato-worker-" + Guid.NewGuid().ToString("N") + ".runtimeconfig.json");
                var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows())
                {
                    create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }
                using (var writer = new StreamWriter(outPath, create))
                {
                    writer.Write(config.ToJsonString());
                }
                return (outPath, RuntimeKey(config, testNode));
            }
        }
        catch { }
        return (null, "unkeyed-" + Guid.NewGuid().ToString("N")[..16]);
    }

    /// <summary>How the run history keys a synthesized runtimeconfig: the Microsoft.NETCore.App version the worker asks
    /// for, then a hash of its runtimeOptions with every object's keys in ordinal order, which covers the tests'
    /// configProperties, their extra shared frameworks and the rollForward that came with a newer runtime. The same
    /// options give the same key whatever order a file lists them in. <paramref name="tests"/>, the tests' own
    /// runtimeconfig, is hashed beside it: the cold phase's bare <c>dotnet exec</c> starts from that file, not the
    /// synthesized one, so a change only it sees (tests moved from 8.0.0 to 9.0.0, both hosted on mutato's runtime
    /// here) must still stop reuse.</summary>
    internal static string RuntimeKey(JsonObject config, JsonObject? tests = null)
    {
        var ro = config["runtimeOptions"] as JsonObject;
        var core = ro is null ? null : CoreVersion(Frameworks(ro));
        var canonical = new StringBuilder();
        Canonical(ro, canonical);
        if (tests?["runtimeOptions"] is JsonObject testsRo)
        {
            canonical.Append("|tests:");
            Canonical(testsRo, canonical);
        }
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())))[..16];
        return $"{core ?? "?"}:{hash}";

        static void Canonical(JsonNode? node, StringBuilder into)
        {
            switch (node)
            {
                case JsonObject o:
                    into.Append('{');
                    foreach (var (key, value) in o.OrderBy(p => p.Key, StringComparer.Ordinal))
                    {
                        into.Append(JsonSerializer.Serialize(key)).Append(':');
                        Canonical(value, into);
                        into.Append(',');
                    }
                    into.Append('}');
                    break;
                case JsonArray a:
                    into.Append('[');
                    foreach (var item in a)
                    {
                        Canonical(item, into);
                        into.Append(',');
                    }
                    into.Append(']');
                    break;
                default:
                    into.Append(node?.ToJsonString() ?? "null");
                    break;
            }
        }
    }

    internal const string CoreFramework = "Microsoft.NETCore.App";

    /// <summary>The runtimeconfig a worker runs under: mutato's own (<paramref name="self"/>) with what the tests'
    /// (<paramref name="tests"/>) says about the runtime the suite runs on. Null when either has no runtimeOptions.
    /// <list type="bullet">
    /// <item>Microsoft.NETCore.App is the newer of the two, so tests built for a newer .NET than mutato's (net11 tests,
    /// net10 mutato) run on their own runtime (#803): a net10 runtime can't load net11's System.Runtime. When the
    /// tests' version wins, so does their rollForward: the one on their Microsoft.NETCore.App entry, which the host
    /// prefers, and the config-wide one beside it. Older tests stay on mutato's runtime, which hosts them by
    /// roll-forward, as it always has.</item>
    /// <item>Every other shared framework the tests reference (e.g. <c>&lt;FrameworkReference
    /// Include="Microsoft.AspNetCore.App"/&gt;</c>) is added, pinned to that same version: its assemblies
    /// (DI.Abstractions, ...) are not copied to the test output, so a worker without the framework can't resolve
    /// them.</item>
    /// <item>configProperties are the tests', as <c>dotnet test</c> would start them (#803): InvariantGlobalization,
    /// GC settings, TieredPGO, the user's own RuntimeHostConfigurationOptions. Startup-time switches can't be set
    /// any later, and a suite built for invariant globalization fails under ICU. Mutato's own two properties
    /// (MetadataUpdater.IsSupported, EnableUnsafeBinaryFormatterSerialization: false) are SDK defaults its code
    /// doesn't rely on, so they make way. The settings mutato wants for a test host go in the environment instead
    /// (<see cref="TestHostEnv.Scrub"/>), which the runtime reads before runtimeconfig, the same way for the bare
    /// cold exec of the tests' own runtimeconfig: DOTNET_TieredPGO=0 still wins over a TieredPGO the tests
    /// set.</item>
    /// </list></summary>
    internal static JsonObject? WorkerRuntimeConfig(JsonObject self, JsonObject tests)
    {
        if (self["runtimeOptions"] is not JsonObject || tests["runtimeOptions"] is not JsonObject testsRo)
        {
            return null;
        }
        var config = self.DeepClone().AsObject();
        var ro = config["runtimeOptions"]!.AsObject();
        var selfCore = CoreVersion(Frameworks(ro)) ?? $"{Environment.Version.Major}.0.0";
        var testsFx = Frameworks(testsRo);
        var testsCore = CoreVersion(testsFx);
        var testsNewer = testsCore is not null && IsNewer(testsCore, selfCore);
        var core = testsNewer ? testsCore! : selfCore;

        var coreEntry = new JsonObject { ["name"] = CoreFramework, ["version"] = core };
        var frameworks = new JsonArray { coreEntry };
        foreach (var entry in testsFx
            .Where(f => (string?)f["name"] is { } n && !n.Equals(CoreFramework, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(f => (string)f["name"]!, StringComparer.OrdinalIgnoreCase))
        {
            // A newer suite's entry is kept as it asked: its own version (ASP.NET 11.0.1 beside core 11.0.0) and its
            // own rollForward, which the host applies per entry, so Disable still finds the exact version it named.
            // Otherwise every framework follows mutato's runtime and policy, as it always has.
            var version = testsNewer && entry["version"]?.GetValueKind() == JsonValueKind.String
                ? (string)entry["version"]!
                : core;
            var extra = new JsonObject { ["name"] = (string?)entry["name"], ["version"] = version };
            if (testsNewer && entry["rollForward"] is { } entryRollForward)
            {
                extra["rollForward"] = entryRollForward.DeepClone();
            }
            frameworks.Add(extra);
        }
        ro.Remove("framework");
        ro["frameworks"] = frameworks;

        if (testsNewer)
        {
            ro.Remove("rollForward");
            if (testsRo["rollForward"] is { } rollForward)
            {
                ro["rollForward"] = rollForward.DeepClone();
            }
            if (CoreEntry(testsFx)?["rollForward"] is { } entryRollForward)
            {
                coreEntry["rollForward"] = entryRollForward.DeepClone();
            }
        }

        ro.Remove("configProperties");
        if (testsRo["configProperties"] is JsonObject properties)
        {
            ro["configProperties"] = properties.DeepClone();
        }
        return config;
    }

    // The shared frameworks a runtimeOptions names, in both forms: the host reads a "framework" as the first entry
    // of the list, before the "frameworks" array, when a file has both.
    static List<JsonObject> Frameworks(JsonObject runtimeOptions)
    {
        var all = new List<JsonObject>();
        if (runtimeOptions["framework"] is JsonObject one)
        {
            all.Add(one);
        }
        if (runtimeOptions["frameworks"] is JsonArray many)
        {
            all.AddRange(many.OfType<JsonObject>());
        }
        return all;
    }

    // The Microsoft.NETCore.App entry the version comes from: the first one that names a version.
    static JsonObject? CoreEntry(List<JsonObject> frameworks) =>
        frameworks.FirstOrDefault(
            f => string.Equals((string?)f["name"], CoreFramework, StringComparison.OrdinalIgnoreCase)
                && f["version"]?.GetValueKind() == JsonValueKind.String);

    static string? CoreVersion(List<JsonObject> frameworks) => (string?)CoreEntry(frameworks)?["version"];

    // Whether framework version a is newer than b, by the numbers before any prerelease suffix: 11.0.0-rc.3 is newer
    // than 10.0.0, and a tie leaves b (mutato's) in place. An unreadable version is never newer.
    static bool IsNewer(string a, string b) =>
        Version.TryParse(a.Split('-')[0], out var va) && Version.TryParse(b.Split('-')[0], out var vb) && va > vb;

    /// <summary>The shared framework the .NET host couldn't find to start a worker on, read from the host's own
    /// "You must install or update .NET" message, with the .NET location it looked in. Null for any other failure.
    /// </summary>
    internal static (string Name, string Version, string? Location)? MissingFramework(string? stderr)
    {
        if (stderr is null || !stderr.Contains("You must install or update .NET", StringComparison.Ordinal))
        {
            return null;
        }
        var framework = Regex.Match(stderr, @"^Framework: '(?<name>[^']+)', version '(?<version>[^']+)'",
            RegexOptions.Multiline);
        if (!framework.Success)
        {
            return null;
        }
        var location = Regex.Match(stderr, @"^\.NET location: (?<dir>.+?)\s*$", RegexOptions.Multiline);
        return (framework.Groups["name"].Value, framework.Groups["version"].Value,
            location.Success ? location.Groups["dir"].Value : null);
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

    /// <summary>The host this worker says it built, which a fallback can make different from the one it
    /// was asked for. Null from a worker that doesn't say.</summary>
    internal string? ReportedHost
    {
        get; init;
    }

    /// <summary>This worker's number in the run trace.</summary>
    internal int TraceId
    {
        get;
    }

    readonly Activity? span;
    int runs;
    int ended;

    internal Worker(
        Process process,
        Task<string> stderr,
        bool prg,
        int testCount,
        int traceId = 0,
        Activity? span = null)
    {
        this.process = process;
        this.stderr = stderr;
        Prg = prg;
        TestCount = testCount;
        TraceId = traceId;
        this.span = span;
    }

    /// <summary>CPU this worker has used so far, the most memory it has held, and what it holds now. Null once it has
    /// exited. macOS keeps no peak for a running process (<see cref="Process.PeakWorkingSet64"/> is 0 there), so the
    /// most it has held is what it holds now: a floor on the peak, as the cold readings take it (<see
    /// cref="ProcessCpuMeter"/>). At 0 the warm lanes never grew and the memory plan had no sizes.</summary>
    internal (TimeSpan Cpu, long PeakBytes, long Bytes)? Usage()
    {
        try
        {
            // Under the process's read lock: the run's meter reads the same process from the admission path.
            return ProcessCpuMeter.Read(process, () =>
            {
                if (process.HasExited)
                {
                    return ((TimeSpan, long, long)?)null;
                }

                process.Refresh();
                var now = process.WorkingSet64;
                return (process.TotalProcessorTime, Math.Max(now, process.PeakWorkingSet64), now);
            });
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Resets the most memory this worker has held to what it holds now, so the next <see cref="Usage"/>'s peak
    /// is what it reached since (#643): on Linux, through <c>/proc/&lt;pid&gt;/clear_refs</c>, which resets the
    /// high-water mark the peak is read from. False where it can't, and the peak stays the worker's over its life.
    /// </summary>
    internal bool ResetPeak()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        try
        {
            File.WriteAllText($"/proc/{process.Id}/clear_refs", "5");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The exit code, if the process exits within <paramref name="waitMs"/>; null while it still runs. The wait
    /// covers a worker whose closed pipe was read before its exit was. <see cref="int.MinValue"/> when it exited but
    /// its code can't be read.</summary>
    internal int? ExitCodeWithin(int waitMs)
    {
        try
        {
            return process.WaitForExit(waitMs) ? process.ExitCode : null;
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException
            or System.ComponentModel.Win32Exception)
        {
            return int.MinValue;
        }
    }

    /// <summary>The next RUN command's place in this worker's life, counted from 1.</summary>
    internal int NextRunSequence() => Interlocked.Increment(ref runs);

    // Once: a worker asked to leave can be killed for overstaying, and the first reason is the real one.
    void EndSpan(string reason)
    {
        if (span is null || Interlocked.Exchange(ref ended, 1) != 0)
        {
            return;
        }

        span.SetTag("ended", reason);
        span.SetTag("runs", Volatile.Read(ref runs));
        try
        {
            if (process.HasExited)
            {
                span.SetTag("exit_code", process.ExitCode);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            // Nothing to say about a process we can't read.
        }

        span.Stop();
    }

    public async Task SendAsync(string line)
    {
        await process.StandardInput.WriteLineAsync(line);
        await process.StandardInput.FlushAsync();
    }

    /// <summary>Where this worker's unsolicited BIND notices go (#334) — set by the pool, which
    /// owns the run-wide tally. Both readers below sideline them, because they arrive whenever the
    /// resolver happens to cross the threshold and never in reply to anything.</summary>
    internal Action<BindNotice>? OnBindNotice
    {
        get; set;
    }

    public Task<string?> ReadUntilAsync(string prefix, int timeoutMs) =>
        ReadUntil(process, prefix, timeoutMs, OnBindNotice);

    /// <summary>Runs as a kill starts: a fresh try's worker stops standing for its try (<see
    /// cref="ProcessCpuMeter.Retire"/>).</summary>
    internal Action? OnKill
    {
        get; init;
    }

    /// <param name="why">Why it's being killed, for the run trace.</param>
    public void Kill(string why = "killed")
    {
        OnKill?.Invoke();
        // Before the kill: a worker that had already died is what makes this a crash, not a kill.
        EndSpan(why);
        try
        {
            process.Kill(true);
        }
        catch { }
    }

    /// <summary>Read a COVER or RECHECK pass to its reply; see <see cref="SuitePassReader"/>.</summary>
    internal Task<SuitePassEnd<T>> ReadSuitePassAsync<T>(Func<string, T?> parseReply, TimeSpan silence,
        Action<int>? onProgress = null, Action<QuirkNotice>? onQuirk = null, Action<string>? observe = null) where T : struct =>
        SuitePassReader.ReadAsync(
            process.StandardOutput,
            parseReply,
            silence,
            onProgress,
            onQuirk,
            OnBindNotice,
            observe);

    /// <summary>Ask the worker to leave, and make sure it does: a worker stuck in a hung test never
    /// reads the BYE, and would outlive the run.</summary>
    public async Task ByeAsync()
    {
        try
        {
            await SendAsync("BYE");
            if (process.WaitForExit(2000))
            {
                EndSpan("bye");
                return;
            }
        }
        catch { }
        Kill("bye-overstayed");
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
    static readonly string[] CrashBanners = {
        "Unhandled exception",
        "Stack overflow",
        "Process terminated",
        "Fatal error",
        "Application terminated"
    };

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

    // Non-matching lines are DISCARDED, which is what makes an unsolicited reply safe at all —
    // PRG has always relied on it, and BIND (#334) joins it. onBind is the one such line a caller
    // wants back rather than dropped.
    internal static Task<string?> ReadUntil(
        Process p,
        string prefix,
        int timeoutMs,
        Action<BindNotice>? onBind = null,
        bool overall = false) =>
        ReadUntil(p.StandardOutput, prefix, timeoutMs, onBind, overall);

    // Split from the Process overload for the line-routing test in Cli.Tests: the ordering below
    // is load-bearing (see the BIND comment) and a stdio-shaped unit test is the cheap way to pin it.
    // timeoutMs is a silence limit, re-armed by every line, unless overall: then it bounds the whole
    // wait, so a worker that keeps printing without ever answering still runs out of time.
    internal static async Task<string?> ReadUntil(
        TextReader stdout,
        string prefix,
        int timeoutMs,
        Action<BindNotice>? onBind = null,
        bool overall = false)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            var wait = overall ? (int)(deadline - Environment.TickCount64) : timeoutMs;
            if (wait <= 0)
            {
                return null;
            }

            var read = stdout.ReadLineAsync();
            if (await Task.WhenAny(read, Task.Delay(wait)) != read)
            {
                return null;
            }

            var l = await read;
            if (l is null)
            {
                return null;
            }

            // BEFORE the prefix test, not after: the coverage pass reads with prefix "" (any
            // line), so a BIND would otherwise come back as an ordinary reply and be dropped by a
            // caller that has no idea what it is — losing every notice from the one worker that
            // runs the whole suite. Sidelined and read past, never returned.
            if (onBind is not null && BindNotice.Parse(l) is { } notice)
            {
                onBind(notice);
                continue;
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

            // A BIND notice is not progress — it must not re-arm the silence timeout, or a worker
            // stuck in a resolve loop would look alive. Recorded and otherwise read past (#334),
            // and tested first for the same reason ReadUntil does it.
            if (OnBindNotice is { } sink && BindNotice.Parse(l) is { } notice)
            {
                sink(notice);
                continue;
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
