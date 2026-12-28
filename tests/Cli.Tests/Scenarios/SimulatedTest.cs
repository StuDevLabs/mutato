using Mutato.Cli;

namespace Cli.Tests.Scenarios;

/// <summary>Where a simulated test finds itself when it runs: what a real test's result can depend on.</summary>
/// <param name="Mutant">The active mutant; null when none is.</param>
/// <param name="Earlier">What ran in this worker before it, this run's own tests included.</param>
/// <param name="FirstRun">Nothing ran in this worker before this run.</param>
/// <param name="Alone">It is the only test the run was asked for.</param>
/// <param name="Attempt">How many times the test has run with this mutant, over every worker, this time
/// included.</param>
internal sealed record Situation(
    SimulatedMutant? Mutant,
    IReadOnlyList<(SimulatedMutant? Mutant, string Test)> Earlier,
    bool FirstRun,
    bool Alone,
    int Attempt)
{
    public bool Unmutated => Mutant is null;

    public bool Is(SimulatedMutant m) => Mutant == m;

    /// <summary>A test ran with <paramref name="m"/> active earlier in this worker, so what it left behind is still
    /// there.</summary>
    public bool After(SimulatedMutant m) => Earlier.Any(e => e.Mutant == m);

    /// <summary><paramref name="test"/> ran earlier in this worker, with any mutant or none.</summary>
    public bool After(string test) => Earlier.Any(e => e.Test == test);
}

/// <summary>How a simulated test ends, and what that does to its worker.</summary>
internal abstract record TestEnd(string Said)
{
    /// <param name="Reached">The active mutant's own code ran.</param>
    public sealed record Passes(bool Reached = true) : TestEnd(Reached
        ? "passed"
        : "passed without running the mutant's code");

    /// <summary>A failed assertion.</summary>
    /// <param name="CachedBy">The mutant under which the exception it fails on was first thrown and cached.</param>
    /// <param name="On">What its message says another process can have caused: a snapshot file, or a port in use.</param>
    /// <param name="Deadline">A woven deadline threw, rather than an assertion.</param>
    /// <param name="WorkerLeaves">A sibling test didn't stop once this one failed, so the worker ends itself.</param>
    public sealed record Fails(
        string Message,
        SimulatedMutant? CachedBy = null,
        string? On = null,
        bool Deadline = false,
        bool WorkerLeaves = false) : TestEnd("failed"
            + (CachedBy is { } by ? $" on a failure cached under {by.Name}" : "")
            + (On is { } what ? $" on {what}" : "")
            + (Deadline ? " at a deadline" : "")
            + (WorkerLeaves ? ", and the worker left" : ""));

    /// <summary>It skips itself.</summary>
    public sealed record Skips() : TestEnd("skipped");

    /// <summary>The host can't find it, and says nothing.</summary>
    public sealed record IsMissing() : TestEnd("wasn't found");

    /// <summary>It hangs somewhere that honours cancellation: the worker ends the run at its budget and lives
    /// on.</summary>
    public sealed record TimesOut() : TestEnd("timed out");

    /// <summary>It hangs where nothing can stop it, and the worker goes silent.</summary>
    public sealed record Hangs() : TestEnd("hung");

    /// <summary>It overstays its own budget, and the worker's watchdog ends the process.</summary>
    public sealed record Overstays() : TestEnd("overstayed");

    /// <summary>It takes the process down.</summary>
    /// <param name="Stderr">The process's last words.</param>
    public sealed record Crashes(int ExitCode, string? Stderr = null) : TestEnd($"crashed the worker ({ExitCode})");
}

/// <summary>When a worker crashes over something a test left running in it, once that test's run was answered.</summary>
public enum LateCrash : byte
{
    /// <summary>It is gone before it is asked for another run.</summary>
    BeforeNextRun,

    /// <summary>It still takes the next run, and crashes before a test of it starts.</summary>
    AsNextRunStarts,
}

/// <summary>A mutant of a scenario, and what routing and earlier runs say of it.</summary>
internal sealed class SimulatedMutant(string name, Mutant mutant)
{
    public string Name => name;
    public Mutant Mutant => mutant;
    public int Id => mutant.Id;

    /// <summary>It also ran outside any test, so a survivor owes a cold run.</summary>
    public bool WarmFirst;

    /// <summary>It is warm-first only for a hit under a type initializer.</summary>
    public bool TypeInitFirst;

    /// <summary>It was hit off its test's own flow.</summary>
    public bool OffFlow;

    /// <summary>The tests that also hit it on their own flow, when it is <see cref="OffFlow"/>.</summary>
    public string[] OnFlowToo = [];

    /// <summary>A first-touch mutant left in a warm lane, over the scan's cold budget.</summary>
    public bool FirstTouchLeftWarm;

    /// <summary>The test that killed it last run, under the same code and tests.</summary>
    public string? KilledLastRunBy;

    /// <summary>It survived last run, under the same code and tests.</summary>
    public bool SurvivedLastRun;

    /// <summary>The covering tests it hasn't survived yet, when it is a survivor whose other tests are
    /// unchanged.</summary>
    public string[]? OnlyNewTests;

    /// <summary>Its verdict comes from the history, so the sweep doesn't read it.</summary>
    public bool Reused;

    /// <summary>It is routed to a cold run from the start.</summary>
    public bool Cold;

    /// <summary>Only the second unmutated pass can say how it is read, so it waits for that.</summary>
    public bool WaitsForSecondPass;

    public override string ToString() => name;
}

/// <summary>A test of a simulated suite: which mutants it covers, and what it does in which situation. It passes unless
/// told otherwise; of what it was told, the first that applies counts.</summary>
internal sealed class SimulatedTest(string name)
{
    private readonly List<(Func<Situation, bool> When, TestEnd End)> behaviours = [];
    private readonly List<(Func<Situation, bool> When, LateCrash Crash)> lateCrashes = [];

    public string Name => name;
    public HashSet<SimulatedMutant> Covered
    {
        get;
    } = [];

    /// <summary>How long it takes, in the coverage pass and in every run it finishes.</summary>
    public double Ms = 10;

    /// <summary>What a run of it leaves in the worker's memory, in MB.</summary>
    public int LeavesMb;

    /// <summary>It skipped itself in the coverage pass too.</summary>
    public bool SkippedInBaseline;

    public SimulatedTest Covers(params SimulatedMutant[] mutants)
    {
        Covered.UnionWith(mutants);
        return this;
    }

    public SimulatedTest Fails(Func<Situation, bool> when, string message = "expected 1 but was 2") =>
        On(when, new TestEnd.Fails(message));

    public SimulatedTest FailsOnFailureCachedBy(SimulatedMutant earlier, Func<Situation, bool> when) =>
        On(when, new TestEnd.Fails("The type initializer threw an exception", CachedBy: earlier));

    public SimulatedTest FailsOnSnapshot(string file, Func<Situation, bool> when) =>
        On(when, new TestEnd.Fails($"{file} doesn't match", On: file));

    public SimulatedTest FailsOnPort(Func<Situation, bool> when) =>
        On(when, new TestEnd.Fails("address already in use", On: Collisions.Port));

    public SimulatedTest FailsAtDeadline(Func<Situation, bool> when) =>
        On(when, new TestEnd.Fails("the wait was cancelled", Deadline: true));

    public SimulatedTest FailsAndItsWorkerLeaves(Func<Situation, bool> when) =>
        On(when, new TestEnd.Fails("expected 1 but was 2", WorkerLeaves: true));

    public SimulatedTest MissesTheMutant(Func<Situation, bool> when) => On(when, new TestEnd.Passes(Reached: false));

    public SimulatedTest Skips(Func<Situation, bool> when) => On(when, new TestEnd.Skips());

    public SimulatedTest IsMissing(Func<Situation, bool> when) => On(when, new TestEnd.IsMissing());

    public SimulatedTest TimesOut(Func<Situation, bool> when) => On(when, new TestEnd.TimesOut());

    public SimulatedTest Hangs(Func<Situation, bool> when) => On(when, new TestEnd.Hangs());

    public SimulatedTest Overstays(Func<Situation, bool> when) => On(when, new TestEnd.Overstays());

    public SimulatedTest Crashes(Func<Situation, bool> when, int exitCode = 134) =>
        On(when, new TestEnd.Crashes(exitCode));

    /// <summary>A server on a thread of its own finds its port taken, which no test sees.</summary>
    public SimulatedTest CrashesOnPort(Func<Situation, bool> when) =>
        On(when, new TestEnd.Crashes(134, "Unhandled exception. System.InvalidOperationException: bind failed"));

    /// <summary>However it ends, it leaves something running that crashes the worker after the run.</summary>
    public SimulatedTest CrashesItsWorkerLater(Func<Situation, bool> when, LateCrash crash = LateCrash.BeforeNextRun)
    {
        lateCrashes.Add((when, crash));
        return this;
    }

    public LateCrash? Leaves(Situation at) =>
        lateCrashes.Where(c => c.When(at)).Select(c => (LateCrash?)c.Crash).FirstOrDefault();

    public TestEnd Run(Situation at) =>
        behaviours.FirstOrDefault(b => b.When(at)).End ?? new TestEnd.Passes(Reached: Covers(at.Mutant));

    private bool Covers(SimulatedMutant? m) => m is not null && Covered.Contains(m);

    private SimulatedTest On(Func<Situation, bool> when, TestEnd end)
    {
        behaviours.Add((when, end));
        return this;
    }
}
