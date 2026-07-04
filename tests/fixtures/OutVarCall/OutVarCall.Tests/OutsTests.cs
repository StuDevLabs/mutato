using OutVarCall;

namespace OutVarCall.Tests;

public class OutsTests
{
    [Fact]
    public void Bump_pins_seed_plus_one()
    {
        Assert.Equal(42, Outs.Bump());
    }

    [Fact]
    public void Twice_pins_seed_bump_double()
    {
        Assert.Equal(84, Outs.Twice());
    }
}
