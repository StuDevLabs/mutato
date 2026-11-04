using HungTest;

namespace HungTest.Tests;

public class HungTests
{
    private static int s_runs;

    [Test]
    public async Task Adds() => await Assert.That(Adder.Add(2, 3)).IsEqualTo(5);

    // Hangs on the Nth run in a process, N coming from HUNG_TEST_ON_RUN, and leaves its pid behind so
    // the test can check the worker didn't outlive the run. Touches no target code, so warm mutant
    // runs never select it.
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
