using System.Diagnostics;

namespace Engine.Tests;

/// <summary>
/// The cold `.cctor` one-shot runs the whole suite as a subprocess and reads its verdict from
/// the exit code. A mutant can leave a child process that outlives the one-shot still holding
/// the stdout/stderr pipe open — an ASP.NET in-memory host a mutant kept from disposing did
/// exactly this on JasperFx/alba (#87). The cold phase then blocked forever on `ReadToEnd`,
/// hanging the entire run with no watchdog. Fix: tree-kill + BOUND the post-exit drain
/// (Orchestrator cold phase). This fixture leaks a pipe-holding child only during the cold
/// one-shot (gated on MUTANT_ACTIVE_ID, which only the cold recipe sets); without the fix the
/// run never returns and the harness times out.
/// </summary>
public class ColdPhaseHangTests
{
    [Fact]
    public void Cold_one_shot_that_leaks_a_pipe_holding_child_does_not_hang_the_run()
    {
        Harness.CleanFixture("ColdHang");
        var fx = Harness.Fixture("ColdHang");
        var scratch = Harness.ScratchDir("cold-phase-hang");
        var report = Path.Combine(scratch, "report.json");

        ProcResult r;
        try
        {
            r = Harness.Mutate("ColdHang",
                "--project", Path.Combine(fx, "ColdHang", "ColdHang.csproj"),
                "--tests-project", Path.Combine(fx, "ColdHang.Tests", "ColdHang.Tests.csproj"),
                "--json", report,
                "--workers", "2");
        }
        finally
        {
            // The fixture intentionally orphans a `sleep 100000` that outlives the cold one-shot
            // (that is the whole repro). Reap it so it does not linger on the dev box / CI.
            try { Process.Start(new ProcessStartInfo("pkill", "-f \"sleep 100000\"") { UseShellExecute = false })?.WaitForExit(5000); }
            catch { }
        }

        // THE guard: without the tree-kill + bounded drain the cold phase blocks forever on
        // ReadToEnd and mutato never returns -> the harness kills it at its timeout.
        Assert.False(r.TimedOut, "mutato hung (cold-phase drain never bounded):\n" + r.Merged);
        Assert.Contains("baseline green", r.StdOut);
        // Both mutants die -> no survivors -> exit 0.
        Assert.True(r.ExitCode == 0, $"expected exit 0 (all killed), got {r.ExitCode}:\n" + r.Merged);

        var rows = Harness.ParseReport(report);
        string StatusOf(string replacement) =>
            Assert.Single(rows, m => m.Replacement == replacement).Status;

        Assert.Equal("Killed", StatusOf("6 / 7"));   // the COLD (.cctor) mutant, via the one-shot
        Assert.Equal("Killed", StatusOf("x - 1"));   // a warm mutant alongside it
    }
}
