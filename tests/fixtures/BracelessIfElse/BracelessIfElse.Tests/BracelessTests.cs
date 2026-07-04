using BracelessIfElse;

namespace BracelessIfElse.Tests;

// These pin the PRISTINE behaviour exactly — under the dangling-else bug the
// instrumented assembly fails them with NO mutant active (baseline red), which is
// precisely what the harness' parity check must catch.
public class RegistryTests
{
    [Fact]
    public void New_keys_and_existing_keys_both_register()
    {
        var r = new Registry();
        r.Register("a", "h1");
        r.Register("a", "h2");   // existing key -> then-branch (list.Add)
        r.Register("b", "h3");   // new key -> else-branch (the one the dangling else eats)
        Assert.Equal(new[] { "h1", "h2" }, r.Handlers("a"));
        Assert.Equal(new[] { "h3" }, r.Handlers("b"));
    }

    [Fact]
    public void Every_second_registration_still_lands()
    {
        var r = new Registry();
        for (var i = 0; i < 6; i++)
        {
            r.Register("k" + (i % 2), "h" + i);
        }

        Assert.Equal(new[] { "h0", "h2", "h4" }, r.Handlers("k0"));
        Assert.Equal(new[] { "h1", "h3", "h5" }, r.Handlers("k1"));
    }
}

public class BracelessTests
{
    [Theory]
    [InlineData(-1, "neg")]
    [InlineData(0, "zero")]
    [InlineData(5, "pos")]
    public void Bucket_labels_each_branch(int x, string expected)
    {
        var log = new List<string>();
        Assert.Equal(expected, Braceless.Bucket(x, log));
        Assert.Equal(new[] { expected }, log);
    }

    [Theory]
    [InlineData(5, 105)]
    [InlineData(0, 99)]
    [InlineData(-2, 99)]
    public void Balance_pins_both_branches(int x, int expected)
    {
        Assert.Equal(expected, Braceless.Balance(x));
    }

    [Theory]
    [InlineData(5, 15)]
    [InlineData(1, 1)]
    [InlineData(0, 0)]
    public void SumTo_pins_the_loop(int n, int expected)
    {
        Assert.Equal(expected, Braceless.SumTo(n));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(0)]
    public void Advance_pins_the_while(int n)
    {
        Assert.Equal(n, Braceless.Advance(n));
    }

    [Fact]
    public void UseOnce_pins_the_using_body_and_disposal_order()
    {
        Assert.Equal(new[] { "touch", "dispose" }, Braceless.UseOnce());
    }
}
