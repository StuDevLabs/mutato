namespace PortCollision.Tests;

public class Tests
{
    [Fact]
    public void Over_a_port_opened_on_a_thread_of_its_own() =>
        Assert.Equal("small narrow shallow light slow m", Machine.OverPortOnAThread());
}
