using CachedEffect;

namespace CachedEffect.Tests;

public class SpansTests
{
    // Measures a text no run has measured before, so it runs Measure every time, and pins nothing about the answer.
    [Fact]
    public void A_new_text_is_measured()
    {
        Spans.Of(Guid.NewGuid().ToString("N"));
    }

    [Fact]
    public void A_hash_span_counts_two()
    {
        Assert.Equal(5, Spans.Of("#abc"));
    }
}
