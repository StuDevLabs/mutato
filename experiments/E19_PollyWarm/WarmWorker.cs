using System.Reflection;
using Mutator;
using Xunit.Runner.Common;
using Xunit.Sdk;
using Xunit.v3;

namespace E19;

/// <summary>
/// The warm in-process xUnit v3 host. Discovers the target test class ONCE, then
/// runs the cached cases per mutant driven over stdin, flipping ActiveId in-proc.
/// IPC is on a raw stdout writer; the framework's Console output is diverted to
/// stderr so it can't corrupt the protocol. Isolated in its own type so its
/// xUnit references JIT only after the caller has installed the assembly resolver.
/// </summary>
internal static class WarmWorker
{
    public static async Task Run(string testDir, string testDll, string testClass)
    {
        // Raw stdout for IPC; divert everything else (xUnit chatter) to stderr.
        var ipc = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        Console.SetOut(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });

        // A mutated Debug.Assert would FailFast and kill the warm host; route it
        // through a listener that throws so it becomes a normal test failure.
        // (E19_NO_ASSERT_LISTENER=1 disables this — used to exercise the
        // orchestrator's crash-respawn backstop.)
        if (Environment.GetEnvironmentVariable("E19_NO_ASSERT_LISTENER") != "1")
        {
            System.Diagnostics.Trace.Listeners.Clear();
            System.Diagnostics.Trace.Listeners.Add(new ThrowingTraceListener());
        }

        var testAsm = Assembly.LoadFrom(testDll);
        var retryType = testAsm.GetType(testClass) ?? throw new InvalidOperationException($"{testClass} not found");

        Xunit.TestContext.SetForInitialization(new NullSink(), diagnosticMessages: false, internalDiagnosticMessages: false);

        var framework = new XunitTestFramework();
        var controller = new InProcessFrontController(framework, testAsm, configFilePath: null);
        var opts = TestFrameworkOptions.Empty();

        // discover ONCE
        var cases = new List<ITestCase>();
        await controller.Find(new NullSink(), opts, _ => true, new CancellationTokenSource(),
            new[] { retryType }, (tc, _) => { lock (cases) cases.Add(tc); return new ValueTask<bool>(true); });
        var byUid = cases.ToDictionary(c => c.UniqueID);

        // Attribute each coverage Hit to the test case currently executing on this
        // async flow. xUnit v3's TestContext.Current is ambient per test, so this is
        // correct even under parallel test execution.
        MutantContext.CurrentTestResolver = () => Xunit.TestContext.Current?.TestCase?.UniqueID;

        ipc.WriteLine("READY");

        string? line;
        while ((line = Console.In.ReadLine()) is not null)
        {
            if (line == "BYE") break;

            if (line.StartsWith("COVER "))
            {
                // Baseline + coverage in one pass: run ALL cases with recording on;
                // the woven Hit(id) calls record mutantId -> covering test uids.
                MutantContext.ActiveId = 0;
                MutantContext.ClearCoverage();
                MutantContext.Recording = true;
                var sink = new CountingSink();
                await controller.Run(sink, opts, cases, new CancellationTokenSource());
                MutantContext.Recording = false;
                using (var w = new StreamWriter(line.Substring(6)))
                    foreach (var (mid, uids) in MutantContext.Coverage)
                        w.WriteLine($"{mid}\t{string.Join("\t", uids)}");
                ipc.WriteLine($"COVERED {MutantContext.Coverage.Count} {sink.Passed} {sink.Failed}");
                continue;
            }

            if (!line.StartsWith("RUN ")) continue;
            // "RUN <id>\t<uid>\t<uid>..."  — run only the covering cases (all if none given).
            var parts = line.Split('\t');
            int id = int.Parse(parts[0].AsSpan(4));
            IReadOnlyCollection<ITestCase> run = cases;
            if (parts.Length > 1)
            {
                var sel = new List<ITestCase>(parts.Length - 1);
                for (int i = 1; i < parts.Length; i++)
                    if (byUid.TryGetValue(parts[i], out var c)) sel.Add(c);
                run = sel;
            }
            MutantContext.ActiveId = id;
            var rsink = new CountingSink();
            await controller.Run(rsink, opts, run, new CancellationTokenSource());
            ipc.WriteLine($"RES {id} {rsink.Passed} {rsink.Failed}");
        }
    }
}

internal sealed class CountingSink : IMessageSink
{
    public int Passed, Failed;
    public bool OnMessage(IMessageSinkMessage message)
    {
        if (message is ITestPassed) Passed++;
        else if (message is ITestFailed) Failed++;
        return true;
    }
}

internal sealed class NullSink : IMessageSink
{
    public bool OnMessage(IMessageSinkMessage message) => true;
}

// Turns a failed Debug.Assert into a catchable exception (mutant killed) instead
// of an Environment.FailFast that would abort the warm host.
internal sealed class ThrowingTraceListener : System.Diagnostics.TraceListener
{
    public override void Fail(string? message) => throw new InvalidOperationException("Debug.Assert failed: " + message);
    public override void Fail(string? message, string? detail) => throw new InvalidOperationException("Debug.Assert failed: " + message + " " + detail);
    public override void Write(string? message) { }
    public override void WriteLine(string? message) { }
}
