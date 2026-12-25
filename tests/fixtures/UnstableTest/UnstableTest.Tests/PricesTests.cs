using System.Runtime.CompilerServices;
using UnstableTest;

namespace UnstableTest.Tests;

public class LiveTests
{
    [Fact]
    public void The_service_answers()
    {
        Prices.Pinned(1);
        Prices.Loose(1);
        Prices.Lonely(1);
        Assert.True(Calls("once.txt") == 1, "429 (Too Many Requests)");
    }

    // Refuses the second call of every three, so a kill's clean replay passes.
    [Fact]
    public void The_busy_service_answers()
    {
        Prices.Busy(1);
        Assert.True(Calls("busy.txt") % 3 != 2, "429 (Too Many Requests)");
    }

    // The calls so far, this one too, kept beside this file since every worker is a process of its own.
    private static long Calls(string file, [CallerFilePath] string here = "")
    {
        var calls = Path.Combine(Path.GetDirectoryName(here)!, file);
        File.AppendAllText(calls, "x");
        return new FileInfo(calls).Length;
    }
}

public class StableTests
{
    // Slower than the live test, so a lane reaches that one first and stops there.
    [Fact]
    public void Pinned_triples()
    {
        Thread.Sleep(50);
        Assert.Equal(12, Prices.Pinned(4));
    }

    [Fact]
    public void Loose_returns()
    {
        Thread.Sleep(50);
        Assert.NotEqual(int.MinValue, Prices.Loose(4));
    }
}
