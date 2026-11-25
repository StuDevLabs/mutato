using FirstTouchOrder;

namespace FirstTouchOrder.Tests;

// The suite is idempotent: the cache only ever holds the right values, and FreshValues asserts
// nothing. See ../FirstTouchOrder/Rates.cs for what each test is for.
public class RatesTests
{
    private static int s_fresh;

    [Fact]
    public void Two_units()
    {
        Assert.Equal(127, Rates.Scaled(2));
        Assert.Equal("many", Rates.Label(2));
    }

    [Fact]
    public void Three_units()
    {
        Assert.Equal("many", Rates.Label(3));
    }

    [Fact]
    public void One_unit_is_one()
    {
        Assert.Equal("one", Rates.Label(1));
    }

    [Fact]
    public void Zero_units_are_one()
    {
        Assert.Equal("one", Rates.Label(0));
    }

    // Asks for a value no earlier call asked for, when the run says so: Compute then runs on every
    // pass, but nothing here notices what it returns.
    [Fact]
    public void FreshValues()
    {
        if (Environment.GetEnvironmentVariable("FIRST_TOUCH_ORDER_FRESH") == "1")
        {
            _ = Rates.Scaled(1000 + Interlocked.Increment(ref s_fresh));
        }
    }
}
