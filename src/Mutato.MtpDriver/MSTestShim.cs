// The inline consumer and the graceful stop are both experimental platform API: HostGate holds the suite to the 2.x
// releases they were checked against.
#pragma warning disable TPEXP
using System.Reflection;
using Microsoft.Testing.Platform.Builder;
using Microsoft.Testing.Platform.Capabilities.TestFramework;
using Microsoft.Testing.Platform.Extensions;
using Mutato.HostContract;

namespace Mutato.MtpDriver;

internal sealed class MSTestShim : FrameworkShim
{
    private readonly Action<ITestApplicationBuilder, string[]> register;
    /// <summary>The MSTest from which the shim relies on MSTest to clear a stop left by an earlier run when the next run
    /// starts, keeping one already asked of the run it starts. 4.4 already does; 4.5 is the release its maintainers say
    /// to rely on.</summary>
    private static readonly Version ClearsOwnStop = new(4, 5);

    /// <summary>Clears a stop left by an earlier run, or null when nothing can. Before 4.5 the flag a stop sets is
    /// never cleared, and every later run in the process would stop before its first test, so this writes it back by
    /// reflection. From 4.5 MSTest clears it itself, and this does nothing.</summary>
    private readonly Action? clearStop;
    /// <summary>The run in progress's stop, null between runs.</summary>
    private volatile IGracefulStopTestExecutionCapability? stop;

    public MSTestShim(string testDir, Assembly testAssembly) : base(testDir, testAssembly)
    {
        var path = Path.Combine(testDir, "MSTest.TestAdapter.dll");
        if (!File.Exists(path))
        {
            path = Path.Combine(testDir, "Microsoft.VisualStudio.TestPlatform.MSTest.TestAdapter.dll");
        }

        var adapter = MtpTestDriver.LoadInOwnContext(path);
        var hook = adapter.GetType(
            "Microsoft.VisualStudio.TestTools.UnitTesting.TestingPlatformBuilderHook")?.GetMethod(
            "AddExtensions",
            BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException(
                "The MSTest adapter has no native MTP registration hook. Use --host vstest for this suite.");
        register = hook.CreateDelegate<Action<ITestApplicationBuilder, string[]>>();
        clearStop = adapter.GetName().Version >= ClearsOwnStop
            ? static () =>
            {
            }
        : ClearStopOf(testDir);
    }

    private static Action? ClearStopOf(string testDir)
    {
        var path = Path.Combine(testDir, "MSTestAdapter.PlatformServices.dll");
        if (!File.Exists(path))
        {
            return null;
        }

        var services = MtpTestDriver.LoadInOwnContext(path);
        var instance = services.GetType(
            "Microsoft.VisualStudio.TestPlatform.MSTest.TestAdapter.PlatformServiceProvider")?.GetProperty(
            "Instance",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null);
        var flag = instance?.GetType().GetProperty("IsGracefulStopRequested",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return flag is { CanWrite: true, PropertyType: var type } && type == typeof(bool)
            ? () => flag.SetValue(instance, false)
            : null;
    }

    // Between tests only: MSTest checks the flag before each one, so the test running goes on to its result.
    public override void RequestStop() => stop?.StopTestExecutionAsync(CancellationToken.None);

    public override Func<string?>? BuildCurrentTestResolver() => null;

    public override async Task<int> RunAsync(string[] mtpArgs, IMutatoRunSink sink)
    {
        var builder = await TestApplication.CreateBuilderAsync(
            mtpArgs,
            new TestApplicationOptions { EnableTelemetry = false });
        register(builder, mtpArgs);
        builder.TestHost.AddDataConsumer(services =>
        {
            // A stop we can't undo would stop every later run in this process, so none is asked for.
            if (clearStop is not null)
            {
                stop = (services.GetService(
                    typeof(ITestFrameworkCapabilities)) as ITestFrameworkCapabilities)?.GetCapability<IGracefulStopTestExecutionCapability>();
            }

            return new BlockingCollector(sink);
        });
        using var app = await builder.BuildAsync();
        clearStop?.Invoke();
        try
        {
            return await app.RunAsync();
        }
        finally
        {
            stop = null;
        }
    }

    // MSTest publishes the start before running the case. A queued consumer can observe that start
    // after the body has already hit coverage probes, so consume it inline on the serial MSTest host.
    private sealed class BlockingCollector(IMutatoRunSink sink) : MtpCollector(sink), IBlockingDataConsumer;
}
