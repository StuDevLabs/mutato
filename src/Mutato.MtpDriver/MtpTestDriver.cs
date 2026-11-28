using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Testing.Platform.Builder;
using Microsoft.Testing.Platform.Extensions;
using Microsoft.Testing.Platform.Extensions.Messages;
using Microsoft.Testing.Platform.Extensions.TestHost;
using Mutato.HostContract;

namespace Mutato.MtpDriver;

/// <summary>
/// The test-side half of the MTP warm host (see IMutatoDriver): loads the test
/// assembly, detects the framework shim, and runs MTP applications over it,
/// reporting to the host's corlib-only IMutatoRunSink. Everything MTP-typed lives
/// in THIS assembly, so under --host mtp-isolated the whole thing loads into a
/// test-rooted AssemblyLoadContext where the suite's own MTP is the only MTP.
/// </summary>
public sealed class MtpTestDriver : IMutatoDriver
{
    private readonly FrameworkShim _shim;

    /// <summary>The loaded test assembly — exposed for the host's tunit-direct
    /// eligibility probe (default-context runs only; Assembly is corlib, so the
    /// property itself is boundary-safe).</summary>
    public Assembly TestAssembly
    {
        get;
    }

    public MtpTestDriver(string testDll)
    {
        var path = Path.GetFullPath(testDll);
        TestAssembly = LoadInOwnContext(path);
        // The MTP adapters locate the test assembly via Assembly.GetEntryAssembly()
        // (E28: proven by IL for xunit.v3.mtp-v2). Repoint it at the target (.NET 10 API).
        Assembly.SetEntryAssembly(TestAssembly);
        _shim = FrameworkShim.Detect(Path.GetDirectoryName(path)!, TestAssembly);
    }

    public void Prime() => _shim.Prime(TestAssembly);

    public Func<string?>? BuildCurrentTestResolver() => _shim.BuildCurrentTestResolver();

    public Task<int> RunAsync(string[] mtpArgs, bool failFast, IMutatoRunSink sink)
    {
        var args = failFast ? mtpArgs.Concat(_shim.FailFastArgs()).ToArray() : mtpArgs;
        return _shim.RunAsync(args, new MtpCollector(sink));
    }

    /// <summary>Load an assembly by path into THIS assembly's load context. In the
    /// default context that is Assembly.LoadFrom (keeps its directory-probing
    /// semantics — today's --host mtp behaviour, byte for byte); in the isolated
    /// context it is the child ALC, whose resolver routes the transitive closure
    /// through the test's own deps.json.</summary>
    internal static Assembly LoadInOwnContext(string path)
    {
        var alc = AssemblyLoadContext.GetLoadContext(typeof(MtpTestDriver).Assembly);
        return alc is null || alc == AssemblyLoadContext.Default
            ? Assembly.LoadFrom(path)
            : alc.LoadFromAssemblyPath(path);
    }
}

/// <summary>
/// The per-framework invocation shim — the ONLY framework-specific code in the MTP
/// host. It answers three questions: how to register the framework with an MTP
/// builder, how to read "the currently executing test id" for coverage attribution,
/// and how to stop at the first failure. (A test selection's filter is spelled host-side, by
/// TestHostRegistry.MtpFilterArgs, from the same markers <see cref="Detect"/> reads.)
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
    internal static Func<string?> CompileChain(PropertyInfo staticRoot, params string[] props)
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

            var pi = FindProp(root.Type, props[i]) ?? throw new InvalidOperationException(
                $"{root.Type}.{props[i]} not found");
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
        var adapter = MtpTestDriver.LoadInOwnContext(Path.Combine(testDir, adapterName + ".dll"));
        _runAsync = adapter.GetType("Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework")?.GetMethod(
            "RunAsync",
            BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException($"{adapterName}: TestPlatformTestFramework.RunAsync not found");
    }

    public override Task<int> RunAsync(string[] mtpArgs, MtpCollector collector)
    {
        // Deliberately skip the assembly's SelfRegisteredExtensions (telemetry, code
        // coverage, CI loggers) — mutation runs want the bare framework + our sink.
        void Register(ITestApplicationBuilder builder, string[] a) =>
            builder.TestHost.AddDataConsumer(_ => collector);

        return (Task<int>)_runAsync.Invoke(
            null,
            new object[] { mtpArgs, (Action<ITestApplicationBuilder, string[]>)Register })!;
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
        return () =>
        {
            try
            {
                return f();
            }
            catch
            {
                return null;
            }
        };
    }
}

/// <summary>TUnit: the source-generated hook convention (E16-proven) —
/// <c>TUnit.Engine.Framework.TestingPlatformBuilderHook.AddExtensions(builder, args)</c>;
/// we create the MTP builder ourselves and register the framework into it.</summary>
internal sealed class TUnitShim : FrameworkShim
{
    private readonly MethodInfo _addExtensions;

    public TUnitShim(string testDir, Assembly testAsm) : base(testDir, testAsm)
    {
        var engine = MtpTestDriver.LoadInOwnContext(Path.Combine(testDir, "TUnit.Engine.dll"));
        _addExtensions = engine.GetType("TUnit.Engine.Framework.TestingPlatformBuilderHook")?.GetMethod(
            "AddExtensions",
            BindingFlags.Public | BindingFlags.Static)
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
            return () =>
            {
                try
                {
                    return f();
                }
                catch
                {
                    return null;
                }
            };
        }
        catch
        {
            return null;
        } // property shape varies across TUnit versions
    }

    /// <summary>TUnit's own fail-fast option ("Cancel the test run after the first test
    /// failure") — verified in `--help` on TUnit 1.57.</summary>
    public override string[] FailFastArgs() => new[] { "--fail-fast" };

    /// <summary>Run the test assembly's module initializer NOW, so TUnit's source generator
    /// finishes registering its tests/hooks (and flips SourceRegistrar.IsEnabled) BEFORE MTP
    /// builds the app. Without this, when TUnit's engine is driven out of its normal generated
    /// entry point, registration completes too late and lazily: the engine runs a
    /// discovery-that-executes PLUS an execution pass, so every test's [Before(Test)] setup runs
    /// TWICE (a mock's call count silently doubles). Module initializers are idempotent, so this
    /// is safe if the assembly was already touched. (TUnitDirectHost relies on the same call.)</summary>
    public override void Prime(Assembly testAsm) =>
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(testAsm.ManifestModule.ModuleHandle);
}

/// <summary>The MTP results consumer: translates TestNodeUpdateMessage into the
/// host's corlib-only IMutatoRunSink calls. All counting/first-failure/timing logic
/// lives host-side in the sink — no MTP type crosses the boundary.</summary>
internal sealed class MtpCollector : IDataConsumer
{
    private readonly IMutatoRunSink _sink;

    public MtpCollector(IMutatoRunSink sink) => _sink = sink;

    public string Uid => nameof(MtpCollector);
    public string Version => "1.0.0";
    public string DisplayName => "mutation collector";
    public string Description => "collects per-test outcomes for the mutation host";
    public Task<bool> IsEnabledAsync() => Task.FromResult(true);
    public Type[] DataTypesConsumed
    {
        get;
    } = new[] { typeof(TestNodeUpdateMessage) };

    public Task ConsumeAsync(IDataProducer producer, IData value, CancellationToken ct)
    {
        var node = ((TestNodeUpdateMessage)value).TestNode;
        var state = node.Properties.SingleOrDefault<TestNodeStateProperty>();
        if (state is InProgressTestNodeStateProperty)
        {
            _sink.CaseStarting(node.Uid.Value, node.DisplayName, TestNodeClass.Of(node));
            return Task.CompletedTask;
        }
        if (state is PassedTestNodeStateProperty)
        {
            Report(node, passed: true, detail: null);
        }
        else if (state is FailedTestNodeStateProperty f)
        {
            Report(node, passed: false, (f.Explanation ?? f.Exception?.Message) ?? "(failure, details unavailable)");
        }
        else if (state is ErrorTestNodeStateProperty e)
        {
            Report(node, passed: false, (e.Explanation ?? e.Exception?.Message) ?? "(failure, details unavailable)");
        }
        else if (state is TimeoutTestNodeStateProperty)
        {
            Report(node, passed: false, detail: null); // a timeout carries no diagnostic text
        }
        else if (state is SkippedTestNodeStateProperty)
        {
            // A test that skipped itself at run time (xUnit's Assert.Skip) ran: the coverage pass lists it, and a
            // mutant run counts it, so it doesn't make every mutant it covers an under-run (#606).
            _sink.NonVerdict(node.Uid.Value, Millis(node));
        }
        else
        {
            return Task.CompletedTask; // discovered/other non-terminal — not a case boundary
        }

        _sink.CaseFinished(node.Uid.Value);
        return Task.CompletedTask;
    }

    private void Report(Microsoft.Testing.Platform.Extensions.Messages.TestNode node, bool passed, string? detail)
        => _sink.Result(node.Uid.Value, passed, Millis(node), detail);

    private static double Millis(Microsoft.Testing.Platform.Extensions.Messages.TestNode node)
    {
        var t = node.Properties.SingleOrDefault<TimingProperty>();
        return t is null ? -1 : (t.GlobalTiming.EndTime - t.GlobalTiming.StartTime).TotalMilliseconds;
    }
}
