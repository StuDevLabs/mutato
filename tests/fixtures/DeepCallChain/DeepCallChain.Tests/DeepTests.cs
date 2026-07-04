using DeepCallChain;

namespace DeepCallChain.Tests;

public class DeepTests
{
    [Fact]
    public void Two_hundred_frames_of_recursion_pass_the_baseline()
    {
        Assert.Equal(200, Deep.CountDown(200));
    }

    [Fact]
    public void Three_million_iterations_pass_the_baseline()
    {
        // Well past the 1M loop budget — inert guards or bust.
        Assert.Equal(1_500_000, Deep.SumOdd(3_000_000));
    }
}
