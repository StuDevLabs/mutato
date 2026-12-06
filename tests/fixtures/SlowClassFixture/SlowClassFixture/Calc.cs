// SlowClassFixture (#820): the code under test is trivial; what matters is the test class's fixture,
// which takes seconds to start (a database container, in the corpus), as every warm run builds it again.
namespace SlowClassFixture;

public static class Calc
{
    // Killed: SlowTests pins the sum.
    public static int Add(int a, int b) => a + b;

    // Survivor: SlowTests calls it and never looks at the answer.
    public static string Describe(int x) => "n=" + x;

    // Killed by the run's deadline: without Settle the wait below never ends, and only the woven guard on it unwinds
    // the test. EchoTests is the run's first test, so it starts before the host has reported it started.
    public static int Echo(int x)
    {
        var done = new TaskCompletionSource<int>();
        Task.Run(() => x).ContinueWith(t =>
        {
            Settle(done, t.Result);
        }, TaskContinuationOptions.ExecuteSynchronously);
        return done.Task.Result;
    }

    private static void Settle(TaskCompletionSource<int> done, int x) => done.TrySetResult(x);
}
