namespace Rewriter.Tests;

/// <summary>
/// The <c>true</c> of an infinite loop (<c>while (true)</c>, <c>do … while (true)</c>,
/// <c>for (; true;)</c>) is not an ordinary literal: the compiler's reachability analysis
/// reads it as a constant, and a method whose only exits are returns inside the loop compiles
/// only because the loop's end is unreachable. Schemata turn it into
/// <c>IsActive(n) ? false : true</c>, which is not constant, so the method can now fall off its
/// end (CS0161). The error sits on the method's name rather than on any mutant, the backstop
/// cannot attribute it, and the whole file reverts. The Boolean operator must not offer it.
/// Real-world: Dekaf's RecordAccumulator.cs, a CAS-retry <c>while (true)</c> in
/// <c>ReadyBatch.TryAcquireResourcePin</c>, 2559 mutants lost.
/// </summary>
public class InfiniteLoopConditionTests
{
    private const string Source = """
        namespace InfiniteLoop;

        using System.Threading;

        public sealed class Pins
        {
            private int _pins;

            public bool TryAcquire(bool open)
            {
                while (true)
                {
                    if (!open)
                        return false;
                    var current = Volatile.Read(ref _pins);
                    if (Interlocked.CompareExchange(ref _pins, current + 1, current) == current)
                        return true;
                }
            }

            public int Drain()
            {
                do
                {
                    if (Interlocked.Decrement(ref _pins) <= 0)
                        return _pins;
                }
                while ((true));
            }

            public int Spin()
            {
                for (var i = 0; true; i++)
                {
                    if (i > _pins)
                        return i;
                }
            }

            // CONTROL: a bool literal that is not a loop condition still flips.
            public bool Flag() => false;
        }
        """;

    [Test]
    public async Task An_infinite_loop_condition_is_not_mutated()
    {
        var r = Snippets.Rewrite(Source);
        await Snippets.AssertMutatedCompiles(r);

        var booleans = r.Catalog.Where(m => m.Category == "Boolean").ToList();
        await Assert.That(booleans.Any(m => m.MethodName is "Drain" or "Spin")).IsFalse().Because(r.Dump());
        // TryAcquire keeps its two returned literals; only the loop's `true` is refused.
        await Assert.That(booleans.Count(m => m.MethodName == "TryAcquire")).IsEqualTo(2).Because(r.Dump());
        await Assert.That(booleans).Contains(m => m.MethodName == "Flag");
    }
}
