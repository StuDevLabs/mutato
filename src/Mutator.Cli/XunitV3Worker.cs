using System.Reflection;
using Mutator;
using Xunit.Runner.Common;
using Xunit.Sdk;
using Xunit.v3;

namespace Mutator.Cli;

/// <summary>
/// The warm in-process xUnit v3 host (the framework adapter). Discovers the target
/// tests ONCE, then over stdin: COVER records per-mutant coverage, RUN executes the
/// covering cases for one mutant with ActiveId flipped in-process. Isolated in its
/// own type so its xUnit references JIT only after the caller installs the resolver.
/// A different framework (TUnit/MTP, xUnit v2) would be a sibling adapter behind the
/// same COVER/RUN protocol.
/// </summary>
internal static class XunitV3Worker
{
    public static async Task Run(string testDll, string? testClass)
    {
        MutantContext.HostActive = true;   // user hooks (MutationTesting.IsActive) light up
        var ipc = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        Console.SetOut(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });

        // A mutated Debug.Assert would FailFast and kill the warm host; make it throw.
        if (Environment.GetEnvironmentVariable("MUTATE_NO_ASSERT_LISTENER") != "1")
        {
            System.Diagnostics.Trace.Listeners.Clear();
            System.Diagnostics.Trace.Listeners.Add(new ThrowingTraceListener());
        }

        var testAsm = Assembly.LoadFrom(testDll);
        Type[]? types = null;
        if (testClass is not null)
            types = new[] { testAsm.GetType(testClass) ?? throw new InvalidOperationException($"test class '{testClass}' not found") };

        Xunit.TestContext.SetForInitialization(new NullSink(), diagnosticMessages: false, internalDiagnosticMessages: false);

        var framework = new XunitTestFramework();
        var controller = new InProcessFrontController(framework, testAsm, configFilePath: null);
        var opts = TestFrameworkOptions.Empty();

        // discover ONCE
        var cases = new List<ITestCase>();
        await controller.Find(new NullSink(), opts, _ => true, new CancellationTokenSource(),
            types, (tc, _) => { lock (cases) cases.Add(tc); return new ValueTask<bool>(true); });
        var byUid = cases.ToDictionary(c => c.UniqueID);

        // attribute coverage to the current test case (xUnit v3 ambient context)
        MutantContext.CurrentTestResolver = () => Xunit.TestContext.Current?.TestCase?.UniqueID;

        ipc.WriteLine($"READY {cases.Count}");

        string? line;
        while ((line = Console.In.ReadLine()) is not null)
        {
            if (line == "BYE") break;

            if (line.StartsWith("COVER "))
            {
                MutantContext.ActiveId = 0;
                MutantContext.ClearCoverage();
                MutantContext.Recording = true;
                var sink = new CountingSink();
                await controller.Run(sink, opts, cases, new CancellationTokenSource());
                MutantContext.Recording = false;
                var covFile = line.Substring(6);
                using (var w = new StreamWriter(covFile))
                    foreach (var (mid, uids) in MutantContext.Coverage)
                        w.WriteLine($"{mid}\t{string.Join("\t", uids)}");
                // Per-case baseline durations -> adaptive per-mutant timeout.
                using (var w = new StreamWriter(covFile + ".time"))
                    foreach (var (uid, ms) in sink.CaseMillis)
                        w.WriteLine($"{uid}\t{ms:F1}");
                // Per-test max magnitude reported through the cooperative budget guard
                // (only non-empty when the target's tests installed an adapter, e.g. the
                // GuardedTimeProvider) -> per-mutant budget ceiling.
                var budgets = MutantContext.BudgetBaseline();
                if (budgets.Count > 0)
                    using (var w = new StreamWriter(covFile + ".budget"))
                        foreach (var (uid, v) in budgets)
                            w.WriteLine($"{uid}\t{v:F1}");
                if (sink.Failures.Count > 0)   // diagnostics: why baseline isn't green
                    File.WriteAllLines(covFile + ".fail", sink.Failures);
                ipc.WriteLine($"COVERED {MutantContext.Coverage.Count} {sink.Passed} {sink.Failed}");
                continue;
            }

            if (!line.StartsWith("RUN ")) continue;
            // "RUN <id> <timeoutMs> <budgetCeiling>\t<uid>\t<uid>..."  (budget optional)
            var parts = line.Split('\t');
            var head = parts[0].Split(' ');
            int id = int.Parse(head[1]);
            int timeoutMs = head.Length > 2 ? int.Parse(head[2]) : 30000;
            double budgetCeiling = head.Length > 3 ? double.Parse(head[3]) : 0;
            IReadOnlyCollection<ITestCase> run = cases;
            if (parts.Length > 1)
            {
                var sel = new List<ITestCase>(parts.Length - 1);
                for (int i = 1; i < parts.Length; i++)
                    if (byUid.TryGetValue(parts[i], out var c)) sel.Add(c);
                run = sel;
            }
            MutantContext.ActiveId = id;
            MutantContext.BudgetCeiling = budgetCeiling;   // arm the cooperative budget guard (0 = off)
            // Cooperative cancel: a hung mutant trips the token; xUnit stops the
            // pipeline and (where the test honours cancellation) unwinds — so the
            // worker stays alive and no respawn is needed. Truly-stuck (native
            // uncancellable) runs never return here; the orchestrator's outer
            // timeout then hard-kills + respawns.
            // Deadline checkpoint: arm the SAME budget on the woven LoopStep/GuardStack
            // checkpoints, so a mutant that spins / progresses too slowly (and never
            // observes the cancellation token) is killed in-process at the deadline
            // instead of running to the outer timeout + respawn.
            using var cts = new CancellationTokenSource(timeoutMs);
            MutantContext.ArmDeadline(timeoutMs);
            // Bail on first failure: ONE failing covering test kills the mutant, so the
            // remaining covering tests are pure waste. Cancel the pipeline (xUnit stops
            // scheduling further cases) and poison the woven deadline so tests already
            // in flight on parallel collections die at their next checkpoint instead of
            // running out. `bailed` keeps the RES cancelled-flag honest — a bail is a
            // normal kill, not a coop-timeout.
            bool bailed = false;
            var rsink = new CountingSink { OnFirstFailure = () => { bailed = true; cts.Cancel(); MutantContext.ArmDeadline(1); } };
            try { await controller.Run(rsink, opts, run, cts); }
            catch (OperationCanceledException) { }
            finally { MutantContext.DisarmDeadline(); MutantContext.BudgetCeiling = 0; }
            ipc.WriteLine($"RES {id} {rsink.Passed} {rsink.Failed} {(cts.IsCancellationRequested && !bailed ? 1 : 0)}");
        }
    }
}

internal sealed class CountingSink : IMessageSink
{
    public int Passed, Failed;
    public readonly List<string> Failures = new();
    /// <summary>Test-case UniqueID -> total execution milliseconds (for adaptive timeouts).</summary>
    public readonly Dictionary<string, double> CaseMillis = new();
    /// <summary>Invoked on the first failed test. Set by mutant RUNs to bail early
    /// (one failure = killed); COVER leaves it null — the baseline must run everything.
    /// May fire more than once under parallel collections, so it must be idempotent.</summary>
    public Action? OnFirstFailure;
    public bool OnMessage(IMessageSinkMessage message)
    {
        if (message is ITestResultMessage rm)
        {
            var uid = rm.TestCaseUniqueID;
            if (uid is not null)
                CaseMillis[uid] = CaseMillis.GetValueOrDefault(uid) + (double)rm.ExecutionTime * 1000.0;
        }
        if (message is ITestPassed) Passed++;
        else if (message is ITestFailed tf)
        {
            Failed++;
            if (Failures.Count < 25)
                try { Failures.Add(string.Join("|", tf.ExceptionTypes) + ": " + (tf.Messages.Length > 0 ? tf.Messages[0] : "")); }
                catch { Failures.Add("(failure, details unavailable)"); }
            if (Failed == 1) OnFirstFailure?.Invoke();
        }
        return true;
    }
}

internal sealed class NullSink : IMessageSink
{
    public bool OnMessage(IMessageSinkMessage message) => true;
}

internal sealed class ThrowingTraceListener : System.Diagnostics.TraceListener
{
    public override void Fail(string? message) => throw new InvalidOperationException("Debug.Assert failed: " + message);
    public override void Fail(string? message, string? detail) => throw new InvalidOperationException("Debug.Assert failed: " + message + " " + detail);
    public override void Write(string? message) { }
    public override void WriteLine(string? message) { }
}
