using WarmFirstLeftovers;

[assembly: AssemblyFixture(typeof(WarmFirstLeftovers.Tests.AppFixture))]

namespace WarmFirstLeftovers.Tests;

public sealed class AppFixture
{
    public int Value { get; } = Target.WarmFirst(1);
}

public class LeftoverTests
{
    private static int _runs;

    public LeftoverTests(AppFixture app) => _ = app;

    // Covers both mutants and fails from its second run in a process, whichever mutant is active:
    // what a warm lane's leftovers look like to the mutant that happens to come next.
    [Fact]
    public void Passes_only_on_first_run_in_a_process()
    {
        _ = Target.Earlier(1);
        _ = Target.WarmFirst(1);
        Assert.Equal(1, Interlocked.Increment(ref _runs));
    }
}
