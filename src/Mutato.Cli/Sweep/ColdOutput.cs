using Mutato.Cli.Tracing;
using Mutato.HostContract;

namespace Mutato.Cli.Sweep;

/// <summary>
/// What a bare-exec cold run's stdout says about itself. Mutato's own cold workers report this on
/// stderr, but a bare exec is the test app's own runner: this reads what it happens to print, and every
/// field is null when it didn't. A run stopped by <c>--fail-fast</c> or killed prints no summary.
/// <para>
/// The trace reads it, and so does one verdict: whether a green fail-fast run needs its confirming re-run
/// (<see cref="WhyRerun"/>).
/// </para>
/// </summary>
internal sealed record ColdOutput(int? Total, int? Failed, int? Succeeded, int? Skipped, string? FirstFailed,
    bool StoppedByFailFast, string? LastActive)
{
    /// <summary>Tests that ran, the same count a cold worker reports: passed plus failed, without skipped.
    /// </summary>
    public int? Executed => Total - (Skipped ?? 0);

    /// <summary>What the trace tags of a bare exec's <paramref name="stdout"/>: null when it gave none.</summary>
    public static RunTrace.PrintedTests? ForTrace(string? stdout)
    {
        if (stdout is null)
        {
            return null;
        }
        try
        {
            var o = Parse(stdout);
            return new RunTrace.PrintedTests(o.Executed, o.Succeeded, o.Failed, o.FirstFailed, o.StoppedByFailFast,
                o.LastActive);
        }
        catch (Exception e)
        {
            // This reads whatever a suite printed, and a trace must never fail a run.
            return new RunTrace.PrintedTests(null, null, null, null, false, null,
                Unreadable: $"couldn't read the output ({e.GetType().Name})");
        }
    }

    /// <summary>
    /// Why a fail-fast bare exec that exited 0 must still be re-run without fail-fast, or null when its
    /// summary shows the whole suite passed. In process, a fail-fast abort can tear the session down before a
    /// failure is reported (<see cref="MtpHost.FailFastMayDropFailure"/>), so a bare exec's exit code isn't
    /// trusted alone either. A failure dropped that way also leaves the count short: the failing test and
    /// everything not yet run are missing from <c>succeeded</c>. So <c>succeeded</c> equal to the baseline's
    /// passed count, with nothing failed and nothing unaccounted for, means every test the baseline passed
    /// passed again.
    /// <para>
    /// The baseline counts passes only, as <c>succeeded</c> does: neither host counts a skipped test, and
    /// the direct host leaves out the <c>[Skip]</c> and <c>[Explicit]</c> tests TUnit's own runner wouldn't
    /// run, which that runner reports under <c>skipped</c> or not at all. A count that differs either way
    /// re-runs: a filter that matched another class, or a mutant that changed a test's data rows, costs
    /// the saving and never the verdict.
    /// </para>
    /// </summary>
    /// <param name="baselinePassed">Tests the coverage pass passed, under the same <c>--test-class</c>.</param>
    public string? WhyRerun(int baselinePassed)
    {
        if (Total is not { } total || Failed is not { } failed || Succeeded is not { } succeeded
            || Skipped is not { } skipped)
        {
            return StoppedByFailFast ? "fail-fast stopped the run before a summary" : "no test summary";
        }

        if (StoppedByFailFast)
        {
            return "fail-fast stopped the run";
        }

        if (failed != 0)
        {
            return $"the summary counts {failed} failed";
        }

        if (total != succeeded + skipped)
        {
            return $"the summary doesn't add up ({total} total, {succeeded} succeeded, {skipped} skipped)";
        }

        if (baselinePassed <= 0)
        {
            return "no baseline count to compare with";
        }

        return succeeded == baselinePassed ? null : $"{succeeded} passed, the baseline {baselinePassed}";
    }

    private const string SummaryMarker = "Test run summary:";
    private const string FailFastMarker = "Test execution stopped due to fail-fast";

    public static ColdOutput Parse(string stdout)
    {
        int? total = null, failed = null, succeeded = null, skipped = null;
        string? firstFailed = null, lastActive = null;
        var stopped = false;
        var inSummary = false;
        foreach (var printed in stdout.AsSpan().EnumerateLines())
        {
            // In CI the platform colours its output even into a pipe. Stripped a line at a time, so an escape sequence
            // a test left open can't take the lines after it along.
            var raw = printed.Contains('\e')
                ? TestText.StripTerminalEscapes(printed.ToString()).AsSpan()
                : printed;
            var line = raw.Trim();
            if (line.StartsWith(SummaryMarker))
            {
                // Each summary stands alone: a later one missing a field must not borrow the earlier one's.
                inSummary = true;
                total = failed = succeeded = skipped = null;
            }
            else if (line.StartsWith(FailFastMarker))
            {
                stopped = true;
            }
            else if (inSummary && Count(line, "total:") is { } t)
            {
                total = t;
            }
            else if (inSummary && Count(line, "failed:") is { } f)
            {
                failed = f;
            }
            else if (inSummary && Count(line, "succeeded:") is { } s)
            {
                succeeded = s;
            }
            else if (inSummary && Count(line, "skipped:") is { } k)
            {
                skipped = k;
            }
            else if (firstFailed is null && raw.StartsWith("failed ") && line.Length > "failed ".Length)
            {
                firstFailed = FailedName(line);
            }
            else if (line.Contains("active:", StringComparison.Ordinal))
            {
                lastActive = line.ToString();
            }
        }

        return new ColdOutput(total, failed, succeeded, skipped, firstFailed, stopped, lastActive);
    }

    private static int? Count(ReadOnlySpan<char> line, string field) =>
        line.StartsWith(field) && int.TryParse(line[field.Length..].Trim(), out var n) ? n : null;

    /// <summary>"failed Some_Test (12ms)" -> Some_Test.</summary>
    private static string FailedName(ReadOnlySpan<char> line)
    {
        var name = line["failed ".Length..];
        var paren = name.LastIndexOf(" (");
        return (paren > 0 ? name[..paren] : name).ToString();
    }
}
