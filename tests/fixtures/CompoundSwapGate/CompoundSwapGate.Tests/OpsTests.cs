using CompoundSwapGate;

namespace CompoundSwapGate.Tests;

public class OpsTests
{
    [Fact]
    public void Numeric_pins_seed_plus_one()
    {
        Assert.Equal(42, Ops.Numeric(41));
    }

    [Fact]
    public void Concat_pins_string_append()
    {
        Assert.Equal("ax", Ops.Concat("a"));
    }

    [Fact]
    public void Custom_pins_operator_plus()
    {
        Assert.Equal(46, Ops.Custom(41));
    }
}
