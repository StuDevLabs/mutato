namespace Mutato.HostContract;

/// <summary>
/// Partitions a prioritized list of selected test cases into geometrically growing execution stages
/// for frameworks that schedule collections in parallel or reorder cases within a run.
///
/// The first atomic unit runs alone so a known killer (or the fastest covering test) kills without
/// starting slower parallel tests. Later stages never mix units from a slower duration tier into a
/// faster tier, growing geometrically within the fast tier so survivors pay only a logarithmic number
/// of stages while slow tests run only if every faster tier passes. Cases that share a fixture or an
/// explicit orderer share a group key and stay together in one stage.
/// </summary>
public static class TestStagePlanner
{
    private const double FastTierMs = 25.0;

    public static List<List<int>> Plan(
        IReadOnlyList<(int Index, string Uid)> selected,
        Func<int, string?> groupKeyOf,
        Func<string, double> estimateMs)
    {
        var units = new List<(List<int> Indices, double EstMs)>();
        var unitByGroup = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (index, uid) in selected)
        {
            var est = estimateMs(uid);
            if (groupKeyOf(index) is { } key)
            {
                if (unitByGroup.TryGetValue(key, out var pos))
                {
                    var existing = units[pos];
                    existing.Indices.Add(index);
                    units[pos] = (existing.Indices, existing.EstMs + est);
                }
                else
                {
                    unitByGroup[key] = units.Count;
                    units.Add(([index], est));
                }
            }
            else
            {
                units.Add(([index], est));
            }
        }

        if (units.Count <= 1)
        {
            return units.Count == 0 ? [] : [units[0].Indices];
        }

        var stages = new List<List<int>> { units[0].Indices };
        var u = 1;
        var maxUnits = 4;
        while (u < units.Count)
        {
            var tierCeiling = TierCeiling(units[u].EstMs);
            var stage = new List<int>();
            var taken = 0;
            var stageCost = 0.0;
            while (u < units.Count && taken < maxUnits)
            {
                var unitCost = units[u].EstMs;
                if (taken > 0)
                {
                    if (double.IsPositiveInfinity(tierCeiling) || unitCost > tierCeiling)
                    {
                        break;
                    }

                    if (tierCeiling > FastTierMs && stageCost + unitCost > tierCeiling * 2.0)
                    {
                        break;
                    }
                }

                stage.AddRange(units[u].Indices);
                stageCost += unitCost;
                taken++;
                u++;
            }

            stages.Add(stage);
            if (tierCeiling <= FastTierMs)
            {
                maxUnits = maxUnits <= int.MaxValue / 4 ? maxUnits * 4 : int.MaxValue;
            }
        }

        return stages;
    }

    private static double TierCeiling(double estMs) => estMs switch
    {
        <= FastTierMs => FastTierMs,
        <= 125.0 => 125.0,
        <= 500.0 => 500.0,
        <= 2000.0 => 2000.0,
        _ => double.PositiveInfinity,
    };
}
