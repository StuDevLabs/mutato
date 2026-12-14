using System.Reflection;
using Microsoft.Testing.Platform.Builder;
using Microsoft.Testing.Platform.Extensions;
using Mutato.HostContract;

namespace Mutato.MtpDriver;

internal sealed class MSTestShim : FrameworkShim
{
    private readonly Action<ITestApplicationBuilder, string[]> register;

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
    }

    public override Func<string?>? BuildCurrentTestResolver() => null;

    public override async Task<int> RunAsync(string[] mtpArgs, IMutatoRunSink sink)
    {
        var builder = await TestApplication.CreateBuilderAsync(
            mtpArgs,
            new TestApplicationOptions { EnableTelemetry = false });
        register(builder, mtpArgs);
        builder.TestHost.AddDataConsumer(_ => new BlockingCollector(sink));
        using var app = await builder.BuildAsync();
        return await app.RunAsync();
    }

    // MSTest publishes the start before running the case. A queued consumer can observe that start
    // after the body has already hit coverage probes, so consume it inline on the serial MSTest host.
#pragma warning disable TPEXP
    private sealed class BlockingCollector(IMutatoRunSink sink) : MtpCollector(sink), IBlockingDataConsumer;
#pragma warning restore TPEXP
}
