using Lib;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Lib.Integration.Tests;

public class IntegrationTests
{
    [Test]
    public async Task Adds() => await Assert.That(Calc.Add(2, 3)).IsEqualTo(5);
}
