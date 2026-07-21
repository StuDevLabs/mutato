using MtpRollForward;

namespace MtpRollForward.Tests;

public class CalcTests
{
    [Test]
    public async Task Add_adds() => await Assert.That(Calc.Add(2, 3)).IsEqualTo(5);

    [Test]
    public async Task Add_identity() => await Assert.That(Calc.Add(7, 0)).IsEqualTo(7);

    [Test]
    public async Task IsPositive_true_above_zero() => await Assert.That(Calc.IsPositive(1)).IsTrue();

    [Test]
    public async Task IsPositive_false_at_zero() => await Assert.That(Calc.IsPositive(0)).IsFalse();

    [Test]
    public async Task IsPositive_false_below_zero() => await Assert.That(Calc.IsPositive(-2)).IsFalse();
}
