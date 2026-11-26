using Lib;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Lib.Red.Tests;

// A suite whose baseline is red: a run that takes it second must stop before any mutant runs.
public class RedTests
{
    [Test]
    public async Task Half_of_four_is_three() => await Assert.That(Calc.Half(4)).IsEqualTo(3);
}
