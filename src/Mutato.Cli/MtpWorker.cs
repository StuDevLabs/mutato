using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Testing.Platform.Builder;
using Microsoft.Testing.Platform.Extensions;
using Microsoft.Testing.Platform.Extensions.Messages;
using Microsoft.Testing.Platform.Extensions.TestHost;
using Mutato;

namespace Mutato.Cli;

/// <summary>
/// The framework-agnostic warm test host: hosts the target test assembly through
/// Microsoft.Testing.Platform (MTP) instead of one framework's internals, behind the
/// SAME stdin protocol as <see cref="XunitV3Worker"/> (READY / COVER / RUN / RES / BYE).
/// Each COVER/RUN builds and runs a fresh MTP application (re-discovery per run,
/// ~tens of ms — E16/E28-measured); results come from an IDataConsumer reading
/// TestNodeUpdateMessage; RUN scopes to the covering tests via the platform-level
/// --filter-uid option. Framework differences are confined to a small invocation
/// shim (E28: xUnit v3 registers via TestPlatformTestFramework.RunAsync, TUnit via
/// the TestingPlatformBuilderHook convention) — everything else is shared.
/// </summary>
internal static class MtpWorker
{
    public static async Task Run(string testDll, string? testClass)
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

        var testAsm = Assembly.LoadFrom(testDll);
        // The MTP adapters locate the test assembly via Assembly.GetEntryAssembly()
        // (E28: proven by IL for xunit.v3.mtp-v2). Repoint it at the target (.NET 10 API).
        Assembly.SetEntryAssembly(testAsm);

        var shim = FrameworkShim.Detect(Path.GetDirectoryName(Path.GetFullPath(testDll))!, testAsm);
        shim.Prime(testAsm);
        MutantContext.CurrentTestResolver = shim.BuildCurrentTestResolver();

        ipc.WriteLine("READY 0 PRG");

        string? line;
        while ((line = Console.In.ReadLine()) is not null)
        {
            if (line == "BYE")
            {
                break;
            }

            // tunit-direct discoverability probe (#51): the orchestrator asks the (single)
            // coverage worker whether the fast direct host would be eligible for this suite, so
            // it can hint it at end of run. Answer with the direct host's own eligibility rules —
            // discovery only, no test run, no side effects.
            if (line == "PROBE-DIRECT")
            {
                string? reason;
                try { reason = await TUnitDirectWorker.ProbeEligibilityAsync(testAsm, testClass); }
                catch (Exception ex) { reason = ex.GetType().Name; }
                ipc.WriteLine(reason is null ? "DIRECT-ELIGIBLE 1" : "DIRECT-ELIGIBLE 0");
                continue;
            }

            if (line.StartsWith("COVER "))
            {
                MutantContext.ActiveId = 0;
                MutantContext.ClearCoverage();
                MutantContext.Recording = true;
                // Throttled "PRG <completed>" heartbeats so the orchestrator can show
                // baseline progress (see XunitV3Worker's COVER for the convention).
                long coverLastPrg = 0;
                int coverDone = 0;
                var collector = new MtpCollector
                {
                    OnAnyResult = () =>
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
                await shim.RunAsync(testClass is null ? Array.Empty<string>() : shim.ClassFilterArgs(testClass), collector);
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

            if (!line.StartsWith("RUN "))
            {
                continue;
            }
            // "RUN <id> <timeoutMs> <inactivityMs> <envelopeCeiling>\t<uid[ perTestBudgetMs]>..."
            // The platform --timeout is the mutant's TOTAL budget; on top of it a per-test
            // overstay watchdog (below) kills a hang at its OWN budget — so a slow sibling
            // covering test can't stretch a hang out to the ceiling (as the xUnit host does).
            var parts = line.Split('\t');
            var head = parts[0].Split(' ');
            int id = int.Parse(head[1]);
            int timeoutMs = head.Length > 2 ? int.Parse(head[2]) : 30000;
            double envelopeCeiling = head.Length > 4 ? double.Parse(head[4]) : 0;
            var runArgs = new List<string>();
            var caseBudget = new Dictionary<string, int>();
            if (parts.Length > 1)
            {
                runArgs.Add("--filter-uid");
                for (int i = 1; i < parts.Length; i++)
                {
                    var f = parts[i].Split('\u001f');
                    runArgs.Add(f[0]);
                    if (f.Length > 1 && int.TryParse(f[1], out var b))
                    {
                        caseBudget[f[0]] = b;
                    }
                }
            }
            // Cooperative cancellation: MTP's RunAsync takes no token, but the platform's
            // built-in --timeout option arms its OWN cancellation source (the same token
            // Ctrl+C trips, flowing into the framework adapters) — and since we build a
            // fresh app per RUN, it can carry this mutant's adaptive budget. A run that
            // blows the budget is cancelled in-process and RunAsync returns exit code 3
            // (test session aborted) with the worker still warm — no hard-kill, no respawn.
            // Truly-stuck native waits still ignore the token and ride the orchestrator's
            // outer timeout, exactly like the xUnit host.
            runArgs.Add("--timeout");
            runArgs.Add((timeoutMs / 1000.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "s");
            MutantContext.ActiveId = id;
            // Bail on first failure: ONE failing covering test kills the mutant, so the
            // remaining covering tests are pure waste. Two levers, framework-permitting:
            // the shim's fail-fast option stops the session (cuts TEST-side time), and
            // poisoning the woven deadline makes tests already in flight throw at their
            // next checkpoint (cuts MUTATED-CODE time). `bailed` keeps the RES
            // cancelled-flag honest — a bail is a normal kill, not a coop-timeout.
            // Throttled PRG heartbeats on test completion -> orchestrator hard-kills on
            // INACTIVITY (silence) instead of waiting out the full total budget.
            long lastPrg = 0;
            void Heartbeat()
            {
                var now = Environment.TickCount64;
                var seen = Interlocked.Read(ref lastPrg);
                if (now - seen >= 200 && Interlocked.CompareExchange(ref lastPrg, now, seen) == seen)
                {
                    lock (ipc)
                    {
                        ipc.WriteLine($"PRG {id}");
                    }
                }
            }
            async Task<(int rc, MtpCollector sink, bool bailed)> RunOnce(bool failFast)
            {
                bool bailed = false;
                // Per-test watchdog: each covering test carries its OWN budget (from its
                // baseline). A hang is the CURRENT test overstaying — detectable in ~1s even
                // when the mutant is also covered by legitimately slow tests. Fed by the
                // collector's in-progress/terminal TestNode messages (mirrors the xUnit host).
                var inflight = new System.Collections.Concurrent.ConcurrentDictionary<string, (long start, int budget)>();
                var sink = new MtpCollector
                {
                    OnFirstFailure = () => { bailed = true; MutantContext.ArmDeadline(1); },
                    OnAnyResult = Heartbeat,
                    OnCaseStarting = uid => { if (caseBudget.TryGetValue(uid, out var b)) { inflight[uid] = (Environment.TickCount64, b); } },
                    OnCaseFinished = uid => inflight.TryRemove(uid, out _),
                };
                var args = failFast ? runArgs.Concat(shim.FailFastArgs()).ToArray() : runArgs.ToArray();
                MutantContext.EnvelopeCeiling = envelopeCeiling;   // arm the cooperative envelope guard (0 = off)
                MutantContext.ArmDeadline(timeoutMs);
                using var wdStop = new CancellationTokenSource();
                var watchdog = Task.Run(async () =>
                {
                    try
                    {
                        while (true)
                        {
                            await Task.Delay(100, wdStop.Token).ConfigureAwait(false);
                            var now = Environment.TickCount64;
                            foreach (var kv in inflight)
                            {
                                if (now - kv.Value.start <= kv.Value.budget)
                                {
                                    continue;
                                }
                                // Overstayed: poison the woven deadline (the cooperative kill —
                                // MTP's RunAsync takes no token). If still stuck shortly after,
                                // the wait is native/uncancellable — exit so the orchestrator
                                // respawns (~0.13s) instead of riding the mutant's total budget.
                                // Grace is verdict-neutral (hard-kill and coop kill both score Killed).
                                MutantContext.ArmDeadline(1);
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
                int rc = 0;
                try
                {
                    rc = await shim.RunAsync(args, sink);
                }
                catch (Exception) { }
                finally { MutantContext.DisarmDeadline(); MutantContext.EnvelopeCeiling = 0; wdStop.Cancel(); }
                return (rc, sink, bailed);
            }
            var (rc, rsink, bailed) = await RunOnce(failFast: true);
            // A fail-fast abort can tear the session down before the failing test's
            // result reaches our consumer — the failure is dropped from BOTH the message
            // stream and (racily) the exit code, which would score the mutant a spurious
            // SURVIVED (observed with TUnit --fail-fast). The airtight invariant: a
            // genuine survivor PASSES every requested covering test. Any zero-failure
            // run that ended early is ambiguous -> re-run once without fail-fast for the
            // definitive verdict (rare, so the bail savings on kills are kept). A rerun
            // that then outlives the orchestrator's outer deadline is hard-killed and
            // scored Killed — same as any other stuck run.
            int requested = parts.Length - 1;
            if (requested > 0 && rc != 2 && rc != 3 && rsink.Failed == 0 && rsink.Passed < requested)
            {
                (rc, rsink, bailed) = await RunOnce(failFast: false);
            }

            bool cancelled = rc == 3 && !bailed;   // ExitCodes.TestSessionAborted (--timeout / Ctrl+C)
            // rc 2 = AtLeastOneTestFailed: trust it even if the failing result message
            // was dropped by a fail-fast teardown.
            int failed = rsink.Failed > 0 ? rsink.Failed : rc == 2 ? 1 : 0;
            ipc.WriteLine($"RES {id} {rsink.Passed} {failed} {(cancelled ? 1 : 0)}");
        }
    }
}

/// <summary>
/// The per-framework invocation shim — the ONLY framework-specific code in the MTP
/// host. It answers three questions: how to register the framework with an MTP
/// builder, how to read "the currently executing test id" for coverage attribution,
/// and how to spell a class filter.
/// </summary>
internal abstract class FrameworkShim
{
    protected readonly string TestDir;
    protected readonly Assembly TestAsm;
    protected FrameworkShim(string testDir, Assembly testAsm)
    {
        TestDir = testDir;
        TestAsm = testAsm;
    }

    public abstract Task<int> RunAsync(string[] mtpArgs, MtpCollector collector);
    public abstract Func<string?>? BuildCurrentTestResolver();
    public abstract string[] ClassFilterArgs(string testClass);
    /// <summary>Extra args for mutant RUNs (never COVER) that make the framework stop
    /// the session on the first failure — the strong half of bail-on-first-failure
    /// (it cuts TEST-side time; the deadline poison only cuts woven-code time).
    /// Empty when the framework has no such option.</summary>
    public virtual string[] FailFastArgs() => Array.Empty<string>();
    /// <summary>Bring the framework's static registration into a known-good state before the
    /// first MTP run — a hook for frameworks that need it (TUnit); a no-op otherwise.</summary>
    public virtual void Prime(Assembly testAsm)
    {
    }

    public static FrameworkShim Detect(string testDir, Assembly testAsm)
    {
        foreach (var name in new[] { "xunit.v3.mtp-v2", "xunit.v3.mtp-v1" })
        {
            if (File.Exists(Path.Combine(testDir, name + ".dll")))
            {
                return new XunitMtpShim(testDir, testAsm, name);
            }
        }

        if (File.Exists(Path.Combine(testDir, "TUnit.Engine.dll")))
        {
            return new TUnitShim(testDir, testAsm);
        }

        throw new InvalidOperationException(
            "no MTP test framework found beside the test assembly (looked for xunit.v3.mtp-v*.dll / TUnit.Engine.dll) — use --host xunit for the in-process xUnit host");
    }

    /// <summary>Compile a null-propagating static-property chain (e.g. TestContext.Current
    /// ?.TestCase?.UniqueID) into a delegate — it runs at every coverage Hit, so it must
    /// not be raw reflection.</summary>
    protected static Func<string?> CompileChain(PropertyInfo staticRoot, params string[] props)
    {
        // interface properties can live on a BASE interface (e.g. xunit's
        // ITestCase.UniqueID comes from ITestCaseMetadata) — GetProperty doesn't walk those
        static PropertyInfo? FindProp(Type t, string name) =>
            t.GetProperty(name) ?? t.GetInterfaces().Select(i => i.GetProperty(name)).FirstOrDefault(p => p is not null);

        // nested null-conditionals from the outside in: root == null ? null : (… rest …)
        Expression Guarded(Expression root, int i)
        {
            if (i == props.Length)
            {
                return root.Type == typeof(string) ? root : Expression.Constant(null, typeof(string));
            }

            var pi = FindProp(root.Type, props[i]) ?? throw new InvalidOperationException($"{root.Type}.{props[i]} not found");
            var inner = Guarded(Expression.Property(root, pi), i + 1);
            if (root.Type.IsValueType)
            {
                return inner;
            }

            return Expression.Condition(
                Expression.ReferenceEqual(root, Expression.Constant(null, root.Type)),
                Expression.Constant(null, typeof(string)), inner);
        }
        var expr = Guarded(Expression.Property(null, staticRoot), 0);
        return Expression.Lambda<Func<string?>>(expr).Compile();
    }
}

/// <summary>xUnit v3: no builder-hook convention (E28). Its sanctioned MTP entry is
/// <c>Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework.RunAsync(args, extensionRegistration)</c>
/// in xunit.v3.mtp-v{1,2}.dll — the callback hands us the builder, where we add our consumer.</summary>
internal sealed class XunitMtpShim : FrameworkShim
{
    private readonly MethodInfo _runAsync;

    public XunitMtpShim(string testDir, Assembly testAsm, string adapterName) : base(testDir, testAsm)
    {
        var adapter = Assembly.LoadFrom(Path.Combine(testDir, adapterName + ".dll"));
        _runAsync = adapter.GetType("Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework")
            ?.GetMethod("RunAsync", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException($"{adapterName}: TestPlatformTestFramework.RunAsync not found");
    }

    public override Task<int> RunAsync(string[] mtpArgs, MtpCollector collector)
    {
        // Deliberately skip the assembly's SelfRegisteredExtensions (telemetry, code
        // coverage, CI loggers) — mutation runs want the bare framework + our sink.
        void Register(ITestApplicationBuilder builder, string[] a) =>
            builder.TestHost.AddDataConsumer(_ => collector);
        return (Task<int>)_runAsync.Invoke(null, new object[] { mtpArgs, (Action<ITestApplicationBuilder, string[]>)Register })!;
    }

    public override Func<string?>? BuildCurrentTestResolver()
    {
        // Xunit.TestContext.Current?.TestCase?.UniqueID — resolved from the same
        // xunit.v3.core the adapter binds to; uids match the MTP TestNode uids.
        var core = Assembly.Load(new AssemblyName("xunit.v3.core"));
        var ctx = core.GetType("Xunit.TestContext");
        var cur = ctx?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static);
        if (cur is null)
        {
            return null;
        }

        var f = CompileChain(cur, "TestCase", "UniqueID");
        return () => { try { return f(); } catch { return null; } };
    }

    public override string[] ClassFilterArgs(string testClass) => new[] { "--filter-class", testClass };
}

/// <summary>TUnit: the source-generated hook convention (E16-proven) —
/// <c>TUnit.Engine.Framework.TestingPlatformBuilderHook.AddExtensions(builder, args)</c>;
/// we create the MTP builder ourselves and register the framework into it.</summary>
internal sealed class TUnitShim : FrameworkShim
{
    private readonly MethodInfo _addExtensions;

    public TUnitShim(string testDir, Assembly testAsm) : base(testDir, testAsm)
    {
        var engine = Assembly.LoadFrom(Path.Combine(testDir, "TUnit.Engine.dll"));
        _addExtensions = engine.GetType("TUnit.Engine.Framework.TestingPlatformBuilderHook")
            ?.GetMethod("AddExtensions", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException("TUnit.Engine: TestingPlatformBuilderHook.AddExtensions not found");
    }

    public override async Task<int> RunAsync(string[] mtpArgs, MtpCollector collector)
    {
        ITestApplicationBuilder builder = await TestApplication.CreateBuilderAsync(mtpArgs);
        _addExtensions.Invoke(null, new object[] { builder, mtpArgs });
        builder.TestHost.AddDataConsumer(_ => collector);
        using ITestApplication app = await builder.BuildAsync();
        return await app.RunAsync();
    }

    public override Func<string?>? BuildCurrentTestResolver()
    {
        // TUnit.Core.TestContext.Current?.TestDetails?.TestId (AsyncLocal-backed).
        var core = Assembly.Load(new AssemblyName("TUnit.Core"));
        var ctx = core.GetType("TUnit.Core.TestContext");
        var cur = ctx?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static);
        if (cur is null)
        {
            return null;
        }

        try
        {
            var f = CompileChain(cur, "TestDetails", "TestId");
            return () => { try { return f(); } catch { return null; } };
        }
        catch { return null; }   // property shape varies across TUnit versions
    }

    public override string[] ClassFilterArgs(string testClass) =>
        new[] { "--treenode-filter", $"/*/*/{testClass.Split('.').Last()}/*" };

    /// <summary>TUnit's own fail-fast option ("Cancel the test run after the first test
    /// failure") — verified in `--help` on TUnit 1.57.</summary>
    public override string[] FailFastArgs() => new[] { "--fail-fast" };

    /// <summary>Run the test assembly's module initializer NOW, so TUnit's source generator
    /// finishes registering its tests/hooks (and flips SourceRegistrar.IsEnabled) BEFORE MTP
    /// builds the app. Without this, when TUnit's engine is driven out of its normal generated
    /// entry point, registration completes too late and lazily: the engine runs a
    /// discovery-that-executes PLUS an execution pass, so every test's [Before(Test)] setup runs
    /// TWICE (a mock's call count silently doubles). Module initializers are idempotent, so this
    /// is safe if the assembly was already touched. (TUnitDirectWorker relies on the same call.)</summary>
    public override void Prime(Assembly testAsm) =>
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(testAsm.ManifestModule.ModuleHandle);
}

/// <summary>Shared MTP results sink: outcome counts, per-case durations (adaptive
/// timeout input), and first-failure diagnostics — the MTP twin of CountingSink.</summary>
internal sealed class MtpCollector : IDataConsumer
{
    public int Passed, Failed;
    public readonly List<string> Failures = new();
    /// <summary>Test node uid -> total execution milliseconds (for adaptive timeouts).</summary>
    public readonly Dictionary<string, double> CaseMillis = new();
    /// <summary>Invoked on the first non-passed result (failed/error/timeout). Set by
    /// mutant RUNs to bail early (one failure = killed); COVER leaves it null — the
    /// baseline must run everything.</summary>
    public Action? OnFirstFailure;
    /// <summary>Invoked on every test result — the RUN progress heartbeat.</summary>
    public Action? OnAnyResult;
    /// <summary>Test-node lifecycle hooks — feed the per-test overstay watchdog. Starting
    /// fires on the in-progress TestNode update; finished on any terminal state.</summary>
    public Action<string>? OnCaseStarting, OnCaseFinished;
    public string Uid => nameof(MtpCollector);
    public string Version => "1.0.0";
    public string DisplayName => "mutation collector";
    public string Description => "collects per-test outcomes for the mutation host";
    public Task<bool> IsEnabledAsync() => Task.FromResult(true);
    public Type[] DataTypesConsumed { get; } = new[] { typeof(TestNodeUpdateMessage) };

    public Task ConsumeAsync(IDataProducer producer, IData value, CancellationToken ct)
    {
        var node = ((TestNodeUpdateMessage)value).TestNode;
        var state = node.Properties.SingleOrDefault<TestNodeStateProperty>();
        if (state is InProgressTestNodeStateProperty)
        {
            OnCaseStarting?.Invoke(node.Uid.Value);
            return Task.CompletedTask;
        }
        if (state is PassedTestNodeStateProperty)
        {
            OnResult(node, passed: true);
        }
        else if (state is FailedTestNodeStateProperty f)
        {
            OnResult(node, passed: false);
            Fail(f.Explanation ?? f.Exception?.Message);
        }
        else if (state is ErrorTestNodeStateProperty e)
        {
            OnResult(node, passed: false);
            Fail(e.Explanation ?? e.Exception?.Message);
        }
        else if (state is TimeoutTestNodeStateProperty)
        {
            OnResult(node, passed: false);
        }
        else
        {
            return Task.CompletedTask;   // discovered/other non-terminal — not a case boundary
        }

        OnCaseFinished?.Invoke(node.Uid.Value);
        return Task.CompletedTask;
    }

    private void OnResult(TestNode node, bool passed)
    {
        bool firstFailure;
        lock (this)
        {
            if (passed)
            {
                Passed++;
            }
            else
            {
                Failed++;
            }

            firstFailure = !passed && Failed == 1;
            var t = node.Properties.SingleOrDefault<TimingProperty>();
            if (t is not null)
            {
                var uid = node.Uid.Value;
                CaseMillis[uid] = CaseMillis.GetValueOrDefault(uid) + (t.GlobalTiming.EndTime - t.GlobalTiming.StartTime).TotalMilliseconds;
            }
        }
        if (firstFailure)
        {
            OnFirstFailure?.Invoke();
        }

        OnAnyResult?.Invoke();
    }

    private void Fail(string? detail)
    {
        lock (this)
        {
            if (Failures.Count < 25)
            {
                Failures.Add(detail ?? "(failure, details unavailable)");
            }
        }
    }
}
