using GeneratedPartials;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeneratedPartials.Tests;

public class GeneratedTests
{
    [Fact]
    public void Send_pins_sum_then_double()
    {
        Assert.Equal(10, new Notifier(NullLogger.Instance).Send(2, 3));
    }

    [Theory]
    [InlineData("abc", true)]
    [InlineData("Abc", false)]
    [InlineData("", false)]
    public void IsLowerWord_pins_the_generated_regex(string s, bool expected)
    {
        Assert.Equal(expected, Ids.IsLowerWord(s));
    }
}
