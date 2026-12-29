using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Mutato.HostContract;
using Xunit.Abstractions;

namespace Mutato.Xunit2Driver;

/// <summary>
/// The test-side half of the in-process xUnit v2 host (see <see cref="IMutatoXunit2Driver"/>): binds the suite's own
/// <c>xunit.execution.dotnet.dll</c> directly, discovers <see cref="ITestCase"/> instances once per worker, honours
/// <c>xunit.runner.json</c>, and executes filtered fail-fast runs in priority-ordered stages via
/// <see cref="TestStagePlanner"/>.
/// </summary>
public sealed class Xunit2TestDriver : IMutatoXunit2Driver
{
    private readonly string testDll;
    private readonly List<ITestCase> cases = [];
    private readonly Dictionary<string, int> indexOfUid = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> uidOfUniqueId = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> atomicGroupOfIndex = [];
    private readonly ConcurrentDictionary<string, double> observedMs = new(StringComparer.Ordinal);
    private ITestFramework? framework;
    private ITestFrameworkExecutor? executor;
    private RunnerConfig runnerConfig = RunnerConfig.Default;
    private bool canStage = true;

    public Xunit2TestDriver(string testDll) => this.testDll = Path.GetFullPath(testDll);

    public int TestCount => cases.Count;

    public void Discover(TestFilter? filter)
    {
        var dir = Path.GetDirectoryName(testDll)!;
        TestFolderProbe.Install(dir);
        var testAsm = TestEntry.Load(testDll, AssemblyLoadContext.Default.LoadFromAssemblyPath);
        var execDll = Path.Combine(dir, "xunit.execution.dotnet.dll");
        var execAsm = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(a =>
                string.Equals(a.GetName().Name, "xunit.execution.dotnet", StringComparison.OrdinalIgnoreCase))
            ?? AssemblyLoadContext.Default.LoadFromAssemblyPath(execDll);

        runnerConfig = RunnerConfig.Load(testDll);

        var fwType = execAsm.GetType("Xunit.Sdk.XunitTestFramework", throwOnError: true)!;
        var reflectorType = execAsm.GetType("Xunit.Sdk.Reflector", throwOnError: true)!;

        framework = (ITestFramework)Activator.CreateInstance(fwType, new NullSink())!;
        var asmInfo = (IAssemblyInfo)reflectorType.GetMethod("Wrap", [typeof(Assembly)])!.Invoke(null, [testAsm])!;
        using var discoverer = framework.GetDiscoverer(asmInfo);

        var discovered = new List<ITestCase>();
        using var done = new ManualResetEventSlim();
        var discOpts = new DictOptions();
        discOpts.SetValue("xunit.discovery.SynchronousMessageReporting", true);
        discOpts.SetValue("xunit.discovery.PreEnumerateTheories", runnerConfig.PreEnumerateTheories);
        discOpts.SetValue("xunit.discovery.IncludeSourceInformation", false);
        if (runnerConfig.MethodDisplay is { } md
            && execAsm.GetType("Xunit.Sdk.TestMethodDisplay") is { IsEnum: true } mdEnum
            && Enum.TryParse(mdEnum, md, ignoreCase: true, out var parsedMd))
        {
            discOpts.SetValue("xunit.discovery.MethodDisplay", parsedMd);
        }
        if (runnerConfig.MethodDisplayOptions is { } mdo
            && execAsm.GetType("Xunit.Sdk.TestMethodDisplayOptions") is { IsEnum: true } mdoEnum
            && Enum.TryParse(mdoEnum, mdo, ignoreCase: true, out var parsedMdo))
        {
            discOpts.SetValue("xunit.discovery.MethodDisplayOptions", parsedMdo);
        }

        discoverer.Find(includeSourceInformation: false, new DiscoverySink(discovered, done), discOpts);
        done.Wait();

        // Assembly-level orderers impose an order across classes or collections that priority staging would split.
        if (testAsm.GetCustomAttributesData().Any(a =>
                a.AttributeType.FullName is "Xunit.TestCollectionOrdererAttribute" or "Xunit.TestCaseOrdererAttribute"))
        {
            canStage = false;
        }

        var stable = new StableUids();
        foreach (var tc in discovered)
        {
            var cls = tc.TestMethod.TestClass.Class.Name;
            var mth = tc.TestMethod.Method.Name;
            var uid = uidOfUniqueId[tc.UniqueID] = stable.Next($"{cls}\n{mth}\n{tc.DisplayName}");
            if (filter is null || filter.Keeps(cls, mth, TestFilter.Traits(tc.Traits)))
            {
                var idx = cases.Count;
                cases.Add(tc);
                indexOfUid[uid] = idx;
                if (GroupKeyOf(tc) is { } gk)
                {
                    atomicGroupOfIndex[idx] = gk;
                }
            }
        }

        executor = framework.GetExecutor(testAsm.GetName());
    }

    private static string? GroupKeyOf(ITestCase tc)
    {
        static bool HasAttrInChain(Type type, string fullName)
        {
            for (var t = type; t is not null; t = t.BaseType)
            {
                if (t.GetCustomAttributesData().Any(a => a.AttributeType.FullName == fullName))
                {
                    return true;
                }
            }
            return false;
        }

        static bool HasAttr(ITypeInfo ti, string fullName) =>
            ti is IReflectionTypeInfo rti && HasAttrInChain(rti.Type, fullName);

        var col = tc.TestMethod.TestClass.TestCollection;
        if (col.CollectionDefinition is { } colDef
            && (colDef.Interfaces.Any(i => i.Name.StartsWith("Xunit.ICollectionFixture`", StringComparison.Ordinal))
                || HasAttr(colDef, "Xunit.TestCaseOrdererAttribute")))
        {
            return "col:" + col.UniqueID;
        }

        var cls = tc.TestMethod.TestClass.Class;
        if (cls.Interfaces.Any(i => i.Name.StartsWith("Xunit.IClassFixture`", StringComparison.Ordinal))
            || HasAttr(cls, "Xunit.TestCaseOrdererAttribute"))
        {
            return "cls:" + cls.Name;
        }

        return null;
    }

    public string? DisplayName(string uid) => indexOfUid.TryGetValue(uid, out var i) ? cases[i].DisplayName : null;

    internal string UidOf(ITestCase tc) =>
        uidOfUniqueId.TryGetValue(tc.UniqueID, out var uid) ? uid : StableUids.Of(tc.UniqueID);

    internal void RecordDuration(string uid, double ms)
    {
        if (ms >= 0)
        {
            observedMs[uid] = ms;
        }
    }

    private double EstimateMs(string uid, IReadOnlyDictionary<string, int>? caseBudgets)
    {
        if (observedMs.TryGetValue(uid, out var ms))
        {
            return Math.Max(ms, 0.5);
        }
        if (caseBudgets is not null && caseBudgets.TryGetValue(uid, out var budget) && budget > 1000)
        {
            return Math.Max(125.0, (budget - 500) / 4.0);
        }
        return 1.0;
    }

    public void Run(IReadOnlyList<string>? uids, IMutatoRunSink sink, CancellationToken ct,
        bool failFast = false, IReadOnlyDictionary<string, int>? caseBudgets = null)
    {
        var execOpts = new DictOptions();
        execOpts.SetValue("xunit.execution.SynchronousMessageReporting", true);
        execOpts.SetValue("xunit.execution.DisableParallelization", true);
        execOpts.SetValue("xunit.execution.StopOnFail", failFast);
        if (runnerConfig.Culture is not null)
        {
            execOpts.SetValue("xunit.execution.Culture", runnerConfig.Culture);
        }

        if (uids is null)
        {
            RunBatch(cases, sink, execOpts, failFast, ct);
            return;
        }

        var selected = new List<(int Index, string Uid)>(uids.Count);
        var seen = new HashSet<int>();
        foreach (var u in uids)
        {
            if (indexOfUid.TryGetValue(u, out var idx) && seen.Add(idx))
            {
                selected.Add((idx, u));
            }
        }
        if (selected.Count == 0)
        {
            return;
        }

        if (!failFast || !canStage || selected.Count == 1)
        {
            RunBatch(selected.ConvertAll(s => cases[s.Index]), sink, execOpts, failFast, ct);
            return;
        }

        var stages = TestStagePlanner.Plan(selected, i => atomicGroupOfIndex.GetValueOrDefault(i),
            u => EstimateMs(u, caseBudgets));
        foreach (var stage in stages)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }
            if (RunBatch(stage.ConvertAll(i => cases[i]), sink, execOpts, failFast, ct))
            {
                break;
            }
        }
    }

    private bool RunBatch(IReadOnlyList<ITestCase> batch, IMutatoRunSink sink, DictOptions execOpts,
        bool failFast, CancellationToken ct)
    {
        using var done = new ManualResetEventSlim();
        var msgSink = new ExecutionSink(this, sink, done, failFast, runnerConfig.FailSkips, ct);
        executor!.RunTests(batch, msgSink, execOpts);
        done.Wait();
        return msgSink.SawFailure;
    }

    private readonly record struct RunnerConfig(
        bool PreEnumerateTheories,
        string? MethodDisplay,
        string? MethodDisplayOptions,
        bool FailSkips,
        string? Culture)
    {
        public static readonly RunnerConfig Default = new(
            PreEnumerateTheories: true,
            MethodDisplay: null,
            MethodDisplayOptions: null,
            FailSkips: false,
            Culture: null);

        public static RunnerConfig Load(string testDll)
        {
            var dir = Path.GetDirectoryName(testDll)!;
            var asmSpecific = Path.Combine(dir, Path.GetFileNameWithoutExtension(testDll) + ".xunit.runner.json");
            var generic = Path.Combine(dir, "xunit.runner.json");
            var path = File.Exists(asmSpecific) ? asmSpecific : File.Exists(generic) ? generic : null;
            if (path is null)
            {
                return Default;
            }

            try
            {
                using var stream = File.OpenRead(path);
                using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return Default;
                }

                var preEnum = true;
                string? methodDisplay = null;
                string? methodDisplayOptions = null;
                var failSkips = false;
                string? culture = null;

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Name.Equals("preEnumerateTheories", StringComparison.OrdinalIgnoreCase)
                        && prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        preEnum = prop.Value.GetBoolean();
                    }
                    else if (prop.Name.Equals("methodDisplay", StringComparison.OrdinalIgnoreCase)
                        && prop.Value.ValueKind == JsonValueKind.String)
                    {
                        methodDisplay = prop.Value.GetString();
                    }
                    else if (prop.Name.Equals("methodDisplayOptions", StringComparison.OrdinalIgnoreCase)
                        && prop.Value.ValueKind == JsonValueKind.String)
                    {
                        methodDisplayOptions = prop.Value.GetString();
                    }
                    else if (prop.Name.Equals("failSkips", StringComparison.OrdinalIgnoreCase)
                        && prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        failSkips = prop.Value.GetBoolean();
                    }
                    else if (prop.Name.Equals("culture", StringComparison.OrdinalIgnoreCase)
                        && prop.Value.ValueKind == JsonValueKind.String
                        && prop.Value.GetString() is { } c)
                    {
                        culture = c.ToUpperInvariant() switch
                        {
                            "DEFAULT" => null,
                            "INVARIANT" => "",
                            _ => c,
                        };
                    }
                }

                return new RunnerConfig(preEnum, methodDisplay, methodDisplayOptions, failSkips, culture);
            }
            catch (Exception e) when (e is IOException or JsonException)
            {
                return Default;
            }
        }
    }

    private sealed class NullSink : IMessageSink
    {
        public bool OnMessage(IMessageSinkMessage message) => true;
    }

    private sealed class DictOptions : ITestFrameworkDiscoveryOptions, ITestFrameworkExecutionOptions
    {
        private readonly Dictionary<string, object?> map = new(StringComparer.Ordinal);
        public TValue GetValue<TValue>(string name) =>
            map.TryGetValue(name, out var v) && v is TValue typed ? typed : default!;
        public void SetValue<TValue>(string name, TValue value) => map[name] = value;
    }

    private sealed class DiscoverySink(List<ITestCase> cases, ManualResetEventSlim done) : IMessageSink
    {
        public bool OnMessage(IMessageSinkMessage message)
        {
            if (message is ITestCaseDiscoveryMessage d)
            {
                lock (cases)
                {
                    cases.Add(d.TestCase);
                }
            }
            else if (message is IDiscoveryCompleteMessage)
            {
                done.Set();
            }
            return true;
        }
    }

    private sealed class ExecutionSink(
        Xunit2TestDriver owner,
        IMutatoRunSink sink,
        ManualResetEventSlim done,
        bool failFast,
        bool failSkips,
        CancellationToken ct) : IMessageSink
    {
        private int sawFailure;
        private string? firstStartedUid;

        public bool SawFailure => Volatile.Read(ref sawFailure) != 0;

        public bool OnMessage(IMessageSinkMessage message)
        {
            switch (message)
            {
                case ITestCaseStarting s:
                    var suid = owner.UidOf(s.TestCase);
                    Interlocked.CompareExchange(ref firstStartedUid, suid, null);
                    sink.CaseStarting(suid, s.TestCase.DisplayName, s.TestCase.TestMethod.TestClass.Class.Name);
                    break;
                case ITestCaseFinished f:
                    sink.CaseFinished(owner.UidOf(f.TestCase));
                    break;
                case ITestPassed p:
                    var puid = owner.UidOf(p.TestCase);
                    var pms = (double)p.ExecutionTime * 1000.0;
                    owner.RecordDuration(puid, pms);
                    sink.Result(puid, passed: true, pms, null);
                    break;
                case ITestFailed fl:
                    Volatile.Write(ref sawFailure, 1);
                    var fuid = owner.UidOf(fl.TestCase);
                    var fms = (double)fl.ExecutionTime * 1000.0;
                    var detail = fl.TestCase.DisplayName + " — " + Describe(fl);
                    sink.Result(fuid, passed: false, fms, detail);
                    break;
                case ITestSkipped sk:
                    var skuid = owner.UidOf(sk.TestCase);
                    var skms = (double)sk.ExecutionTime * 1000.0;
                    if (failSkips)
                    {
                        Volatile.Write(ref sawFailure, 1);
                        sink.Result(skuid, passed: false, skms, sk.TestCase.DisplayName + " — skipped: " + sk.Reason);
                    }
                    else
                    {
                        sink.NonVerdict(skuid, skms);
                    }
                    break;
                case ITestAssemblyFinished:
                    done.Set();
                    break;
                case IFailureInformation err when IsCleanupFailure(message) && firstStartedUid is { } first:
                    Volatile.Write(ref sawFailure, 1);
                    sink.Result(first, passed: false, millis: -1, HostFailures.CleanupPrefix + Describe(err));
                    break;
            }

            return !(failFast && SawFailure) && !ct.IsCancellationRequested;
        }

        private static bool IsCleanupFailure(IMessageSinkMessage m) =>
            m is ITestAssemblyCleanupFailure or ITestCollectionCleanupFailure or ITestClassCleanupFailure
                or ITestMethodCleanupFailure or ITestCaseCleanupFailure or ITestCleanupFailure;

        private static string Describe(IFailureInformation err) =>
            string.Join("|", err.ExceptionTypes) + ": "
            + (err.Messages.Length > 0 ? err.Messages[0]?.ReplaceLineEndings(" ¶ ") : "");
    }
}
