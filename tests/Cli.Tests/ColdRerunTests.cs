using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// A green cold run under <c>--fail-fast</c> is re-run without it unless its summary shows the whole suite
/// passed (<see cref="ColdOutput.WhyRerun"/>). Every case that isn't a full count must re-run: a torn-down
/// session drops the failing test and everything after it, so a short count is exactly what a hidden
/// failure looks like.
/// </summary>
public class ColdRerunTests
{
    private static string Summary(int total, int failed, int succeeded, int skipped) => $"""
          running... 1249 completed | active: Some_Test

        Test run summary: Passed! - /x/Kevlar.Tests.dll (net10.0|x64)
          total: {total}
          failed: {failed}
          succeeded: {succeeded}
          skipped: {skipped}
          duration: 15s 402ms
        """;

    private static string? Why(string stdout, int baselinePassed) => ColdOutput.Parse(stdout).WhyRerun(baselinePassed);

    [Test]
    public async Task The_full_count_needs_no_re_run() =>
        await Assert.That(Why(Summary(1402, 0, 1402, 0), 1402)).IsNull();

    /// <summary>What Microsoft.Testing.Platform prints when <c>CI</c> or <c>GITHUB_ACTIONS</c> is set, even into a
    /// pipe: a colour code opens the summary line and most of its counts.</summary>
    [Test]
    public async Task A_coloured_full_count_needs_no_re_run() =>
        await Assert.That(Why(
            "\e[32mTest run summary: Passed!\e[90m - \e[m/x/Suite.Tests.dll (net10.0|x64)\n"
            + "\e[m  total: 8\n"
            + "  failed: 0\n"
            + "\e[32m  succeeded: 6\n"
            + "\e[m\e[33m  skipped: 2\n"
            + "\e[m  duration: 89ms\n", 6)).IsNull();

    /// <summary>The baseline counts passes only, so skipped tests in the summary don't count against it.
    /// TUnit reports a [Skip] test under skipped and leaves an [Explicit] one out.</summary>
    [Test]
    public async Task Skipped_tests_are_not_compared_with_the_baseline() =>
        await Assert.That(Why(Summary(8, 0, 6, 2), 6)).IsNull();

    /// <summary>A hang: 1,249 of 1,402 and no failure.</summary>
    [Test]
    public async Task A_short_count_re_runs() =>
        await Assert.That(Why(Summary(1249, 0, 1249, 0), 1402)).IsEqualTo("1249 passed, the baseline 1402");

    /// <summary>More than the baseline: a --test-class filter that matched another class of the same name,
    /// or a mutant that added data rows. Neither proves the suite passed.</summary>
    [Test]
    public async Task A_count_above_the_baseline_re_runs() =>
        await Assert.That(Why(Summary(1410, 0, 1410, 0), 1402)).IsEqualTo("1410 passed, the baseline 1402");

    [Test]
    public async Task A_failure_in_the_summary_re_runs() =>
        await Assert.That(Why(Summary(1402, 1, 1401, 0), 1402)).IsEqualTo("the summary counts 1 failed");

    [Test]
    public async Task A_summary_that_does_not_add_up_re_runs() =>
        await Assert.That(Why(Summary(1402, 0, 1400, 0), 1400))
            .IsEqualTo("the summary doesn't add up (1402 total, 1400 succeeded, 0 skipped)");

    [Test]
    public async Task No_baseline_count_re_runs() =>
        await Assert.That(Why(Summary(3, 0, 3, 0), 0)).IsEqualTo("no baseline count to compare with");

    [Test]
    [Arguments("")]
    [Arguments("  running... 1249 completed | active: Queued_Reservations_Are_Scheduled_In_Order\n")]
    public async Task A_missing_summary_re_runs(string stdout) =>
        await Assert.That(Why(stdout, 1402)).IsEqualTo("no test summary");

    /// <summary>A summary missing a field, or with a field that isn't a number, is no summary.</summary>
    [Test]
    [Arguments("Test run summary: Passed!\n  total: 1402\n  failed: 0\n  succeeded: 1402\n")]
    [Arguments("Test run summary: Passed!\n  total: 1402\n  failed: 0\n  succeeded: lots\n  skipped: 0\n")]
    public async Task A_partial_summary_re_runs(string stdout) =>
        await Assert.That(Why(stdout, 1402)).IsEqualTo("no test summary");

    /// <summary>Counts printed before the summary line are a test's own output, not the runner's.</summary>
    [Test]
    public async Task Counts_outside_the_summary_are_not_read() =>
        await Assert.That(Why("  total: 1402\n  failed: 0\n  succeeded: 1402\n  skipped: 0\n", 1402))
            .IsEqualTo("no test summary");

    /// <summary>A second summary that stops short doesn't inherit the first one's counts.</summary>
    [Test]
    public async Task A_partial_later_summary_re_runs() =>
        await Assert.That(Why(Summary(8, 0, 6, 2) + "\nTest run summary: Passed!\n  total: 8\n", 6))
            .IsEqualTo("no test summary");

    /// <summary>An unterminated title sequence hides the rest of its own line at most, never the failure after it.</summary>
    [Test]
    public async Task An_escape_left_open_does_not_hide_the_lines_after_it() =>
        await Assert.That(Why(
            "\e]0;title\nTest execution stopped due to fail-fast.\n\a" + Summary(1402, 0, 1402, 0), 1402))
            .IsEqualTo("fail-fast stopped the run");

    [Test]
    public async Task A_run_fail_fast_stopped_re_runs_even_with_a_full_count() =>
        await Assert.That(Why("Test execution stopped due to fail-fast.\n" + Summary(1402, 0, 1402, 0), 1402))
            .IsEqualTo("fail-fast stopped the run");
}
