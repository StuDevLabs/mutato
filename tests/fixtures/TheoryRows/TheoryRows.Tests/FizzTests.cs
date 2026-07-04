using TheoryRows;

namespace TheoryRows.Tests;

// Multi-row theories: exactly 25 test cases (15 inline + 10 member rows). The harness
// pins the host's baseline count to 25 — a host that double-counts theory rows (the
// 1673/829 progress overshoot) or splits/loses cases drifts off it, and theory-case
// uids must round-trip the worker protocol for the warm phase to kill anything.
public class FizzTests
{
    [Theory]
    [InlineData(1, "1")]
    [InlineData(2, "2")]
    [InlineData(3, "fizz")]
    [InlineData(4, "4")]
    [InlineData(5, "buzz")]
    [InlineData(6, "fizz")]
    [InlineData(7, "7")]
    [InlineData(8, "8")]
    [InlineData(9, "fizz")]
    [InlineData(10, "buzz")]
    [InlineData(11, "11")]
    [InlineData(12, "fizz")]
    [InlineData(13, "13")]
    [InlineData(14, "14")]
    [InlineData(15, "fizzbuzz")]
    public void Of_inline_row(int n, string expected)
    {
        Assert.Equal(expected, Fizz.Of(n));
    }

    public static IEnumerable<object[]> Rows()
    {
        for (var n = 16; n <= 25; n++)
        {
            var expected = n % 15 == 0 ? "fizzbuzz" : n % 3 == 0 ? "fizz" : n % 5 == 0 ? "buzz" : n.ToString();
            yield return [n, expected];
        }
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public void Of_member_row(int n, string expected)
    {
        Assert.Equal(expected, Fizz.Of(n));
    }
}
