using Microsoft.VisualStudio.TestTools.UnitTesting;
using MsTestClassic;

namespace MsTestClassic.Tests;

[TestClass]
public class CalcTests
{
    [TestMethod]
    public void Adds() => Assert.AreEqual(3, Calc.Add(1, 2));

    [DataTestMethod]
    [DataRow(2, 3, 5)]
    [DataRow(10, -4, 6)]
    public void Adds_rows(int a, int b, int expected) => Assert.AreEqual(expected, Calc.Add(a, b));

    [TestMethod]
    public void Threshold_pins_the_cctor() => Assert.AreEqual(15, Calc.Threshold);

    // Covers Twice without killing its mutant: 0 + 0 == 0 - 0.
    [TestMethod]
    public void Twice_zero() => Assert.AreEqual(0, Calc.Twice(0));
}
