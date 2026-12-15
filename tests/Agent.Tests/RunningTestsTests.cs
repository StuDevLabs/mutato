using Mutato.HostContract;

namespace Agent.Tests;

/// <summary>
/// The running set a framework's threads report into, and the one test it publishes as running alone. Each test holds
/// one thread inside <c>publish</c> and lets another test start or finish meanwhile: the last value published must
/// still be the running set's, or an off-flow hit is blamed on a test that has ended, or on one of two running side by
/// side.
/// </summary>
public class RunningTestsTests
{
    // How long a held publish waits for the other test's change to land. A running set that publishes under its lock
    // keeps that change waiting, so the wait runs out.
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(1);

    [Test]
    public async Task A_finish_never_leaves_the_cell_naming_a_test_that_has_ended()
    {
        string? cell = null;
        var armed = false;
        using var heldPublishing = new ManualResetEventSlim();
        using var otherFinished = new ManualResetEventSlim();
        var tests = new RunningTests(id =>
        {
            if (Volatile.Read(ref armed) && id == "a" && !heldPublishing.IsSet)
            {
                heldPublishing.Set();
                otherFinished.Wait(Hold);
            }

            Volatile.Write(ref cell, id);
        });
        tests.Start("a", 1);
        tests.Start("b", 2);
        Volatile.Write(ref armed, true);

        // b's finish publishes "a" as the sole running test; a finishes before that lands.
        var finishB = Task.Run(() => tests.TryFinish("b", out _));
        heldPublishing.Wait();
        var finishA = Task.Run(() =>
        {
            tests.TryFinish("a", out _);
            otherFinished.Set();
        });
        await Task.WhenAll(finishA, finishB);

        await Assert.That(tests.Snapshot()).IsEmpty();
        await Assert.That(Volatile.Read(ref cell)).IsNull();
    }

    [Test]
    public async Task A_start_never_leaves_the_cell_naming_one_of_two_running_tests()
    {
        string? cell = null;
        using var heldPublishing = new ManualResetEventSlim();
        using var otherStarted = new ManualResetEventSlim();
        var tests = new RunningTests(id =>
        {
            if (id == "a" && !heldPublishing.IsSet)
            {
                heldPublishing.Set();
                otherStarted.Wait(Hold);
            }

            Volatile.Write(ref cell, id);
        });

        // a's start publishes "a" as the sole running test; b starts before that lands.
        var startA = Task.Run(() => tests.Start("a", 1));
        heldPublishing.Wait();
        var startB = Task.Run(() =>
        {
            tests.Start("b", 2);
            otherStarted.Set();
        });
        await Task.WhenAll(startA, startB);

        await Assert.That(tests.Snapshot()).IsEquivalentTo(new[] { "a", "b" });
        await Assert.That(Volatile.Read(ref cell)).IsNull();
    }

    [Test]
    public async Task Once_closed_a_late_report_publishes_nothing()
    {
        var published = new List<string?>();
        var tests = new RunningTests(published.Add);
        tests.Start("a", 1);
        tests.Close();
        tests.TryFinish("a", out _);
        tests.Start("b", 2);
        tests.Close();

        await Assert.That(published).IsEquivalentTo(
            new[] { "a", null },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }
}
