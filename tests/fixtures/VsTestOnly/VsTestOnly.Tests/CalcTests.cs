using Xunit;
using VsTestOnly;

namespace VsTestOnly.Tests;

// The run is ALWAYS scoped: --test-class VsTestOnly.Tests.CalcTests. Only this class may
// execute — in the warm VSTest host AND in every cold one-shot subprocess.
public class CalcTests
{
    [Fact]
    public void Adds() => Assert.Equal(3, Calc.Add(1, 2));

    // Theory rows: the VSTest adapter pre-enumerates serializable rows into separate
    // TestCases — exercises multi-case uid handling in coverage + scoped RUNs.
    [Theory]
    [InlineData(2, 3, 5)]
    [InlineData(10, -4, 6)]
    public void Adds_rows(int a, int b, int expected) => Assert.Equal(expected, Calc.Add(a, b));

    [Fact]
    public void Threshold_pins_the_cctor() => Assert.Equal(15, Calc.Threshold);

    // The .cctor mutant fails this one too: a cold run that stops at its first failure fails one of the two.
    [Fact]
    public void Threshold_is_above_ten() => Assert.True(Calc.Threshold > 10);

    // Covers Twice without killing its mutant: 0 + 0 == 0 - 0.
    [Fact]
    public void Twice_zero() => Assert.Equal(0, Calc.Twice(0));
}

// Deliberately ALWAYS RED and excluded by the scope: if the VSTest host drops or
// mistranslates the class filter (warm discovery scoping, cold one-shot), this fires and
// the harness sees it (red baseline, or the Untouched survivor spuriously Killed).
public class OtherTests
{
    [Fact]
    public void Tripwire_must_never_run()
    {
        Assert.Fail("scope leak: --test-class VsTestOnly.Tests.CalcTests did not exclude OtherTests");
    }
}
