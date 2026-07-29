using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Mutato;

namespace Mutato.Cli;

/// <summary>
/// The direct TUnit host (opt-in <c>--host tunit-direct</c>): a warm worker that drives
/// TUnit's source-generated test delegates DIRECTLY, with no Microsoft.Testing.Platform
/// pipeline per RUN. It speaks the SAME COVER/RUN/RES/BYE stdin protocol as
/// <see cref="XunitV3Worker"/>/<see cref="MtpWorker"/>, so the orchestrator (coverage,
/// sharding, adaptive timeout, respawn) is unchanged — only the per-RUN cost is cheaper.
///
/// The win (E29): the MTP host rebuilds a TestApplication + re-discovers every RUN
/// (~85–115 ms floor even for one covering test); here discovery happens ONCE and a RUN
/// is just delegate invocations, so the per-mutant floor drops to ~test-execution time.
/// That is transformative for large FAST unit suites; on slow/async suites the saving is
/// real but secondary (test time dominates).
///
/// It handles the common shape — parameterless test classes with parameterless or
/// <c>[Arguments]</c> tests — and FEATURE-DETECTS anything it cannot host faithfully
/// (other data sources, any lifecycle hooks, property injection, non-parameterless test
/// ctors, dynamic tests), FALLING BACK to <see cref="MtpWorker"/> for the whole run so
/// verdicts are never silently wrong. Because detection is deterministic, every worker
/// in the pool makes the same choice.
/// </summary>
internal static class TUnitDirectWorker
{
    // A discovered, runnable test case: a stable id (shared across worker processes),
    // an instance factory, and a body invoker taking a real per-invocation token.
    private readonly record struct Runnable(string Id, Func<object> New, Func<object, CancellationToken, Task> Invoke);

    public static async Task Run(string testDll, string? testClass)
    {
        testDll = Path.GetFullPath(testDll);
        var dir = Path.GetDirectoryName(testDll)!;

        // The worker-mode entry point (Program.cs) already installed the AssemblyResolve
        // that maps the target's dependencies (and the injected runtime) out of `dir`.

        // ---- Discover + feature-detect BEFORE touching Console (a fallback delegates
        //      to MtpWorker, which does its own stdout/stderr wiring). ----
        var testAsm = Assembly.LoadFrom(testDll);
        List<Runnable> runnables = new();
        string? fallback = await DiscoverOrFallbackAsync(testAsm, testClass, runnables);

        if (fallback is not null)
        {
            Console.Error.WriteLine($"[tunit-direct] {fallback} — falling back to the MTP host for this run.");
            // isolated: the promoted default — the fallback must behave exactly like
            // --host mtp would have. (The default-context copies of the test assembly
            // and TUnit that discovery above loaded stay idle; the child ALC loads
            // its own, and MutantContext state is shared through the corlib cells.)
            await MtpWorker.Run(testDll, testClass, isolated: true);
            return;
        }

        // ---- Supported: set up the warm loop. ----
        MutantContext.HostActive = true;                                  // user MutationTesting hooks light up
        var ipc = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        Console.SetOut(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
        if (Environment.GetEnvironmentVariable("MUTATE_NO_ASSERT_LISTENER") != "1")
        {
            // A mutated Debug.Assert would FailFast and kill the warm host; make it throw.
            System.Diagnostics.Trace.Listeners.Clear();
            System.Diagnostics.Trace.Listeners.Add(new ThrowingTraceListener());
        }
        // We own the loop, so attribute coverage by setting CurrentTest directly around
        // each invocation — no ambient-context resolver needed (leave it null).
        var byId = runnables.ToDictionary(r => r.Id);

        ipc.WriteLine($"READY {runnables.Count} PRG");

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
                var caseMs = new Dictionary<string, double>();
                var failures = new List<string>();
                int passed = 0, failed = 0;
                long coverLastPrg = 0;   // throttled "PRG <completed>" baseline progress
                foreach (var r in runnables)
                {
                    MutantContext.CurrentTest.Value = r.Id;
                    var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    try
                    {
                        await RunOne(r, CancellationToken.None);
                        passed++;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        if (failures.Count < 25)
                        {
                            failures.Add($"{r.Id}: {Unwrap(ex).Message.Split('\n')[0]}");
                        }
                    }
                    caseMs[r.Id] = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    var nowPrg = Environment.TickCount64;
                    if (nowPrg - coverLastPrg >= 500)
                    {
                        coverLastPrg = nowPrg;
                        ipc.WriteLine($"PRG {passed + failed}");
                    }
                }
                MutantContext.Recording = false;
                MutantContext.CurrentTest.Value = null;

                var covFile = line.Substring(6);
                using (var w = new StreamWriter(covFile))
                {
                    foreach (var (mid, uids) in MutantContext.Coverage)
                    {
                        w.WriteLine($"{mid}\t{string.Join("\t", uids)}");
                    }
                }

                using (var w = new StreamWriter(covFile + ".time"))
                {
                    foreach (var (uid, ms) in caseMs)
                    {
                        w.WriteLine($"{uid}\t{ms:F1}");
                    }
                }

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

                if (failures.Count > 0)
                {
                    File.WriteAllLines(covFile + ".fail", failures);
                }

                ipc.WriteLine($"COVERED {MutantContext.Coverage.Count} {passed} {failed}");
                continue;
            }

            // The second unmutated pass (#170) is not implemented on this host: its COVER path is a
            // hand-rolled loop over pre-resolved TUnit runnables rather than a re-runnable
            // controller, and duplicating it here would fork the one place mutant coverage is
            // recorded. Answer "unsupported" (-1) rather than staying silent — the orchestrator says
            // so and carries on. TUnit suites get the feature on the default --host mtp path; this
            // host is opt-in.
            if (line.StartsWith("RECHECK "))
            {
                ipc.WriteLine("RECHECKED -1 0 0");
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

            IEnumerable<Runnable> run = runnables;
            var caseBudget = new Dictionary<string, int>();
            if (parts.Length > 1)
            {
                var sel = new List<Runnable>(parts.Length - 1);
                for (int i = 1; i < parts.Length; i++)
                {
                    var f = parts[i].Split('\u001f');
                    if (!byId.TryGetValue(f[0], out var r))
                    {
                        continue;
                    }

                    sel.Add(r);
                    if (f.Length > 1 && int.TryParse(f[1], out var b))
                    {
                        caseBudget[f[0]] = b;
                    }
                }
                run = sel;
            }

            MutantContext.ActiveId = id;
            MutantContext.EnvelopeCeiling = envelopeCeiling;   // arm the cooperative envelope guard (0 = off)
            MutantContext.ArmDeadline(timeoutMs);          // arm the woven deadline checkpoints
            // Cooperative cancel: the token is passed straight into each test body. A mutant
            // that spins/blocks-cooperatively trips it -> OperationCanceledException -> we stop
            // and the worker stays warm (no respawn). A truly-stuck native wait never returns
            // here; the orchestrator's outer timeout then hard-kills + respawns, as with the
            // other hosts. Kill detection needs only ONE failing covering test, so we stop early.
            int passedR = 0, failedR = 0;
            using var cts = new CancellationTokenSource(timeoutMs);
            // Throttled PRG heartbeats -> orchestrator hard-kills on INACTIVITY (silence)
            // instead of waiting out the full total budget. Single-threaded loop: no lock.
            long lastPrg = 0;
            void Heartbeat()
            {
                var now = Environment.TickCount64;
                if (now - lastPrg >= 200)
                {
                    lastPrg = now;
                    ipc.WriteLine($"PRG {id}");
                }
            }
            try
            {
                foreach (var r in run)
                {
                    MutantContext.CurrentTest.Value = r.Id;
                    try
                    {
                        var one = RunOne(r, cts.Token);
                        // Per-test watchdog: a test overstaying its OWN budget is a hang.
                        // Cooperative kill first; if still stuck after the grace, the wait
                        // is native/uncancellable — exit so the orchestrator respawns
                        // instead of waiting out the mutant's total budget.
                        if (!one.IsCompleted && caseBudget.TryGetValue(r.Id, out var b) &&
                            await Task.WhenAny(one, Task.Delay(b)) != one)
                        {
                            cts.Cancel();
                            MutantContext.ArmDeadline(1);
                            if (await Task.WhenAny(one, Task.Delay(500)) != one)
                            {
                                Environment.Exit(87);
                            }
                        }
                        await one;
                        passedR++;
                        Heartbeat();
                    }
                    catch (Exception ex)
                    {
                        if (Unwrap(ex) is OperationCanceledException && cts.IsCancellationRequested)
                        {
                            throw;
                        }

                        failedR++;
                        break;   // one failure = mutant killed
                    }
                }
            }
            catch (OperationCanceledException) { /* budget tripped -> cancelled kill */ }
            finally
            {
                MutantContext.DisarmDeadline();
                MutantContext.EnvelopeCeiling = 0;
                MutantContext.ActiveId = 0;
                MutantContext.CurrentTest.Value = null;
            }
            ipc.WriteLine($"RES {id} {passedR} {failedR} {(cts.IsCancellationRequested ? 1 : 0)}");
        }
    }

    private static async Task RunOne(Runnable r, CancellationToken ct)
    {
        var inst = r.New();
        try
        {
            await r.Invoke(inst, ct);
        }
        finally
        {
            if (inst is IAsyncDisposable ad)
            {
                await ad.DisposeAsync();
            }
            else if (inst is IDisposable d)
            {
                d.Dispose();
            }
        }
    }

    private static Exception Unwrap(Exception ex) =>
        ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;

    // Shared discovery + feature-detection: populate <paramref name="runnables"/> and return
    // null when the direct host can run this suite faithfully, else a human reason for falling
    // back to MTP. The single source of truth for tunit-direct eligibility — driven both by the
    // host itself (above) and by the coverage worker's discoverability probe (#51).
    private static async Task<string?> DiscoverOrFallbackAsync(Assembly testAsm, string? testClass, List<Runnable> runnables)
    {
        Assembly? core;
        try
        {
            core = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "TUnit.Core")
                     ?? Assembly.Load(new AssemblyName("TUnit.Core"));
        }
        catch { core = null; }

        if (core is null)
        {
            return "not a TUnit suite (TUnit.Core not found)";
        }
        // The TUnit source generator registers into public static state from a module
        // initializer; trigger it, then read the registry.
        RuntimeHelpers.RunModuleConstructor(testAsm.ManifestModule.ModuleHandle);
        var sources = core.GetType("TUnit.Core.Sources")!;
        return UnsupportedGlobalFeature(core, sources) ?? await TryDiscoverAsync(core, sources, testClass, runnables);
    }

    /// <summary>Would the fast direct host run this suite faithfully? Returns null when eligible,
    /// else the reason it would fall back to MTP. Runs the exact rules <see cref="Run"/> uses (no
    /// tests executed, no side effects) so the end-of-run "--host tunit-direct" hint (#51) never
    /// points at a run that would silently fall back.</summary>
    internal static Task<string?> ProbeEligibilityAsync(Assembly testAsm, string? testClass)
        => DiscoverOrFallbackAsync(testAsm, testClass, new List<Runnable>());

    // ---- Discovery -----------------------------------------------------------
    // Populates <paramref name="runnables"/>; returns a non-null reason string if the
    // suite uses anything the direct path can't host faithfully (=> caller falls back).
    //
    // Data rows are captured as DEFERRED factories (Func&lt;Task&lt;object?[]&gt;&gt;) and invoked
    // per test run, not cached — so each run gets fresh arguments (matching TUnit, and
    // matching the MTP host, which regenerates data under the active mutant too).
    private static async Task<string?> TryDiscoverAsync(Assembly core, Type sources, string? testClass, List<Runnable> runnables)
    {
        var entries = (IDictionary)sources.GetField("TestEntries")!.GetValue(null)!;
        var iface = core.GetType("TUnit.Core.ITestEntrySource")!;
        var classTypeProp = iface.GetProperty("ClassType")!;
        var getFilterData = iface.GetMethod("GetFilterData")!;
        var expander = new DataSourceExpander(core);

        foreach (DictionaryEntry kv in entries)
        {
            var src = kv.Value!;
            if (!iface.IsInstanceOfType(src))
            {
                continue;
            }

            var cls = (Type)classTypeProp.GetValue(src)!;
            if (testClass is not null && cls.FullName != testClass)
            {
                continue;
            }
            // We create instances with no constructor arguments; anything needing ctor
            // injection (class data sources, DI) would be built wrong.
            if (cls.GetConstructor(Type.EmptyTypes) is null)
            {
                return $"test class '{cls.FullName}' has no parameterless constructor";
            }

            getFilterData.Invoke(src, [0]);   // force materialization of the private entries
            var arr = (Array)src.GetType().GetField("_entries", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(src)!;
            foreach (var entry in arr)
            {
                var et = entry!.GetType();
                var name = (string)et.GetProperty("MethodName")!.GetValue(entry)!;
                int mi = (int)et.GetProperty("MethodIndex")!.GetValue(entry)!;
                var create = (Delegate)et.GetProperty("CreateInstance")!.GetValue(entry)!;
                var invoke = (Delegate)et.GetProperty("InvokeBody")!.GetValue(entry)!;
                var ds = (Array)et.GetProperty("TestDataSources")!.GetValue(entry)!;

                var rowFactories = new List<Func<Task<object?[]>>>();
                if (ds.Length == 0)
                {
                    rowFactories.Add(static () => Task.FromResult(Array.Empty<object?>()));
                }
                else
                {
                    foreach (var d in ds)
                    {
                        // Literal [Arguments] rows are constant — take them directly.
                        if (d!.GetType().Name == "ArgumentsAttribute" &&
                            d.GetType().GetProperty("Values")?.GetValue(d) is object?[] vals)
                        {
                            rowFactories.Add(() => Task.FromResult(vals));
                            continue;
                        }
                        // Any other IDataSourceAttribute (MethodDataSource, generators, ...) is
                        // expanded through TUnit's own GetDataRowsAsync — the same contract its
                        // engine uses — so we cover them without reimplementing the TestBuilder.
                        if (!expander.CanExpand(d))
                        {
                            return $"test '{cls.FullName}.{name}' uses an unsupported data source ({d.GetType().Name})";
                        }

                        try
                        {
                            rowFactories.AddRange(await expander.ExpandAsync(d, entry));
                        }
                        catch (Exception ex)
                        {
                            return $"data source {d.GetType().Name} on '{cls.FullName}.{name}' failed to expand ({Unwrap(ex).GetType().Name})";
                        }
                    }
                }

                for (int rIdx = 0; rIdx < rowFactories.Count; rIdx++)
                {
                    var factory = rowFactories[rIdx];   // captured per row
                    var id = $"{cls.FullName}.{name}#{rIdx}";
                    runnables.Add(new Runnable(id,
                        () => create.DynamicInvoke((object)Type.EmptyTypes, (object)Array.Empty<object?>())!,
                        async (inst, ct) =>
                        {
                            var row = await factory();
                            await (dynamic)invoke.DynamicInvoke(inst, mi, row, ct)!;
                        }));
                }
            }
        }
        if (runnables.Count == 0)
        {
            return "no directly-runnable TUnit tests discovered";
        }

        return null;
    }

    // Expands any TUnit IDataSourceAttribute (MethodDataSource, custom generators) into
    // deferred argument-row factories via its own GetDataRowsAsync(DataGeneratorMetadata) —
    // the contract TUnit's TestBuilder calls. A minimal metadata (test-parameter kind, the
    // entry's MethodMetadata, a fresh builder context) is enough for the common data sources.
    private sealed class DataSourceExpander
    {
        private readonly Type _idsa, _dgm, _acc, _ctx;
        private readonly object _testParams;
        private readonly MethodInfo _getRows;

        public DataSourceExpander(Assembly core)
        {
            _idsa = core.GetType("TUnit.Core.IDataSourceAttribute")!;
            _dgm = core.GetType("TUnit.Core.DataGeneratorMetadata")!;
            _acc = core.GetType("TUnit.Core.TestBuilderContextAccessor")!;
            _ctx = core.GetType("TUnit.Core.TestBuilderContext")!;
            _testParams = Enum.Parse(core.GetType("TUnit.Core.Enums.DataGeneratorType")!, "TestParameters");
            _getRows = _idsa.GetMethod("GetDataRowsAsync")!;
        }

        public bool CanExpand(object dataSource) => _idsa.IsInstanceOfType(dataSource);

        public async Task<List<Func<Task<object?[]>>>> ExpandAsync(object dataSource, object entry)
        {
            var mm = entry.GetType().GetProperty("MethodMetadata")!.GetValue(entry)!;
            var dgm = Activator.CreateInstance(_dgm)!;
            _dgm.GetProperty("Type")!.SetValue(dgm, _testParams);
            _dgm.GetProperty("TestInformation")!.SetValue(dgm, mm);
            _dgm.GetProperty("TestSessionId")!.SetValue(dgm, "mutato");
            _dgm.GetProperty("TestBuilderContext")!.SetValue(dgm, Activator.CreateInstance(_acc, Activator.CreateInstance(_ctx)));
            if (mm.GetType().GetProperty("Parameters")?.GetValue(mm) is { } pars)
            {
                _dgm.GetProperty("MembersToGenerate")!.SetValue(dgm, pars);
            }

            // GetDataRowsAsync -> IAsyncEnumerable<Func<Task<object?[]>>>; the element type is
            // all BCL, so the concrete iterator casts cleanly to the closed interface.
            var seq = (IAsyncEnumerable<Func<Task<object?[]>>>)_getRows.Invoke(dataSource, [dgm])!;
            var factories = new List<Func<Task<object?[]>>>();
            await foreach (var f in seq)
            {
                factories.Add(f);
            }

            return factories;
        }
    }

    // Any lifecycle hook / property injection / dynamic test / global initializer means the
    // direct path would skip setup the tests depend on — detect and fall back wholesale.
    private static readonly string[] ExecutionAffectingBags =
    [
        "BeforeTestHooks", "AfterTestHooks", "BeforeEveryTestHooks", "AfterEveryTestHooks",
        "BeforeClassHooks", "AfterClassHooks", "BeforeEveryClassHooks", "AfterEveryClassHooks",
        "BeforeAssemblyHooks", "AfterAssemblyHooks", "BeforeEveryAssemblyHooks", "AfterEveryAssemblyHooks",
        "BeforeTestSessionHooks", "AfterTestSessionHooks",
        "BeforeTestDiscoveryHooks", "AfterTestDiscoveryHooks",
        "PropertySources", "GlobalInitializers", "DynamicTestSources", "AssemblyLoaders",
    ];

    private static string? UnsupportedGlobalFeature(Assembly core, Type sources)
    {
        foreach (var fieldName in ExecutionAffectingBags)
        {
            var field = sources.GetField(fieldName);
            var value = field?.GetValue(null);
            if (value is null)
            {
                continue;
            }
            // ConcurrentQueue/Bag/Dictionary all expose IsEmpty.
            if (value.GetType().GetProperty("IsEmpty")?.GetValue(value) is false)
            {
                return $"suite registers {fieldName} (lifecycle hooks / injection the direct host doesn't run)";
            }
        }
        return PropertyInjectionRegistered(core);
    }

    // Newer TUnit (≥ ~1.61) registers [ClassDataSource<T>]-style property injection into
    // TUnit.Core.PropertySourceRegistry (per-type dictionary), NOT the legacy
    // Sources.PropertySources queue the bag sweep above covers. Instances we build with
    // create() would have those properties left null — detect and fall back wholesale.
    private static string? PropertyInjectionRegistered(Assembly core)
    {
        var registry = core.GetType("TUnit.Core.PropertySourceRegistry");
        if (registry?.GetMethod("GetAllSources")?.Invoke(null, null) is not IEnumerable all)
        {
            return null;   // older TUnit: no registry; the legacy bag check above suffices
        }

        foreach (var tuple in all)
        {
            // Item2 of the (Type, IPropertySource) tuple; ShouldInitialize=false entries
            // are types the generator saw but that have no injectable properties.
            var src = tuple?.GetType().GetField("Item2")?.GetValue(tuple);
            if (src?.GetType().GetProperty("ShouldInitialize")?.GetValue(src) is true)
            {
                var owner = src.GetType().GetProperty("Type")?.GetValue(src) as Type;
                return $"suite registers property injection on '{owner?.FullName ?? "?"}' (data-source properties the direct host doesn't set)";
            }
        }
        return null;
    }
}
