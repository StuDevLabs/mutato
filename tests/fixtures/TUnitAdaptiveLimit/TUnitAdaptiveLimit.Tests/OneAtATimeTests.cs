using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using TUnitAdaptiveLimit;

namespace TUnitAdaptiveLimit.Tests;

// Turns on TUnit's adaptive parallelism (1.88+) the way a suite can from code, with an adaptive maximum
// above the one test at a time mutato's in-process host runs. Without a pin from the host, that maximum
// replaces the host's limit of 1, and once TUnit finds headroom (seconds into a run of idle tests) it runs
// several tests at once.
public static class Setup
{
    [Before(HookType.TestDiscovery)]
    public static void Configure(BeforeTestDiscoveryContext context)
    {
#pragma warning disable TUNITEXP001 // Adaptive parallelism is experimental
        context.Settings.Parallelism.Adaptive = true;
        context.Settings.Parallelism.AdaptiveMaximumParallelTests = 8;
#pragma warning restore TUNITEXP001
    }
}

public class OneAtATimeTests
{
    private static int _inFlight;

    // Mutato's in-process host promises one test at a time; elsewhere (dotnet run, a cold run) TUnit runs
    // these in parallel as usual, so only that host's runs check the promise.
    private static readonly bool InMutatoHost =
        AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Mutato.MtpDriver");

    public static IEnumerable<int> Cases() => Enumerable.Range(0, 80);

    [Test]
    [MethodDataSource(nameof(Cases))]
    public async Task Waits_alone(int _)
    {
        var inFlight = Interlocked.Increment(ref _inFlight);
        try
        {
            // Idle, so the CPUs show the headroom adaptive mode raises its limit for.
            await Task.Delay(50);
            if (InMutatoHost)
            {
                await Assert.That(inFlight).IsEqualTo(1);
                await Assert.That(Volatile.Read(ref _inFlight)).IsEqualTo(1);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    [Test]
    public async Task Add_pins_sum() => await Assert.That(Ops.Add(2, 3)).IsEqualTo(5);
}
