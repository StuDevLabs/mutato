using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Mutato;

namespace Mutato.Cli;

/// <summary>
/// The direct TUnit host (opt-in <c>--host tunit-direct</c>): drives TUnit's
/// source-generated test delegates DIRECTLY, with no Microsoft.Testing.Platform
/// pipeline per RUN.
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
/// ctors, dynamic tests): <see cref="TryCreateAsync"/> then returns a fallback reason and
/// the registry runs the whole suite on <see cref="MtpHost"/> instead, so verdicts are
/// never silently wrong. Because detection is deterministic, every worker in the pool
/// makes the same choice.
/// </summary>
internal sealed class TUnitDirectHost : ITestHost
{
    // A discovered, runnable test case: a stable id (shared across worker processes),
    // an instance factory, and a body invoker taking a real per-invocation token.
    private readonly record struct Runnable(string Id, Func<object> New, Func<object, CancellationToken, Task> Invoke);

    private readonly List<Runnable> runnables;
    private readonly Dictionary<string, Runnable> byId;

    private TUnitDirectHost(List<Runnable> runnables)
    {
        this.runnables = runnables;
        byId = runnables.ToDictionary(r => r.Id);
        // We own the loop, so attribute coverage by setting CurrentTest directly around
        // each invocation — no ambient-context resolver needed (leave it null).
    }

    public int TestCount => runnables.Count;

    // The second unmutated pass (#170) is the same loop run again: instances and data rows
    // are built per run, so nothing from the first pass is reused.
    public bool CanRecheck => true;
    public bool FailFastMayDropFailure => false; // a failure is recorded before the bail breaks

    /// <summary>Discover + feature-detect. Returns the host, or a human reason the direct
    /// path would be unfaithful — the caller then falls back to the MTP host for the whole
    /// run. (The default-context copies of the test assembly and TUnit that discovery loaded
    /// stay idle on fallback; the MTP host's isolated ALC loads its own, and MutantContext
    /// state is shared through the corlib cells.)</summary>
    public static async Task<(TUnitDirectHost? Host, string? FallbackReason)> TryCreateAsync(
        string testDll,
        TestSelection? selection)
    {
        // The worker-mode entry point already installed the AssemblyResolve that maps the
        // target's dependencies (and the injected runtime) out of the test dir.
        var testAsm = Assembly.LoadFrom(Path.GetFullPath(testDll));
        var runnables = new List<Runnable>();
        var reason = await DiscoverOrFallbackAsync(testAsm, selection, runnables);
        return reason is not null ? (null, reason) : (new TUnitDirectHost(runnables), null);
    }

    public void PrepareRun() => CollectLeftovers();

    public async Task RunAllAsync(RunSink sink, CancellationToken ct)
    {
        CollectLeftovers();
        try
        {
            foreach (var r in runnables)
            {
                await RunCase(r, sink, CancellationToken.None, rethrowCancel: false);
            }
        }
        finally
        {
            MutantContext.CurrentTest.Value = null;
        }
    }

    public async Task<HostRunOutcome> RunTestsAsync(IReadOnlyList<string> uids, int timeoutMs, bool failFast,
        RunSink sink, CancellationToken ct)
    {
        IEnumerable<Runnable> run = runnables;
        if (uids.Count > 0)
        {
            var sel = new List<Runnable>(uids.Count);
            foreach (var u in uids)
            {
                if (byId.TryGetValue(u, out var r))
                {
                    sel.Add(r);
                }
            }
            run = sel;
        }

        // Cooperative cancel: the token is passed straight into each test body. A mutant
        // that spins/blocks-cooperatively trips it -> OperationCanceledException -> we stop
        // and the worker stays warm (no respawn). A truly-stuck native wait never returns
        // here; the loop's watchdog exits the process and the orchestrator respawns, as
        // with the other hosts. Kill detection needs only ONE failing covering test, so a
        // fail-fast run stops at the first failure (recorded first — never dropped).
        try
        {
            foreach (var r in run)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                if (!await RunCase(r, sink, ct, rethrowCancel: true) && failFast)
                {
                    break; // one failure = mutant killed
                }
            }
        }
        catch (OperationCanceledException) { /* budget tripped -> the loop scores a cancelled kill */ }
        finally
        {
            MutantContext.ActiveId = 0;
            MutantContext.CurrentTest.Value = null;
        }
        return default; // the loop's token is the whole cancellation story here
    }

    // This host allocates almost nothing per run, so a worker can go many runs without a GC, and
    // objects from earlier runs stay alive: anything a suite tracks weakly still counts them. A late
    // GC then drops a batch mid-test. On Kevlar, MetricsTests counts every live series with a fixed
    // shield name, and that falsely killed 8 mutants that passed alone and on the real suite. The MTP
    // host never sees this, because building a test application per run keeps collecting. Before the
    // next mutant is armed: a finalizer from an earlier run must not execute its code.
    private static void CollectLeftovers()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <summary>Run one case, reporting to the sink. Returns false on failure. With
    /// <paramref name="rethrowCancel"/>, a cancellation that tripped the run's token
    /// propagates instead of counting as a test failure.</summary>
    private static async Task<bool> RunCase(Runnable r, RunSink sink, CancellationToken ct, bool rethrowCancel)
    {
        MutantContext.CurrentTest.Value = r.Id;
        // Tests run one at a time here, so code the test's flow doesn't reach (a pool thread under
        // ExecutionContext.SuppressFlow) still ran for this test. Without it, Kevlar's 146 mutants
        // hit that way read as outside any test, and each owed a full-suite cold run.
        MutantContext.RunningTest = r.Id;
        sink.CaseStarting(r.Id, r.Id);
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            await RunOne(r, ct);
            sink.Result(r.Id, passed: true, Elapsed(t0), null);
            return true;
        }
        catch (Exception ex)
        {
            if (rethrowCancel && Unwrap(ex) is OperationCanceledException && ct.IsCancellationRequested)
            {
                throw;
            }

            sink.Result(r.Id, passed: false, Elapsed(t0), $"{r.Id}: {Unwrap(ex).Message.Split('\n')[0]}");
            return false;
        }
        finally
        {
            MutantContext.RunningTest = null;
            sink.CaseFinished(r.Id);
        }
    }

    private static double Elapsed(long t0) => System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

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
    // back to MTP. The single source of truth for tunit-direct eligibility.
    private static async Task<string?> DiscoverOrFallbackAsync(
        Assembly testAsm,
        TestSelection? selection,
        List<Runnable> runnables)
    {
        Assembly? core;
        try
        {
            core = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "TUnit.Core")
                     ?? Assembly.Load(new AssemblyName("TUnit.Core"));
        }
        catch
        {
            core = null;
        }

        if (core is null)
        {
            return "not a TUnit suite (TUnit.Core not found)";
        }
        // The TUnit source generator registers into public static state from a module
        // initializer; trigger it, then read the registry.
        RuntimeHelpers.RunModuleConstructor(testAsm.ManifestModule.ModuleHandle);
        var sources = core.GetType("TUnit.Core.Sources")!;
        return UnsupportedGlobalFeature(core, sources) ?? await TryDiscoverAsync(core, sources, selection, runnables);
    }

    // ---- Discovery -----------------------------------------------------------
    // Populates <paramref name="runnables"/>; returns a non-null reason string if the
    // suite uses anything the direct path can't host faithfully (=> caller falls back).
    //
    // Data rows are captured as DEFERRED factories (Func&lt;Task&lt;object?[]&gt;&gt;) and invoked
    // per test run, not cached — so each run gets fresh arguments (matching TUnit, and
    // matching the MTP host, which regenerates data under the active mutant too).
    private static async Task<string?> TryDiscoverAsync(
        Assembly core,
        Type sources,
        TestSelection? selection,
        List<Runnable> runnables)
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
            if (selection is not null && !selection.Matches(cls.FullName))
            {
                continue;
            }
            // We create instances with no constructor arguments; anything needing ctor
            // injection (class data sources, DI) would be built wrong.
            if (cls.GetConstructor(Type.EmptyTypes) is null)
            {
                return $"test class '{cls.FullName}' has no parameterless constructor";
            }

            getFilterData.Invoke(src, [0]); // force materialization of the private entries
            var arr = (Array)src.GetType().GetField(
                "_entries",
                BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(src)!;
            var overloads = arr.Cast<object>()
                .GroupBy(e => (string)e.GetType().GetProperty("MethodName")!.GetValue(e)!)
                .ToDictionary(g => g.Key, g => g.Count());
            foreach (var entry in arr)
            {
                var et = entry!.GetType();
                var name = (string)et.GetProperty("MethodName")!.GetValue(entry)!;
                int mi = (int)et.GetProperty("MethodIndex")!.GetValue(entry)!;
                var create = (Delegate)et.GetProperty("CreateInstance")!.GetValue(entry)!;
                var invoke = (Delegate)et.GetProperty("InvokeBody")!.GetValue(entry)!;
                var ds = (Array)et.GetProperty("TestDataSources")!.GetValue(entry)!;

                // TUnit wouldn't run these, so they can't be allowed to cover or kill anything. A
                // subclass of SkipAttribute decides per test at run time, which only the engine does.
                var createAttributes = (Delegate)et.GetProperty("CreateAttributes")!.GetValue(entry)!;
                var attributeGroup = et.GetProperty("AttributeGroupIndex")!.GetValue(entry);
                var attributes = (Attribute[])createAttributes.DynamicInvoke(attributeGroup)!;
                if (attributes.FirstOrDefault(IsConditionalSkip) is { } conditional)
                {
                    return $"test '{cls.FullName}.{name}' uses a conditional skip ({conditional.GetType().Name})";
                }

                if (attributes.Any(
                        x => x.GetType().FullName is "TUnit.Core.SkipAttribute" or "TUnit.Core.ExplicitAttribute"))
                {
                    continue;
                }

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
                    var factory = rowFactories[rIdx]; // captured per row
                    // Overloads share a name, and an id has to tell them apart.
                    var id = overloads[name] > 1
                        ? $"{cls.FullName}.{name}@{mi}#{rIdx}"
                        : $"{cls.FullName}.{name}#{rIdx}";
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

    private static bool IsConditionalSkip(Attribute attribute)
    {
        for (var t = attribute.GetType().BaseType; t is not null; t = t.BaseType)
        {
            if (t.FullName == "TUnit.Core.SkipAttribute")
            {
                return true;
            }
        }

        return false;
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
            _dgm.GetProperty("TestBuilderContext")!.SetValue(
                dgm,
                Activator.CreateInstance(_acc, Activator.CreateInstance(_ctx)));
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
            return null; // older TUnit: no registry; the legacy bag check above suffices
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
