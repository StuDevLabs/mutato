using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using Mutato.HostContract;

namespace Mutato.Cli;

/// <summary>
/// THROWAWAY spike (2026-11-19): can a fresh collectible AssemblyLoadContext inside one long-lived
/// process stand in for a fresh worker process? Entered from the worker (all its setup applied) when
/// MUTATO_ALC_SPIKE is set; see docs/SPIKE-ALC-FRESH-WORKER.md.
///
/// Modes (MUTATO_ALC_SPIKE):
///   list  one ALC, discover + run everything; write every uid and its outcome to MUTATO_SPIKE_UIDS.
///   cost  MUTATO_SPIKE_ITERS fresh ALCs; each: create+discover, first run, second (steady) run, unload.
///         The first run is MUTATO_SPIKE_SUBSET tests (stride over the uid list; "all" = whole suite).
///   cold  for each mutant id in MUTATO_SPIKE_MUTANTS (one per line): activate it, then a fresh ALC,
///         discover, run the whole suite failing fast, record the verdict, deactivate, unload.
/// Every record is a JSON line appended to MUTATO_SPIKE_OUT.
/// </summary>
internal static class AlcSpike
{
    private static string outPath = "";
    private static TextWriter? origOut;
    private static TextWriter? origErr;
    private static Dictionary<string, string?> envAtStart = [];
    private static HashSet<string> switchesAtStart = [];
    private static readonly List<WeakReference> Pending = [];

    public static async Task<int> RunAsync(string mode, string hostKind, string testDll)
    {
        outPath = Environment.GetEnvironmentVariable("MUTATO_SPIKE_OUT") ?? "spike.jsonl";
        origOut = Console.Out;
        origErr = Console.Error;
        envAtStart = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value);
        switchesAtStart = AppContextKeys();
        var startMs = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
        var cpu0 = Environment.CpuUsage.TotalTime.TotalMilliseconds;
        Emit(new { kind = "start", mode, hostKind, pid = Environment.ProcessId, sinceProcessStartMs = startMs, cpuMs = cpu0 });

        // A mutated Debug.Assert must throw rather than FailFast, as on the hosts.
        XunitCold.Prepare();

        var uids = File.Exists(Env("MUTATO_SPIKE_UIDS", ""))
            ? File.ReadAllLines(Env("MUTATO_SPIKE_UIDS")).Select(l => l.Split('\t')).Where(p => p.Length > 1 && p[1] == "pass")
                .Select(p => p[0]).ToList()
            : [];

        switch (mode)
        {
            case "list":
            {
                var (rec, _) = await OneAlcAsync(hostKind, testDll, 0, [], [], failFast: false, steady: false,
                    hardTimeoutMs: 600_000);
                File.WriteAllLines(Env("MUTATO_SPIKE_UIDS"),
                    rec.Outcomes.Select(o => $"{o.Key}\t{(o.Value ? "pass" : "fail")}"));
                Emit(rec.ToJson("list", 0));
                break;
            }
            case "cost":
            {
                var iters = int.Parse(Env("MUTATO_SPIKE_ITERS", "5"));
                var subset = Subset(uids, Env("MUTATO_SPIKE_SUBSET", "all"));
                for (var i = 0; i < iters; i++)
                {
                    var (rec, wr) = await OneAlcAsync(hostKind, testDll, 0, subset, subset, failFast: false, steady: true,
                        hardTimeoutMs: 600_000);
                    Emit(rec.ToJson("cost", i));
                    await Task.Yield(); // off the completed context frame, which is still on this stack
                    Emit(UnloadReport(wr, i));
                }

                break;
            }
            case "cold":
            {
                var ids = File.ReadAllLines(Env("MUTATO_SPIKE_MUTANTS")).Select(l => l.Trim()).Where(l => l.Length > 0)
                    .Select(int.Parse).ToList();
                var deadline = int.Parse(Env("MUTATO_SPIKE_DEADLINE_MS", "30000"));
                var i = 0;
                foreach (var id in ids)
                {
                    var (rec, wr) = await OneAlcAsync(hostKind, testDll, id, [], [], failFast: true, steady: false,
                        hardTimeoutMs: deadline + 15_000, deadlineMs: deadline);
                    Emit(rec.ToJson("cold", i));
                    if (rec.Hung)
                    {
                        // A thread is still running the mutant: this process cannot go on (the outer
                        // loop restarts from the next id). Exactly what a production host would have to do.
                        origErr!.Flush();
                        Environment.Exit(3);
                    }

                    await Task.Yield(); // off the completed context frame, which is still on this stack
                    Emit(UnloadReport(wr, i));
                    i++;
                }

                break;
            }
            default:
                Console.Error.WriteLine($"unknown spike mode {mode}");
                return 2;
        }

        var settle = Stopwatch.StartNew();
        for (var r = 0; r < 20 && PendingAlive() > 0 && Environment.GetEnvironmentVariable("MUTATO_SPIKE_SETTLE") != "0"; r++)
        {
            await Task.Delay(250);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Emit(new { kind = "settle", ms = settle.Elapsed.TotalMilliseconds, pending = PendingAlive() });
        Emit(new { kind = "end", cpuMs = Environment.CpuUsage.TotalTime.TotalMilliseconds, pending = PendingAlive() });
        if (Environment.GetEnvironmentVariable("MUTATO_SPIKE_DUMP") is { Length: > 0 } dump && PendingAlive() > 0)
        {
            // Who pins the contexts: dump, then `gcroot` the TestScopedLoadContext instances.
            using var p = Process.Start(new ProcessStartInfo(Env("MUTATO_SPIKE_DOTNET_DUMP"),
                ["collect", "-p", Environment.ProcessId.ToString(), "-o", dump, "--type", "Full"]))!;
            p.WaitForExit();
        }

        return 0;
    }

    private static List<string> Subset(List<string> uids, string spec)
    {
        if (spec == "all" || uids.Count == 0)
        {
            return [];
        }

        var n = Math.Min(int.Parse(spec), uids.Count);
        var stride = uids.Count / (double)n;
        return [.. Enumerable.Range(0, n).Select(i => uids[(int)(i * stride)])];
    }

    private sealed class Record
    {
        public double CreateMs, CreateCpu, FirstMs, FirstCpu, SteadyMs, SteadyCpu;
        public int Tests, Ran, Failed;
        public string? FirstFailure, FailDetail;
        public bool Hung, Cancelled;
        public string? Error;
        public int ActiveId;
        public Dictionary<string, bool> Outcomes = new(StringComparer.Ordinal);
        public List<string> FailedUids = [];
        public int SteadyFailed;
        public Dictionary<string, object> Jit = [];

        public object ToJson(string kind, int iter) => new
        {
            kind,
            iter,
            id = ActiveId,
            createMs = CreateMs,
            createCpu = CreateCpu,
            firstMs = FirstMs,
            firstCpu = FirstCpu,
            steadyMs = SteadyMs,
            steadyCpu = SteadyCpu,
            tests = Tests,
            ran = Ran,
            failed = Failed,
            steadyFailed = SteadyFailed,
            jit = Jit,
            failedUids = FailedUids.Take(20),
            killer = FirstFailure,
            detail = FailDetail is null ? null : FailDetail[..Math.Min(300, FailDetail.Length)],
            hung = Hung,
            cancelled = Cancelled,
            error = Error,
            verdict = Error is not null ? "error" : Hung ? "timeout" : Failed > 0 ? "killed" : Cancelled ? "timeout" : "survived",
        };
    }

    private sealed class Sink(Record rec, CancellationTokenSource? bail) : IMutatoRunSink
    {
        public bool Steady;

        public void CaseStarting(string uid, string displayName) => MutantContext.RunningTest = null;

        public void CaseFinished(string uid)
        {
        }

        public void Result(string uid, bool passed, double millis, string? failDetail)
        {
            lock (rec)
            {
                if (Steady)
                {
                    if (!passed)
                    {
                        rec.SteadyFailed++;
                    }

                    return;
                }

                rec.Ran++;
                rec.Outcomes[uid] = passed && (!rec.Outcomes.TryGetValue(uid, out var p) || p);
                if (!passed)
                {
                    rec.Failed++;
                    rec.FailedUids.Add(uid);
                    if (rec.FirstFailure is null)
                    {
                        rec.FirstFailure = uid;
                        rec.FailDetail = failDetail;
                        bail?.Cancel();
                    }
                }
            }
        }

        public void NonVerdict(string? uid, double millis)
        {
        }
    }

    /// <summary>One fresh collectible ALC, start to finish. Returns only a weak reference to it, so nothing
    /// on this frame's state machine keeps it alive once the task completes.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(Record, WeakReference)> OneAlcAsync(string hostKind, string testDll, int activeId,
        List<string> firstUids, List<string> steadyUids, bool failFast, bool steady, int hardTimeoutMs, int deadlineMs = 0)
    {
        var rec = new Record { ActiveId = activeId };
        AssemblyLoadContext? alc = null;
        ISpikeDriver? driver = null;
        var metersBefore = AllMeters();
        if (activeId != 0)
        {
            MutantContext.ActiveId = activeId;
            if (deadlineMs > 0)
            {
                MutantContext.ArmDeadline(deadlineMs);
            }
        }

        try
        {
            var jit = JitTally.Start();
            var (w0, c0) = Now();
            (driver, alc) = Load(hostKind, testDll);
            var discover = driver.DiscoverAsync();
            if (await Task.WhenAny(discover, Task.Delay(hardTimeoutMs)) != discover)
            {
                rec.Hung = true;
                rec.Error = "discovery hung";
                return (rec, new WeakReference(alc));
            }

            await discover;
            MutantContext.CurrentTestResolver = driver.CurrentTest;
            rec.Tests = driver.TestCount;
            var (w1, c1) = Now();
            rec.Jit["create"] = jit.Mark();
            rec.CreateMs = w1 - w0;
            rec.CreateCpu = c1 - c0;

            using var bail = new CancellationTokenSource();
            var sink = new Sink(rec, failFast ? bail : null);
            var run = driver.RunAsync(firstUids, failFast, sink, bail.Token);
            if (await Task.WhenAny(run, Task.Delay(hardTimeoutMs)) != run)
            {
                rec.Hung = true;
                return (rec, new WeakReference(alc));
            }

            rec.Cancelled = await run;
            var (w2, c2) = Now();
            rec.Jit["first"] = jit.Mark();
            rec.FirstMs = w2 - w1;
            rec.FirstCpu = c2 - c1;

            if (steady)
            {
                sink.Steady = true;
                await driver.RunAsync(steadyUids, false, sink, CancellationToken.None);
                var (w3, c3) = Now();
                rec.Jit["steady"] = jit.Mark();
                rec.SteadyMs = w3 - w2;
                rec.SteadyCpu = c3 - c2;
            }
        }
        catch (Exception ex)
        {
            rec.Error = ex.GetType().Name + ": " + ex.Message;
        }
        finally
        {
            if (activeId != 0 && !rec.Hung)
            {
                MutantContext.DisarmDeadline();
                MutantContext.ActiveId = 0;
            }

            if (!rec.Hung)
            {
                // What the host itself pointed into the context.
                MutantContext.CurrentTestResolver = null;
                MutantContext.RunningTest = null;
                Assembly.SetEntryAssembly(null);
                if (Console.Out != origOut)
                {
                    Console.SetOut(origOut!);
                }

                if (Console.Error != origErr)
                {
                    Console.SetError(origErr!);
                }
            }
        }

        var wr = new WeakReference(alc);
        if (!rec.Hung)
        {
            alc?.Unload();
            if (ClearCaches)
            {
                ClearFrameworkCaches();
            }

            if (Scrub)
            {
                ScrubPins(metersBefore);
                // DispatchProxy (the TUnit driver's console client) keeps a proxy assembly per context in a
                // table keyed by the context, and that assembly's types point back at it: a cycle the
                // runtime's own strong handle on an unloading context never lets go of.
                var gen = typeof(DispatchProxy).Assembly.GetType("System.Reflection.DispatchProxyGenerator");
                var map = gen?.GetField("s_alcProxyAssemblyMap", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null);
                map?.GetType().GetMethod("Remove", [typeof(AssemblyLoadContext)])?.Invoke(map, [alc]);
            }
        }

        return (rec, wr);
    }

    private static readonly bool ClearCaches = Environment.GetEnvironmentVariable("MUTATO_SPIKE_CLEAR") == "1";

    /// <summary>What hot reload calls after an edit: every [MetadataUpdateHandler] ClearCache in the
    /// default context's (shared framework) assemblies, which drops their reflection caches, the ones that
    /// hold the old context's types.</summary>
    private static void ClearFrameworkCaches()
    {
        foreach (var asm in AssemblyLoadContext.Default.Assemblies)
        {
            foreach (var attr in asm.GetCustomAttributesData()
                         .Where(a => a.AttributeType.FullName == "System.Reflection.Metadata.MetadataUpdateHandlerAttribute"))
            {
                if (attr.ConstructorArguments[0].Value is Type handler
                    && handler.GetMethod("ClearCache", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                        [typeof(Type[])]) is { } clear)
                {
                    try
                    {
                        clear.Invoke(null, [null]);
                    }
                    catch
                    {
                    }
                }
            }
        }
    }

    private static readonly bool Scrub = Environment.GetEnvironmentVariable("MUTATO_SPIKE_SCRUB") == "1";

    private static List<System.Diagnostics.Metrics.Meter> AllMeters()
    {
        var l = StaticField(typeof(System.Diagnostics.Metrics.Meter), "s_allMeters") as IList;
        if (l is null)
        {
            return [];
        }

        lock (l)
        {
            return [.. l.Cast<System.Diagnostics.Metrics.Meter>()];
        }
    }

    /// <summary>Unhook what the context's code registered with process-global (default-context) state:
    /// corlib event handlers, trace listeners, meters created while it was loaded.</summary>
    private static void ScrubPins(List<System.Diagnostics.Metrics.Meter> before)
    {
        foreach (var (type, field) in new[]
                 {
                     (typeof(AppContext), "ProcessExit"), (typeof(AppContext), "UnhandledException"),
                     (typeof(AppContext), "FirstChanceException"), (typeof(TaskScheduler), "_unobservedTaskException"),
                 })
        {
            var f = type.GetField(field, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (f?.GetValue(null) is Delegate d)
            {
                var keep = d.GetInvocationList().Where(x => !(x.Method.DeclaringType?.Assembly.IsCollectible == true
                    || (x.Target is not null && IsCollectible(x.Target)))).ToArray();
                f.SetValue(null, Delegate.Combine(keep));
            }
        }

        foreach (var l in System.Diagnostics.Trace.Listeners.Cast<System.Diagnostics.TraceListener>().Where(IsCollectible).ToList())
        {
            System.Diagnostics.Trace.Listeners.Remove(l);
        }

        foreach (var m in AllMeters().Except(before))
        {
            m.Dispose();
        }

        timersClosed += CloseCollectibleTimers();
    }

    private static int timersClosed;

    /// <summary>Close every timer queued in corlib's TimerQueue whose callback or state is the context's.</summary>
    private static int CloseCollectibleTimers()
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        var tq = typeof(System.Threading.Timer).Assembly.GetType("System.Threading.TimerQueue")!;
        var tqt = typeof(System.Threading.Timer).Assembly.GetType("System.Threading.TimerQueueTimer")!;
        var queues = (Array)tq.GetProperty("Instances", Any)!.GetValue(null)!;
        var next = tqt.GetField("_next", Any)!;
        var cb = tqt.GetField("_timerCallback", Any)!;
        var st = tqt.GetField("_state", Any)!;
        var close = tqt.GetMethod("Close", Any, Type.EmptyTypes) ?? tqt.GetMethod("Dispose", Any, Type.EmptyTypes)!;
        var victims = new List<object>();
        foreach (var q in queues)
        {
            lock (q)
            {
                foreach (var head in new[] { "_shortTimers", "_longTimers" })
                {
                    for (var t = tq.GetField(head, Any)!.GetValue(q); t is not null; t = next.GetValue(t))
                    {
                        var d = cb.GetValue(t) as Delegate;
                        var state = st.GetValue(t);
                        if ((d is not null && (d.Method.DeclaringType?.Assembly.IsCollectible == true
                                || (d.Target is not null && IsCollectible(d.Target))))
                            || (state is not null && IsCollectible(state)))
                        {
                            victims.Add(t);
                        }
                    }
                }
            }
        }

        foreach (var t in victims)
        {
            close.Invoke(t, null);
        }

        return victims.Count;
    }

    /// <summary>JIT work per phase: methods and compile time from the runtime, and methods per owning
    /// namespace root from the runtime's MethodLoadVerbose events.</summary>
    private sealed class JitTally : System.Diagnostics.Tracing.EventListener
    {
        private static JitTally? instance;
        private readonly Dictionary<string, int> byRoot = [];
        private long methods0;
        private TimeSpan time0;

        public static JitTally Start()
        {
            instance ??= new JitTally();
            instance.Reset();
            return instance;
        }

        private void Reset()
        {
            lock (byRoot)
            {
                byRoot.Clear();
            }

            methods0 = System.Runtime.JitInfo.GetCompiledMethodCount();
            time0 = System.Runtime.JitInfo.GetCompilationTime();
        }

        public object Mark()
        {
            Dictionary<string, int> roots;
            lock (byRoot)
            {
                roots = new Dictionary<string, int>(byRoot);
            }

            var r = new
            {
                methods = System.Runtime.JitInfo.GetCompiledMethodCount() - methods0,
                jitMs = (System.Runtime.JitInfo.GetCompilationTime() - time0).TotalMilliseconds,
                byRoot = roots.OrderByDescending(kv => kv.Value).Take(8).ToDictionary(),
            };
            Reset();
            return r;
        }

        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime")
            {
                EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose,
                    (System.Diagnostics.Tracing.EventKeywords)0x10);
            }
        }

        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
        {
            if (e.EventName?.StartsWith("MethodLoadVerbose", StringComparison.Ordinal) != true || e.Payload is null)
            {
                return;
            }

            var i = e.PayloadNames!.IndexOf("MethodNamespace");
            var ns = i >= 0 ? e.Payload[i] as string ?? "" : "";
            var flagsAt = e.PayloadNames!.IndexOf("MethodFlags");
            // Generic instantiations over the suite's types are compiled for the context too.
            var root = ns.Split('.', '[', '`', '+')[0];
            var generic = ns.Contains('[');
            var key = generic ? root + "<>" : root;
            lock (byRoot)
            {
                byRoot[key] = byRoot.GetValueOrDefault(key) + 1;
            }
        }
    }

    private static (double Wall, double Cpu) Now() =>
        (Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency, Environment.CpuUsage.TotalTime.TotalMilliseconds);

    private static object UnloadReport(WeakReference wr, int iter)
    {
        var sw = Stopwatch.StartNew();
        var cpu0 = Environment.CpuUsage.TotalTime.TotalMilliseconds;
        var gcs = 0;
        for (; gcs < 10 && wr.IsAlive; gcs++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        var unloaded = !wr.IsAlive;
        if (!unloaded)
        {
            Pending.Add(wr);
        }

        var probe = Probe();
        return new
        {
            kind = "unload",
            iter,
            unloaded,
            gcs,
            ms = sw.Elapsed.TotalMilliseconds,
            cpuMs = Environment.CpuUsage.TotalTime.TotalMilliseconds - cpu0,
            pendingAlive = PendingAlive(),
            heapMb = GC.GetTotalMemory(false) / 1048576.0,
            rssMb = Environment.WorkingSet / 1048576.0,
            probe,
        };
    }

    private static int PendingAlive() => Pending.Count(w => w.IsAlive);

    /// <summary>Process-global state a context's code can leave behind, as seen from the host.</summary>
    private static object Probe()
    {
        var p = Process.GetCurrentProcess();
        var env = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value);
        var envChanged = env.Where(kv => !envAtStart.TryGetValue(kv.Key, out var v) || v != kv.Value).Select(kv => kv.Key)
            .Concat(envAtStart.Keys.Where(k => !env.ContainsKey(k))).ToList();
        var switches = AppContextKeys();
        var meters = StaticField(typeof(System.Diagnostics.Metrics.Meter), "s_allMeters") as IList;
        var meterNames = meters?.Cast<System.Diagnostics.Metrics.Meter>().GroupBy(m => m.Name).Where(g => g.Count() > 1)
            .Select(g => $"{g.Key}x{g.Count()}").ToList();
        return new
        {
            threads = p.Threads.Count,
            threadPool = ThreadPool.ThreadCount,
            envChanged,
            appContextAdded = switches.Except(switchesAtStart).Take(20).ToList(),
            meters = meters?.Count,
            dupMeters = meterNames,
            eventSources = System.Diagnostics.Tracing.EventSource.GetSources().Count(),
            consoleOut = Console.Out == origOut,
            collectibleHandlers = new
            {
                processExit = Collectible(StaticField(typeof(AppContext), "ProcessExit") as Delegate),
                unhandled = Collectible(StaticField(typeof(AppContext), "UnhandledException") as Delegate),
                firstChance = Collectible(StaticField(typeof(AppContext), "FirstChanceException") as Delegate),
                unobserved = Collectible(StaticField(typeof(TaskScheduler), "_unobservedTaskException") as Delegate),
                traceListeners = System.Diagnostics.Trace.Listeners.Cast<object>().Count(IsCollectible),
            },
            loadedCollectibleAsms = AppDomain.CurrentDomain.GetAssemblies().Count(a => a.IsCollectible),
            alcs = AssemblyLoadContext.All.Count(),
            timersClosed,
        };
    }

    private static HashSet<string> AppContextKeys()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in new[] { "s_switches", "s_dataStore" })
        {
            if (StaticField(typeof(AppContext), name) is IDictionary d)
            {
                lock (d)
                {
                    foreach (var k in d.Keys)
                    {
                        keys.Add(name[2..] + ":" + k);
                    }
                }
            }
        }

        return keys;
    }

    private static object? StaticField(Type t, string name) =>
        t.GetField(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(null);

    private static int Collectible(Delegate? d) =>
        d?.GetInvocationList().Count(x => x.Method.DeclaringType?.Assembly.IsCollectible == true
            || (x.Target is not null && IsCollectible(x.Target))) ?? 0;

    private static bool IsCollectible(object o) => o.GetType().Assembly.IsCollectible;

    private static string Env(string name, string? fallback = null) =>
        Environment.GetEnvironmentVariable(name) ?? fallback ?? throw new InvalidOperationException($"{name} not set");

    private static readonly object EmitGate = new();

    private static void Emit(object o)
    {
        lock (EmitGate)
        {
            File.AppendAllText(outPath, JsonSerializer.Serialize(o) + "\n");
        }
    }

    private interface ISpikeDriver
    {
        int TestCount { get; }
        Func<string?> CurrentTest { get; }
        Task DiscoverAsync();

        /// <summary>Returns whether the run was cancelled.</summary>
        Task<bool> RunAsync(List<string> uids, bool failFast, IMutatoRunSink sink, CancellationToken ct);
    }

    private static (ISpikeDriver, AssemblyLoadContext) Load(string hostKind, string testDll)
    {
        if (hostKind is "tunit-runner" or "tunit-direct")
        {
            var (d, alc) = IsolatedMtpHost.CreateIn<IMutatoTUnitDriver>(testDll, "Mutato.MtpDriver",
                "Mutato.MtpDriver.TUnitSessionDriver", collectible: true);
            return (new TUnitSpike(d), alc);
        }

        if (hostKind is "xunit")
        {
            var (d, alc) = IsolatedMtpHost.CreateIn<IMutatoXunitDriver>(testDll, "Mutato.XunitDriver",
                "Mutato.XunitDriver.XunitTestDriver", collectible: true);
            return (new XunitSpike(d), alc);
        }

        throw new InvalidOperationException($"spike: host {hostKind} not supported");
    }

    private sealed class TUnitSpike(IMutatoTUnitDriver d) : ISpikeDriver
    {
        private Func<string?>? current;
        public int TestCount => d.TestCount;
        public Func<string?> CurrentTest => current ??= d.BuildCurrentTestResolver();
        public Task DiscoverAsync() => d.DiscoverAsync(null);

        public async Task<bool> RunAsync(List<string> uids, bool failFast, IMutatoRunSink sink, CancellationToken ct)
        {
            GC.Collect(1, GCCollectionMode.Forced, blocking: true);
            var (cancelled, _) = await d.RunTestsAsync(uids, failFast, sequential: true, sink, ct);
            return cancelled;
        }
    }

    private sealed class XunitSpike(IMutatoXunitDriver d) : ISpikeDriver
    {
        private Func<string?>? current;
        public int TestCount => d.TestCount;
        public Func<string?> CurrentTest => current ??= d.BuildCurrentTestResolver();
        public Task DiscoverAsync() => d.DiscoverAsync(null);

        public async Task<bool> RunAsync(List<string> uids, bool failFast, IMutatoRunSink sink, CancellationToken ct)
        {
            if (uids.Count == 0 && !failFast)
            {
                await d.RunAllAsync(sink);
                return false;
            }

            try
            {
                return await d.RunTestsAsync(uids, sink, ct);
            }
            catch (OperationCanceledException)
            {
                return true;
            }
        }
    }
}
