using NUnit.Framework;

namespace NUnitTests;

public static class Calc
{
    public static int Mode;
    public static int Add(int a, int b) => Mode == 1 ? a - b : a + b;
    public static int Mul(int a, int b) => a * b;
    public static bool IsEven(int n) => n % 2 == 0;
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

public class SlowA { [Test] public void Slow() { Probe.Enter(); Thread.Sleep(150); Probe.Exit(); } }
public class SlowB { [Test] public void Slow() { Probe.Enter(); Thread.Sleep(150); Probe.Exit(); } }

public class CalcTests
{
    [Test] public void Add_Basic() => Assert.That(Calc.Add(2, 3), Is.EqualTo(5));
    [Test] public void Add_Negative() => Assert.That(Calc.Add(2, -3), Is.EqualTo(-1));
    [Test] public void Mul_Basic() => Assert.That(Calc.Mul(2, 3), Is.EqualTo(6));
    [Test] public void Mul_Zero() => Assert.That(Calc.Mul(2, 0), Is.EqualTo(0));
    [Test] public void IsEven_True() => Assert.That(Calc.IsEven(4), Is.True);
    [Test] public void IsEven_False() => Assert.That(Calc.IsEven(5), Is.False);

    [TestCase(1, 1, 2)]
    [TestCase(0, 0, 0)]
    [TestCase(-5, 5, 0)]
    [TestCase(100, 23, 123)]
    public void Add_Cases(int a, int b, int expected) => Assert.That(Calc.Add(a, b), Is.EqualTo(expected));

    [TestCase(2, 2, 4)]
    [TestCase(3, 3, 9)]
    [TestCase(-2, 3, -6)]
    public void Mul_Cases(int a, int b, int expected) => Assert.That(Calc.Mul(a, b), Is.EqualTo(expected));
}

public class MoreTests
{
    [Test] public void A() => Assert.That(1, Is.EqualTo(1));
    [Test] public void B() => Assert.That(2, Is.EqualTo(2));
    [Test] public void C() => Assert.That(3, Is.EqualTo(3));
    [Test] public void D() => Assert.That(4, Is.EqualTo(4));
    [Test] public void E() => Assert.That(5, Is.EqualTo(5));
    [Test] public void F() => Assert.That(6, Is.EqualTo(6));
    [Test] public void G() => Assert.That(7, Is.EqualTo(7));
    [Test] public void H() => Assert.That(8, Is.EqualTo(8));
}
