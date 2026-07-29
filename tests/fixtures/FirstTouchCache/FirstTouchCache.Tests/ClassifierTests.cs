using FirstTouchCache;

namespace FirstTouchCache.Tests;

// Every assertion here is load-bearing: it pins one of the mutation points inside the
// FIRST-TOUCH-ONLY regions of ../FirstTouchCache/Classifier.cs, so on a FIRST run in a fresh
// process those mutants are genuinely covered and genuinely killable. In a warm worker that
// has already driven another mutant through Classify/Threshold, the same assertions cannot
// see the mutation at all — that gap is what the fixture exists to expose.
//
// Nothing below accumulates state: the suite is IDEMPOTENT and passes on every replay in the
// same process (the memo just returns the same cached values). Contrast
// tests/fixtures/NonIdempotentSuite, which is deliberately not.
public class ClassifierTests
{
    // "#abcd": tagged AND long -> 5 - 2 == 3.
    // Kills '> -> <=' (not long -> 0) and '- -> +' (7).
    [Fact]
    public void Classify_scores_a_tagged_long_key()
    {
        Assert.Equal(3, Classifier.Classify("#abcd"));
    }

    // "abcd": long but NOT tagged -> 0. Kills '&& -> ||' (which would score 4 - 2 == 2).
    [Fact]
    public void Classify_ignores_an_untagged_key()
    {
        Assert.Equal(0, Classifier.Classify("abcd"));
    }

    // "#ab": tagged but exactly at the length boundary (3) -> 0.
    // Kills '> -> >=' (which would make it long and score 3 - 2 == 1).
    [Fact]
    public void Classify_pins_the_length_boundary()
    {
        Assert.Equal(0, Classifier.Classify("#ab"));
    }

    [Fact]
    public void Classify_ignores_a_short_untagged_key()
    {
        Assert.Equal(0, Classifier.Classify("ab"));
    }

    // Asserts the memo's contract rather than its contents: the same key always yields the
    // same score. True on the first call and on the millionth, so this stays idempotent.
    [Fact]
    public void Classify_is_stable_across_repeated_calls()
    {
        var first = Classifier.Classify("#stable");
        Assert.Equal(first, Classifier.Classify("#stable"));
        Assert.Equal(5, first);
    }

    // Pins the static Lazy<T> factory body: 4 * 5. Kills '* -> /' (which yields 0), but only
    // on the first read of Threshold in the process.
    [Fact]
    public void Threshold_pins_the_lazy_factory()
    {
        Assert.Equal(20, Classifier.Threshold);
    }

    // Control: uncached, so it is killable in any worker at any time.
    [Fact]
    public void Bump_pins_the_increment()
    {
        Assert.Equal(4, Classifier.Bump(3));
    }
}
