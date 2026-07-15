using CeProbe;

namespace CeProbe.Tests;

public class ProbeTests
{
    [Fact]
    public void Compound_string() => Assert.Equal("seedxy", Compound.BuildString("seed"));

    [Fact]
    public void Compound_numeric() => Assert.Equal(16, Compound.Accumulate(5));

    [Fact]
    public void Const_switch() => Assert.Equal("five", ConstContext.Switch(5));

    [Fact]
    public void Const_switch_str() => Assert.Equal("A", ConstContext.SwitchStr("a"));

    [Fact]
    public void Const_default() => Assert.Equal(7, ConstContext.WithDefault());

    [Fact]
    public void TypeGating_null() => Assert.True(TypeGating.NullCheck(null));

    [Fact]
    public void TypeGating_num() => Assert.True(TypeGating.NumCompare(1, 2));

    [Fact]
    public void NoOp_money() => Assert.Equal(3m, NoOperator.MakeMoney(3m).Amount);

    [Fact]
    public void NoOp_pattern() => Assert.Equal(2, NoOperator.PatternMatch("ab"));

    [Fact]
    public async Task NoOp_async() => Assert.Equal(5, await NoOperator.Compute());

    [Fact]
    public void Neighbors_scale() => Assert.Equal(20, Neighbors.Scale(2, 5));

    [Fact]
    public void Neighbors_both() => Assert.True(Neighbors.Both(true, true));
}
