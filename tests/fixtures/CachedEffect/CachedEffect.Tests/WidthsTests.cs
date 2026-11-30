using CachedEffect;

namespace CachedEffect.Tests;

// Each test measures a text of its own, so each is the one that builds its cache entry, and only in the first run
// that reaches it in a process.
public class WidthsTests
{
    [Fact]
    public void A_plain_text_is_one_per_character()
    {
        Assert.Equal(3, Widths.Of("abc"));
    }

    [Fact]
    public void A_hash_counts_two()
    {
        Assert.Equal(4, Widths.Of("#ab"));
    }

    [Fact]
    public void Two_hashes_count_four()
    {
        Assert.Equal(5, Widths.Of("##x"));
    }

    [Fact]
    public void Pad_adds_one()
    {
        Assert.Equal(4, Widths.Pad(3));
    }
}
