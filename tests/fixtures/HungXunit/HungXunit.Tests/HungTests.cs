using HungXunit;

namespace HungXunit.Tests;

public class HungTests
{
    private static int s_runs;

    [Fact]
    public void Adds() => Assert.Equal(5, Adder.Add(2, 3));

    // Hangs on the Nth run in a process, as in the HungTest fixture.
    [Fact]
    public async Task Awaits_forever_on_demand()
    {
        if (Interlocked.Increment(ref s_runs).ToString() == Environment.GetEnvironmentVariable("HUNG_TEST_ON_RUN"))
        {
            File.WriteAllText(Environment.GetEnvironmentVariable("HUNG_TEST_PID_FILE")!, Environment.ProcessId.ToString());
            await new TaskCompletionSource().Task;
        }
    }
}
