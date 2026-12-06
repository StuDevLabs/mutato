using NUnit.Framework;
using NUnitStderrVsTest;

namespace NUnitStderrVsTest.Tests;

public class CalcTests
{
    // Both stderr writers NUnit captures: Console.Error (swapped for the test) and TestContext.Error.
    [Test]
    public void Adds()
    {
        Console.Error.WriteLine("Adds writes to Console.Error");
        Assert.That(Calc.Add(1, 2), Is.EqualTo(3));
    }

    [Test]
    public void Twice_zero()
    {
        TestContext.Error.WriteLine("Twice_zero writes to TestContext.Error");
        Assert.That(Calc.Twice(0), Is.EqualTo(0));
    }
}
