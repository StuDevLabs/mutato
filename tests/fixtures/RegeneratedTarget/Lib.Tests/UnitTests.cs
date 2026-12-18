using Lib;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Lib.Tests;

public class UnitTests
{
    [Test]
    public async Task Positive_at_the_boundary()
    {
        await Assert.That(Calc.IsPositive(1)).IsTrue();
        await Assert.That(Calc.IsPositive(0)).IsFalse();
    }
}
