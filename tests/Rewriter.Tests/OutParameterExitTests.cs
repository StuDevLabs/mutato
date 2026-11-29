namespace Rewriter.Tests;

/// <summary>
/// An <c>out</c> parameter is definitely assigned when a condition like
/// <c>map?.TryGetValue(key, out value) == true</c> is true: the null-conditional call ran, and
/// its <c>out</c> argument wrote the parameter. A mutant that flips the condition's value
/// (<c>==</c> to <c>!=</c>, <c>!x</c> to <c>x</c>, <c>is</c> to <c>is not</c>, the <c>true</c> of
/// <c>(b &amp;&amp; M(out v)) == true</c>) reaches the branch without that write, so the <c>return</c> inside it leaves
/// the method with the parameter unassigned: CS0177, outside every schema, where the backstop
/// can only drop the mutants it guesses at. A local read after the branch is CS0165 the same
/// way. Real-world: Humanizer's TokenMapWordsToNumberConverter.cs (<c>4574b938</c>),
/// <c>exactOrdinalMap?.TryGetValue(words, out value) == true</c>: the two <c>==</c> to <c>!=</c>
/// mutants lost.
/// </summary>
public class OutParameterExitTests
{
    private const string Source = """
        using System.Collections.Generic;

        namespace OutParameterExit;

        public sealed class Lookup
        {
            private readonly Dictionary<string, long>? _map;

            public Lookup(Dictionary<string, long>? map) => _map = map;

            public bool TryExact(string words, out long value)
            {
                if (_map?.TryGetValue(words, out value) == true)
                {
                    return true;
                }

                return Fallback(words, out value);
            }

            public bool TryCompound(string words, bool strict, out long value)
            {
                if ((strict && Fallback(words, out value)) == true)
                {
                    return true;
                }

                return Fallback(words, out value);
            }

            public bool TryCast(string words, bool strict, out long value)
            {
                if ((strict && Fallback(words, out value)) == (bool)true)
                {
                    return true;
                }

                return Fallback(words, out value);
            }

            public bool TryNested(string words, out long value)
            {
                if ((_map?.TryGetValue(words, out value) == true) == true)
                {
                    return true;
                }

                return Fallback(words, out value);
            }

            public bool TryPattern(string words, out long value)
            {
                if (_map?.TryGetValue(words, out value) is true)
                {
                    return true;
                }

                return Fallback(words, out value);
            }

            public bool TryCoalesce(string words, out long value)
            {
                if (_map?.TryGetValue(words, out value) ?? false)
                {
                    return true;
                }

                return Fallback(words, out value);
            }

            public bool TryNegated(string words, bool strict, out long value)
            {
                if (!(strict && Fallback(words, out value)))
                {
                    return Fallback(words + "!", out value);
                }

                return true;
            }

            public long ReadLocal(string words)
            {
                long found;
                if (_map?.TryGetValue(words, out found) != true)
                {
                    return -1;
                }

                return found;
            }

            // CONTROL: the parameter is assigned before the condition, so flipping it compiles
            // and the comparison is mutated.
            public bool TryAssigned(string words, out long value)
            {
                value = 0;
                if (_map?.TryGetValue(words, out value) == true)
                {
                    return true;
                }

                return Fallback(words, out value);
            }

            // CONTROL: the call runs on every evaluation, so the write survives any flip.
            public bool TryDirect(Dictionary<string, long> map, string words, out long value)
            {
                if (map.TryGetValue(words, out value) == true)
                {
                    return true;
                }

                return !Fallback(words, out value);
            }

            // CONTROL: both arms assign, so no flip can skip the write.
            public bool TryEitherArm(string words, bool strict, out long value)
            {
                if ((strict ? Fallback(words, out value) : Fallback(words + "!", out value)) == true)
                {
                    return true;
                }

                return !Fallback(words, out value);
            }

            private static bool Fallback(string words, out long value)
            {
                value = words.Length;
                return value > 3;
            }
        }
        """;

    [Test]
    public async Task Flipping_a_condition_that_assigns_an_out_parameter_is_not_offered()
    {
        var r = Snippets.Rewrite(Source);
        await Snippets.AssertMutatedCompiles(r);

        string[] deciding = [
            "TryExact",
            "TryCompound",
            "TryCast",
            "TryNested",
            "TryPattern",
            "TryCoalesce",
            "TryNegated",
            "ReadLocal"
        ];
        var onTheWrite = r.Catalog.Where(m => deciding.Contains(m.MethodName) && m.LineText.Contains("out ")
            && m.Category is "Equality" or "Boolean" or "Unary" or "Pattern").ToList();
        // `== true` -> `== false` is kept: either comparison is false on null, so it still holds
        // only when the call ran (and `!= true` -> `!= false` is false only when it ran). Flipping
        // it where the write rides on && (TryCompound, also behind a cast: TryCast), on an inner
        // comparison (TryNested), or
        // the `false` of `?? false`, is not.
        await Assert.That(onTheWrite.Select(m => (m.MethodName, m.Category)))
            .IsEquivalentTo([("TryExact", "Boolean"), ("TryNested", "Boolean"), ("ReadLocal", "Boolean")])
            .Because(r.Dump());
        // TryNested's is the inner `true`, beside the `?.` access; the outer one, beside a
        // comparison that is already false on null, is refused.
        var nested = onTheWrite.Single(m => m.MethodName == "TryNested");
        await Assert.That(nested.StartColumn).IsEqualTo(
            nested.LineText.IndexOf("== true", StringComparison.Ordinal) + 4);
        await Assert.That(r.In("TryAssigned")).Contains(m => m.Category == "Equality");
        await Assert.That(r.In("TryAssigned")).Contains(m => m.Category == "Boolean");
        await Assert.That(r.In("TryDirect")).Contains(m => m.Category == "Equality");
        await Assert.That(r.In("TryDirect")).Contains(m => m.Category == "Unary");
        await Assert.That(r.In("TryEitherArm")).Contains(m => m.Category == "Equality");
    }

    // Guard removal never evaluates the condition, so it may not drop a guard whose
    // condition is the first write either.
    [Test]
    public async Task Every_operator_keeps_the_out_parameter_assigned()
    {
        var r = Snippets.RewriteWithEveryOperator(Source);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.In("TryAssigned")).Contains(m => m.Category == "GuardRemoval");
    }
}
