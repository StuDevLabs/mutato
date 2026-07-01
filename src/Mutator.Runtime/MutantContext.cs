using System.Diagnostics;

namespace Mutator;

/// <summary>
/// Process-global state that the injected IL talks to. There is exactly one
/// active mutant at a time (<see cref="ActiveId"/>); coverage records, per
/// test, which mutation points executed.
/// </summary>
public static class MutantContext
{
    /// <summary>0 = original behaviour; otherwise the active mutant id.</summary>
    public static int ActiveId;

    /// <summary>
    /// True when a mutation-testing host is orchestrating this process (set by the
    /// warm workers at startup; the cold subprocess signals via <c>MUTANT_ACTIVE_ID</c>
    /// instead). Lets user-authored test hooks (via <c>Mutator.MutationTesting</c>)
    /// stay inert under a normal test run.
    /// </summary>
    public static bool HostActive;

    /// <summary>
    /// Seeds <see cref="ActiveId"/> from the <c>MUTANT_ACTIVE_ID</c> environment
    /// variable on first touch. This lets a SELF-HOSTING test process (e.g. an
    /// xUnit v3 test assembly we can't set state inside before it runs) select
    /// the active mutant purely by being launched with that env var — the woven
    /// IL reads the value the first time it hits a mutation point. Harmless for
    /// the in-process host model, which just overwrites ActiveId directly.
    /// </summary>
    static MutantContext()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("MUTANT_ACTIVE_ID"), out var id))
            ActiveId = id;
    }

    /// <summary>
    /// The test currently executing on this async flow. Set by a TUnit
    /// <c>[Before(Test)]</c> hook so coverage hits can be attributed even when
    /// tests run in parallel (AsyncLocal isolates concurrent tests).
    /// </summary>
    public static readonly AsyncLocal<string?> CurrentTest = new();

    private static readonly object _gate = new();

    // mutantId -> set of test ids that executed it.
    private static readonly Dictionary<int, HashSet<string>> _coverage = new();

    // Whether we are recording coverage (only during the baseline pass).
    public static bool Recording;

    /// <summary>
    /// Optional host-supplied resolver for the currently-running test id, read
    /// at Hit time. Lets a framework that exposes an ambient test context
    /// (e.g. xUnit.v3 <c>TestContext.Current</c>) attribute coverage without a
    /// before-test hook. Takes precedence over <see cref="CurrentTest"/>.
    /// </summary>
    public static Func<string?>? CurrentTestResolver;

    /// <summary>Called from injected IL at every mutation point. MUST NOT throw —
    /// it runs inside instrumented user code, so any exception here would corrupt
    /// that code's behaviour and fail tests spuriously (e.g. a host resolver that
    /// throws when the ambient test context is unavailable on a pooled thread).</summary>
    /// <summary>
    /// Called from SOURCE-rewritten schemata (the csc-wrapper front-end) at each
    /// mutation point: records coverage for the mutant and returns the active id
    /// the ternary chain selects on — i.e. <c>Sel(id)==id ? mutated : original</c>.
    /// Folds Hit + ActiveId into one call so the rewrite is a pure expression
    /// (no statement, no lambda/closure — safe around ref structs and spans).
    /// </summary>
    public static int Sel(int mutantId)
    {
        Hit(mutantId);
        return ActiveId;
    }

    public static void Hit(int mutantId)
    {
        if (!Recording) return;
        // Per-test id from the resolver (xUnit.v3) or an AsyncLocal hook (TUnit);
        // otherwise a process sentinel so coverage still records "exercised".
        var test = ResolveTest();
        lock (_gate)
        {
            if (!_coverage.TryGetValue(mutantId, out var set))
                _coverage[mutantId] = set = new();
            set.Add(test);
        }
    }

    // Never throws — attribution is best-effort (the resolver can fail on a pooled
    // or non-test thread), and neither coverage nor the time guard may perturb the
    // code they observe.
    private static string ResolveTest()
    {
        try { return CurrentTestResolver?.Invoke() ?? CurrentTest.Value ?? "*"; }
        catch { return "*"; }
    }

    public static IReadOnlyDictionary<int, HashSet<string>> Coverage
    {
        get { lock (_gate) return _coverage.ToDictionary(k => k.Key, v => new HashSet<string>(v.Value)); }
    }

    public static void ClearCoverage() { lock (_gate) _coverage.Clear(); }

    // ---- Cooperative budget guard (generic extensibility point) ----------
    // A test-side ADAPTER reports the SIZE of an operation the code under test is about
    // to perform via Report(magnitude). The runtime does NOT know what the magnitude
    // represents — a delay length, a retry count, an allocation size — only that during
    // the recording (coverage) pass it should learn the largest value each test
    // legitimately produces, and during a mutant run it should throw if a report exceeds
    // the per-mutant ceiling the host arms (k× that baseline). This deliberately knows
    // nothing of TimeProvider: the TimeProvider guard lives in the Mutator.Testing adapter
    // and simply translates a delay into a magnitude and calls Report. That keeps this
    // runtime domain-free and lets any future adapter (allocations, retries, I/O) reuse
    // the same seam. The win it buys: a mutant that inflates an operation is killed AT THE
    // REQUEST, before it ever blocks — which cancellation cannot do (a native wait ignores
    // a token, but it never starts if the adapter throws here first).

    /// <summary>Per-mutant ceiling for reported magnitudes, set by the host before each
    /// run. &lt;= 0 disables the check (no adapter installed, or the recording pass).</summary>
    public static double BudgetCeiling;

    // test id -> largest magnitude reported during the recording pass.
    private static readonly Dictionary<string, double> _budgetBaseline = new();

    /// <summary>The generic extensibility point. A test-side adapter reports the magnitude
    /// of an operation the code under test is about to perform. While recording, learns the
    /// per-test baseline; during a mutant run, throws if the magnitude exceeds the armed
    /// ceiling — a cooperative in-process kill (no orchestrator hard-kill + respawn).</summary>
    public static void Report(double magnitude)
    {
        if (Recording)
        {
            var test = ResolveTest();
            lock (_gate)
            {
                if (!_budgetBaseline.TryGetValue(test, out var cur) || magnitude > cur)
                    _budgetBaseline[test] = magnitude;
            }
            return;
        }
        var ceiling = BudgetCeiling;
        if (ceiling > 0 && magnitude > ceiling)
            throw new MutationBudgetException();
    }

    /// <summary>Snapshot of the per-test max magnitude learned in the recording pass, for
    /// the host to serialise into per-mutant ceilings.</summary>
    public static IReadOnlyDictionary<string, double> BudgetBaseline()
    {
        lock (_gate) return new Dictionary<string, double>(_budgetBaseline);
    }

    // ---- Loop guard ------------------------------------------------------
    // The transpiler injects a per-call iteration counter at every loop
    // back-edge and calls LoopStep with it. A mutant that turns a loop
    // infinite trips the budget and throws, so the test fails (mutant killed)
    // without killing the host process.
    public static long LoopBudget = 1_000_000;

    public static void LoopStep(long counter)
    {
        if (counter > LoopBudget)
            throw new MutationLoopException();
        // Cheap wall-clock checkpoint (see Checkpoint). Only every 1024th iteration,
        // so the per-iteration cost stays a single mask+compare; the Stopwatch read
        // is amortised. Catches a mutant that iterates slowly-but-forever (each pass
        // cheap, but the loop as a whole blows the time budget) which the iteration
        // count alone would not — it stays under LoopBudget for a long time.
        if ((counter & 1023) == 0)
            Checkpoint();
    }

    // ---- Deadline (cooperative time budget) ------------------------------
    // Armed per-mutant by the host right before it runs the covering tests, using
    // the same adaptive budget the orchestrator computes. The woven checkpoints
    // (LoopStep at loop back-edges, GuardStack at method entry) call Checkpoint,
    // so a mutant that makes PROGRESS but too slowly (spin, many iterations, deep
    // recursion, lots of small ops) trips the deadline and throws a CATCHABLE
    // exception — an in-process kill, no orchestrator hard-kill + respawn. A mutant
    // BLOCKED in a single wait never reaches a checkpoint; that class is handled by
    // the TimeProvider guard (at the delay request) or, failing both, the outer timeout.
    private static long _deadlineTs;   // Stopwatch timestamp; 0 = disarmed

    public static void ArmDeadline(int budgetMs) =>
        _deadlineTs = budgetMs <= 0
            ? 0
            : Stopwatch.GetTimestamp() + (long)(budgetMs * (Stopwatch.Frequency / 1000.0));

    public static void DisarmDeadline() => _deadlineTs = 0;

    public static void Checkpoint()
    {
        var d = _deadlineTs;
        if (d != 0 && Stopwatch.GetTimestamp() > d)
            throw new MutationTimeoutException();
    }

    // ---- Recursion guard -------------------------------------------------
    // Injected at every woven method's ENTRY. A mutant that breaks a recursion
    // base case would recurse unboundedly -> StackOverflowException, which is
    // UNCATCHABLE and kills the whole (warm) host. EnsureSufficientExecutionStack
    // throws a CATCHABLE InsufficientExecutionStackException just before the real
    // overflow instead -> the test fails = mutant killed, host survives. It is
    // stateless (measures live stack), so — unlike a depth counter — there is
    // nothing to reset and no leak on exception unwinding.
    public static void GuardStack()
    {
        Checkpoint();
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
    }
}

/// <summary>Thrown by the injected loop guard when a mutant runs a loop past
/// the iteration budget. Surfaces as a failing test = killed (timeout).</summary>
public sealed class MutationLoopException : Exception
{
    public MutationLoopException() : base("Mutation exceeded loop iteration budget (likely an infinite loop).") { }
}

/// <summary>Thrown by the deadline checkpoint (<see cref="MutantContext.Checkpoint"/>) when
/// a slow-but-progressing mutant runs past the armed wall-clock budget. Surfaces as a failing
/// test = killed, without hanging until the orchestrator's outer timeout hard-kills and
/// respawns the worker.</summary>
public sealed class MutationTimeoutException : Exception
{
    public MutationTimeoutException() : base("Mutation exceeded the cooperative time budget.") { }
}

/// <summary>Thrown by the cooperative budget guard (<see cref="MutantContext.Report"/>) when a
/// test-side adapter reports a magnitude beyond the per-mutant ceiling — e.g. a mutant that
/// inflated a delay/backoff to an absurd value. Catchable = the test fails = mutant killed,
/// in-process, before the operation ever blocks (so no respawn).</summary>
public sealed class MutationBudgetException : Exception
{
    public MutationBudgetException() : base("Mutation exceeded the cooperative budget.") { }
}
