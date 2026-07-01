// E28 part 2: LIVE-host an xUnit v3 test assembly (Polly.Core.Tests) through MTP by
// reflecting TestPlatformTestFramework.RunAsync from xunit.v3.mtp-v{1,2}.dll and
// injecting our own IDataConsumer via the extensionRegistration callback.
// Proves: (a) the reflected invocation works, (b) our collector sees per-test
// results + timings, (c) --filter-uid / xunit filter options scope the run.
// Usage: dotnet run host.cs -- <test.dll> [extra MTP args...]
#:package Microsoft.Testing.Platform@2.0.2
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Testing.Platform.Builder;
using Microsoft.Testing.Platform.Extensions;
using Microsoft.Testing.Platform.Extensions.Messages;
using Microsoft.Testing.Platform.Extensions.TestHost;

var testDll = Path.GetFullPath(args[0]);
var extra = args.Skip(1).ToArray();
var dir = Path.GetDirectoryName(testDll)!;

AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    var name = new AssemblyName(e.Name).Name!;
    if (name == "Microsoft.Testing.Platform") return null;   // ours (2.x) must win — one copy only
    var p = Path.Combine(dir, name + ".dll");
    return File.Exists(p) ? Assembly.LoadFrom(p) : null;
};

Console.WriteLine($"our MTP: {typeof(TestApplication).Assembly.GetName().Version}  ({typeof(TestApplication).Assembly.Location})");

var testAsm = Assembly.LoadFrom(testDll);

// The xunit MTP adapter picks its test assembly via Assembly.GetEntryAssembly()
// (proven by IL: RunAsync display-class calls GetEntryAssembly + GetSafeLocation).
// .NET 10+ lets a host repoint it.
Assembly.SetEntryAssembly(testAsm);
Console.WriteLine($"entry assembly now: {Assembly.GetEntryAssembly()!.GetName().Name}");

// find the xunit MTP adapter (protocol version varies by name)
Assembly? mtpAdapter = null;
foreach (var candidate in new[] { "xunit.v3.mtp-v2", "xunit.v3.mtp-v1" })
{
    var p = Path.Combine(dir, candidate + ".dll");
    if (File.Exists(p)) { mtpAdapter = Assembly.LoadFrom(p); break; }
}
if (mtpAdapter is null) { Console.WriteLine("no xunit.v3.mtp-v* adapter found"); return; }
Console.WriteLine($"adapter: {mtpAdapter.GetName().Name} {mtpAdapter.GetName().Version}");
Console.WriteLine($"adapter's MTP ref: {mtpAdapter.GetReferencedAssemblies().First(r => r.Name == "Microsoft.Testing.Platform").Version}");

var tptf = mtpAdapter.GetType("Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework")
    ?? throw new InvalidOperationException("TestPlatformTestFramework not found");
var runAsync = tptf.GetMethod("RunAsync", BindingFlags.Public | BindingFlags.Static)!;
Console.WriteLine($"RunAsync: {runAsync}");

// the generated per-assembly extension aggregator (may be absent)
var selfReg = testAsm.GetType(testAsm.GetName().Name + ".SelfRegisteredExtensions")
    ?? testAsm.GetTypes().FirstOrDefault(t => t.Name == "SelfRegisteredExtensions");
var selfRegMethod = selfReg?.GetMethod("AddSelfRegisteredExtensions", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
Console.WriteLine($"SelfRegisteredExtensions: {(selfRegMethod is null ? "(none)" : selfReg!.FullName)}");

var collector = new Collector();
var runArgs = extra;

void Register(ITestApplicationBuilder builder, string[] a)
{
    // Skip the assembly's self-registered extensions (telemetry/codecoverage/github-logger)
    // — we only want the bare framework + our sink. (Real worker may need them off anyway.)
    builder.TestHost.AddDataConsumer(_ => collector);
}

var sw = Stopwatch.StartNew();
var task = (Task<int>)runAsync.Invoke(null, new object[] { runArgs, (Action<ITestApplicationBuilder, string[]>)Register })!;
int exit = await task;
sw.Stop();

Console.WriteLine($"\nexit={exit}  wall={sw.ElapsedMilliseconds}ms");
Console.WriteLine($"passed={collector.Passed} failed={collector.Failed} skipped={collector.Skipped}");
Console.WriteLine($"distinct uids seen: {collector.Uids.Count}");
foreach (var (uid, ms) in collector.Timings.Take(5))
    Console.WriteLine($"  e.g. {uid}  {ms:F1}ms");

// --- warm-loop check: repeated RunAsync in the same process, --filter-uid scoped ---
var oneUid = collector.Uids.Keys.OrderBy(u => u).First();
Console.WriteLine($"\nwarm loop on --filter-uid {oneUid[..12]}…:");
for (int i = 0; i < 5; i++)
{
    var c2 = new Collector();
    void Reg2(ITestApplicationBuilder b, string[] a) => b.TestHost.AddDataConsumer(_ => c2);
    var swi = Stopwatch.StartNew();
    int e2 = await (Task<int>)runAsync.Invoke(null, new object[] {
        new[] { "--filter-uid", oneUid }, (Action<ITestApplicationBuilder, string[]>)Reg2 })!;
    swi.Stop();
    Console.WriteLine($"  run {i}: exit={e2} passed={c2.Passed} failed={c2.Failed} uids={c2.Uids.Count}  {swi.ElapsedMilliseconds}ms");
}

internal sealed class Collector : IDataConsumer
{
    public int Passed, Failed, Skipped;
    public readonly ConcurrentDictionary<string, bool> Uids = new();
    public readonly ConcurrentDictionary<string, double> Timings = new();
    public string Uid => nameof(Collector);
    public string Version => "1.0.0";
    public string DisplayName => "collector";
    public string Description => "";
    public Task<bool> IsEnabledAsync() => Task.FromResult(true);
    public Type[] DataTypesConsumed => new[] { typeof(TestNodeUpdateMessage) };
    public Task ConsumeAsync(IDataProducer p, IData value, CancellationToken ct)
    {
        var node = ((TestNodeUpdateMessage)value).TestNode;
        var s = node.Properties.SingleOrDefault<TestNodeStateProperty>();
        if (s is PassedTestNodeStateProperty) Passed++;
        else if (s is FailedTestNodeStateProperty or ErrorTestNodeStateProperty or TimeoutTestNodeStateProperty) Failed++;
        else if (s is SkippedTestNodeStateProperty) Skipped++;
        if (s is PassedTestNodeStateProperty or FailedTestNodeStateProperty)
        {
            Uids[node.Uid.Value] = true;
            var t = node.Properties.SingleOrDefault<TimingProperty>();
            if (t is not null) Timings[node.Uid.Value] = (t.GlobalTiming.EndTime - t.GlobalTiming.StartTime).TotalMilliseconds;
        }
        return Task.CompletedTask;
    }
}
