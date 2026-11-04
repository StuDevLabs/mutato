using HungVsTest;
using NUnit.Framework;

namespace HungVsTest.Tests;

public class HungTests
{
    private static int s_runs;

    [Test]
    public void Adds() => Assert.That(Adder.Add(2, 3), Is.EqualTo(5));

    // Hangs on the Nth run in a process, as in the HungTest fixture.
    [Test]
    public async Task Awaits_forever_on_demand()
    {
        if (Interlocked.Increment(ref s_runs).ToString() == Environment.GetEnvironmentVariable("HUNG_TEST_ON_RUN"))
        {
            File.WriteAllText(Environment.GetEnvironmentVariable("HUNG_TEST_PID_FILE")!, Environment.ProcessId.ToString());
            await new TaskCompletionSource().Task;
        }
    }
}
