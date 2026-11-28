using StaticLambda;

namespace StaticLambda.Tests;

public class NumericsTests
{
    [Fact]
    public void Parses_an_integer() => Assert.Equal(123L, Numerics.IntegerInt64("123"));

    [Fact]
    public void Base_is_ten() => Assert.Equal(10, Numerics.Base);
}
