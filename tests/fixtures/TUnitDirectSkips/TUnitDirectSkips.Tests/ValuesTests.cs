using TUnit.Core;
using TUnitDirectSkips;

namespace TUnitDirectSkips.Tests;

public class ValuesTests
{
    // Covers everything and pins nothing, so every mutant here is an honest survivor.
    [Test]
    public async Task Touches_all_of_them()
    {
        await Assert.That(Values.Add(1, 1) + Values.One(1) + Values.Two(1)).IsNotEqualTo(int.MinValue);
    }

    [Test, Skip("not run")]
    public async Task Skipped_pin() => await Assert.That(Values.Add(2, 3)).IsEqualTo(5);

    [Test, Explicit]
    public async Task Explicit_pin() => await Assert.That(Values.One(1)).IsEqualTo(2);
}

[Skip("not run")]
public class SkippedClassTests
{
    [Test]
    public async Task Pin_in_a_skipped_class() => await Assert.That(Values.Two(1)).IsEqualTo(2);
}
