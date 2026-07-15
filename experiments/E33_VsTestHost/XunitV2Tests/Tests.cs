using Xunit;

namespace XunitV2Tests;

// Deliberately trivial: the spike measures HOST overhead per RunTests call,
// so the tests themselves must be ~free.
public static class Calc
{
    // Mode stands in for MutantContext.ActiveId: the host flips it via reflection to
    // prove in-process state reaches adapter-run tests (the mutant-activation shape).
    public static int Mode;
    public static int Add(int a, int b) => Mode == 1 ? a - b : a + b;
    public static int Mul(int a, int b) => a * b;
    public static bool IsEven(int n) => n % 2 == 0;
}

// Did the adapter REALLY serialize execution under DisableParallelization, or does clean
// RecordStart/End bracketing just reflect a serialized reporting channel? Two slow tests in
// different classes (= different xunit collections) overlap iff execution is parallel.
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

public class SlowA { [Fact] public void Slow() { Probe.Enter(); Thread.Sleep(150); Probe.Exit(); } }
public class SlowB { [Fact] public void Slow() { Probe.Enter(); Thread.Sleep(150); Probe.Exit(); } }

public class CalcTests
{
    [Fact] public void Add_Basic() => Assert.Equal(5, Calc.Add(2, 3));
    [Fact] public void Add_Negative() => Assert.Equal(-1, Calc.Add(2, -3));
    [Fact] public void Mul_Basic() => Assert.Equal(6, Calc.Mul(2, 3));
    [Fact] public void Mul_Zero() => Assert.Equal(0, Calc.Mul(2, 0));
    [Fact] public void IsEven_True() => Assert.True(Calc.IsEven(4));
    [Fact] public void IsEven_False() => Assert.False(Calc.IsEven(5));

    [Theory]
    [InlineData(1, 1, 2)]
    [InlineData(0, 0, 0)]
    [InlineData(-5, 5, 0)]
    [InlineData(100, 23, 123)]
    public void Add_Theory(int a, int b, int expected) => Assert.Equal(expected, Calc.Add(a, b));

    [Theory]
    [InlineData(2, 2, 4)]
    [InlineData(3, 3, 9)]
    [InlineData(-2, 3, -6)]
    public void Mul_Theory(int a, int b, int expected) => Assert.Equal(expected, Calc.Mul(a, b));
}

public class MoreTests
{
    [Fact] public void A() => Assert.Equal(1, 1);
    [Fact] public void B() => Assert.Equal(2, 2);
    [Fact] public void C() => Assert.Equal(3, 3);
    [Fact] public void D() => Assert.Equal(4, 4);
    [Fact] public void E() => Assert.Equal(5, 5);
    [Fact] public void F() => Assert.Equal(6, 6);
    [Fact] public void G() => Assert.Equal(7, 7);
    [Fact] public void H() => Assert.Equal(8, 8);
}
