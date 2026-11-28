using Core;
using Extras;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace All.Tests;

// The second suite, reaching Extras directly and Core through it: it pins Scale, and IsLong at its boundary.
public class AllTests
{
    [Test]
    public async Task Scale_pins_the_product() => await Assert.That(Calc.Scale(2, 3)).IsEqualTo(6);

    [Test]
    [Arguments("abcd", true)]
    [Arguments("abc", false)]
    public async Task IsLong_pins_the_boundary(string s, bool expected) =>
        await Assert.That(Words.IsLong(s)).IsEqualTo(expected);
}
