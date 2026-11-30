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

    // The .cctor mutant fails this one too: a cold run that stops at its first failure fails one of the two.
    [TestMethod]
    public void Threshold_is_above_ten() => Assert.IsTrue(Calc.Threshold > 10);

    // Covers Twice without killing its mutant: 0 + 0 == 0 - 0.
    [TestMethod]
    public void Twice_zero() => Assert.AreEqual(0, Calc.Twice(0));
}
