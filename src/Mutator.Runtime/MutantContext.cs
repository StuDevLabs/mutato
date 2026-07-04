// Explicit usings (no ImplicitUsings): this file is INJECTED as source into arbitrary
// target compilations, which may not enable implicit usings.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace Mutator;

/// <summary>
/// Process-global state that the woven mutation points talk to. There is exactly one
/// active mutant at a time (<see cref="ActiveId"/>); coverage records, per test, which
/// mutation points executed.
///
/// STATE CELLS: this type's statics hold no state of their own — all mutable state lives
/// in corlib-typed cells (int[1], bool[1], Dictionary, AsyncLocal, a delegate box)
/// acquired once, in the static ctor, from the process-global AppDomain data store.
/// Why: this type is COPIED, not shared. csc-mut injects this source into the target
/// assembly; the opt-in test hooks (Mutator.Testing) bind to a Mutator.Runtime.dll; the
/// host has its own compiled-in copy. Those are distinct .NET types (assembly identity),
/// but because every copy aliases the SAME cells, any number of copies behave as one —
/// no shared assembly, no binding redirects, no reflection bridge. Only the shared
/// surface needs shared identity, and the cells are all corlib, the one assembly every
/// party already shares.
///
/// Version skew: the rendezvous key carries a schema version. A copy from a different
/// schema generation would acquire different cells and degrade to inert guards (mutants
/// still die by the orchestrator's outer timeout) rather than crash or corrupt.
/// </summary>
public static class MutantContext
{
    // ---- Shared cells (all corlib types; see class doc) ----------------------
    private static readonly int[] _activeId;
    private static readonly bool[] _hostActive;
    private static readonly bool[] _recording;
    private static readonly object _gate;
    private static readonly Dictionary<int, HashSet<string>> _coverage;   // mutantId -> test ids
    private static readonly AsyncLocal<string?> _currentTest;
    private static readonly Func<string?>?[] _resolver;                   // box: delegate slot
    private static readonly double[] _budgetCeiling;
    private static readonly Dictionary<string, double> _budgetBaseline;   // test id -> max magnitude
    private static readonly long[] _deadlineTs;                           // Stopwatch ts; 0 = disarmed
    private static readonly long[] _loopBudget;

    static MutantContext()
    {
        // Acquire-or-create the shared cells. First copy to load creates and publishes
        // them; every later copy aliases. Lock target must be one object ALL copies see:
        // string.Intern returns the single process-wide instance for the literal (and
        // guards against NoStringInterning), so every copy contends on the same monitor.
        const string Key = "Mutator.MutantState.v1";
        var domain = AppDomain.CurrentDomain;
        Dictionary<string, object> cells;
        lock (string.Intern(Key))
        {
            if (domain.GetData(Key) is Dictionary<string, object> existing)
            {
                cells = existing;
            }
            else
            {
                cells = new Dictionary<string, object>
                {
                    ["ActiveId"] = new int[1],
                    ["HostActive"] = new bool[1],
                    ["Recording"] = new bool[1],
                    ["Gate"] = new object(),
                    ["Coverage"] = new Dictionary<int, HashSet<string>>(),
                    ["CurrentTest"] = new AsyncLocal<string?>(),
                    ["Resolver"] = new Func<string?>?[1],
                    ["BudgetCeiling"] = new double[1],
                    ["BudgetBaseline"] = new Dictionary<string, double>(),
                    ["DeadlineTs"] = new long[1],
                    ["LoopBudget"] = new long[] { 1_000_000 },
                };
                // SELF-HOSTING (cold) process: no host is in-process to set ActiveId, so
                // the cells' creator seeds it from the env var the orchestrator passed.
                // Idempotent across copies — every copy reads the same variable.
                if (int.TryParse(Environment.GetEnvironmentVariable("MUTANT_ACTIVE_ID"), out var id))
                {
                    ((int[])cells["ActiveId"])[0] = id;
                }

                domain.SetData(Key, cells);
            }
        }
        _activeId = (int[])cells["ActiveId"];
        _hostActive = (bool[])cells["HostActive"];
        _recording = (bool[])cells["Recording"];
        _gate = cells["Gate"];
        _coverage = (Dictionary<int, HashSet<string>>)cells["Coverage"];
        _currentTest = (AsyncLocal<string?>)cells["CurrentTest"];
        _resolver = (Func<string?>?[])cells["Resolver"];
        _budgetCeiling = (double[])cells["BudgetCeiling"];
        _budgetBaseline = (Dictionary<string, double>)cells["BudgetBaseline"];
        _deadlineTs = (long[])cells["DeadlineTs"];
        _loopBudget = (long[])cells["LoopBudget"];
    }

    /// <summary>0 = original behaviour; otherwise the active mutant id.</summary>
    public static int ActiveId
    {
        get => _activeId[0]; set => _activeId[0] = value;
    }

    /// <summary>
    /// True when a mutation-testing host is orchestrating this process (set by the
    /// warm workers at startup; the cold subprocess signals via <c>MUTANT_ACTIVE_ID</c>
    /// instead). Lets user-authored test hooks (via <c>Mutator.MutationTesting</c>)
    /// stay inert under a normal test run.
    /// </summary>
    public static bool HostActive
    {
        get => _hostActive[0]; set => _hostActive[0] = value;
    }

    /// <summary>Whether we are recording coverage (only during the baseline pass).</summary>
    public static bool Recording
    {
        get => _recording[0]; set => _recording[0] = value;
    }

    /// <summary>
    /// The test currently executing on this async flow. Set by the host around each
    /// invocation (or by a before-test hook) so coverage hits can be attributed even
    /// when tests run in parallel (AsyncLocal isolates concurrent tests).
    /// </summary>
    public static AsyncLocal<string?> CurrentTest => _currentTest;

    /// <summary>
    /// Optional host-supplied resolver for the currently-running test id, read
    /// at Hit time. Lets a framework that exposes an ambient test context
    /// (e.g. xUnit.v3 <c>TestContext.Current</c>) attribute coverage without a
    /// before-test hook. Takes precedence over <see cref="CurrentTest"/>.
    /// </summary>
    public static Func<string?>? CurrentTestResolver
    {
        get => _resolver[0]; set => _resolver[0] = value;
    }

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
        return _activeId[0];
    }

    /// <summary>Called from woven code at every mutation point. MUST NOT throw —
    /// it runs inside instrumented user code, so any exception here would corrupt
    /// that code's behaviour and fail tests spuriously (e.g. a host resolver that
    /// throws when the ambient test context is unavailable on a pooled thread).</summary>
    // Per-thread dedup memo (direct-mapped by mutant id): a schema inside a hot loop
    // hits the SAME (mutant, test) thousands of times per pass, and taking the global
    // _gate for each one convoys the instrumented code against the test thread — on
    // Brighter that slowed the message pump enough to fail ~48 timing-window baseline
    // tests. Attribution stays exact (the resolver still runs per hit); only the
    // already-recorded lock round-trip is elided. Mutant ids start at 1, so the
    // arrays' 0-default can never alias a real id.
    [ThreadStatic] private static int[]? _memoIds;
    [ThreadStatic] private static string?[]? _memoTests;

    public static void Hit(int mutantId)
    {
        if (!_recording[0])
        {
            return;
        }
        // Per-test id from the resolver (xUnit.v3) or an AsyncLocal hook (TUnit);
        // otherwise a process sentinel so coverage still records "exercised".
        var test = ResolveTest();
        var ids = _memoIds ??= new int[256];
        var tests = _memoTests ??= new string?[256];
        int slot = mutantId & 255;
        if (ids[slot] == mutantId && string.Equals(tests[slot], test))
        {
            return;   // this (mutant, test) pair is already in the coverage map
        }

        lock (_gate)
        {
            if (!_coverage.TryGetValue(mutantId, out var set))
            {
                _coverage[mutantId] = set = new();
            }

            set.Add(test);
        }
        ids[slot] = mutantId;
        tests[slot] = test;
    }

    // Never throws — attribution is best-effort (the resolver can fail on a pooled
    // or non-test thread), and neither coverage nor the time guard may perturb the
    // code they observe.
    private static string ResolveTest()
    {
        try
        {
            return _resolver[0]?.Invoke() ?? _currentTest.Value ?? "*";
        }
        catch { return "*"; }
    }

    public static IReadOnlyDictionary<int, HashSet<string>> Coverage
    {
        get
        {
            lock (_gate)
            {
                return _coverage.ToDictionary(k => k.Key, v => new HashSet<string>(v.Value));
            }
        }
    }

    public static void ClearCoverage()
    {
        lock (_gate)
        {
            _coverage.Clear();
        }
    }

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
    public static double BudgetCeiling
    {
        get => _budgetCeiling[0]; set => _budgetCeiling[0] = value;
    }

    /// <summary>The generic extensibility point. A test-side adapter reports the magnitude
    /// of an operation the code under test is about to perform. While recording, learns the
    /// per-test baseline; during a mutant run, throws if the magnitude exceeds the armed
    /// ceiling — a cooperative in-process kill (no orchestrator hard-kill + respawn).</summary>
    public static void Report(double magnitude)
    {
        if (_recording[0])
        {
            var test = ResolveTest();
            lock (_gate)
            {
                if (!_budgetBaseline.TryGetValue(test, out var cur) || magnitude > cur)
                {
                    _budgetBaseline[test] = magnitude;
                }
            }
            return;
        }
        var ceiling = _budgetCeiling[0];
        if (ceiling > 0 && magnitude > ceiling)
        {
            throw new MutationBudgetException();
        }
    }

    /// <summary>Snapshot of the per-test max magnitude learned in the recording pass, for
    /// the host to serialise into per-mutant ceilings.</summary>
    public static IReadOnlyDictionary<string, double> BudgetBaseline()
    {
        lock (_gate)
        {
            return new Dictionary<string, double>(_budgetBaseline);
        }
    }

    // ---- Loop guard ------------------------------------------------------
    // The transpiler injects a per-call iteration counter at every loop
    // back-edge and calls LoopStep with it. A mutant that turns a loop
    // infinite trips the budget and throws, so the test fails (mutant killed)
    // without killing the host process.
    public static long LoopBudget
    {
        get => _loopBudget[0]; set => _loopBudget[0] = value;
    }

    public static void LoopStep(long counter)
    {
        // Guards exist to kill runaway MUTANTS; with no mutant active (baseline,
        // coverage, plain test runs of an instrumented assembly) they must be free
        // AND inert — on Brighter, unconditional guards failed 49 baseline tests
        // (deep pipelines tripping the stack probe, swallowed by dispatch catch-alls).
        if (_activeId[0] == 0)
        {
            return;
        }

        if (counter > _loopBudget[0])
        {
            throw new MutationLoopException();
        }
        // Cheap wall-clock checkpoint (see Checkpoint). Only every 1024th iteration,
        // so the per-iteration cost stays a single mask+compare; the Stopwatch read
        // is amortised. Catches a mutant that iterates slowly-but-forever (each pass
        // cheap, but the loop as a whole blows the time budget) which the iteration
        // count alone would not — it stays under LoopBudget for a long time.
        if ((counter & 1023) == 0)
        {
            Checkpoint();
        }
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
    public static void ArmDeadline(int budgetMs) =>
        _deadlineTs[0] = budgetMs <= 0
            ? 0
            : Stopwatch.GetTimestamp() + (long)(budgetMs * (Stopwatch.Frequency / 1000.0));

    public static void DisarmDeadline() => _deadlineTs[0] = 0;

    public static void Checkpoint()
    {
        var d = _deadlineTs[0];
        if (d != 0 && Stopwatch.GetTimestamp() > d)
        {
            throw new MutationTimeoutException();
        }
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
        if (_activeId[0] == 0)
        {
            return;   // see LoopStep — guards only protect runs with a live mutant
        }

        Checkpoint();
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
    }
}

/// <summary>Thrown by the injected loop guard when a mutant runs a loop past
/// the iteration budget. Surfaces as a failing test = killed (timeout). NOTE: exception
/// types are per-copy (unlike the state cells) — that's fine, because nothing catches
/// them by type across an assembly boundary; they only need to FAIL the running test.</summary>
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
