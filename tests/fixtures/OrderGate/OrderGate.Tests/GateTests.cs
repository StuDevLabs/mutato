using NUnit.Framework;
using OrderGate;

namespace OrderGate.Tests;

// A opens the gate before B runs, which [Order] fixes: NUnit's default order (by name today) is not a documented
// contract. Run in the other order, B would never call Triple and its mutants would read NoCoverage, failing the
// engine test rather than passing it.
public class GateTests
{
    [Test, Order(0)]
    public void A_opens_the_gate() => Gate.Open = true;

    [Test, Order(1)]
    public void B_triples_through_an_open_gate()
    {
        if (!Gate.Open)
        {
            return;
        }

        Gate.Open = false;
        Assert.That(Gate.Triple(4), Is.EqualTo(12));
    }
}
