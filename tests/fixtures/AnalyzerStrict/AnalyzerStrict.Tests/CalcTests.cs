using AnalyzerStrict;

namespace AnalyzerStrict.Tests;

public class CalcTests
{
    [Fact]
    public void Add_sums()
    {
        // Deliberate IDE0008 violation: `var` for a built-in type where the fixture's
        // .editorconfig prefers an explicit type AND raises the rule to error. This line
        // is what fails the passthrough build when analyzer strictness is not demoted.
        var result = Calc.Add(2, 3);
        Assert.Equal(5, result);
    }

    [Fact]
    public void IsPositive_reflects_sign()
    {
        Assert.True(Calc.IsPositive(1));
        Assert.False(Calc.IsPositive(-1));
    }

    // Deliberate CA1822 (raised to error in the .editorconfig): a private helper that
    // touches no instance state. Fails the build only if analyzers run.
    private int Negate(int n)
    {
        return -n;
    }

    [Fact]
    public void Negate_flips_sign()
    {
        // Deliberate CS0219 (listed in WarningsAsErrors): assigned, never read.
        int unused = 0;
        Assert.Equal(-2, Negate(2));
    }
}
