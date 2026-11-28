using NUnit.Framework;
using NUnitMtp;

namespace NUnitMtp.Tests;

// Thirty more tests covering Add, run after CalcTests (NUnit orders fixtures by name). A warm kill
// of Add fails first in CalcTests, so a run that bails on that failure never starts most of these;
// one that can't bail runs and fails all thirty.
public class TailTests
{
    private static IEnumerable<int> Rows() => Enumerable.Range(1, 30);

    [TestCaseSource(nameof(Rows))]
    public void Adds_one(int k) => Assert.That(Calc.Add(k, 1), Is.EqualTo(k + 1));
}
