using SinceScope;

namespace SinceScope.Tests;

public class CalcTests
{
    [Fact]
    public void Add_adds() => Assert.Equal(5, Calc.Add(2, 3));

    [Fact]
    public void Sub_subtracts() => Assert.Equal(2, Calc.Sub(5, 3));
}
