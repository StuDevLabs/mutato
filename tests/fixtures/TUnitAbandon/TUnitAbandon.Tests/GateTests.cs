using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace TUnitAbandon.Tests;

// One class, every test [NotInParallel] and behind a class hook: a session stuck in one of these tests holds
// the class and the constraint key, and the next session, in the same worker, has to run them all again.
[NotInParallel]
public class GateTests
{
    private static int classSetups;

    [Before(Class)]
    public static void SetUp() => classSetups++;

    [Test]
    public async Task Double_doubles() => await Assert.That(await Gate.DoubleAsync(3)).IsEqualTo(6);

    [Test]
    public async Task Pause_is_short()
    {
        await Task.Delay(Gate.PauseMs(false));
        await Assert.That(Gate.PauseMs(false)).IsEqualTo(0);
    }

    [Test]
    public async Task Ready_settles()
    {
        var ready = Gate.Ready(1);
        while (!ready)
        {
        }

        // The slowest test, so its mutants run last: the spin ends the worker.
        await Task.Delay(800);
        await Assert.That(ready).IsTrue();
    }

    [Test]
    public async Task Add_adds()
    {
        await Assert.That(classSetups).IsGreaterThan(0);
        await Assert.That(Gate.Add(2, 3)).IsEqualTo(5);
    }

    // Slow enough that the mutants after a woken pause are still running when it wakes.
    [Test]
    public async Task Sub_subtracts()
    {
        await Task.Delay(400);
        await Assert.That(Gate.Sub(5, 3)).IsEqualTo(2);
    }
}
