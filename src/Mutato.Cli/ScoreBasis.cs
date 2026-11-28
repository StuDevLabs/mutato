namespace Mutato.Cli;

/// <summary>
/// Which score the verdict, the colours and the break gate read (#575): <c>thresholds.basis</c> /
/// <c>--threshold-basis</c>. The covered score leaves NoCoverage out, so it measures whether the tests that
/// reach the code would notice a change to it. The all-mutants score counts NoCoverage as survived, as Stryker's
/// headline and Stryker's own thresholds do, so <c>init --from-stryker</c> imports a break with basis <c>all</c>:
/// otherwise the imported number would gate a different, higher score.
/// </summary>
public enum ScoreBasis
{
    Covered,
    All,
}

public static class ScoreBases
{
    /// <summary>The config/flag spelling: <c>covered</c> or <c>all</c>, any case. Null is the default, covered.</summary>
    public static bool TryParse(string? text, out ScoreBasis basis)
    {
        basis = ScoreBasis.Covered;
        if (text is null || text.Equals("covered", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (text.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            basis = ScoreBasis.All;
            return true;
        }
        return false;
    }

    /// <summary>The score <paramref name="basis"/> reads, and whether there was anything to measure: an empty
    /// denominator is no measurement, not 0%.</summary>
    public static (double Score, bool Measured) Of(ScoreBasis basis, int killed, int survived, int noCoverage)
    {
        int denom = basis == ScoreBasis.All ? killed + survived + noCoverage : killed + survived;
        return denom == 0 ? (0, false) : (100.0 * killed / denom, true);
    }
}
