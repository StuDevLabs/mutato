using EmptyLoopBody;

namespace EmptyLoopBody.Tests;

public class LoopsTests
{
    [Theory]
    [InlineData(new[] { 1, 2, 5, 3 }, 5, 2)]
    [InlineData(new[] { 1, 2, 3 }, 10, 3)]
    [InlineData(new int[0], 1, 0)]
    public void CountBelow_pins_empty_for_body(int[] xs, int target, int expected)
    {
        Assert.Equal(expected, Loops.CountBelow(xs, target));
    }

    [Theory]
    [InlineData(new[] { 0, 0, 7, 0 }, 3)]
    [InlineData(new[] { 4, 0 }, 1)]
    [InlineData(new[] { 0, 0 }, 2)]
    public void FirstNonZero_pins_empty_while_body(int[] xs, int expected)
    {
        Assert.Equal(expected, Loops.FirstNonZero(xs));
    }
}
