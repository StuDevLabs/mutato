using KnownVerdicts;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace KnownVerdicts.Tests;

// Each test's assertions are load-bearing for the expected-mutants file: they force
// exactly the KILLED verdicts documented in Verdicts.cs. Tests marked "gap" execute
// a mutation point WITHOUT pinning it — those mutants must SURVIVE, proving the
// engine reports real test gaps (Survived), not just lack of coverage.
public class VerdictsTests
{
    [Test]
    public async Task Add_pins_sum()
    {
        await Assert.That(Verdicts.Add(2, 3)).IsEqualTo(5);
    }

    [Test]
    public async Task ZeroBlind_gap_zero_operands()
    {
        // Deliberate gap: with zero operands, +/- and */÷ all yield 0.
        await Assert.That(Verdicts.ZeroBlind(0, 0)).IsEqualTo(0);
    }

    [Test]
    [Arguments(1, true)]
    [Arguments(0, false)]   // boundary: kills '> -> >='
    [Arguments(-1, false)]
    public async Task IsPositive_pins_boundary(int x, bool expected)
    {
        await Assert.That(Verdicts.IsPositive(x)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(11, true)]   // kills '>= -> <'
    [Arguments(5, false)]
    public async Task AtLeastTen_gap_boundary_untested(int x, bool expected)
    {
        // Deliberate gap: x=10 (the boundary) is never tested, so '>= -> >' survives.
        await Assert.That(Verdicts.AtLeastTen(x)).IsEqualTo(expected);
    }

    [Test]
    public async Task IsZero_pins_equality()
    {
        await Assert.That(Verdicts.IsZero(0)).IsTrue();
        await Assert.That(Verdicts.IsZero(1)).IsFalse();
    }

    [Test]
    [Arguments(1, 1, true)]
    [Arguments(0, 1, false)]   // kills '&& -> ||' and 'a> -> a>='
    [Arguments(1, 0, false)]   // kills 'b> -> b>='
    public async Task BothPositive_pins_all_variants(int a, int b, bool expected)
    {
        await Assert.That(Verdicts.BothPositive(a, b)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(-1, 0, true)]   // kills '|| -> &&' and 'a< -> a>='
    [Arguments(0, -1, true)]   // kills 'b< -> b>='
    [Arguments(0, 0, false)]   // kills 'a< -> a<=' and 'b< -> b<='
    public async Task EitherNegative_pins_all_variants(int a, int b, bool expected)
    {
        await Assert.That(Verdicts.EitherNegative(a, b)).IsEqualTo(expected);
    }

    [Test]
    public async Task Enabled_pins_literal()
    {
        await Assert.That(Verdicts.Enabled()).IsTrue();
    }

    [Test]
    public async Task Fallback_gap_value_never_asserted()
    {
        // Deliberate gap: both calls flip together under the mutant, so this passes.
        await Assert.That(Verdicts.Fallback()).IsEqualTo(Verdicts.Fallback());
    }

    [Test]
    public async Task Greet_pins_text()
    {
        await Assert.That(Verdicts.Greet()).IsEqualTo("hello");
    }

    [Test]
    public async Task Tag_gap_only_nullness_checked()
    {
        // Deliberate gap: "" is still non-null.
        await Assert.That(Verdicts.Tag()).IsNotNull();
    }

    [Test]
    public async Task IsOff_pins_negation()
    {
        await Assert.That(Verdicts.IsOff(true)).IsFalse();
        await Assert.That(Verdicts.IsOff(false)).IsTrue();
    }

    [Test]
    public async Task Head_pins_first()
    {
        await Assert.That(Verdicts.Head([1, 2])).IsEqualTo(1);
    }

    [Test]
    public async Task Smallest_pins_min()
    {
        await Assert.That(Verdicts.Smallest([1, 2])).IsEqualTo(1);
    }

    [Test]
    public async Task Tail_gap_single_element()
    {
        // Deliberate gap: with one element, First()==Last().
        await Assert.That(Verdicts.Tail([7])).IsEqualTo(7);
    }

    [Test]
    public async Task Accumulate_pins_compound_add()
    {
        await Assert.That(Verdicts.Accumulate([1, 2])).IsEqualTo(3);
    }

    [Test]
    public async Task Next_pins_increment()
    {
        await Assert.That(Verdicts.Next(1)).IsEqualTo(2);
    }

    [Test]
    public async Task Push_pins_side_effect()
    {
        var sink = new List<int>();
        Verdicts.Push(sink, 4);
        await Assert.That(sink.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CountUp_gap_sink_never_asserted()
    {
        // Kills the '+ -> -' on the return; the sink.Add removal survives (gap).
        var sink = new List<int>();
        await Assert.That(Verdicts.CountUp(sink, 1)).IsEqualTo(2);
    }

    [Test]
    public async Task LimitsCap_pins_cold_cctor()
    {
        await Assert.That(Limits.Cap).IsEqualTo(100);
    }

    // NOTE: Dormant is deliberately never touched — its .cctor mutant must SURVIVE.
}
