using WarnAsError;

namespace WarnAsError.Tests;

public class GuardedTests
{
    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 1)]
    [InlineData("ab", 3)]
    public void Len_pins_guard_and_arithmetic(string? s, int expected)
    {
        Assert.Equal(expected, Guarded.Len(s));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("ab", "AB")]
    public void Upper_pins_both_guards(string? s, string expected)
    {
        Assert.Equal(expected, Guarded.Upper(s));
    }
}
