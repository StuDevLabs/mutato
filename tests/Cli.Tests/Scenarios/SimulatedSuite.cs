using Microsoft.Extensions.Time.Testing;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests.Scenarios;

/// <summary>
/// A test suite that runs in no process: its workers answer a run by asking each test what it does there
/// (<see cref="SimulatedTest"/>), and keep to what a real worker does around that. A run stops at its first failure,
/// replays a clean kill's test with no mutant active when asked to, and says whether the mutant's own code ran.
/// <para>
/// A run takes no time but on <see cref="Clock"/>, and never waits, so one lane finishes all there is before the next
/// starts: the lanes of a sweep run one after another, in the same order every time.
/// </para>
/// </summary>
internal sealed class SimulatedSuite : IWorkerPool
{
    private const long WorkerMb = 100;

    private readonly Dictionary<string, SimulatedTest> tests = new(StringComparer.Ordinal);
    private readonly Dictionary<int, SimulatedMutant> mutants = [];
    private readonly Dictionary<(string Test, int Mutant), int> attempts = [];
    private readonly List<(Func<Situation, bool> When, Action Do)> hooks = [];
    private int started;

    public FakeTimeProvider Clock
    {
        get;
    } = new();

    /// <summary>What ran, a line per run: which worker, which mutant, and how each test ended.</summary>
    public List<string> Transcript
    {
        get;
    } = [];

    /// <summary>How many workers will start; the rest don't.</summary>
    public int WorkersThatStart = int.MaxValue;

    /// <summary>Whether a run started with this mutant gets stuck in the suite's own set-up, before any test.</summary>
    public Func<SimulatedMutant?, bool> SetUpHangs = _ => false;

    /// <summary>Whether a run started with this mutant crashes the worker in the suite's own set-up, before any
    /// test.</summary>
    public Func<SimulatedMutant?, bool> SetUpCrashes = _ => false;

    /// <summary>Whether the worker of this number starts, and then dies before it is asked for a run.</summary>
    public Func<int, bool> DiesOnceReady = _ => false;

    public IReadOnlyCollection<SimulatedTest> Tests => tests.Values;

    public IReadOnlyCollection<SimulatedMutant> Mutants => mutants.Values;

    TimeProvider IWorkerPool.Time => Clock;

    double IWorkerPool.FirstReadyMs => started > 0 ? 1 : 0;

    public void Add(SimulatedTest test) => tests.Add(test.Name, test);

    public void Add(SimulatedMutant mutant) => mutants.Add(mutant.Id, mutant);

    /// <summary>Does <paramref name="then"/> once, right after the first run in which <paramref name="when"/>
    /// held of a test.</summary>
    public void AfterRun(Func<Situation, bool> when, Action then) => hooks.Add((when, then));

    public Task<IWorker?> StartAsync(WorkerStart start)
    {
        if (started >= WorkersThatStart)
        {
            Transcript.Add("no worker started");
            return Task.FromResult<IWorker?>(null);
        }

        started++;
        var with = start.ActiveMutant is { } id ? $", started with {mutants[id].Name}" : "";
        return Task.FromResult<IWorker?>(new Worker(this, started, $"worker {started}{with}"));
    }

    /// <summary>Every test in a process of its own with <paramref name="mutant"/> active, in the order they were made,
    /// as a cold run does. Null when it gave no answer.</summary>
    public async Task<RunResult?> RunColdAsync(SimulatedMutant mutant) =>
        (await new Worker(this, 0, "cold run").RunAsync(
            new RunCommand(mutant.Id, 10_000, 10_000, 0, [.. tests.Keys.Select(t => (t, 10_000))]), 0)).Answer;

    long IWorkerPool.LargestProcessBytes() => WorkerMb << 20;

    private sealed class Worker(SimulatedSuite suite, int number, string name) : IWorker
    {
        private const int Abort = 128 + 6;

        private readonly List<(SimulatedMutant? Mutant, string Test)> ran = [];
        private int runs, sequence;
        private long heldMb = WorkerMb;
        private TimeSpan busy;
        private string? stderr;
        private int? exitCode = suite.DiesOnceReady(number) ? Abort : null;
        private LateCrash? toCome;

        public int TraceId => number;

        public int NextRunSequence() => ++sequence;

        public bool ReportsProgress => true;

        public TickRate MutantRate
        {
            get;
        } = new();

        public Task<WorkerRun> RunAsync(RunCommand command, int setUpMs)
        {
            if (exitCode is not null)
            {
                Say($"{NameOf(command.MutantId)} → the worker was gone");
                return Task.FromResult(new WorkerRun(null, Sent: false));
            }

            var mutant = command.MutantId == 0 ? null : suite.mutants[command.MutantId];
            if (suite.SetUpHangs(mutant))
            {
                Say($"{NameOf(command.MutantId)} → hung in the suite's set-up");
                Take(setUpMs + command.TimeoutMs);
                return Task.FromResult(new WorkerRun(null) { EndedIdle = true, IdleMs = setUpMs + command.TimeoutMs });
            }

            if (toCome is LateCrash.AsNextRunStarts || suite.SetUpCrashes(mutant))
            {
                Say($"{NameOf(command.MutantId)} → the worker crashed before any test started");
                exitCode = Abort;
                return Task.FromResult(new WorkerRun(null) { EndedIdle = true });
            }

            var due = new List<Action>();
            var run = Answer(command, mutant, [.. command.Tests.Select(t => t.Uid)], due);
            foreach (var then in due)
            {
                then();
            }

            if (toCome is LateCrash.BeforeNextRun)
            {
                exitCode ??= Abort;
            }

            return Task.FromResult(run);
        }

        private WorkerRun Answer(RunCommand command, SimulatedMutant? mutant, string[] uids, List<Action> due)
        {
            var first = runs++ == 0;
            var ends = new List<(string Test, TestEnd End)>();
            foreach (var uid in uids)
            {
                var test = suite.tests[uid];
                var attempt = suite.attempts[(uid, command.MutantId)] =
                    suite.attempts.GetValueOrDefault((uid, command.MutantId)) + 1;
                var at = new Situation(mutant, [.. ran], first, Alone: uids.Length == 1, attempt);
                var end = test.Run(at);
                ends.Add((uid, end));
                toCome ??= test.Leaves(at);
                due.AddRange(suite.hooks.Where(h => h.When(at)).Select(h => h.Do));
                suite.hooks.RemoveAll(h => due.Contains(h.Do));
                if (end is not TestEnd.IsMissing)
                {
                    ran.Add((mutant, uid));
                    heldMb += test.LeavesMb;
                    Take(test.Ms);
                }

                if (end is not (TestEnd.Passes or TestEnd.Skips or TestEnd.IsMissing))
                {
                    break;
                }
            }

            Say($"{NameOf(command.MutantId)} → " + string.Join(", ", ends.Select(
                e => $"{e.Test} {(mutant is null && e.End is TestEnd.Passes ? "passed" : e.End.Said)}")));

            var (last, how) = ends[^1];
            var passed = ends.Count(e => e.End is TestEnd.Passes);
            var result = new RunResult(command.MutantId, passed, 0, Cancelled: false, RunMs: 0, TestMs: 0,
                Skipped: ends.Count(e => e.End is TestEnd.Skips && command.SkippedInBaseline.Contains(e.Test)),
                PassedTests: passed, Reach: ReachOf(ends));
            switch (how)
            {
                case TestEnd.Fails fails:
                    result = result with
                    {
                        Failed = 1,
                        KilledBy = last,
                        Detail = fails.Message,
                        MessageHash = WorkerProtocol.MessageHash(fails.Message),
                        CarriedFrom = fails.CachedBy?.Id ?? 0,
                        Collision = fails.On,
                        GuardKill = fails.Deadline,
                        WorkerExiting = fails.WorkerLeaves,
                    };
                    if (fails.WorkerLeaves)
                    {
                        exitCode = WorkerExit.Overstay;
                    }
                    else if (command.CleanReplay && mutant is not null && fails is { CachedBy: null, Deadline: false })
                    {
                        var began = suite.Clock.GetTimestamp();
                        var replay = Answer(command with { MutantId = 0, CleanReplay = false }, null, [last], due);
                        result = result with
                        {
                            CleanReplay = new CleanReplayOutcome(
                                replay.Answer is { Failed: 0, Cancelled: false, Ran: 1 },
                                suite.Clock.GetElapsedTime(began).TotalMilliseconds),
                        };
                    }

                    break;
                case TestEnd.TimesOut:
                    Take(command.TimeoutMs);
                    result = result with { Cancelled = true, KilledBy = last };
                    break;
                case TestEnd.Hangs:
                    Take(command.InactivityMs + WorkerRun.GraceMs);
                    return new WorkerRun(null) { TestStarted = true };
                case TestEnd.Overstays:
                    Take(command.Tests.First(t => t.Uid == last).BudgetMs);
                    exitCode = WorkerExit.Overstay;
                    return new WorkerRun(null) { TestStarted = true, Overstayed = last };
                case TestEnd.Crashes crash:
                    exitCode = crash.ExitCode;
                    stderr = crash.Stderr;
                    return new WorkerRun(null) { TestStarted = true };
            }

            return new WorkerRun(result) { TestStarted = ends.Any(e => e.End is not TestEnd.IsMissing) };
        }

        private static Reach ReachOf(IReadOnlyList<(string Test, TestEnd End)> ends)
        {
            var missed = ends.Count(e => e.End is TestEnd.Passes { Reached: false });
            return missed == 0 ? Reach.Ran : missed == ends.Count ? Reach.Never : new Reach(missed);
        }

        private void Take(double ms)
        {
            busy += TimeSpan.FromMilliseconds(ms);
            suite.Clock.Advance(TimeSpan.FromMilliseconds(ms));
        }

        private void Say(string what) => suite.Transcript.Add($"{name}: {what}");

        private string NameOf(int mutant) => mutant == 0 ? "no mutant" : suite.mutants[mutant].Name;

        public int? ExitCodeWithin(int waitMs) => exitCode;

        public Task<string?> StderrTailAsync() => Task.FromResult(stderr);

        public (TimeSpan Cpu, long PeakBytes, long Bytes)? Usage() =>
            exitCode is null ? (busy, heldMb << 20, heldMb << 20) : null;

        public bool ResetPeak() => true;

        public Task ByeAsync()
        {
            exitCode ??= 0;
            return Task.CompletedTask;
        }

        // Killed from outside, which no one asks the exit code of.
        public void Kill(string why = "killed") => exitCode ??= 128 + 9;
    }
}
