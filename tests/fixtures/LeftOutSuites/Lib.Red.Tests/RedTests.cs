using Lib;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Lib.Red.Tests;

// A suite whose baseline is red, as akka.net's Akka.Remote.Tests was on a timing test (#856): found or named, it stops the
// run, which names the user's choices; --exclude-test-class Lib.Red.Tests.RedTests is one.
public class RedTests
{
    [Test]
    public async Task Scale_passes() => await Assert.That(Calc.Scale(1, 1)).IsEqualTo(1);

    [Test]
    public async Task Always_fails() => await Assert.That(Calc.Scale(2, 2)).IsEqualTo(5);
}
