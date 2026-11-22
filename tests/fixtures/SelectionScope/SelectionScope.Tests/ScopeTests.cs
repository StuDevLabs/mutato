using SelectionScope;

namespace SelectionScope.Tests;

// Every method is covered and every mutant killable: a sentinel asserts on the mutants
// SELECTED, so anything reported as NoCoverage would be a second explanation for a row
// going missing and would blunt the assertion.
public class ScopeTests
{
    [Fact]
    public void Add_adds() => Assert.Equal(5, Alpha.Add(2, 3));

    [Fact]
    public void Clamp_floors_at_zero() => Assert.Equal(0, Alpha.Clamp(-4, 10));

    [Fact]
    public void Clamp_caps_at_the_limit() => Assert.Equal(10, Alpha.Clamp(40, 10));

    [Fact]
    public void Clamp_passes_a_value_through() => Assert.Equal(3, Alpha.Clamp(3, 10));

    [Fact]
    public void Later_adds_days() => Assert.Equal(new DateTime(2026, 1, 3), Alpha.Later(new DateTime(2026, 1, 1), 2));

    [Fact]
    public void Width_ignores_padding() => Assert.Equal(3, Alpha.Width(" abc "));

    [Fact]
    public void Sub_subtracts() => Assert.Equal(2, Beta.Sub(5, 3));
}
