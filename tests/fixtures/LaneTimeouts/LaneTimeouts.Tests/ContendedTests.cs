using System.Diagnostics;
using LaneTimeouts;
using Xunit;

namespace LaneTimeouts.Tests;

/// <summary>Stands in for a test that waits on something another lane holds (#854): a machine-wide named lock a
/// neighbour's mutant never releases, or cores a neighbour's mutant spins on. 50 ms alone, and 650 ms more while
/// another process runs one too. Each test stays within its own 1 s floor, but sixteen of them run several times past
/// the run budget the warm lanes allow, so a run beside another lane ends in a cooperative timeout, on its first
/// reading and on its second. Each running test leaves a file named for its process in LANE_TIMEOUTS_DIR; without the
/// variable, the test only takes its 50 ms.</summary>
internal static class Busy
{
    public static void Contend()
    {
        var dir = Environment.GetEnvironmentVariable("LANE_TIMEOUTS_DIR");
        if (string.IsNullOrEmpty(dir))
        {
            Thread.Sleep(50);
            return;
        }

        Directory.CreateDirectory(dir);
        var me = Path.Combine(dir, Environment.ProcessId.ToString());
        File.WriteAllText(me, "");
        try
        {
            Thread.Sleep(50);
            if (Directory.EnumerateFiles(dir).Any(f => f != me && Alive(f)))
            {
                Thread.Sleep(650);
            }
        }
        finally
        {
            File.Delete(me);
        }
    }

    // A worker the watchdog ended leaves its file behind.
    private static bool Alive(string file)
    {
        try
        {
            using var p = Process.GetProcessById(int.Parse(Path.GetFileName(file)));
            return !p.HasExited;
        }
        catch (Exception e) when (e is ArgumentException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }
}

public class ContendedTests
{
    public static IEnumerable<object[]> Rows => Enumerable.Range(1, 16).Select(i => new object[] { i });

    [Theory]
    [MemberData(nameof(Rows))]
    public void Labels_run_but_are_never_checked(int x)
    {
        Busy.Contend();
        _ = Label.Describe(x);
        _ = Label.Twice(x);
    }
}
