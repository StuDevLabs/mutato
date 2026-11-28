using System.Collections.Concurrent;

namespace FirstTouchCache;

// ===========================================================================================
// FIRST-TOUCH CACHE fixture.
//
// Every mutation point inside the two regions marked FIRST-TOUCH-ONLY below executes exactly
// ONCE per process: a `private static readonly` memo is populated on the first call and is
// never invalidated, so every later call short-circuits on the cached value.
//
// That makes those mutants unevaluable in a warm worker that has already run other mutants
// through this process: by the time the mutant is activated, the branch carrying it is dead
// for the rest of the process's life, the suite passes, and the mutant is scored Survived —
// a fabricated verdict, not a test gap. Only the FIRST mutant to reach the branch in a given
// process gets an honest verdict.
//
// The shape is lifted from Polly/Brighter, where the memo usually sits in a dependency and is
// therefore invisible to both source analysis and coverage.
//
// Unlike its counterpart tests/fixtures/NonIdempotentSuite, this fixture IS IDEMPOTENT: the
// unmutated suite passes however many times it is replayed in one process, because the tests
// only assert the cached function's RESULT (which is stable), never accumulating state. The
// two fixtures therefore isolate two different signals.
// ===========================================================================================
public static class Classifier
{
    // Never invalidated. Populated on first touch of each key and read forever after.
    private static readonly ConcurrentDictionary<string, int> s_memo = new();

    public static int Classify(string key)
    {
        // The guard itself carries no mutation point (mutato's unary operator does not fire on
        // a negated call), so EVERY mutant below sits inside the first-touch-only region.
        if (!s_memo.TryGetValue(key, out var score))
        {
            // ---- BEGIN FIRST-TOUCH-ONLY REGION (runs once per key per PROCESS) ----------
            // Comparison mutants '> -> >=' / '> -> <=':
            var isLong = key.Length > 3;
            // Boolean mutant '&& -> ||':
            var isTagged = key.StartsWith('#') && isLong;
            // Arithmetic mutant '- -> +':
            score = isTagged ? key.Length - 2 : 0;

            s_memo[key] = score;
            // ---- END FIRST-TOUCH-ONLY REGION -------------------------------------------
        }

        return score;
    }

    // The other real-world memo shape: a static Lazy<T> whose factory body runs on the first
    // read of Threshold in the process and never again. NOTE: because a static initializer builds
    // the Lazy, mutato routes this mutant COLD (lazy static initialization) — a fresh process
    // per mutant — so it is the one first-touch mutant in this fixture that is already safe.
    // The ConcurrentDictionary region above is the warm-lane hazard.
    private static readonly Lazy<int> s_threshold = new(() =>
        // ---- FIRST-TOUCH-ONLY: arithmetic mutant '* -> /' lives on the next line ---------
        4 * 5);

    public static int Threshold => s_threshold.Value;

    // CONTROL — no cache. This body executes on EVERY call, so its '+ -> -' mutant is
    // honestly evaluable in any warm worker no matter how many mutants preceded it.
    public static int Bump(int n) => n + 1;
}
