using Microsoft.VisualStudio.TestTools.UnitTesting;
using MsTestMtpHost;

namespace MsTestMtpHost.Tests;

// Thirty more tests covering Add. A warm kill of Add fails at the first of its covering tests, so a run that
// bails on that failure never starts most of these; one whose Cancel() does not stop MSTest runs and fails
// all of them (MSTest 4.x, VSTest path).
[TestClass]
public class TailTests
{
    public static IEnumerable<object[]> Rows => Enumerable.Range(1, 30).Select(k => new object[] { k });

    [TestMethod]
    [DynamicData(nameof(Rows))]
    public void Adds_one(int k) => Assert.AreEqual(k + 1, Calc.Add(k, 1));
}
