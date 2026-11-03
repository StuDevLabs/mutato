using TUnit.Core;
using TUnitDirectOverloads;

namespace TUnitDirectOverloads.Tests;

public class ValuesTests
{
    [Test, Arguments(5)]
    public async Task Pins(int expected) => await Assert.That(Values.Add(2, 3)).IsEqualTo(expected);

    [Test, Arguments("five")]
    public async Task Pins(string name) => await Assert.That(name.Length + Values.Add(2, 3)).IsEqualTo(9);
}
