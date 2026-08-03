using System.Reflection;
using System.Runtime.Loader;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;
using Mutato;

namespace Mutato.Cli;

/// <summary>
/// The warm host for VSTest-only suites (xUnit v2, NUnit, classic MSTest) — the LAST-RESORT
/// host, auto-selected only when neither xUnit v3's native runner nor a bindable MTP shim is
/// deployed (see <see cref="HostSelect"/>). It skips vstest.console/testhost entirely: the
/// VSTest adapter beside the tests (*.testadapter.dll) implements ITestDiscoverer /
/// ITestExecutor from the stable ObjectModel ABI, so we load it IN-PROCESS and drive
/// RunTests directly against stub IRunContext/IFrameworkHandle implementations — tests then
/// run in this process, which is what mutant activation and coverage recording require.
/// Discovery happens ONCE per worker; each RUN passes the cached TestCase subset (adapters
/// carry their own state in TestCase properties, so nothing re-discovers — E33 measured
/// 0.5–2ms per scoped re-run). Coverage attribution has no cross-framework ambient context
/// (xUnit v2 has none at all), so the runsettings force SERIAL execution and "the current
/// test" is a static cell bracketed by RecordStart/RecordEnd (E33 probed genuinely-serial
/// execution under these settings, not just a serialized reporting channel).
/// </summary>
internal static class VsTestWorker
{
    // The currently-executing test's uid, RecordStart/RecordEnd-bracketed — valid only
    // because execution is serial. Read by MutantContext.CurrentTestResolver at Hit time.
    private static string? currentUid;

    internal static void SetCurrentUid(string? uid) => Volatile.Write(ref currentUid, uid);

    /// <summary>Uid = the adapter-assigned TestCase.Id: deterministic (hash of executor uri +
    /// source + FQN), so it matches across the coverage worker and every warm worker.</summary>
    internal static string Uid(TestCase tc) => tc.Id.ToString("N");

    // Parallelism off in both dialects the adapters understand: RunConfiguration's generic
    // switch (the xUnit v2 and MSTest adapters honour it) and NUnit's own worker knob
    // (0 = run inline on the engine thread). DisableAppDomain is a no-op on modern .NET but
    // keeps a net-framework-shaped adapter from trying.
    internal const string SettingsXml = """
        <RunSettings>
          <RunConfiguration>
            <DisableAppDomain>true</DisableAppDomain>
            <DisableParallelization>true</DisableParallelization>
          </RunConfiguration>
          <NUnit>
            <NumberOfTestWorkers>0</NumberOfTestWorkers>
          </NUnit>
        </RunSettings>
        """;

    public static void Run(string testDll, string? testClass)
    {
        MutantContext.HostActive = true;   // user hooks (MutationTesting.IsActive) light up
        var ipc = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        Console.SetOut(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });

        // A mutated Debug.Assert would FailFast and kill the warm host; make it throw.
        if (Environment.GetEnvironmentVariable("MUTATE_NO_ASSERT_LISTENER") != "1")
        {
            System.Diagnostics.Trace.Listeners.Clear();
            System.Diagnostics.Trace.Listeners.Add(new ThrowingTraceListener());
        }

        var (adapters, cases) = AdapterSet.LoadAndDiscover(Path.GetDirectoryName(Path.GetFullPath(testDll))!, testDll, testClass);
        if (cases.Count == 0)
        {
            // A silent 0-case baseline would score everything Survived; die pre-READY so the
            // orchestrator surfaces this stderr instead ("worker failed to start").
            Console.Error.WriteLine(
                $"VSTest host: [{adapters.Names}] discovered 0 tests in {Path.GetFileName(testDll)}"
              + (testClass is null ? "" : $" for --test-class {testClass}"));
            Environment.Exit(1);
        }
        var byUid = cases.ToDictionary(Uid);
        MutantContext.CurrentTestResolver = () => Volatile.Read(ref currentUid);

        ipc.WriteLine($"READY {cases.Count} PRG");

        string? line;
        while ((line = Console.In.ReadLine()) is not null)
        {
            if (line == "BYE")
            {
                break;
            }

            if (line.StartsWith("COVER "))
            {
                MutantContext.ActiveId = 0;
                MutantContext.ClearCoverage();
                MutantContext.Recording = true;
                // Throttled "PRG <completed>" heartbeats: completed-CASE count, so the
                // orchestrator can show baseline progress against READY's case total.
                long coverLastPrg = 0;
                int coverDone = 0;
                var collector = new RunHandle
                {
                    OnCaseFinished = _ =>
                    {
                        var n = Interlocked.Increment(ref coverDone);
                        var now = Environment.TickCount64;
                        var seen = Interlocked.Read(ref coverLastPrg);
                        if (now - seen >= 500 && Interlocked.CompareExchange(ref coverLastPrg, now, seen) == seen)
                        {
                            lock (ipc)
                            {
                                ipc.WriteLine($"PRG {n}");
                            }
                        }
                    },
                };
                RunCases(adapters, cases, collector);
                MutantContext.Recording = false;
                var covFile = line.Substring(6);
                using (var w = new StreamWriter(covFile))
                {
                    foreach (var (mid, uids) in MutantContext.Coverage)
                    {
                        w.WriteLine($"{mid}\t{string.Join("\t", uids)}");
                    }
                }
                // Per-case baseline durations -> adaptive per-mutant timeout.
                using (var w = new StreamWriter(covFile + ".time"))
                {
                    foreach (var (uid, ms) in collector.CaseMillis)
                    {
                        w.WriteLine($"{uid}\t{ms:F1}");
                    }
                }
                // Per-test max magnitude reported through the cooperative envelope guard.
                var budgets = MutantContext.EnvelopeBaseline();
                if (budgets.Count > 0)
                {
                    using (var w = new StreamWriter(covFile + ".budget"))
                    {
                        foreach (var (uid, v) in budgets)
                        {
                            w.WriteLine($"{uid}\t{v:F1}");
                        }
                    }
                }

                if (collector.Failures.Count > 0)   // diagnostics: why baseline isn't green
                {
                    File.WriteAllLines(covFile + ".fail", collector.Failures);
                }

                ipc.WriteLine($"COVERED {MutantContext.Coverage.Count} {collector.Passed} {collector.Failed}");
                continue;
            }

            // RECHECK <covfile> — the SECOND unmutated pass (#170). Identical to COVER except its
            // coverage lands in a separate file, so the orchestrator can diff the two passes: a
            // mutant covered in pass 1 but absent in pass 2 sits in code that only runs on FIRST
            // TOUCH (a static memo, a Lazy<T>, one-time registration), and no warm worker that has
            // already run another mutant can honestly evaluate it — it belongs in a cold one-shot.
            // The pass/fail counts double as an in-process idempotence check on the suite itself:
            // a suite that cannot survive being run twice in one process makes every warm verdict
            // suspect, and also makes this diff meaningless (a test that failed early in pass 2
            // never reached the code whose absence we would otherwise read as "first touch only").
            if (line.StartsWith("RECHECK "))
            {
                MutantContext.ActiveId = 0;
                MutantContext.ClearCoverage();
                MutantContext.Recording = true;
                var reSink = new RunHandle();
                RunCases(adapters, cases, reSink);
                MutantContext.Recording = false;
                WorkerProtocol.WriteRecheck(line.Substring(8), reSink.Failures);
                ipc.WriteLine($"RECHECKED {MutantContext.Coverage.Count} {reSink.Passed} {reSink.Failed}");
                continue;
            }

            if (!line.StartsWith("RUN "))
            {
                continue;
            }
            // "RUN <id> <timeoutMs> <inactivityMs> <envelopeCeiling>\t<uid[ perTestBudgetMs]>..."
            var parts = line.Split('\t');
            var head = parts[0].Split(' ');
            int id = int.Parse(head[1]);
            int timeoutMs = head.Length > 2 ? int.Parse(head[2]) : 30000;
            double envelopeCeiling = head.Length > 4 ? double.Parse(head[4]) : 0;
            var run = new List<TestCase>(parts.Length - 1);
            var caseBudget = new Dictionary<string, int>();
            for (int i = 1; i < parts.Length; i++)
            {
                var f = parts[i].Split('\u001f');
                if (!byUid.TryGetValue(f[0], out var c))
                {
                    continue;
                }

                run.Add(c);
                if (f.Length > 1 && int.TryParse(f[1], out var b))
                {
                    caseBudget[f[0]] = b;
                }
            }
            MutantContext.ActiveId = id;
            // Bail on first failure: one failing covering test kills the mutant, so the rest
            // are waste. ITestExecutor has no fail-fast option, but it HAS Cancel() — and our
            // Handle records the failure before we cancel, so (unlike TUnit --fail-fast) the
            // verdict can't be dropped by the teardown; no defensive re-run is needed.
            // Poisoning the woven deadline additionally kills mutated-code time.
            bool bailed = false, timedOut = false;
            ITestExecutor? currentExec = null;
            void CancelRun()
            {
                // NUnit's ITestExecutor.Cancel() maps to MasterTestRunner.StopRun, whose
                // WorkItemTracker.WaitForCompletion DEADLOCKS under our serial
                // (NumberOfTestWorkers=0) in-process config — RunTests then never returns and
                // every kill degrades to a watchdog timeout + respawn (#83, NUnit3TestAdapter
                // 6.x). So skip Cancel() for the NUnit adapter and let RunTests finish: the
                // failure is already recorded (bail is a perf optimisation, not correctness),
                // and the poisoned woven deadline below makes the remaining covering tests'
                // mutated code abort fast, so the run returns in ~test time. xUnit v2 / MSTest
                // honour Cancel() without latching, so they still bail early.
                var exec = Volatile.Read(ref currentExec);
                if (exec is not null && !CancelDeadlocks(exec))
                {
                    try { exec.Cancel(); } catch { }
                }
                MutantContext.ArmDeadline(1);
            }
            // Throttled PRG heartbeats on test completion -> orchestrator hard-kills on
            // INACTIVITY (silence) instead of waiting out the full total budget.
            long lastPrg = 0;
            // Per-test watchdog: each covering test carries its OWN budget (from its
            // baseline); a hang is the CURRENT test overstaying it — detectable in ~1s even
            // when the mutant is also covered by legitimately slow tests.
            var inflight = new System.Collections.Concurrent.ConcurrentDictionary<string, (long start, int budget)>();
            var handle = new RunHandle
            {
                Quiet = true,   // mutant runs fail tests by design — no adapter log passthrough
                OnFirstFailure = () => { bailed = true; CancelRun(); },
                OnCaseStarting = uid => { if (caseBudget.TryGetValue(uid, out var b)) { inflight[uid] = (Environment.TickCount64, b); } },
                OnCaseFinished = uid => inflight.TryRemove(uid, out _),
                OnResult = uid =>
                {
                    // Multi-row theories: each row's result slides the case's window.
                    if (uid is not null && inflight.TryGetValue(uid, out var e))
                    {
                        inflight[uid] = (Environment.TickCount64, e.budget);
                    }

                    var now = Environment.TickCount64;
                    var seen = Interlocked.Read(ref lastPrg);
                    if (now - seen >= 200 && Interlocked.CompareExchange(ref lastPrg, now, seen) == seen)
                    {
                        lock (ipc)
                        {
                            ipc.WriteLine($"PRG {id}");
                        }
                    }
                },
            };
            MutantContext.EnvelopeCeiling = envelopeCeiling;   // arm the cooperative envelope guard (0 = off)
            MutantContext.ArmDeadline(timeoutMs);
            using var wdStop = new CancellationTokenSource();
            long deadlineAt = Environment.TickCount64 + timeoutMs;
            bool totalCancelled = false;
            var watchdog = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        await Task.Delay(100, wdStop.Token).ConfigureAwait(false);
                        var now = Environment.TickCount64;
                        // Total budget blown: cancel cooperatively and keep waiting — if the
                        // adapter never returns, the orchestrator's outer deadline hard-kills
                        // (mirrors the MTP host's platform --timeout behaviour).
                        if (!totalCancelled && now >= deadlineAt)
                        {
                            totalCancelled = timedOut = true;
                            CancelRun();
                        }

                        foreach (var kv in inflight)
                        {
                            if (now - kv.Value.start <= kv.Value.budget)
                            {
                                continue;
                            }
                            // Overstayed: cooperative kill first (Cancel + poisoned woven
                            // deadline). If still stuck shortly after, the wait is native/
                            // uncancellable — exit so the orchestrator respawns (~0.13s)
                            // instead of riding the mutant's total budget. Grace is verdict-
                            // neutral (hard-kill and coop kill both score Killed).
                            timedOut = true;
                            CancelRun();
                            await Task.Delay(500).ConfigureAwait(false);
                            if (!wdStop.IsCancellationRequested)
                            {
                                Environment.Exit(87);
                            }

                            return;
                        }
                    }
                }
                catch (OperationCanceledException) { }
            });
            try
            {
                RunCases(adapters, run, handle, ex => Volatile.Write(ref currentExec, ex));
            }
            catch (OperationCanceledException) { }
            finally { MutantContext.DisarmDeadline(); MutantContext.EnvelopeCeiling = 0; wdStop.Cancel(); }
            ipc.WriteLine($"RES {id} {handle.Passed} {handle.Failed} {(timedOut && !bailed ? 1 : 0)}");
        }
    }

    /// <summary>The cold-phase one-shot: run the (class-scoped) suite ONCE in this fresh
    /// process — MUTANT_ACTIVE_ID seeded the runtime state cells at load — and exit like a
    /// test runner: 0 all-passed, non-zero otherwise. Exists because a VSTest test app's
    /// auto-generated Main is EMPTY: `dotnet exec tests.dll` runs nothing and exits 0, which
    /// would score every cold .cctor mutant Survived.</summary>
    public static int RunCold(string testDll, string? testClass)
    {
        try
        {
            var (adapters, cases) = AdapterSet.LoadAndDiscover(Path.GetDirectoryName(Path.GetFullPath(testDll))!, testDll, testClass);
            if (cases.Count == 0)
            {
                // The warm worker discovered tests from this same deployment, so an empty
                // cold discovery means the mutant broke it — a kill, not an error.
                return 3;
            }

            var handle = new RunHandle { Quiet = true };
            RunCases(adapters, cases, handle);
            return handle.Failed > 0 ? 2 : 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("VSTest cold run crashed: " + ex.Message);
            return 1;   // non-zero = Killed — the mutant took the runner down with it
        }
    }

    /// <summary>Run <paramref name="run"/> through the owning executor(s) — a FRESH instance
    /// per call, because Cancel() latches on some adapters. RunTests blocks until the group
    /// completes; unexpected executor exceptions propagate (the worker dies, the orchestrator
    /// respawns and scores the mutant Killed — same policy as the xUnit v3 host).</summary>
    /// <summary>True for executors whose <see cref="ITestExecutor.Cancel"/> deadlocks under our
    /// serial in-process driving (NUnit's StopRun → WorkItemTracker.WaitForCompletion never
    /// completes with NumberOfTestWorkers=0). Such adapters must not be Cancel()-bailed — the run
    /// is let to finish instead (#83).</summary>
    internal static bool CancelDeadlocks(ITestExecutor exec) =>
        exec.GetType().FullName is { } n && n.StartsWith("NUnit.", StringComparison.Ordinal);

    private static void RunCases(AdapterSet adapters, IReadOnlyList<TestCase> run, RunHandle handle,
        Action<ITestExecutor>? onExecutor = null)
    {
        var ctx = new StubRunContext(SettingsXml);
        foreach (var group in run.GroupBy(adapters.ExecutorTypeFor))
        {
            var exec = (ITestExecutor)Activator.CreateInstance(group.Key)!;
            onExecutor?.Invoke(exec);
            exec.RunTests(group.ToList(), ctx, handle);
        }
    }
}

/// <summary>The private load context for the VSTest adapter set — see <see cref="AdapterSet.Load"/>
/// for why. Shares the VSTest ObjectModel ABI (and Mutato's runtime + the framework/system stack)
/// with the host so the discoverer/executor/TestCase/IFrameworkHandle types unify across the
/// boundary; private-loads everything the test deployment carries (the target's
/// Microsoft.Testing.Platform*, the MSTest framework, the test assembly, the mutated target) so
/// their platform version is the TARGET's, free of the worker's Default-context TPA pin.</summary>
internal sealed class AdapterLoadContext : AssemblyLoadContext
{
    private readonly string testDir;

    public AdapterLoadContext(string testDir)
        : base("mutato-vstest-adapters", isCollectible: false) => this.testDir = testDir;

    protected override Assembly? Load(AssemblyName name)
    {
        // Share with the host (defer to Default): the VSTest ObjectModel ABI mutato drives, and
        // Mutato's own runtime surface. Everything else the target deploys loads privately here.
        if (name.Name is null
            || name.Name.StartsWith("Microsoft.VisualStudio.TestPlatform", StringComparison.Ordinal)
            || name.Name is "Mutato" or "Mutato.Runtime")
        {
            return null;   // -> Default (shared identity)
        }

        var p = Path.Combine(testDir, name.Name + ".dll");
        return File.Exists(p) ? LoadFromAssemblyPath(p) : null;   // else -> Default (system/runtime)
    }
}

/// <summary>The loaded VSTest adapter surface of a test dir: every *testadapter*.dll's
/// discoverers plus executors keyed by ExtensionUri (a multi-adapter dir routes each
/// TestCase back to its owner). Our Microsoft.TestPlatform.ObjectModel is the one true copy —
/// adapters built against an older ObjectModel roll forward onto it (found >= requested),
/// the same policy the MTP host applies to its platform assemblies.</summary>
internal sealed class AdapterSet
{
    private readonly List<ITestDiscoverer> discoverers = new();
    private readonly Dictionary<string, Type> executorsByUri = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> names = new();

    public string Names => string.Join(", ", names);

    /// <summary>
    /// Discover with the two context strategies in order. First the isolated
    /// <see cref="AdapterLoadContext"/> (the default: MSTest/MTP suites NEED their platform
    /// assemblies private — see <see cref="Load"/>). If that finds nothing, retry with the
    /// whole adapter + test closure in the DEFAULT context: some adapters LoadFrom the test
    /// assembly into Default themselves (YoloDev's Expecto TestSdk), where the isolated
    /// context's framework types can never match the attribute types the scan materializes —
    /// discovery comes back empty rather than failing. Shared identity (plus a Resolving
    /// probe into the test dir, so the closure actually resolves there) is exactly what
    /// those adapters get under testhost. A 0-case tier-1 result is already fatal upstream,
    /// so the retry can only rescue.
    /// </summary>
    public static (AdapterSet Adapters, List<TestCase> Cases) LoadAndDiscover(string testDir, string testDll, string? testClass)
    {
        var isolated = Load(testDir);
        var cases = isolated.Discover(testDll, testClass);
        if (cases.Count > 0)
        {
            return (isolated, cases);
        }

        InstallDefaultTestDirProbe(testDir);
        var shared = Load(testDir, sharedContext: true);
        var retry = shared.Discover(testDll, testClass);
        return retry.Count > 0 ? (shared, retry) : (isolated, cases);
    }

    // Default-context fallback resolution into the test dir, for the shared-identity tier:
    // fires only for names NOTHING else resolved (mutato's own TPA pins always win first).
    private static readonly HashSet<string> probedDirs = new(StringComparer.OrdinalIgnoreCase);

    private static void InstallDefaultTestDirProbe(string testDir)
    {
        lock (probedDirs)
        {
            if (!probedDirs.Add(testDir))
            {
                return;
            }
        }

        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            var p = name.Name is null ? null : Path.Combine(testDir, name.Name + ".dll");
            if (p is null || !File.Exists(p))
            {
                return null;
            }

            // Best-effort: a native/corrupt dll (BadImageFormatException) or one whose identity
            // clashes with something already loaded (FileLoadException) must fall through as an
            // unresolved name. Throwing out of a Resolving handler propagates into the ORIGINAL
            // load, turning a probe miss into a discovery-killing exception.
            try
            {
                return ctx.LoadFromAssemblyPath(p);
            }
            catch (Exception)
            {
                return null;
            }
        };
    }

    public static AdapterSet Load(string testDir, bool sharedContext = false)
    {
        // The adapters (and everything they drag in — the target's Microsoft.Testing.Platform*, the
        // MSTest framework, the test assembly, the mutated target) load in a DEDICATED context, not
        // the worker's Default ALC. The worker runs as `dotnet exec Mutato.Cli.dll`, whose Default
        // TPA pins mutato's OWN bundled Microsoft.Testing.Platform (for the unrelated MTP host). An
        // MSTest-native/MTP suite references the TARGET's Platform version; if it differs from
        // mutato's pin, MSTest's discovery-time GetTypes hits a "manifest does not match"
        // FileLoadException and the worker dies before READY. You can't LoadFromAssemblyPath a
        // TPA-shadowed assembly into Default (the runtime refuses a second copy), so the target's
        // Platform can only bind in a private context. AdapterLoadContext shares the VSTest
        // ObjectModel ABI with the host (so ITestExecutor/TestCase/IFrameworkHandle unify) and
        // private-loads everything else from the test dir. The MTP host path never runs this, so it
        // is untouched. Coverage/activation still work across the boundary: MutantContext keeps all
        // its state in the process-global AppDomain data store (corlib types), not in per-ALC statics.
        var alc = sharedContext ? AssemblyLoadContext.Default : new AdapterLoadContext(testDir);
        var set = new AdapterSet();
        foreach (var file in HostSelect.AdapterFiles(testDir))
        {
            Type[] types;
            try
            {
                var asm = alc.LoadFromAssemblyPath(file);
                try
                {
                    types = asm.GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    types = ex.Types.Where(t => t is not null).Cast<Type>().ToArray();
                }
            }
            catch
            {
                continue;   // native or unloadable — the *testadapter* name glob over-matched
            }
            bool any = false;
            foreach (var t in types.Where(t => t is { IsClass: true, IsAbstract: false }))
            {
                if (typeof(ITestDiscoverer).IsAssignableFrom(t))
                {
                    set.discoverers.Add((ITestDiscoverer)Activator.CreateInstance(t)!);
                    any = true;
                }

                if (typeof(ITestExecutor).IsAssignableFrom(t)
                    && t.GetCustomAttribute<ExtensionUriAttribute>()?.ExtensionUri is { } uri)
                {
                    set.executorsByUri.TryAdd(uri, t);
                    any = true;
                }
            }
            if (any)
            {
                set.names.Add(Path.GetFileName(file));
            }
        }

        if (set.discoverers.Count == 0 || set.executorsByUri.Count == 0)
        {
            throw new InvalidOperationException(
                $"no VSTest adapter (ITestDiscoverer + ITestExecutor in a *testadapter*.dll) found in {testDir}");
        }

        return set;
    }

    /// <summary>Discover once (each discoverer only claims its own framework's tests),
    /// scoped to <paramref name="testClass"/> by FQN prefix when given.</summary>
    public List<TestCase> Discover(string testDll, string? testClass)
    {
        var sink = new CaseSink();
        var ctx = new StubDiscoveryContext(VsTestWorker.SettingsXml);
        var logger = new StderrLogger();
        foreach (var d in discoverers)
        {
            d.DiscoverTests(new[] { testDll }, ctx, logger, sink);
        }

        IEnumerable<TestCase> cases = sink.Cases.DistinctBy(c => c.Id);
        if (testClass is not null)
        {
            cases = cases.Where(c => c.FullyQualifiedName.StartsWith(testClass + ".", StringComparison.Ordinal));
        }

        return cases.ToList();
    }

    public Type ExecutorTypeFor(TestCase tc) =>
        tc.ExecutorUri is { } u && executorsByUri.TryGetValue(u.ToString(), out var t)
            ? t
            : executorsByUri.Values.First();   // single-adapter dirs (the norm) always land here safely
}

/// <summary>The VSTest twin of CountingSink/MtpCollector: outcome counts, per-case durations
/// (adaptive-timeout input), first-failure diagnostics — plus the RecordStart/RecordEnd
/// bracket that feeds coverage attribution, and the IFrameworkHandle plumbing the adapters
/// call back into.</summary>
internal sealed class RunHandle : IFrameworkHandle
{
    public int Passed, Failed;
    public readonly List<string> Failures = new();
    /// <summary>Test-case uid -> total execution milliseconds (for adaptive timeouts).</summary>
    public readonly Dictionary<string, double> CaseMillis = new();
    /// <summary>Invoked on the first failed result. Set by mutant RUNs to bail early
    /// (one failure = killed); COVER leaves it null — the baseline must run everything.</summary>
    public Action? OnFirstFailure;
    /// <summary>Invoked on every test result (with the case uid) — the RUN progress heartbeat.</summary>
    public Action<string?>? OnResult;
    /// <summary>Test-case lifecycle hooks — feed the per-test overstay watchdog.</summary>
    public Action<string>? OnCaseStarting, OnCaseFinished;
    /// <summary>Suppress adapter log passthrough (mutant RUNs fail tests by design).</summary>
    public bool Quiet;
    public bool EnableShutdownAfterTestRun { get; set; }

    public void RecordStart(TestCase testCase)
    {
        var uid = VsTestWorker.Uid(testCase);
        VsTestWorker.SetCurrentUid(uid);
        OnCaseStarting?.Invoke(uid);
    }

    public void RecordEnd(TestCase testCase, TestOutcome outcome)
    {
        VsTestWorker.SetCurrentUid(null);
        OnCaseFinished?.Invoke(VsTestWorker.Uid(testCase));
    }

    public void RecordResult(TestResult testResult)
    {
        var uid = VsTestWorker.Uid(testResult.TestCase);
        bool firstFailure = false;
        lock (this)
        {
            CaseMillis[uid] = CaseMillis.GetValueOrDefault(uid) + testResult.Duration.TotalMilliseconds;
            if (testResult.Outcome == TestOutcome.Passed)
            {
                Passed++;
            }
            else if (testResult.Outcome == TestOutcome.Failed)
            {
                Failed++;
                firstFailure = Failed == 1;
                if (Failures.Count < 25)
                {
                    Failures.Add(testResult.TestCase.DisplayName + " — "
                        + (testResult.ErrorMessage ?? "(failure, details unavailable)").ReplaceLineEndings(" ¶ "));
                }
            }
            // Skipped/None/NotFound: neither passed nor failed — matches the other hosts.
        }
        if (firstFailure)
        {
            OnFirstFailure?.Invoke();
        }

        OnResult?.Invoke(uid);
    }

    public void RecordAttachments(IList<AttachmentSet> attachmentSets)
    {
    }

    public int LaunchProcessWithDebuggerAttached(string filePath, string? workingDirectory, string? arguments,
        IDictionary<string, string?>? environmentVariables) => -1;   // never debugging

    public void SendMessage(TestMessageLevel testMessageLevel, string message)
    {
        if (!Quiet && testMessageLevel != TestMessageLevel.Informational)
        {
            Console.Error.WriteLine($"[vstest {testMessageLevel}] {message}");
        }
    }
}

// ---- stub VSTest plumbing (the host IS the platform, so these are all trivial) -------------

internal sealed class StubRunSettings : IRunSettings
{
    public StubRunSettings(string xml) => SettingsXml = xml;
    public string SettingsXml { get; }
    public ISettingsProvider? GetSettings(string? settingsName) => null;
}

internal sealed class StubDiscoveryContext : IDiscoveryContext
{
    public StubDiscoveryContext(string xml) => RunSettings = new StubRunSettings(xml);
    public IRunSettings? RunSettings { get; }
}

internal sealed class StubRunContext : IRunContext
{
    public StubRunContext(string xml) => RunSettings = new StubRunSettings(xml);
    public IRunSettings? RunSettings { get; }
    public bool KeepAlive => true;
    public bool InIsolation => false;
    public bool IsDataCollectionEnabled => false;
    public bool IsBeingDebugged => false;
    public string? TestRunDirectory => Path.GetTempPath();
    public string? SolutionDirectory => null;
    public ITestCaseFilterExpression? GetTestCaseFilter(IEnumerable<string>? supportedProperties,
        Func<string, TestProperty?> propertyProvider) => null;   // scoping is explicit TestCase lists
}

internal sealed class StderrLogger : IMessageLogger
{
    public void SendMessage(TestMessageLevel testMessageLevel, string message)
    {
        if (testMessageLevel != TestMessageLevel.Informational)
        {
            Console.Error.WriteLine($"[vstest {testMessageLevel}] {message}");
        }
    }
}

internal sealed class CaseSink : ITestCaseDiscoverySink
{
    public List<TestCase> Cases { get; } = new();

    public void SendTestCase(TestCase discoveredTest)
    {
        lock (Cases)
        {
            Cases.Add(discoveredTest);
        }
    }
}
