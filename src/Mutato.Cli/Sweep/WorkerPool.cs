using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mutato.Cli.Build;
using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Presentation;
using Mutato.Cli.Setup;
using Mutato.Cli.Tracing;

namespace Mutato.Cli.Sweep;

// Launches and owns the recipe for warm/coverage worker processes: the suite's own test app
// (`dotnet exec tests.dll`) with mutato's agent as a startup hook (src/Mutato.Agent), which takes the process over
// before the suite's Main, loads the instrumented target in-process and streams line-oriented commands/results over
// stdio. SpawnAsync hands back a live Worker, or null (having surfaced the worker's stderr) if it dies before
// signalling READY.
internal sealed class WorkerPool : IWorkerPool, IDisposable
{
    readonly string tests;
    readonly string self;
    readonly string? host;
    readonly string? spawnHost;
    readonly TestSelection? selection;

    /// <summary>The agent the workers load, shipped in agent/ beside mutato and apart from mutato's own assemblies:
    /// nothing of mutato's but the agent's few files is ever in a suite's process.</summary>
    internal static string AgentDll(string self) => Path.Combine(
        Path.GetDirectoryName(self)!,
        "agent",
        "mutato-agent.dll");

    /// <param name="host">The host the run asked for (null: auto), as traces report it.</param>
    /// <param name="effectiveHost">The host the parent's gate settled on, passed to every worker so none
    /// re-derives it: auto-selection reads the suite's assemblies, which is not free per spawn, and one
    /// decision cannot drift between parent and child. Null: workers get <paramref name="host"/>.</param>
    /// <param name="time">The clock its workers' waits and readings go by.</param>
    public WorkerPool(string tests, string self, string? host, TestSelection? selection, TimeProvider time,
        string? effectiveHost = null, IdBases? idBases = null, MSTestConfiguration? mstestSettings = null)
    {
        Time = time;
        Cpu = new ProcessCpuMeter(time);
        IdBases = idBases;
        this.tests = tests;
        this.self = self;
        this.host = host;
        spawnHost = effectiveHost ?? host;
        this.selection = selection;
        this.mstestSettings = mstestSettings;
        RuntimeSetup = RuntimeSetupOf(tests, out rollsForward);
        hooksOnConfig = HooksOnCopy(tests);
        Folder = new OutputFolder(tests, spawnHost is not { } sh || TestHostRegistry.Info(sh).StartsInCopies);
    }

    /// <summary>The tests' output folder and the copies each test process starts in.</summary>
    internal OutputFolder Folder
    {
        get;
    }

    /// <inheritdoc/>
    public TimeProvider Time
    {
        get;
    }

    /// <summary>The oldest .NET the agent runs on: its own TargetFramework (src/Mutato.Agent).</summary>
    internal const int AgentFloorMajor = 8;

    // The tests ask for a runtime older than the agent's floor (net6.0, netcoreapp3.1), so their app starts with
    // `--roll-forward LatestMajor`, on the newest .NET installed.
    readonly bool rollsForward;
    readonly MSTestConfiguration? mstestSettings;

    // A copy of the tests' runtimeconfig with startup hooks turned back on, when theirs turns them off (see
    // HooksOff); every worker starts with `--runtimeconfig` naming it. Null: the tests' own file is used as is.
    readonly string? hooksOnConfig;

    const string HooksSwitch = "System.StartupHookProvider.IsSupported";

    /// <summary>The runtime every process that runs the suite starts on, as the run history's setup names it
    /// (<see cref="RunHistory.SetupOf"/>): <see cref="RuntimeKey"/> of the tests' own runtimeconfig, which every worker
    /// and every cold exec starts from, so a verdict is reused only on the same runtime under the same startup
    /// properties, and an edit to the runtimeconfig alone (InvariantGlobalization turned on) stops reuse. Empty when
    /// the tests have none. An unreadable one is a key no other run has, so those verdicts are never reused and none is
    /// reused into this run. Tests older than the agent's floor, which run rolled forward, key apart from the same
    /// runtimeconfig run as written.</summary>
    public string RuntimeSetup
    {
        get;
    }

    static string RuntimeSetupOf(string tests, out bool rollsForward)
    {
        rollsForward = false;
        var testRc = Path.ChangeExtension(tests, ".runtimeconfig.json");
        if (!File.Exists(testRc))
        {
            return "";
        }
        try
        {
            if (JsonNode.Parse(File.ReadAllText(testRc), documentOptions: RuntimeConfigJson) is JsonObject testNode)
            {
                rollsForward = OlderThanAgent(testNode);
                var rolledTo = rollsForward
                    ? $"latest-major:{NewestReleaseMajor(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(
                        System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()))!) ?? 0};"
                    : "";
                return rolledTo + RuntimeKey(testNode);
            }
        }
        catch { }
        return "unkeyed-" + Guid.NewGuid().ToString("N")[..16];
    }

    /// <summary>The newest Microsoft.NETCore.App major in <paramref name="sharedFramework"/> (an install's
    /// shared/Microsoft.NETCore.App), which is where `--roll-forward LatestMajor` lands: a release, unless only
    /// previews are installed. Mutato's own runtime came from the same install, which every worker's `dotnet` normally
    /// is. Null when it lists none.</summary>
    internal static int? NewestReleaseMajor(string sharedFramework)
    {
        var versions = Directory.Exists(sharedFramework)
            ? Directory.GetDirectories(sharedFramework).Select(Path.GetFileName).OfType<string>().ToList()
            : [];
        var releases = versions.Where(v => !v.Contains('-')).ToList();
        return (releases.Count > 0 ? releases : versions)
            .Select(v => int.TryParse(v.Split('.')[0], out var major) ? major : (int?)null)
            .Max();
    }

    /// <summary>Whether a runtimeconfig asks for a Microsoft.NETCore.App older than the agent runs on
    /// (<see cref="AgentFloorMajor"/>). One that names no version is taken at its word.</summary>
    internal static bool OlderThanAgent(JsonObject config) =>
        config["runtimeOptions"] is JsonObject ro
        && CoreVersion(Frameworks(ro)) is { } version
        && int.TryParse(version.Split('.')[0], out var major)
        && major < AgentFloorMajor;

    static readonly JsonDocumentOptions RuntimeConfigJson = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>Why the agent can't run in this suite's process, or null when it can: the agent is a startup hook in
    /// the tests' own app, so the tests need a runtimeconfig (their app is what starts).</summary>
    internal static string? CannotHost(string tests) =>
        File.Exists(Path.ChangeExtension(tests, ".runtimeconfig.json"))
            ? null
            : $"{Path.GetFileName(tests)} has no runtimeconfig.json beside it — mutato runs the tests inside their own "
              + "app, and a .NET test project builds one";

    /// <summary>Whether the tests' app starts with startup hooks off. PublishAot and PublishTrimmed write
    /// <c>System.StartupHookProvider.IsSupported: false</c> into the build's runtimeconfig; a Debug build's
    /// runtimeconfig.dev.json turns them back on (for hot reload), and the host reads it over the main file, so only
    /// a Release build is left with them off. An unreadable file is left to the .NET host's own error.</summary>
    internal static bool HooksOff(string tests)
    {
        var testRc = Path.ChangeExtension(tests, ".runtimeconfig.json");
        return Switch(testRc) is false && Switch(Path.ChangeExtension(testRc, ".dev.json")) is not true;

        static bool? Switch(string path)
        {
            try
            {
                return File.Exists(path)
                    && JsonNode.Parse(
                        File.ReadAllText(path),
                        documentOptions: RuntimeConfigJson)?["runtimeOptions"]?["configProperties"]?[HooksSwitch] is { } flag
                    && flag.GetValueKind() is JsonValueKind.True or JsonValueKind.False
                    ? flag.GetValueKind() == JsonValueKind.True
                    : null;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>When <see cref="HooksOff"/>: a copy of the tests' runtimeconfig (and its dev file) with only the
    /// startup-hook switch turned on, in a folder of its own in the run's temp folder, under the tests' file name. The build output is
    /// untrimmed, so nothing the switch guards is missing; every other property stays the suite's. Null when the
    /// tests' own file serves.</summary>
    static string? HooksOnCopy(string tests)
    {
        if (!HooksOff(tests))
        {
            return null;
        }
        var testRc = Path.ChangeExtension(tests, ".runtimeconfig.json");
        var config = JsonNode.Parse(File.ReadAllText(testRc), documentOptions: RuntimeConfigJson)!.AsObject();
        config["runtimeOptions"]!["configProperties"]![HooksSwitch] = true;
        // In the run's own temp folder, which an Environment.Exit or a killed run's successor still clears.
        var dir = Directory.CreateDirectory(
            Path.Combine(RunTemp.Current.Dir, "runtimeconfig-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var copy = Path.Combine(dir, Path.GetFileName(testRc));
        File.WriteAllText(copy, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        if (File.Exists(Path.ChangeExtension(testRc, ".dev.json")))
        {
            File.Copy(Path.ChangeExtension(testRc, ".dev.json"), Path.ChangeExtension(copy, ".dev.json"));
        }
        return copy;
    }

    /// <summary>The id base of each instrumented assembly the tests load (ADR 0002), handed to every process that runs
    /// the suite, the pool's and the cold phase's bare execs alike. Null: none, every base 0.</summary>
    public IdBases? IdBases
    {
        get;
    }

    // The run-wide tally of unsolicited BIND notices. It lives on the POOL rather than on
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
    /// <see cref="BindMissOdometer.RecurringMissThreshold"/>.</summary>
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
    }

    public void Dispose()
    {
        Folder.Dispose();
        if (hooksOnConfig is not null)
        {
            try
            {
                Directory.Delete(Path.GetDirectoryName(hooksOnConfig)!, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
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
    /// discovery came back empty is the suite's own problem, not the worker's (an adapter package with no asset for its
    /// TFMs gets the .NET Framework build, which throws in discovery on .NET), and plain <c>dotnet test</c> shows the
    /// same thing.</summary>
    internal static string StartFailure(string? workerStderr, string? testsProject, TestSelection? selection,
        string relativeTo)
    {
        if (MissingFramework(workerStderr) is var (name, version, location))
        {
            var where = location is null ? "" : $" in {location.TrimEnd('/', '\\')}";
            return $"can't start a worker: {name} {version} isn't installed{where}. Workers run the tests on the runtime "
                + "their runtimeconfig asks for; install that .NET runtime (`dotnet --list-runtimes` lists what is).";
        }
        if (workerStderr?.Contains(WorkerExit.DiscoveredNoTests, StringComparison.Ordinal) != true)
        {
            return "worker failed to start";
        }
        if (selection is not null)
        {
            return $"the suite discovers no tests for {selection.Describe()} — nothing to measure mutants against. "
                + "check that the test selection leaves a test to run.";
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

    /// <inheritdoc/>
    public async Task<IWorker?> StartAsync(WorkerStart start) => await SpawnAsync(start.ActiveMutant, start.Why,
        start.ReadyTimeoutMs, start.DeadlineMs, start.ColdTry, start.SharesLaneFolder);

    /// <inheritdoc/>
    public long LargestProcessBytes() => Cpu.LargestBytes();

    /// <param name="activeMutant">Active from the moment the process starts, as in a cold run, so that
    /// whatever the suite's startup and discovery build, they build under it.</param>
    /// <param name="why">Why this worker exists, for the run trace.</param>
    /// <param name="readyTimeoutMs">How long startup and discovery may take, in all, before the worker counts as not
    /// started.</param>
    /// <param name="deadlineMs">A cooperative deadline armed from process start, as a cold one-shot's is, so a mutant
    /// that hangs static initialization stops at its checkpoints instead of running out the READY wait (0: none).
    /// The first run re-arms it with its own budget.</param>
    /// <param name="freshTry">A fresh worker's try ahead of a cold run, which cold admission counts apart.
    /// </param>
    /// <param name="lane">A warm lane worker, which may share the lanes' copy of the tests' folder
    /// (<see cref="OutputFolder.For"/>); anything else gets a fresh one.</param>
    /// <param name="folder">The folder to start in, which the caller keeps and removes; null takes one from
    /// <see cref="Folder"/> that goes when the worker exits.</param>
    internal async Task<Worker?> SpawnAsync(int? activeMutant = null, string why = "lane", int readyTimeoutMs = WorkerStart.DefaultReadyTimeoutMs,
        int deadlineMs = 0, bool freshTry = false, bool lane = false, OutputFolderCopy? folder = null,
        CancellationToken abort = default)
    {
        var traceId = Interlocked.Increment(ref workerIds);
        var span = RunTrace.Worker(TraceRun, traceId, why, activeMutant, host);
        var spawned = Time.GetTimestamp();
        // A folder the caller passes stays the caller's to remove; one taken here goes with the worker.
        var owned = folder is null;
        folder ??= Folder.For(lane);
        var slot = TestSlot.Take();
        var psi = WorkerPsi(folder.Tests, slot);
        if (activeMutant is { } id)
        {
            psi.Environment["MUTANT_ACTIVE_ID"] = id.ToString();
            if (deadlineMs > 0)
            {
                psi.Environment["MUTANT_DEADLINE_MS"] = deadlineMs.ToString();
            }
        }

        // The worker's copy and its slot go once it has exited, however it ends.
        void Release()
        {
            slot.Dispose();
            if (owned)
            {
                folder.Dispose();
            }
        }

        var wp = new Process { StartInfo = psi, EnableRaisingEvents = true };
        wp.Exited += (_, _) => Release();
        try
        {
            wp.Start();
        }
        catch
        {
            Release();
            throw;
        }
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
        // A worker killed by the abort reads as one that died before READY: the caller tells the two apart.
        var stopOnAbort = abort.Register(() =>
        {
            try
            {
                wp.Kill(entireProcessTree: true);
            }
            catch { /* already gone */ }
        });
        try
        {
            ready = await Worker.ReadUntil(wp, "READY", readyTimeoutMs, Time, b => RecordBind(identity, b),
                overall: true);
        }
        catch
        {
            // A fault here unwinds past the kill below, and a worker left tagged would stand for another try.
            Cpu.Retire(wp);
            throw;
        }
        finally
        {
            stopOnAbort.Dispose();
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
            if (!string.IsNullOrWhiteSpace(err) && MissingFramework(err) is null && !abort.IsCancellationRequested)
            {
                Out.Warn(Worker.StderrDigest(err));
            }
            span?.SetTag("ended", "no-ready");
            span?.Stop();
            return null;
        }

        var line = ReadyLine.Parse(ready);
        var worker = new Worker(wp, errTask, line.Prg, line.Cases, Time, traceId, span)
        {
            ReportedHost = line.Host,
            OnBindNotice = b => RecordBind(identity, b),
            OnKill = freshTry ? () => Cpu.Retire(wp) : null,
        };
        var readyMs = Time.GetElapsedTime(spawned).TotalMilliseconds;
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

    /// <summary>The cold-phase one-shot recipe, for the hosts whose <see cref="TestHostInfo.ColdViaWorker"/> is set:
    /// the normal worker spawn plus --cold-run, which runs the (class-scoped) suite once and exits with the verdict.
    /// Caller sets MUTANT_ACTIVE_ID.</summary>
    internal ProcessStartInfo ColdRunPsi(OutputFolderCopy folder, TestSlot slot)
    {
        var psi = WorkerPsi(folder.Tests, slot, cold: true);
        psi.RedirectStandardInput = false; // the one-shot reads no commands
        return psi;
    }

    /// <param name="tests">The tests' assembly in the folder the process starts in (<see cref="OutputFolder"/>).</param>
    ProcessStartInfo WorkerPsi(string tests, TestSlot slot, bool cold = false)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        // Before the run settings' own variables, which stand over it.
        slot.ApplyTo(psi);
        var args = new List<string> { "--test-assembly", tests };
        if (spawnHost is { } h)
        {
            args.Add("--host");
            args.Add(h);
        }
        args.AddRange(selection?.WorkerArgs() ?? []);
        if (cold)
        {
            args.Add("--cold-run");
        }
        if (mstestSettings is { } settings)
        {
            args.AddRange(["--mstest-config", settings.TestConfig]);
            if (settings.RunSettings is { } runSettings)
            {
                args.AddRange(["--mstest-settings", runSettings]);
            }
            if (settings.Filter is { } filter)
            {
                args.AddRange(["--mstest-filter", filter]);
            }
            if (settings.MinimumExpectedTests is { } minimum && selection is null)
            {
                args.AddRange([
                    "--mstest-minimum",
                    minimum.ToString(System.Globalization.CultureInfo.InvariantCulture)
                ]);
            }
            foreach (var (name, value) in settings.EnvironmentVariables)
            {
                psi.Environment[name] = value;
            }
        }

        // The suite's own app, under its own runtimeconfig and deps.json, from its own folder, with the agent as a
        // startup hook that takes the process over before Main. A hook the user set runs first, as it would under
        // `dotnet test`. The agent clears both variables from its own environment, so a process the tests start
        // isn't taken over too.
        psi.ArgumentList.Add("exec");
        if (rollsForward)
        {
            psi.ArgumentList.Add("--roll-forward");
            psi.ArgumentList.Add("LatestMajor");
        }
        if (hooksOnConfig is not null)
        {
            psi.ArgumentList.Add("--runtimeconfig");
            psi.ArgumentList.Add(hooksOnConfig);
        }
        psi.ArgumentList.Add(tests);
        psi.WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(tests))!;
        var hooks = Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS");
        psi.Environment["DOTNET_STARTUP_HOOKS"] = string.IsNullOrEmpty(hooks)
            ? AgentDll(self)
            : hooks + Path.PathSeparator + AgentDll(self);
        psi.Environment[EnvKnobs.AgentArgs.Name] = string.Join('\n', args);
        psi.Environment["TESTINGPLATFORM_TELEMETRY_OPTOUT"] = "1";
        TestHostEnv.Scrub(psi);
        IdBases.ApplyTo(psi, IdBases);
        return psi;
    }

    /// <summary>How the run history keys a runtimeconfig: the Microsoft.NETCore.App version it asks for, then a hash of
    /// its runtimeOptions with every object's keys in ordinal order, which covers its configProperties, its extra
    /// shared frameworks and its rollForward. The same options give the same key whatever order a file lists them
    /// in.</summary>
    internal static string RuntimeKey(JsonObject config)
    {
        var ro = config["runtimeOptions"] as JsonObject;
        var core = ro is null ? null : CoreVersion(Frameworks(ro));
        var canonical = new StringBuilder();
        Canonical(ro, canonical);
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

    // The version of the first Microsoft.NETCore.App entry that names one.
    static string? CoreVersion(List<JsonObject> frameworks) => (string?)frameworks.FirstOrDefault(
        f => string.Equals((string?)f["name"], CoreFramework, StringComparison.OrdinalIgnoreCase)
            && f["version"]?.GetValueKind() == JsonValueKind.String)?["version"];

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
internal sealed class Worker : IWorker
{
    readonly Process process;
    readonly Task<string> stderr;
    readonly TimeProvider time;

    /// <inheritdoc/>
    public bool ReportsProgress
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
    public int TraceId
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
        TimeProvider time,
        int traceId = 0,
        Activity? span = null)
    {
        this.process = process;
        this.time = time;
        this.stderr = stderr;
        ReportsProgress = prg;
        TestCount = testCount;
        TraceId = traceId;
        this.span = span;
    }

    /// <summary>CPU this worker has used so far, the most memory it has held, and what it holds now. Null once it has
    /// exited. macOS keeps no peak for a running process (<see cref="Process.PeakWorkingSet64"/> is 0 there), so the
    /// most it has held is what it holds now: a floor on the peak, as the cold readings take it (<see
    /// cref="ProcessCpuMeter"/>). At 0 the warm lanes never grew and the memory plan had no sizes.</summary>
    public (TimeSpan Cpu, long PeakBytes, long Bytes)? Usage()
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
                var cpu = ProcessTreeCpu.TryRead(process) ?? process.TotalProcessorTime;
                return (cpu, Math.Max(now, process.PeakWorkingSet64), now);
            });
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Resets the most memory this worker has held to what it holds now, so the next <see cref="Usage"/>'s peak
    /// is what it reached since: on Linux, through <c>/proc/&lt;pid&gt;/clear_refs</c>, which resets the
    /// high-water mark the peak is read from. False where it can't, and the peak stays the worker's over its life.
    /// </summary>
    public bool ResetPeak()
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
    public int? ExitCodeWithin(int waitMs)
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
    public int NextRunSequence() => Interlocked.Increment(ref runs);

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

    /// <summary>Where this worker's unsolicited BIND notices go — set by the pool, which
    /// owns the run-wide tally. Both readers below sideline them, because they arrive whenever the
    /// resolver happens to cross the threshold and never in reply to anything.</summary>
    internal Action<BindNotice>? OnBindNotice
    {
        get; set;
    }

    /// <inheritdoc/>
    public async Task<WorkerRun> RunAsync(RunCommand command, int setUpMs)
    {
        try
        {
            await SendAsync(RunCommand.Format(command.MutantId, command.TimeoutMs, command.InactivityMs,
                command.EnvelopeCeiling, command.Tests, command.SkippedInBaseline, command.CleanReplay));
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // It ended after the run before this one, so nothing here is this run's.
            return new WorkerRun(null, Sent: false);
        }

        RunResult? answer = null;
        try
        {
            var reply = $"RES {command.MutantId} ";
            var budget = AnswerBudgetMs(command);
            answer = RunResult.Parse(ReportsProgress
                ? await ReadResRollingAsync(reply, Saturate(setUpMs + budget + WorkerRun.GraceMs),
                    command.InactivityMs + WorkerRun.GraceMs)
                : await ReadUntil(process, reply, Saturate(budget + WorkerRun.GraceMs), time, OnBindNotice));
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The worker died mid-flight (its stdout closed): a mutant that crashed the host, or a host killed from
            // outside. No answer, rather than a fault that ends the whole sweep.
        }

        return new WorkerRun(answer)
        {
            TestStarted = lastRunStarted,
            EndedIdle = lastRunEndedIdle,
            IdleMs = lastRunIdleMs,
            Overstayed = lastRunOverstayed,
        };
    }

    static int Saturate(long ms) => (int)Math.Min(ms, int.MaxValue);

    /// <summary>The longest the worker may take over <paramref name="command"/> by its own budgets. An inline clean
    /// replay adds up to three steps to the deciding run (the replay, a clean control on a fresh thread, and the kill
    /// confirmed there), each bounded by the inactivity window and what an overstay takes to unwind.</summary>
    static long AnswerBudgetMs(RunCommand command)
    {
        if (!command.CleanReplay)
        {
            return command.TimeoutMs;
        }

        var step = command.InactivityMs > 0 ? Math.Min(command.TimeoutMs, command.InactivityMs) : command.TimeoutMs;
        return command.TimeoutMs + 3L * (step + 500L);
    }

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
            time,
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
        if (await Task.WhenAny(stderr, Task.Delay(TimeSpan.FromSeconds(2), time)) != stderr)
        {
            return null;
        }
        var err = await stderr;
        return string.IsNullOrWhiteSpace(err) ? null : StderrDigest(err);
    }

    // The .NET host prints a fixed banner when a process dies on an unhandled fault; that
    // banner + the innermost frames right after it are the diagnostic core. But it can sit
    // ANYWHERE in a large stderr — a crash mid-suite is preceded by the suite's own logging,
    // so a fixed head/tail window elides the one line that names the failure. Anchor the digest
    // on the runtime banner when present and keep the window forward from it. These are HOST
    // markers, not knowledge of any exception type.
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
    // PRG relies on it, and so does BIND. onBind is the one such line a caller
    // wants back rather than dropped.
    internal static Task<string?> ReadUntil(
        Process p,
        string prefix,
        int timeoutMs,
        TimeProvider time,
        Action<BindNotice>? onBind = null,
        bool overall = false) =>
        ReadUntil(p.StandardOutput, prefix, timeoutMs, time, onBind, overall);

    // Split from the Process overload for the line-routing test in Cli.Tests: the ordering below
    // is load-bearing (see the BIND comment) and a stdio-shaped unit test is the cheap way to pin it.
    // timeoutMs is a silence limit, re-armed by every line, unless overall: then it bounds the whole
    // wait, so a worker that keeps printing without ever answering still runs out of time.
    internal static async Task<string?> ReadUntil(
        TextReader stdout,
        string prefix,
        int timeoutMs,
        TimeProvider time,
        Action<BindNotice>? onBind = null,
        bool overall = false)
    {
        var deadline = Clock.NowMs(time) + timeoutMs;
        while (true)
        {
            var wait = overall ? (int)(deadline - Clock.NowMs(time)) : timeoutMs;
            if (wait <= 0)
            {
                return null;
            }

            if (await ReadLineWithin(stdout, wait, time) is not { } l)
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

    // The next line, or null at end of stream or after waitMs of silence. WaitAsync drops its timer once the read
    // completes, which matters on a wait made for every line a worker prints. The read itself takes no token
    // because ReadLineAsync on a redirected pipe can block past cancellation.
    static async Task<string?> ReadLineWithin(TextReader stdout, int waitMs, TimeProvider time)
    {
        try
        {
            return await stdout.ReadLineAsync().WaitAsync(TimeSpan.FromMilliseconds(waitMs), time);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    // What the read of the current run has seen, which RunAsync hands on as its WorkerRun.
    bool lastRunStarted, lastRunEndedIdle;
    long lastRunIdleMs;
    string? lastRunOverstayed;

    /// <summary>How fast the active mutant's code is running in this worker, from the run's
    /// <see cref="WorkerProtocol.TicksPrefix"/> lines, for the spin watch.</summary>
    public TickRate MutantRate
    {
        get;
    } = new();

    // Like ReadUntil, but with a rolling deadline: the worker streams throttled "PRG"
    // heartbeats on test start and completion, so a HANG is silence — give up after inactivityMs
    // without a line instead of waiting out the (suite-size-scaled) total budget. totalMs
    // stays the ceiling. While no test runs (the class fixtures' set-up, teardown) the worker
    // sends idle heartbeats instead: a fixture can take seconds to start with no test to
    // report (a Testcontainers database), and that is no hang, so they re-arm the window too.
    async Task<string?> ReadResRollingAsync(string prefix, int totalMs, int inactivityMs)
    {
        long start = Clock.NowMs(time), last = start, idleMs = 0;
        // When the current stretch with no test running began: the read starts in one.
        long? idleSince = start;
        lastRunStarted = false;
        lastRunEndedIdle = true;
        lastRunOverstayed = null;
        MutantRate.Reset();
        try
        {
            while (true)
            {
                var now = Clock.NowMs(time);
                var wait = (int)(Math.Min(start + totalMs, last + inactivityMs) - now);
                if (wait <= 0)
                {
                    return null;
                }

                if (await ReadLineWithin(process.StandardOutput, wait, time) is not { } l)
                {
                    return null;
                }

                // A BIND notice is not progress — it must not re-arm the silence timeout, or a worker
                // stuck in a resolve loop would look alive. Recorded and otherwise read past,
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

                if (WorkerProtocol.ParseOverstay(l) is { } overstayed)
                {
                    lastRunOverstayed = overstayed;
                    continue;
                }

                // Not progress either: a mutant that spins ticks on while it hangs.
                if (WorkerProtocol.ParseTicks(l) is { } ticks)
                {
                    MutantRate.Read(ticks, Clock.NowMs(time));
                    continue;
                }

                if (l.StartsWith("PRG ", StringComparison.Ordinal))
                {
                    last = Clock.NowMs(time);
                    lastRunEndedIdle = l.EndsWith(" " + WorkerProtocol.IdleBeat, StringComparison.Ordinal);
                    if (lastRunEndedIdle)
                    {
                        idleSince ??= last;
                    }
                    else
                    {
                        if (idleSince is { } since)
                        {
                            idleMs += last - since;
                            idleSince = null;
                        }

                        lastRunStarted = true;
                    }
                }
            }
        }
        finally
        {
            lastRunIdleMs = idleMs + (idleSince is { } since ? Clock.NowMs(time) - since : 0);
        }
    }
}
