using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PortCollision.Tests;

[TestClass]
public class Tests
{
    private const string Expected = "small narrow shallow light slow m";

    [TestMethod]
    public void Over_a_port() => Assert.AreEqual(Expected, Machine.OverPort());

    [TestMethod]
    public void Over_the_port_again() => Assert.AreEqual(Expected, Machine.OverPort());

    [TestMethod]
    public void Over_a_temp_file() => Assert.AreEqual(Expected, Machine.OverTempFile());
}
