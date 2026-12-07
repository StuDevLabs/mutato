using NUnit.Framework;
using OrderGate;

namespace OrderGate.Tests;

// NUnit runs a fixture's tests in name order.
public class GateTests
{
    [Test]
    public void A_opens_the_gate() => Gate.Open = true;

    [Test]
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
