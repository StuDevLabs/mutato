using Mutato.Cli.History;

namespace Mutato.Cli.Sweep;

/// <summary>How a warm kill is read: what limit ended it, and what ended it.</summary>
internal static class WarmKills
{
    /// <summary>What a warm hard-kill is measured against, by which limit ended it (<paramref name="exitCode"/>
    /// null while the worker still runs). A worker that exited <see cref="WorkerExit.Overstay"/> ended itself
    /// when a test overstayed its own budget: <paramref name="overstay"/>, the least any covering test's budget leaves
    /// over its baseline. One killed from outside (<see cref="KilledFromOutside"/>) says nothing, since a busy machine
    /// does that too: a memory cap kills the largest process. Any other exit is a crash the mutant caused (a stack
    /// overflow aborts), which no budget inferred and no load fakes: the most there is.
    /// A worker still running when it ran out its whole budget is measured by that budget against the covering tests'
    /// prediction; one that went silent past the inactivity window before that, by the window against the slowest
    /// covering test, the most it has to cover. Always the limit, never the time a reading took past it: grace and
    /// unwinding are no evidence. 0 whenever the time is unknown.</summary>
    internal static int HardKillOverrun(int? exitCode, bool prg, long runMs, int budgetMs, int inactivityMs,
        long expectedMs, double? slowestMs, int? overstay)
    {
        if (exitCode is { } code)
        {
            return code == WorkerExit.Overstay ? overstay ?? 0
                : KilledFromOutside(code) ? 0
                    : HistoryEntry.MaxOverrun;
        }

        if (runMs >= budgetMs)
        {
            return RunHistory.Overrun(budgetMs, expectedMs);
        }

        return prg && runMs >= inactivityMs && slowestMs is { } slowest
            ? RunHistory.Overrun(inactivityMs, Math.Max(1, (long)Math.Round(slowest)))
            : 0;
    }

    /// <summary>Which of a warm hard-kill's causes ended it, for its status reason, read from what
    /// <see cref="HardKillOverrun"/> reads: an exit code means the worker ended, by its own crash (named by its signal on
    /// Unix), by a kill from outside, or by itself on a test that overstayed its own budget; a worker still running ran
    /// out its whole budget, went silent past the inactivity window (in a test, or with none running), or closed its
    /// output before either.</summary>
    internal static string HardKillCause(int? exitCode, bool prg, bool endedIdle, long runMs, int budgetMs,
        int inactivityMs, int graceMs)
    {
        if (exitCode is { } code)
        {
            return code == WorkerExit.Overstay
                ? $"a test overstayed its own budget, and the worker ended itself (exit code {code})"
                : code == int.MinValue
                    ? "the worker exited, with an exit code that can't be read"
                    : KilledFromOutside(code)
                        ? $"the worker was killed from outside ({ExitText(code)})"
                        + (code == 128 + 9 && !OperatingSystem.IsWindows() ? ", as a memory cap does" : "")
                        : $"the worker crashed ({ExitText(code)})";
        }

        return prg && endedIdle
            ? "the worker went silent with no test running (in the suite's set-up or teardown)"
            : runMs >= budgetMs
                ? $"the worker overran its {budgetMs} ms budget + {graceMs} ms grace"
                : prg && runMs >= inactivityMs
                    ? $"the worker went silent past its {inactivityMs} ms inactivity window"
                    : "the worker closed its output before any limit ran out, and hadn't exited yet";

        static string ExitText(int code) =>
            !OperatingSystem.IsWindows() && code is > 128 and < 160
            && SignalName(code - 128, OperatingSystem.IsMacOS()) is { } signal
                ? $"{signal}, exit code {code}"
                : code < 0
                    ? $"exit code 0x{code:X8}"
                    : $"exit code {code}";
    }

    /// <summary>A Unix signal's name by its number, which Linux and macOS agree on except for 7 and 10.</summary>
    internal static string? SignalName(int signal, bool macOS) => signal switch
    {
        1 => "SIGHUP",
        2 => "SIGINT",
        4 => "SIGILL",
        6 => "SIGABRT",
        7 => macOS ? "SIGEMT" : "SIGBUS",
        8 => "SIGFPE",
        9 => "SIGKILL",
        10 => macOS ? "SIGBUS" : "SIGUSR1",
        11 => "SIGSEGV",
        15 => "SIGTERM",
        _ => null,
    };

    /// <summary>Whether a worker's exit code says something outside it ended it: a signal another process sends
    /// (SIGKILL, as a memory cap does, SIGTERM, SIGINT, SIGHUP: 128 + the signal on Unix), a kill on Windows (-1), or a
    /// code that couldn't be read.</summary>
    internal static bool KilledFromOutside(int exitCode) =>
        exitCode is 128 + 9 or 128 + 15 or 128 + 2 or 128 + 1 or -1 or int.MinValue;

    /// <summary>What a warm cooperative timeout is measured against. One answered before its whole budget was
    /// cancelled by a test overstaying its own budget: <paramref name="overstay"/>
    /// (<see cref="SweepBudget.TryOverstayOverrun"/>). One answered after may have been either, an overstay that took
    /// that long to unwind or the budget itself, so it gets the lesser of the two limits. 0 when unknown.</summary>
    internal static int TimeoutOverrun(long runMs, int budgetMs, long expectedMs, int? overstay) =>
        runMs >= budgetMs
            ? Math.Min(RunHistory.Overrun(budgetMs, expectedMs), overstay ?? 0)
            : overstay ?? 0;

    /// <summary>How long a hard-killed worker is given to show it exited (<see cref="HardKillOverrun"/>).</summary>
    internal const int CrashExitWaitMs = 100;
}
