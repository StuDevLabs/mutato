using System.Diagnostics;
using Microsoft.Testing.Platform.Builder;
using Microsoft.Testing.Platform.Extensions;
using Microsoft.Testing.Platform.Extensions.Messages;

// ============================================================================
// E3 — Can we HOST the MTP/TUnit runner in our own process and RE-RUN the
// suite in a loop, collecting structured results in-memory?
//
// If yes: the mutation tool can be a single process that applies Harmony
// patches once, then loops { set ActiveId; run covering tests; read results }.
// No subprocess-per-mutant, no JSON-RPC. This is the simplest fast design.
//
// Research warned MTP is "one run per process". This experiment tests it
// directly by calling CreateBuilderAsync/BuildAsync/RunAsync N times.
// ============================================================================

const int runs = 3;
var log = new StreamWriter("/tmp/e3_report.txt") { AutoFlush = true };
void Report(string s) { Console.Error.WriteLine(s); log.WriteLine(s); }

Report($"=== E3: in-process MTP host, {runs} sequential runs ===");

for (int i = 1; i <= runs; i++)
{
    var collector = new ResultCollector();
    var sw = Stopwatch.StartNew();
    int exitCode;
    try
    {
        // Quiet the platform down; we only care about our collector.
        var mtpArgs = new[] { "--no-progress", "--no-banner" };
        ITestApplicationBuilder builder = await TestApplication.CreateBuilderAsync(mtpArgs);
        TUnit.Engine.Framework.TestingPlatformBuilderHook.AddExtensions(builder, mtpArgs);
        builder.TestHost.AddDataConsumer(_ => collector);
        using ITestApplication app = await builder.BuildAsync();
        exitCode = await app.RunAsync();
    }
    catch (Exception ex)
    {
        Report($"Run {i}: THREW {ex.GetType().Name}: {ex.Message}");
        Report($"  (in-process re-run is NOT viable beyond run {i - 1})");
        break;
    }
    sw.Stop();
    Report($"Run {i}: exit={exitCode}  passed={collector.Passed} failed={collector.Failed} " +
                      $"skipped={collector.Skipped}  ({sw.Elapsed.TotalMilliseconds:F0} ms)");
}

Report("=== E3 done ===");


// Collects per-test terminal states in memory — no TRX parsing.
internal sealed class ResultCollector : IDataConsumer
{
    public int Passed, Failed, Skipped, Other;

    public string Uid => nameof(ResultCollector);
    public string Version => "1.0.0";
    public string DisplayName => "In-memory result collector";
    public string Description => "Counts pass/fail/skip for mutation testing.";
    public Task<bool> IsEnabledAsync() => Task.FromResult(true);
    public Type[] DataTypesConsumed => new[] { typeof(TestNodeUpdateMessage) };

    public Task ConsumeAsync(IDataProducer dataProducer, IData value, CancellationToken ct)
    {
        var msg = (TestNodeUpdateMessage)value;
        var state = msg.TestNode.Properties.SingleOrDefault<TestNodeStateProperty>();
        switch (state)
        {
            case PassedTestNodeStateProperty: Passed++; break;
            case FailedTestNodeStateProperty: Failed++; break;
            case ErrorTestNodeStateProperty: Failed++; break;
            case TimeoutTestNodeStateProperty: Failed++; break;
            case SkippedTestNodeStateProperty: Skipped++; break;
            // Discovered / InProgress / Cancelled -> ignore for counting.
            default: break;
        }
        return Task.CompletedTask;
    }
}
