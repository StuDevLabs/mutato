using TUnit.Core;
using TUnitRunnerUnbuildable;

namespace TUnitRunnerUnbuildable.Tests;

// The data source divides by Rows.Divisor(). Under the mutant "1 - 1" it throws, so TUnit can't build the
// test, and a run filtered to the test's uid drops it without a result. The runner has to count that as a
// failure, as a whole-suite run does, or the mutant survives.
public class RowsTests
{
    public static IEnumerable<int> Values() => [10 / Rows.Divisor()];

    [Test]
    [MethodDataSource(nameof(Values))]
    public async Task Divisor_is_positive(int row)
    {
        await Assert.That(row).IsEqualTo(5);
        await Assert.That(Rows.Divisor()).IsPositive();
    }
}
