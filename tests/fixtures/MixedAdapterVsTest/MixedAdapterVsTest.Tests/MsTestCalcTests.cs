using MixedAdapterVsTest;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MixedAdapterVsTest.Tests;

[TestClass]
public class MsTestCalcTests
{
    [TestMethod]
    public void Doubles() => Assert.AreEqual(6, Calc.Twice(3));
}
