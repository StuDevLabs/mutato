using System.Diagnostics;
using LaneContention;
using Xunit;

namespace LaneContention.Tests;

/// <summary>Stands in for a test that calls its own database or container (#858): 1 s alone, and 5 s more while another
/// process runs one too, well past the 4x its baseline that the warm lanes allow it. A machine whose lanes all start
/// containers at once slows such tests that way, where the lane sizing can't see it. Each running test leaves a file
/// named for its process in LANE_CONTENTION_DIR; without the variable, the test only takes its 1 s.</summary>
internal static class Busy
{
    public static void Contend()
    {
        var dir = Environment.GetEnvironmentVariable("LANE_CONTENTION_DIR");
        if (string.IsNullOrEmpty(dir))
        {
            Thread.Sleep(1_000);
            return;
        }

        Directory.CreateDirectory(dir);
        var me = Path.Combine(dir, Environment.ProcessId.ToString());
        File.WriteAllText(me, "");
        try
        {
            Thread.Sleep(1_000);
            if (Directory.EnumerateFiles(dir).Any(f => f != me && Alive(f)))
            {
                Thread.Sleep(5_000);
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
    [Fact]
    public void Add_pins_the_sum()
    {
        Busy.Contend();
        Assert.Equal(5, Calc.Add(2, 3));
    }

    [Fact]
    public void Describe_runs_but_is_never_checked()
    {
        Busy.Contend();
        _ = Calc.Describe(7);
    }
}
