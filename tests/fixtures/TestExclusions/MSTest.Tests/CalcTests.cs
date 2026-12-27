using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TestExclusions.MSTestSuite;

// Every test named Left_out fails, so the baseline is green only when each is left out by its own name, its category
// or its property; the coverage pass, every rerun and every cold run have to agree.
[TestClass]
public class CalcTests
{
    [TestMethod]
    public void Adds() => Assert.AreEqual(3, Calc.Add(1, 2));

    [TestMethod]
    public void Seed_is_pinned() => Assert.AreEqual(15, Calc.Seed);

    [TestMethod]
    public void Twice_zero() => Assert.AreEqual(0, Calc.Twice(0));

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public void Left_out_by_name(int n) => Assert.AreEqual(-1, n);

    [TestMethod]
    [TestCategory("Slow")]
    public void Left_out_by_category() => Assert.AreEqual(-1, Untouched.Seed + Calc.Twice(3));

    [TestMethod]
    [TestProperty("Kind", "Net")]
    public void Left_out_by_property() => Assert.AreEqual(-1, Untouched.Seed + Calc.Twice(3));
}

[TestClass]
[TestCategory("Live")]
public class LiveTests
{
    [TestMethod]
    public void Left_out_with_its_class() => Assert.AreEqual(-1, Untouched.Seed + Calc.Twice(3));
}

public abstract class SharedTests
{
    [TestMethod]
    public void Left_out_where_inherited() => Assert.AreEqual(-1, Untouched.Seed + Calc.Twice(3));
}

[TestClass]
public class DerivedTests : SharedTests;
