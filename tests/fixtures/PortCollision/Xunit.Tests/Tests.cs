namespace PortCollision.Tests;

public class Tests
{
    private const string Expected = "small narrow shallow light slow m";

    [Fact]
    public void Over_a_port() => Assert.Equal(Expected, Machine.OverPort());

    [Fact]
    public void Over_the_port_again() => Assert.Equal(Expected, Machine.OverPort());

    [Fact]
    public void Over_a_temp_file() => Assert.Equal(Expected, Machine.OverTempFile());
}
