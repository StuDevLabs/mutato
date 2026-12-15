using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MSTestSettings;

[TestClass]
public class SettingsTests
{
    public TestContext TestContext { get; set; }

    private static int active;

    [TestInitialize]
    public async Task CheckSerialExecution()
    {
        var count = Interlocked.Increment(ref active);
        Assert.IsNotNull(Environment.GetEnvironmentVariable("MSTEST_FIXTURE_CONFIG"));
        if (Environment.GetEnvironmentVariable("MUTATO_FIXTURE_REQUIRE_SERIAL") == "1")
        {
            Assert.AreEqual(1, count);
        }

        await Task.Delay(20);
    }

    [TestCleanup]
    public void Complete() => Interlocked.Decrement(ref active);

    [TestMethod]
    [DataRow(2, 3, 5)]
    [DataRow(10, -4, 6)]
    public void Add(int a, int b, int expected)
    {
        if (Calc.Add(a, b) != expected)
        {
            Assert.Inconclusive("the sum changed");
        }
    }

    [TestMethod]
    public void Threshold()
    {
        var expected = TestContext.Properties.TryGetValue("expectedThreshold", out var value) ? (string)value : "15";
        if (Environment.GetEnvironmentVariable("MSTEST_FIXTURE_CONFIG") == "xml")
        {
            Assert.AreEqual("15", value);
        }

        if (Calc.Threshold != int.Parse(expected))
        {
            Assert.Inconclusive("the initial value changed");
        }
    }

    [TestMethod]
    public void TwiceZero() => Assert.AreEqual(0, Calc.Twice(0));

    [TestMethod]
    [TestCategory("Noise")]
    public void TwiceSix() => Assert.AreEqual(12, Calc.Twice(6));

    [TestMethod]
    [Ignore]
    public void Ignored() => Assert.Fail();
}

[TestClass]
public class OtherTests
{
    [TestMethod]
    public void Other() => Assert.AreEqual(12, Calc.Twice(6));
}

// Half(0) is 0 under "n * 2" too: a mutant only a whole-suite count could kill.
[TestClass]
public class HalfTests
{
    [TestMethod]
    public void HalfZero() => Assert.AreEqual(0, Calc.Half(0));
}
