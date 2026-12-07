using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// #857: a warm hard-kill's status reason says which of its three causes ended it: a crash (with its exit code or
/// signal), silence past the inactivity window, or the whole budget run out. It used to list all three ("crashed, went
/// silent, or overran its budget"); in CppAst.NET and Extism most were crashes (an exception in a native callback ends
/// the process). Read from what <see cref="Orchestrator.HardKillOverrun"/> reads.
/// </summary>
public class HardKillCauseTests
{
    static string Cause(int? exitCode, long runMs, bool prg = true, bool endedIdle = false) =>
        Orchestrator.HardKillCause(exitCode, prg, endedIdle, runMs, budgetMs: 10_000, inactivityMs: 1_500,
            graceMs: 2_000);

    [Test]
    public async Task A_crash_names_its_signal_or_exit_code()
    {
        if (!OperatingSystem.IsWindows())
        {
            // A stack overflow aborts; a native fault segfaults.
            await Assert.That(Cause(134, 400)).IsEqualTo("the worker crashed (SIGABRT, exit code 134)");
            await Assert.That(Cause(139, 400)).IsEqualTo("the worker crashed (SIGSEGV, exit code 139)");
        }
        await Assert.That(Cause(1, 400)).IsEqualTo("the worker crashed (exit code 1)");
        await Assert.That(Cause(unchecked((int)0xC00000FD), 400))
            .IsEqualTo("the worker crashed (exit code 0xC00000FD)");
    }

    [Test]
    public async Task Signals_are_named_by_the_platforms_own_numbers()
    {
        // Linux and macOS agree on the common ones, but not on 7 and 10 (CodeRabbit, #857).
        await Assert.That(Orchestrator.SignalName(7, macOS: false)).IsEqualTo("SIGBUS");
        await Assert.That(Orchestrator.SignalName(7, macOS: true)).IsEqualTo("SIGEMT");
        await Assert.That(Orchestrator.SignalName(10, macOS: true)).IsEqualTo("SIGBUS");
        await Assert.That(Orchestrator.SignalName(10, macOS: false)).IsEqualTo("SIGUSR1");
        foreach (var macOS in new[] { false, true })
        {
            await Assert.That(Orchestrator.SignalName(6, macOS)).IsEqualTo("SIGABRT");
            await Assert.That(Orchestrator.SignalName(11, macOS)).IsEqualTo("SIGSEGV");
            await Assert.That(Orchestrator.SignalName(9, macOS)).IsEqualTo("SIGKILL");
        }
    }

    [Test]
    public async Task A_kill_from_outside_and_an_unreadable_exit_say_so()
    {
        await Assert.That(Cause(137, 400)).IsEqualTo(
            OperatingSystem.IsWindows()
                ? "the worker was killed from outside (exit code 137)"
                : "the worker was killed from outside (SIGKILL, exit code 137), as a memory cap does");
        await Assert.That(Cause(int.MinValue, 400)).IsEqualTo(
            "the worker exited, with an exit code that can't be read");
    }

    [Test]
    public async Task A_worker_that_ended_itself_on_an_overstaying_test_says_so()
    {
        await Assert.That(Cause(WarmHostLoop.OverstayExitCode, 400)).IsEqualTo(
            $"a test overstayed its own budget, and the worker ended itself (exit code {WarmHostLoop.OverstayExitCode})");
    }

    [Test]
    public async Task Silence_and_the_budget_name_their_limit()
    {
        await Assert.That(Cause(null, 2_000)).IsEqualTo("the worker went silent past its 1500 ms inactivity window");
        await Assert.That(Cause(null, 10_400)).IsEqualTo("the worker overran its 10000 ms budget + 2000 ms grace");
        // No progress lines, no silence window: only the budget ends the read.
        await Assert.That(Cause(null, 10_400, prg: false))
            .IsEqualTo("the worker overran its 10000 ms budget + 2000 ms grace");
        // Stuck with no test running: the suite's set-up or teardown, which no budget counts (#820).
        await Assert.That(Cause(null, 2_000, endedIdle: true)).IsEqualTo(
            "the worker went silent with no test running (in the suite's set-up or teardown)");
    }

    [Test]
    public async Task A_worker_that_closed_its_output_before_any_limit_says_that()
    {
        await Assert.That(Cause(null, 200)).IsEqualTo(
            "the worker closed its output before any limit ran out, and hadn't exited yet");
    }
}
