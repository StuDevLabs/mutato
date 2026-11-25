using System.Collections.Concurrent;

namespace FirstTouchOrder;

// ===========================================================================================
// FIRST-TOUCH ORDER fixture (#611).
//
// Compute's mutants run once per units value per PROCESS: the cache is filled on first touch and
// never invalidated, like Fluid's per-zone tzdata cache. Whether the second unmutated pass sees
// them as first-touch only depends on what else asks the cache for a NEW value, and on Fluid that
// changes between runs because tests run in parallel and the zone each one parses first varies.
//
// Here the change is driven, so a test can rely on it: with FIRST_TOUCH_ORDER_FRESH=1 the
// tests' FreshValues asks for a value no earlier run asked for, so Compute runs in the second
// pass too and the pass doesn't find its mutants. Two_units still reads its own value from the
// cache, so in a warm lane where anything has filled it already (an earlier mutant's run, or the
// clean replay of an earlier kill, which runs with no mutant active) Compute's mutants can't be
// seen and read Survived.
//
// Label is the CONTROL: it runs on every call, so its mutants are honest in any worker.
// ===========================================================================================
public static class Rates
{
    private static readonly ConcurrentDictionary<int, int> s_cache = new();

    public static int Scaled(int units) => s_cache.GetOrAdd(units, Compute);

    private static int Compute(int units)
    {
        // ---- FIRST-TOUCH-ONLY (runs once per units value per PROCESS) -------------------------
        var scaled = units * 60;
        return scaled + 7;
    }

    public static string Label(int units) => units > 1 ? "many" : "one";
}
