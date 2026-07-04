using SerialSuite;
using SerialSuite.Tests;
using Xunit.Sdk;
using Xunit.v3;

// xunit v3 randomizes collection order per run (seeded); pin it so the cross-collection
// chain below has a DETERMINISTIC canonical order the warm host must reproduce.
[assembly: TestCollectionOrderer(typeof(AlphabeticalCollectionOrderer))]

namespace SerialSuite.Tests;

public class AlphabeticalCollectionOrderer : ITestCollectionOrderer
{
    public IReadOnlyCollection<TTestCollection> OrderTestCollections<TTestCollection>(IReadOnlyCollection<TTestCollection> testCollections)
        where TTestCollection : ITestCollection =>
        testCollections.OrderBy(c => c.TestCollectionDisplayName, StringComparer.Ordinal).ToList();
}

// Pins runner-config fidelity: this suite declares parallelizeTestCollections:false
// in xunit.runner.json, and its tests share mutable static state such that PARALLEL
// (the gate) or REORDERED (the chain) execution fails. The warm host must honor the
// same config `dotnet exec` honors — Brighter's baseline diverged exactly here.

public static class Gate
{
    private static int _active;

    public static void Enter(string who)
    {
        var now = Interlocked.Increment(ref _active);
        try
        {
            if (now != 1)
            {
                throw new InvalidOperationException(
                    $"parallel overlap detected ({who}: {now} active) — xunit.runner.json parallelizeTestCollections:false was not honored");
            }

            Thread.Sleep(250);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }
}

// Two classes = two test collections: only serial collection execution passes.
public class SerialGateATests
{
    [Fact]
    public void A_holds_the_gate() => Gate.Enter("A");
}

public class SerialGateBTests
{
    [Fact]
    public void B_holds_the_gate() => Gate.Enter("B");
}

// Deterministic in-class order via an explicit orderer; Step2 requires Step1's state.
public class AlphabeticalOrderer : ITestCaseOrderer
{
    public IReadOnlyCollection<TTestCase> OrderTestCases<TTestCase>(IReadOnlyCollection<TTestCase> testCases)
        where TTestCase : notnull, ITestCase =>
        testCases.OrderBy(tc => tc.TestCaseDisplayName, StringComparer.Ordinal).ToList();
}

[TestCaseOrderer(typeof(AlphabeticalOrderer))]
public class OrderedChainTests
{
    private static bool _armed;

    [Fact]
    public void Step1_arms() => _armed = true;

    [Fact]
    public void Step2_requires_step1_ran_first() =>
        Assert.True(_armed, "Step1 must run before Step2 — the host reordered a serialized suite");
}

// Cross-collection order: with the alphabetical collection orderer pinned above, the
// canonical execution order runs CrossChainFirst before CrossChainSecond; the classes
// are deliberately DECLARED in the opposite order so any host path that replays raw
// discovery order without the executor's collection-ordering pipeline trips the
// tripwire. (Known limit: xunit's executor re-applies the orderer even to a
// pre-discovered flat case list, so Run(cases)-vs-FindAndRun specifically is NOT
// distinguishable here — and without an explicit orderer xunit v3's collection order
// is seeded-random per run, so no deterministic fixture can pin it.)
public class CrossChainSecond
{
    [Fact]
    public void Step2_requires_cross_chain_armed() =>
        Assert.True(CrossChain.Armed, "CrossChainFirst must run before CrossChainSecond — the host did not execute collections in canonical order");
}

public static class CrossChain
{
    public static bool Armed;
}

public class CrossChainFirst
{
    [Fact]
    public void Step1_arms() => CrossChain.Armed = true;
}

// Coverage for the target's mutants (fast — these are what mutant runs re-execute).
public class TargetTests
{
    [Fact]
    public void Add_pins_sum() => Assert.Equal(5, Calc.Add(2, 3));

    [Fact]
    public void Big_pins_boundary()
    {
        Assert.True(Calc.Big(101));
        Assert.False(Calc.Big(100));
    }
}
