using Lib;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Lib.Tests;

// The suite that runs: it kills Scale's mutants.
public class UnitTests
{
    [Test]
    public async Task Scale_multiplies() => await Assert.That(Calc.Scale(2, 3)).IsEqualTo(6);
}
