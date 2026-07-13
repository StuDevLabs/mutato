using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MSTestTests;

public static class Calc
{
    public static int Mode;
    public static int Add(int a, int b) => Mode == 1 ? a - b : a + b;
    public static int Mul(int a, int b) => a * b;
}

public static class Probe
{
    public static int Cur;
    public static int Max;
    public static void Enter()
    {
        var c = Interlocked.Increment(ref Cur);
        int m;
        while ((m = Volatile.Read(ref Max)) < c && Interlocked.CompareExchange(ref Max, c, m) != m) { }
    }
    public static void Exit() => Interlocked.Decrement(ref Cur);
}

[TestClass]
public class SlowA { [TestMethod] public void Slow() { Probe.Enter(); Thread.Sleep(150); Probe.Exit(); } }
[TestClass]
public class SlowB { [TestMethod] public void Slow() { Probe.Enter(); Thread.Sleep(150); Probe.Exit(); } }

[TestClass]
public class CalcTests
{
    [TestMethod] public void Add_Basic() => Assert.AreEqual(5, Calc.Add(2, 3));
    [TestMethod] public void Add_Negative() => Assert.AreEqual(-1, Calc.Add(2, -3));
    [TestMethod] public void Mul_Basic() => Assert.AreEqual(6, Calc.Mul(2, 3));
    [TestMethod] public void Mul_Zero() => Assert.AreEqual(0, Calc.Mul(2, 0));

    [DataTestMethod]
    [DataRow(1, 1, 2)]
    [DataRow(0, 0, 0)]
    [DataRow(-5, 5, 0)]
    public void Add_Rows(int a, int b, int expected) => Assert.AreEqual(expected, Calc.Add(a, b));
}

[TestClass]
public class MoreTests
{
    [TestMethod] public void A() => Assert.AreEqual(1, 1);
    [TestMethod] public void B() => Assert.AreEqual(2, 2);
    [TestMethod] public void C() => Assert.AreEqual(3, 3);
    [TestMethod] public void D() => Assert.AreEqual(4, 4);
}
