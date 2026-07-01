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

    /// <summary>Called from injected IL at every mutation point.</summary>
    public static void Hit(int mutantId)
    {
        if (!Recording) return;
        // Per-test id from the resolver (xUnit.v3) or an AsyncLocal hook (TUnit);
        // otherwise a process sentinel so coverage still records "exercised".
        var test = CurrentTestResolver?.Invoke() ?? CurrentTest.Value ?? "*";
        lock (_gate)
        {
            if (!_coverage.TryGetValue(mutantId, out var set))
                _coverage[mutantId] = set = new();
            set.Add(test);
        }
    }

    public static IReadOnlyDictionary<int, HashSet<string>> Coverage
    {
        get { lock (_gate) return _coverage.ToDictionary(k => k.Key, v => new HashSet<string>(v.Value)); }
    }

    public static void ClearCoverage() { lock (_gate) _coverage.Clear(); }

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
    }
}

/// <summary>Thrown by the injected loop guard when a mutant runs a loop past
/// the iteration budget. Surfaces as a failing test = killed (timeout).</summary>
public sealed class MutationLoopException : Exception
{
    public MutationLoopException() : base("Mutation exceeded loop iteration budget (likely an infinite loop).") { }
}
