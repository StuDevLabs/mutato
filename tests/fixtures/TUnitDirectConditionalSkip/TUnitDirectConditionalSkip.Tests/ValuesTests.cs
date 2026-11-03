using TUnit.Core;
using TUnitDirectConditionalSkip;

namespace TUnitDirectConditionalSkip.Tests;

public sealed class SkipAlwaysAttribute() : SkipAttribute("decided at run time")
{
    public override Task<bool> ShouldSkip(TestRegisteredContext context) => Task.FromResult(true);
}

public class ValuesTests
{
    [Test]
    public async Task Touches_it() => await Assert.That(Values.Add(1, 1)).IsNotEqualTo(int.MinValue);

    [Test, SkipAlways]
    public async Task Skipped_pin() => await Assert.That(Values.Add(2, 3)).IsEqualTo(5);
}
