namespace TUnitClassSelection.Tests;

public sealed class SharedFixture
{
    public int Offset => 0;
}

public class FastTests
{
    [Test]
    public async Task Adds() => await Assert.That(Calc.Add(2, 3)).IsEqualTo(5);

    // Holds no test, and shares its name with one nested in SlowTests.
    public sealed class Payload;

    public class SeedTests
    {
        [Test]
        public async Task Seed_is_pinned() => await Assert.That(Calc.Seed).IsEqualTo(15);
    }
}

// Takes constructor data, so TUnit names its type SlowTests(SharedFixture). Fails, so a baseline that runs it is red:
// the run is green only when the selection leaves it out.
[ClassDataSource<SharedFixture>(Shared = SharedType.PerTestSession)]
public class SlowTests(SharedFixture fixture)
{
    [Test]
    public async Task Left_out() => await Assert.That(Calc.Add(1, 1) + fixture.Offset).IsEqualTo(3);

    public sealed class Payload;
}
