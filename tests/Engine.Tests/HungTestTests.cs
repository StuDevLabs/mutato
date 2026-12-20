using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Engine.Tests;

/// <summary>
/// A test that never completes during the coverage passes. On every host the silence limit
/// has to fire, the worker has to die, and the report has to say it was a hang and name the test.
/// A hang in the first pass ends the run; a hang in the second loses only the recheck.
///
/// Each case runs on its own copy of its fixture, not under a fixture lock, so the cases
/// don't form one long serial chain.
/// </summary>
public class HungTestTests
{
    // Above the 30 s at which the MTP worker writes its "running..." line to the protocol pipe, so a
    // reader that took that line for progress would never fire. The other cases only need the limit
    // to outlast RunningReporter's stall delay.
    private const int PastTheMtpHeartbeatMs = 40_000;
    private const int ShortMs = 5_000;

    private static (ProcResult Result, string Report, string PidFile) Run(string name, int hangOnRun, int silenceMs,
        params string[] extra) => Run("HungTest", name, hangOnRun, silenceMs, extra);

    private static (ProcResult Result, string Report, string PidFile) Run(string fixture, string name, int hangOnRun,
        int silenceMs, string[] extra)
    {
        var scratch = Harness.ScratchDir("hung-" + name);
        var pidFile = Path.Combine(scratch, "worker.pid");
        var report = Path.Combine(scratch, "report.json");
        var fx = Harness.CopyFixture(fixture, "hung-" + name + "-fixture");
        var r = Harness.MutateIn(fx,
            new Dictionary<string, string>
            {
                ["HUNG_TEST_ON_RUN"] = hangOnRun.ToString(),
                ["HUNG_TEST_PID_FILE"] = pidFile,
                ["MUTATO_INJECT_SILENCE_MS"] = silenceMs.ToString()
            },
            [
                .. extra,
                "--project", Path.Combine(fx, fixture, fixture + ".csproj"),
                "--test-project", Path.Combine(fx, fixture + ".Tests", fixture + ".Tests.csproj"),
                "--json", report,
                "--html", Path.ChangeExtension(report, ".html"),
                "--workers", "2"
            ]);
        return (r, report, pidFile);
    }

    internal static async Task AssertWorkerGone(string pidFile, string output)
    {
        await Assert.That(File.Exists(pidFile)).IsTrue().Because("the test never hung:\n" + output);
        var pid = int.Parse(File.ReadAllText(pidFile));
        var deadline = Stopwatch.StartNew();
        while (IsRunning(pid) && deadline.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(100);
        }

        var alive = IsRunning(pid);
        if (alive)
        {
            Process.GetProcessById(pid).Kill(entireProcessTree: true);
        }

        await Assert.That(alive).IsFalse().Because("the hung worker outlived the run:\n" + output);
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Test]
    [Arguments("direct", ShortMs, new string[0])]
    [Arguments("mtp", PastTheMtpHeartbeatMs, new[] { "--host", "mtp" })]
    public async Task A_hang_in_the_first_pass_ends_the_run_as_a_hang(string name, int silenceMs, string[] extra)
    {
        var (r, _, pidFile) = Run("first-" + name, hangOnRun: 1, silenceMs, extra);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(1).Because(r.Merged);
        await Assert.That(r.Merged).Contains("coverage pass hung");
        await Assert.That(r.Merged).DoesNotContain("coverage pass crashed");
        await Assert.That(r.Merged).Contains("Awaits_forever_on_demand");
        await AssertWorkerGone(pidFile, r.Merged);
    }

    [Test]
    [Arguments("HungXunit", "native", new string[0])]
    [Arguments("HungXunit", "mtp", new[] { "--host", "mtp" })]
    [Arguments("HungVsTest", "vstest", new[] { "--host", "vstest" })]
    [Arguments("HungVsTest", "nunit", new string[0])] // NUnit defaults to its own host
    public async Task The_hang_names_the_test_where_its_uid_is_an_opaque_hash(
        string fixture, string name, string[] extra)
    {
        var (r, _, pidFile) = Run(fixture, "named-" + fixture + "-" + name, hangOnRun: 1, ShortMs, extra);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.Merged).Contains("coverage pass hung");
        await Assert.That(r.Merged).Contains("Awaits_forever_on_demand");
        await AssertWorkerGone(pidFile, r.Merged);
    }

    [Test]
    [Arguments("direct", new string[0])]
    [Arguments("mtp", new[] { "--host", "mtp" })]
    public async Task A_hang_in_the_second_pass_loses_only_the_recheck(string name, string[] extra)
    {
        var (r, report, pidFile) = Run("second-" + name, hangOnRun: 2, ShortMs, extra);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.Merged).Contains("second unmutated pass hung");
        await Assert.That(r.Merged).Contains("Awaits_forever_on_demand");
        await Assert.That(r.Merged).Contains("the second unmutated pass did not complete");
        await Assert.That(Harness.ParseReport(report)).IsNotEmpty();
        await AssertWorkerGone(pidFile, r.Merged);

        var note = UnansweredRecheckNote(report);
        await Assert.That((bool?)note?["caution"]).IsTrue().Because("the HTML report must warn about the lost recheck");
    }

    [Test]
    public async Task The_trust_note_names_only_the_suite_whose_recheck_hung()
    {
        // A clean first suite must not hide a later suite's unanswered recheck.
        var fx = Harness.CopyFixture("TwoSuites", "hung-clean-suite");
        var (r, report, pidFile) = Run("second-multi", hangOnRun: 2, ShortMs,
            "--project", Path.Combine(fx, "Lib", "Lib.csproj"),
            "--test-project", Path.Combine(fx, "Lib.Tests", "Lib.Tests.csproj"));

        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        await AssertWorkerGone(pidFile, r.Merged);

        var first = r.StdOut.IndexOf("1/2 Lib.Tests", StringComparison.Ordinal);
        var second = r.StdOut.IndexOf("2/2 HungTest.Tests", StringComparison.Ordinal);
        var hang = r.StdOut.IndexOf("second unmutated pass hung", StringComparison.Ordinal);
        await Assert.That(first).IsGreaterThan(-1).Because(r.Merged);
        await Assert.That(second).IsGreaterThan(first).Because(r.Merged);
        await Assert.That(hang).IsGreaterThan(second).Because(r.Merged);

        var note = UnansweredRecheckNote(report);
        await Assert.That((bool?)note?["caution"]).IsTrue();
        var suite = note!["facts"]!.AsArray().Single();
        await Assert.That((string?)suite![1]).IsEqualTo("HungTest.Tests");
    }

    private static JsonNode? UnansweredRecheckNote(string report)
    {
        var html = File.ReadAllText(Path.ChangeExtension(report, ".html"));
        return Harness.HtmlPayload(html)["trust"]?.AsArray().SingleOrDefault(n =>
            (string?)n!["title"] == "Second unmutated pass did not complete");
    }
}
