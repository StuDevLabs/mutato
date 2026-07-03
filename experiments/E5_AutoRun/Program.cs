using System.Collections.Concurrent;
using Microsoft.Testing.Platform.Builder;
using Microsoft.Testing.Platform.Extensions;
using Microsoft.Testing.Platform.Extensions.Messages;
using Mutator;
using SampleLib;
using TUnit.Core;

// ============================================================================
// E5 — Full auto-discovered mutation run against SampleLib via the real
// Mutator engine (scan -> patch -> baseline+coverage -> per-mutant -> report).
// ============================================================================

var log = new StreamWriter("/tmp/e5_report.txt") { AutoFlush = true };
void Say(string s) { Console.Error.WriteLine(s); log.WriteLine(s); }

// Host-supplied test execution. Builds a fresh MTP app each call; optionally
// filters to specific test uids; collects pass/fail in-memory.
async Task<TestRunResult> RunTests(IReadOnlyCollection<string>? filterUids)
{
    var collector = new Collector();
    var args = new List<string> { "--no-progress", "--no-banner" };
    if (filterUids is { Count: > 0 })
    {
        // Coverage keys are MTP display names; translate to TestNode uids.
        var uids = filterUids
            .SelectMany(dn => Probe.UidByDisplay.TryGetValue(dn, out var set) ? set.Keys : Enumerable.Empty<string>())
            .Distinct().ToList();
        if (uids.Count > 0)
        {
            args.Add("--filter-uid");
            args.AddRange(uids);
        }
    }
    var arr = args.ToArray();
    ITestApplicationBuilder builder = await TestApplication.CreateBuilderAsync(arr);
    TUnit.Engine.Framework.TestingPlatformBuilderHook.AddExtensions(builder, arr);
    builder.TestHost.AddDataConsumer(_ => collector);
    using ITestApplication app = await builder.BuildAsync();
    await app.RunAsync();
    return new TestRunResult(collector.Passed, collector.Failed, collector.FailedUids.ToList());
}

var runner = new MutationRunner(
    typeof(Maths).Assembly,
    RunTests,
    new MutationOptions
    {
        TypeFilter = t => t.Namespace == "SampleLib",
        CoverageFiltering = true,    // run only covering tests per mutant
        Log = Say,
    });

Say("=== E5: auto-discovered mutation run ===");
var report = await runner.RunAsync();

// ---- Print results, grouped by status ------------------------------------
Say("\n--- mutants (as code) ---");
Say(MutantPresenter.RenderReport(report.Mutants));

var html = "/tmp/mutation-report.html";
File.WriteAllText(html, MutantPresenter.RenderHtml(report.Mutants, "SampleLib mutation report"));
Say($"HTML report: {html}");

Say("\n=== report ===");
Say($"  discovered : {report.Mutants.Count}");
Say($"  killed     : {report.Killed}");
Say($"  survived   : {report.Survived}   <- test gaps");
Say($"  no-coverage: {report.NoCoverage}");
Say($"  score (covered) = {report.ScoreCovered:F1}%   (total) = {report.ScoreTotal:F1}%");
Say($"  timing: patch {report.PatchMillis} ms, baseline {report.BaselineMillis} ms, " +
    $"mutants {report.MutantMillis} ms ({(report.Covered == 0 ? 0 : report.MutantMillis / report.Covered)} ms/mutant)");
Say($"\n  avg covering tests/mutant = {report.Mutants.Where(m => m.CoveringTests > 0).DefaultIfEmpty().Average(m => m?.CoveringTests ?? 0):F1} (of 21 total)");
Say("=== E5 done ===");


// Sets the current test on this async flow so coverage hits are attributed.
public sealed class CoverageHook
{
    [BeforeEvery(HookType.Test)]
    public static void Before(TestContext context)
    {
        // Key coverage by MTP display name (matches collector's node.DisplayName).
        MutantContext.CurrentTest.Value = context.Metadata.DisplayName;
        // TUnit requires this so the AsyncLocal flows into the test body.
        context.AddAsyncLocalValues();
    }
}

public static class Probe
{
    // MTP display name -> set of TestNode uids (built during the baseline run).
    public static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, bool>> UidByDisplay = new();
}

internal sealed class Collector : IDataConsumer
{
    public int Passed, Failed;
    public readonly ConcurrentBag<string> FailedUids = new();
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
        else if (s is FailedTestNodeStateProperty or ErrorTestNodeStateProperty or TimeoutTestNodeStateProperty)
        { Failed++; FailedUids.Add(node.Uid.Value); }
        if (s is PassedTestNodeStateProperty or FailedTestNodeStateProperty)
            Probe.UidByDisplay.GetOrAdd(node.DisplayName, _ => new())[node.Uid.Value] = true;
        return Task.CompletedTask;
    }
}
