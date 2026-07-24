using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using TUnitPropertyInjection;

namespace TUnitPropertyInjection.Tests;

// A [ClassDataSource<T>] data-source PROPERTY (the JustSaying IntegrationTestBase shape).
// Newer TUnit registers this into TUnit.Core.PropertySourceRegistry, not the legacy
// Sources.PropertySources queue — the direct host must detect it there and fall back to
// MTP, because instances it builds itself would leave the property null (every test NREs).
public sealed class OffsetFixture
{
    public int Offset { get; } = 1;
}

public abstract class InjectedBase
{
    [ClassDataSource<OffsetFixture>(Shared = SharedType.PerTestSession)]
    public required OffsetFixture Fixture { get; init; }
}

public sealed class InjectionTests : InjectedBase
{
    [Test]
    public async Task Add_pins_sum_via_injected_fixture()
    {
        // Dereferences the injected property: on a host that skips injection this
        // throws NullReferenceException — the exact JustSaying baseline failure.
        await Assert.That(Ops.Add(2, 3)).IsEqualTo(4 + Fixture.Offset);
    }
}
