using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using TUnitHooks;

namespace TUnitHooks.Tests;

// A [Before(Test)] lifecycle hook registers into TUnit's global hook bags — the direct host
// can't run those faithfully, so it feature-detects and falls back to MTP.
public class HookTests
{
    private int _armed;

    [Before(Test)]
    public void Arm() => _armed = 1;

    [Test]
    public async Task Add_pins_sum()
    {
        await Assert.That(_armed).IsEqualTo(1);
        await Assert.That(Ops.Add(2, 3)).IsEqualTo(5);
    }
}
