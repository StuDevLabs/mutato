using MixedAdapterVsTest;
using NUnit.Framework;

namespace MixedAdapterVsTest.Tests;

public class NUnitCalcTests
{
    [Test]
    public void Adds() => Assert.That(Calc.Add(1, 2), Is.EqualTo(3));
}
