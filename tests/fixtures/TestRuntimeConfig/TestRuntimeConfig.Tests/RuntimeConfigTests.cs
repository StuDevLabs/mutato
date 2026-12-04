using System.Globalization;
using TestRuntimeConfig;

namespace TestRuntimeConfig.Tests;

public class RuntimeConfigTests
{
    // The regression guard (#803). Under mutato the warm worker is `dotnet exec Mutato.Cli.dll`; unless its runtimeconfig
    // carries the tests' configProperties, it starts with ICU and without the user's own option, and this fails with
    // no mutant active -> baseline red. plain `dotnet test` passes it.
    [Fact]
    public void Runs_under_the_tests_own_runtimeconfig()
    {
        Assert.True(AppContext.TryGetSwitch("System.Globalization.Invariant", out var invariant) && invariant,
            "System.Globalization.Invariant is not on");
        Assert.Equal("from-runtimeconfig", AppContext.GetData("TestRuntimeConfig.Knob") as string);
        // What the switch does, not just that it is set: with predefined cultures only, invariant mode has no fr-FR.
        Assert.Throws<CultureNotFoundException>(() => CultureInfo.GetCultureInfo("fr-FR"));
    }

    // A pinned mutant (kill) so the run reaches real verdicts.
    [Fact]
    public void Add_is_pinned()
    {
        Assert.Equal(5, Calc.Add(2, 3));
    }

    // Executes Scale (Covered) without pinning its value, so n * 2 -> n / 2 survives.
    [Fact]
    public void Scale_is_only_loosely_covered()
    {
        Assert.True(Calc.Scale(4) >= 0);
    }
}
