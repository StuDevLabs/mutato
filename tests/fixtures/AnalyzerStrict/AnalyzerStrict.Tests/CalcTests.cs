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
}
