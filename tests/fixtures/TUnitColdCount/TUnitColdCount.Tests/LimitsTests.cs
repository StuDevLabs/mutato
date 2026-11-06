using TUnit.Core;
using TUnitColdCount;

namespace TUnitColdCount.Tests;

// Everything TUnit counts differently lives in this one class, so a --test-class run sees it too: data
// rows (one test each), a skipped test (reported as skipped) and an explicit one (not run unasked). The
// direct host's baseline counts neither of the last two, and the cold run's count has to agree with it.
public class LimitsTests
{
    [Test]
    public async Task Max_is_pinned() => await Assert.That(Limits.Max).IsEqualTo(15);

    [Test]
    public async Task Seed_is_read() => await Assert.That(Limits.Seed).IsNotEqualTo(int.MinValue);

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task Rows(int n) => await Assert.That(n).IsPositive();

    [Test, Skip("not run")]
    public async Task Skipped() => await Assert.That(Limits.Seed).IsEqualTo(5);

    [Test, Explicit]
    public async Task Explicit() => await Assert.That(Limits.Seed).IsEqualTo(5);
}

// Outside the --test-class scope, so a filtered run counts fewer tests than an unfiltered one.
public class OtherTests
{
    [Test]
    public async Task Unrelated() => await Assert.That(1 + 1).IsEqualTo(2);

    [Test, Skip("not run")]
    public async Task Skipped_elsewhere() => await Assert.That(1).IsEqualTo(1);
}
