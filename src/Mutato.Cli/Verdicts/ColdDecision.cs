using Mutato.Cli.Model;

namespace Mutato.Cli.Verdicts;

/// <summary>
/// How one cold attempt's process ended, as the cold phase read it, with no judgement in it. <see cref="ExitCode"/> is
/// null when the run killed it at the hard-kill budget or on an abort; <see cref="Aborted"/> says the run was aborting
/// by then. <see cref="Killer"/> is the test our own cold worker named as failing, with what it said; a bare exec names
/// none.
/// </summary>
internal sealed record ColdReading(int? ExitCode, bool Aborted, bool ViaWorker, (string Uid, string? Detail)? Killer);

/// <summary>Which limit ended a cold run that hung: none for one that ended by itself.</summary>
internal enum ColdHang
{
    None,
    /// <summary>No test completed inside the stall window (our cold worker's own guard).</summary>
    Stalled,
    /// <summary>The cooperative deadline elapsed mid-suite.</summary>
    Deadline,
    /// <summary>The run killed it at the hard-kill budget.</summary>
    HardKill,
}

/// <summary>A cold verdict: its status, the limit a hang ran into and the reason it is inferred, the test that killed
/// it, and what the run saw, for its status reason.</summary>
internal sealed record ColdSettlement(MutantStatus Status, ColdHang Hang, string? Inferred, string? KilledBy,
    string? Evidence)
{
    /// <summary>No verdict: the run stopped it, and its exit was the run's doing.</summary>
    public static readonly ColdSettlement Unanswered = new(MutantStatus.Pending, ColdHang.None, null, null, null);

    /// <summary>A kill that ran into no limit and names no test yet: a bare exec's output may name one.</summary>
    public bool Unnamed => Status == MutantStatus.Killed && Hang == ColdHang.None && KilledBy is null;

    /// <summary>The limit a hang ran into, under <paramref name="budget"/>; 0 for a run that ended by itself.</summary>
    public int HangLimitMs(ColdBudget budget) => Hang switch
    {
        ColdHang.Stalled => budget.StallMs,
        ColdHang.Deadline => budget.DeadlineMs,
        ColdHang.HardKill => budget.HardKillMs,
        _ => 0,
    };

    /// <summary>The status reason: why the mutant went cold, then what its run saw. Null when it saw nothing.</summary>
    public string? Reason(string route) => Evidence is null ? null : $"{route}: {Evidence}";
}

/// <summary>Turning a cold run's ending into a verdict, with no I/O.</summary>
internal static class ColdDecision
{
    /// <summary>
    /// A clean exit is a survivor: the whole suite ran green, even while the run was aborting. Any other exit is a kill,
    /// except during an abort, when a terminal's Ctrl-C reaches the subprocess too and its exit says nothing; a hard
    /// kill likewise, unless the abort caused it. Our cold worker's stall and deadline exits are hangs, which keep their
    /// limit; a kill that isn't names the test our worker said failed.
    /// </summary>
    public static ColdSettlement Settle(ColdReading reading, ColdBudget budget)
    {
        if (reading.ExitCode is not { } exit)
        {
            return reading.Aborted
                ? ColdSettlement.Unanswered
                : new ColdSettlement(MutantStatus.Killed, ColdHang.HardKill, "hard-killed at the cold budget", null,
                    $"hard-killed at the {budget.HardKillMs} ms cold budget");
        }
        if (exit == 0)
        {
            return new ColdSettlement(MutantStatus.Survived, ColdHang.None, null, null, "the full suite passed");
        }
        if (reading.Aborted)
        {
            return ColdSettlement.Unanswered;
        }
        if (exit == ColdVerdict.Stalled)
        {
            return new ColdSettlement(MutantStatus.Killed, ColdHang.Stalled,
                "stalled (no test completed inside the stall window)", null,
                $"stalled — no test completed inside the {budget.StallMs} ms stall window");
        }
        if (exit == ColdVerdict.Incomplete)
        {
            return new ColdSettlement(MutantStatus.Killed, ColdHang.Deadline, "ran past the cold deadline", null,
                $"ran past the {budget.DeadlineMs} ms cold deadline");
        }
        if (reading.Killer is { } by)
        {
            return new ColdSettlement(MutantStatus.Killed, ColdHang.None, null, by.Uid, by.Detail ?? "a test failed");
        }
        // The exit-code contract is our cold worker's; a bare exec's runner has its own (MTP's 3 is an aborted
        // session, not empty discovery), so only the code both agree on — 2, a failed test — is read for one.
        return new ColdSettlement(MutantStatus.Killed, ColdHang.None, null, null, exit switch
        {
            ColdVerdict.TestFailed => "a test failed",
            ColdVerdict.DiscoveryEmpty when reading.ViaWorker => "discovery found no tests",
            _ => $"the test run exited {exit}",
        });
    }

    /// <summary>A kill by test <paramref name="uid"/> alone in a fresh worker started with the mutant active, which
    /// spares its cold run. <paramref name="how"/> says how the test was chosen.</summary>
    public static ColdSettlement FreshKill(string uid, string? detail, string how) =>
        new(MutantStatus.Killed, ColdHang.None, null, uid,
            $"{detail ?? "a test failed"} ({how}, alone in a fresh process)");
}
