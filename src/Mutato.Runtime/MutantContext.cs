// This file is INJECTED as source into arbitrary target compilations, so it compiles at the
// oldest language version a target may pin: C# 7.3, the SDK default for netstandard2.0 and
// .NET Framework. The project pins that LangVersion so a newer feature fails here first.
// No file-scoped namespace, nullable annotations, `??=`, `is not`, property patterns or
// target-typed `new()`; explicit usings, since a target may not enable implicit ones.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace Mutato
{
    /// <summary>
    /// Process-global state that the woven mutation points talk to. There is exactly one
    /// active mutant at a time (<see cref="ActiveId"/>); coverage records, per test, which
    /// mutation points executed.
    ///
    /// STATE CELLS: this type's statics hold no state of their own — all mutable state lives
    /// in corlib-typed cells (int[1], bool[1], Dictionary, AsyncLocal, a delegate box)
    /// acquired once, in the static ctor, from the process-global AppDomain data store.
    /// Why: this type is COPIED, not shared. csc-mutato injects this source into the target
    /// assembly; the opt-in test hooks (Mutato.Testing) bind to a Mutato.Runtime.dll; the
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
        private static readonly Dictionary<int, HashSet<string>> _coverage; // mutantId -> test ids
        private static readonly int[] _coverageEpoch; // bumped by ClearCoverage
        private static readonly AsyncLocal<string> _currentTest;
        private static readonly Func<string>[] _resolver; // box: delegate slot
        private static readonly double[] _envelopeCeiling;
        private static readonly Dictionary<string, double> _envelopeBaseline; // test id -> max declared size
        private static readonly long[] _deadlineTs; // Stopwatch ts; 0 = disarmed
        private static readonly CancellationTokenSource[] _deadlineCts; // box: per-mutant deadline token
        private static readonly long[] _loopBudget;
        private static readonly bool[] _seenOnly;
        private static readonly bool[][] _seen; // box: mutantId -> already recorded, SeenOnly passes only
        private static readonly string[] _runningTest; // box: the test a serial host is running, process-wide
        private static readonly int[] _guardFired; // MutationTimeoutException throws, process-wide
        private static readonly int[] _testGen; // bumped by TestChanged; never reused, so a stale stamp never matches
        private static readonly int[][] _genMemo; // box: mutantId -> generation it was recorded in; null = off
        private static readonly bool[] _reached; // the active mutant's own IsActive ran since the host's last BeginReach
        private static readonly HashSet<string>[] _reachTests; // box: the tests it ran in; null = not tracked
        private static readonly int[] _reachHits; // its hits since BeginReach, counted up to ReachHitCap
        private static readonly long[] _mutantTicks; // the active mutant's code running, for the spin watch
        private static readonly int[] _typeInitActive; // type initializers running now, process-wide
        // ... on this async flow: work a type initializer starts and waits for (Task.Run, Parallel.For) runs under it too
        private static readonly AsyncLocal<int> _typeInitDepth;
        private static readonly bool[][] _typeInitMarked; // box: mutantId -> TypeInit already recorded this pass
        private static readonly Dictionary<int, HashSet<string>> _infected; // screened mutantId -> tests it was infected in
        private static readonly bool[][] _screenSeen; // box: mutantId -> its screen ran in the coverage pass
        private static readonly int[][] _screenOpen; // box: mutantId -> short-circuit evaluations entered, not finished

        static MutantContext()
        {
            // Acquire-or-create the shared cells. First copy to load creates and publishes
            // them; every later copy aliases. Lock target must be one object ALL copies see:
            // string.Intern returns the single process-wide instance for the literal (and
            // guards against NoStringInterning), so every copy contends on the same monitor.
            const string Key = "Mutato.MutantState.v2";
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
                        ["CoverageEpoch"] = new int[1],
                        ["CurrentTest"] = new AsyncLocal<string>(),
                        ["Resolver"] = new Func<string>[1],
                        ["EnvelopeCeiling"] = new double[1],
                        ["EnvelopeBaseline"] = new Dictionary<string, double>(),
                        ["DeadlineTs"] = new long[1],
                        ["DeadlineCts"] = new CancellationTokenSource[1],
                        ["LoopBudget"] = new long[] { 1_000_000 },
                    };
                    // SELF-HOSTING (cold) process: no host is in-process to set ActiveId, so
                    // the cells' creator seeds it from the env var the orchestrator passed.
                    // Idempotent across copies — every copy reads the same variable.
                    if (int.TryParse(Environment.GetEnvironmentVariable("MUTANT_ACTIVE_ID"), out var id))
                    {
                        ((int[])cells["ActiveId"])[0] = id;
                        // Cold deadline: no host calls ArmDeadline in a one-shot subprocess, so
                        // arm it here from the budget the orchestrator passed — this is what
                        // makes the woven checkpoints AND MutationTesting.CancellationToken
                        // live in cold runs. Directly against the cells (the static fields are
                        // not assigned yet at this point in the cctor).
                        if (int.TryParse(
                                Environment.GetEnvironmentVariable("MUTANT_DEADLINE_MS"),
                                out var deadlineMs) && deadlineMs > 0)
                        {
                            var cts = new CancellationTokenSource();
                            cts.CancelAfter(deadlineMs);
                            ((CancellationTokenSource[])cells["DeadlineCts"])[0] = cts;
                            ((long[])cells["DeadlineTs"])[0] =
                                Stopwatch.GetTimestamp() + (long)(deadlineMs * (Stopwatch.Frequency / 1000.0));
                        }
                    }

                    domain.SetData(Key, cells);
                }

                // Added without bumping the key: a Mutato.Testing copy from an older build may have
                // created the cells, and these two matter only to the copies a host drives.
                if (!cells.ContainsKey("SeenOnly"))
                {
                    cells["SeenOnly"] = new bool[1];
                    cells["Seen"] = new bool[1][];
                }

                if (!cells.ContainsKey("RunningTest"))
                {
                    cells["RunningTest"] = new string[1];
                }

                if (!cells.ContainsKey("GuardFired"))
                {
                    cells["GuardFired"] = new int[1];
                }

                if (!cells.ContainsKey("TestGen"))
                {
                    cells["TestGen"] = new int[1];
                    cells["GenMemo"] = new int[1][];
                }

                if (!cells.ContainsKey("Reached"))
                {
                    cells["Reached"] = new bool[1];
                    cells["ReachTests"] = new HashSet<string>[1];
                    cells["ReachHits"] = new int[1];
                }

                if (!cells.ContainsKey("MutantTicks"))
                {
                    cells["MutantTicks"] = new long[1];
                }

                if (!cells.ContainsKey("Infected"))
                {
                    cells["Infected"] = new Dictionary<int, HashSet<string>>();
                    cells["ScreenSeen"] = new bool[1][];
                    cells["ScreenOpen"] = new int[1][];
                }

                if (!cells.ContainsKey("TypeInitActive"))
                {
                    cells["TypeInitActive"] = new int[1];
                    cells["TypeInitFlow"] = new AsyncLocal<int>();
                    cells["TypeInitMarked"] = new bool[1][];
                }
            }
            _activeId = (int[])cells["ActiveId"];
            _hostActive = (bool[])cells["HostActive"];
            _recording = (bool[])cells["Recording"];
            _gate = cells["Gate"];
            _coverage = (Dictionary<int, HashSet<string>>)cells["Coverage"];
            _coverageEpoch = (int[])cells["CoverageEpoch"];
            _currentTest = (AsyncLocal<string>)cells["CurrentTest"];
            _resolver = (Func<string>[])cells["Resolver"];
            _envelopeCeiling = (double[])cells["EnvelopeCeiling"];
            _envelopeBaseline = (Dictionary<string, double>)cells["EnvelopeBaseline"];
            _deadlineTs = (long[])cells["DeadlineTs"];
            _deadlineCts = (CancellationTokenSource[])cells["DeadlineCts"];
            _loopBudget = (long[])cells["LoopBudget"];
            _seenOnly = (bool[])cells["SeenOnly"];
            _seen = (bool[][])cells["Seen"];
            _runningTest = (string[])cells["RunningTest"];
            _guardFired = (int[])cells["GuardFired"];
            _testGen = (int[])cells["TestGen"];
            _genMemo = (int[][])cells["GenMemo"];
            _reached = (bool[])cells["Reached"];
            _reachTests = (HashSet<string>[])cells["ReachTests"];
            _reachHits = (int[])cells["ReachHits"];
            _mutantTicks = (long[])cells["MutantTicks"];
            _typeInitActive = (int[])cells["TypeInitActive"];
            _typeInitDepth = (AsyncLocal<int>)cells["TypeInitFlow"];
            _typeInitMarked = (bool[][])cells["TypeInitMarked"];
            _infected = (Dictionary<int, HashSet<string>>)cells["Infected"];
            _screenSeen = (bool[][])cells["ScreenSeen"];
            _screenOpen = (int[][])cells["ScreenOpen"];
            _idBase = ReadIdBase();
        }

        /// <summary>0 = original behaviour; otherwise the active mutant id.</summary>
        public static int ActiveId
        {
            get => _activeId[0]; set => _activeId[0] = value;
        }

        /// <summary>
        /// True when a mutation-testing host is orchestrating this process (set by the
        /// warm workers at startup; the cold subprocess signals via <c>MUTANT_ACTIVE_ID</c>
        /// instead). Lets user-authored test hooks (via <c>Mutato.MutationTesting</c>)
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

        /// <summary>Record only WHICH mutants run, not which test ran them: the second unmutated pass
        /// needs no more, and attributing every hit is most of what that pass costs on a hot suite.</summary>
        public static bool SeenOnly
        {
            get => _seenOnly[0]; set => _seenOnly[0] = value;
        }

        /// <summary>
        /// The test currently executing on this async flow. Set by the host around each
        /// invocation (or by a before-test hook) so coverage hits can be attributed even
        /// when tests run in parallel (AsyncLocal isolates concurrent tests).
        /// </summary>
        public static AsyncLocal<string> CurrentTest => _currentTest;

        /// <summary>
        /// The test running now, for the whole process: set only by a host that runs one test at a
        /// time, around each one. A hit that <see cref="CurrentTest"/> can't attribute, because the
        /// code runs where the test's async flow doesn't reach (a pool thread under
        /// <c>ExecutionContext.SuppressFlow</c>, a timer), belongs to this test. It is recorded
        /// with <see cref="OffFlow"/> beside it, so the orchestrator can tell the two apart. Null
        /// between tests, and on hosts that run tests side by side, where it would be a guess.
        /// </summary>
        public static string RunningTest
        {
            get => Volatile.Read(ref _runningTest[0]); set => Volatile.Write(ref _runningTest[0], value);
        }

        /// <summary>Recorded beside a test id that came from <see cref="RunningTest"/> rather than
        /// the test's own flow. Not a test id.</summary>
        public const string OffFlow = "~";

        /// <summary>Recorded beside the tests of a mutant the coverage pass saw run under a type initializer. Not
        /// a test id.</summary>
        public const string TypeInit = "^";

        /// <summary>
        /// Called by a host whose test id is the same on every thread (VSTest's serial executor keeps it
        /// in a static) each time that id changes: when a test starts and when it ends. Between two calls
        /// every hit would resolve to the same test, so once a mutant is recorded, <see cref="Hit"/> skips
        /// resolving the test at all and compares one int. That is most of the coverage pass on a
        /// byte-level loop. A host whose test id lives on the test's async flow (TUnit, xUnit v3,
        /// MTP) must not call it: hits there are attributed one by one. <see cref="ClearCoverage"/> turns
        /// it off until the host's next call.
        /// </summary>
        public static void TestChanged()
        {
            // After the id is published, so a hit that reads this generation resolves this test or a later one.
            NextGeneration();

            // The memo is published only after the generation has moved off 0; until then hits take the
            // per-thread path.
            if (_genMemo[0] == null)
            {
                lock (_gate)
                {
                    if (_genMemo[0] == null)
                    {
                        _genMemo[0] = new int[1024];
                    }
                }
            }
        }

        /// <summary>
        /// Optional host-supplied resolver for the currently-running test id, read
        /// at Hit time. Lets a framework that exposes an ambient test context
        /// (e.g. xUnit.v3 <c>TestContext.Current</c>) attribute coverage without a
        /// before-test hook. Takes precedence over <see cref="CurrentTest"/>.
        /// </summary>
        public static Func<string> CurrentTestResolver
        {
            get => _resolver[0]; set => _resolver[0] = value;
        }

        /// <summary>
        /// Called from SOURCE-rewritten schemata (the csc-wrapper front-end) at each
        /// mutation point: records coverage for the mutant and says whether it is the active one,
        /// which the ternary chain selects on — i.e. <c>IsActive(id) ? mutated : original</c>.
        /// Folds Hit + the active-id check into one call so the rewrite is a pure expression
        /// (no statement, no lambda/closure — safe around ref structs and spans).
        /// <paramref name="mutantId"/> is the id the front-end wove, local to this assembly; what is recorded and
        /// compared is the run's global id, this assembly's base plus it (ADR 0002).
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System
            .Runtime
            .CompilerServices
            .MethodImplOptions
            .AggressiveInlining)]
        public static bool IsActive(int mutantId)
        {
            var idBase = _idBase;
            if (idBase == UnknownIdBase)
            {
                ThrowUnknownIdBase();
            }

            var id = mutantId + idBase;
            // Tested here as well as in Hit, so a run that isn't recording never calls it.
            if (_recording[0])
            {
                Hit(id);
            }
            if (_activeId[0] != id)
            {
                return false;
            }

            Reach();
            return true;
        }

        // Throws, with the reason: see IdBaseOf.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void ThrowUnknownIdBase()
        {
            IdBaseOf(Environment.GetEnvironmentVariable(IdBasesVariable), OwnAssembly());
        }

        // ---- Reach of the active mutant ----------------------------------------------------
        // A warm survivor is only a survivor if its covering tests ran its code. They reached it in the coverage pass,
        // but a warm worker can have cached what that code builds (a pattern cache, a lazily built table, a memo filled
        // under an earlier mutant), so this time the tests pass without running it at all. A host clears these before
        // each mutant's run and reads them after, so it can tell an untested pass from a survivor.

        /// <summary>Hits past this many in one run aren't attributed to tests: a point that hot is no cache's
        /// construction, and resolving the test on every pass of a hot loop would slow the run it observes.</summary>
        public const int ReachHitCap = 1 << 16;

        /// <summary>Clears what <see cref="ActiveReached"/> and <see cref="ReachedTests"/> report, for the mutant about to
        /// run. <paramref name="perTest"/> also records which tests ran its point.</summary>
        public static void BeginReach(bool perTest)
        {
            lock (_gate)
            {
                _reachHits[0] = 0;
                _reachTests[0] = perTest ? new HashSet<string>() : null;
                Volatile.Write(ref _reached[0], false);
            }
        }

        /// <summary>True once the active mutant's own mutation point has run since <see cref="BeginReach"/>.</summary>
        public static bool ActiveReached => Volatile.Read(ref _reached[0]);

        /// <summary>The tests the active mutant's point ran in since <see cref="BeginReach"/> asked for them; null when
        /// it didn't. Once the point has run <see cref="ReachHitCap"/> times (<see cref="ReachCapped"/>), the tests it ran
        /// in after that go unrecorded, so the set is only some of them.</summary>
        public static HashSet<string> ReachedTests()
        {
            lock (_gate)
            {
                var tests = _reachTests[0];
                return tests == null ? null : new HashSet<string>(tests);
            }
        }

        /// <summary>How often the active mutant's own code has run in this process, never reset: one tick each time
        /// its point runs, and one every 64th pass of a woven loop while a mutant is active. Counted without a lock, so a
        /// few ticks on threads racing each other can be lost: it is read as a rate, how fast the mutant's code is
        /// running, which tells a mutant that spins from a lane busy with the suite's own threads.</summary>
        public static long MutantTicks => Volatile.Read(ref _mutantTicks[0]);

        /// <summary>True once the active mutant's point has run <see cref="ReachHitCap"/> times since
        /// <see cref="BeginReach"/>: <see cref="ReachedTests"/> may miss tests it ran in after that.</summary>
        public static bool ReachCapped => Volatile.Read(ref _reachHits[0]) >= ReachHitCap;

        // Out of line, so IsActive stays small at every other point. Read before the write: the point can sit in a hot
        // loop, and a store on every pass would bounce the cache line between the threads running it. The tick is the
        // one store every pass makes.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void Reach()
        {
            _mutantTicks[0]++;
            if (!_reached[0])
            {
                Volatile.Write(ref _reached[0], true);
            }

            if (_reachTests[0] == null || Volatile.Read(ref _reachHits[0]) >= ReachHitCap)
            {
                return;
            }

            var test = ResolveTest(out _);
            lock (_gate)
            {
                var tests = _reachTests[0];
                if (tests != null && _reachHits[0] < ReachHitCap)
                {
                    _reachHits[0]++;
                    tests.Add(test);
                }
            }
        }

        /// <summary>The variable that gives each instrumented assembly of a run its id base, as
        /// <c>Name:base|Name:base</c> by assembly name (ADR 0002).</summary>
        public const string IdBasesVariable = "MUTATO_ID_BASES";

        // Each front-end numbers a target's mutants from its own start, so its compiled output doesn't depend on which
        // other targets share the run. The run gives each target a base that keeps their ranges apart, because every
        // copy of this type shares one active id and one memo (the cells above). Read in the static constructor, so IsActive
        // reads a field of its own type and pays no initialization check; a map that doesn't name this copy's assembly
        // leaves the sentinel, and only IsActive acts on it: the host's and the hooks' copies never call IsActive, and aren't in it.
        private const int UnknownIdBase = int.MinValue;
        private static readonly int _idBase;

        private static string OwnAssembly() => typeof(MutantContext).Assembly.GetName().Name;

        private static int ReadIdBase()
        {
            try
            {
                return IdBaseOf(Environment.GetEnvironmentVariable(IdBasesVariable), OwnAssembly());
            }
            catch (InvalidOperationException)
            {
                return UnknownIdBase;
            }
        }

        /// <summary>
        /// The base <paramref name="map"/> (<see cref="IdBasesVariable"/>) gives <paramref name="assembly"/>: 0 with no
        /// map, as outside a run. A map that doesn't name the assembly throws, and IsActive throws it again at every mutant
        /// of the assembly, failing every test that reaches one: its mutants came from a build the run didn't make (a
        /// target an earlier run instrumented), and scoring them under some other target's ids would activate both at
        /// once.
        /// </summary>
        public static int IdBaseOf(string map, string assembly)
        {
            if (string.IsNullOrEmpty(map))
            {
                return 0;
            }

            foreach (var entry in map.Split('|'))
            {
                var colon = entry.LastIndexOf(':');
                int idBase;
                if (colon > 0 && string.Equals(entry.Substring(0, colon), assembly, StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(entry.Substring(colon + 1), System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out idBase))
                {
                    return idBase;
                }
            }

            throw new InvalidOperationException(
                "mutato: " + assembly + " carries mutants this run didn't instrument (" + IdBasesVariable
                + " has no base for it). An earlier run instrumented it; rebuild it, or delete its obj/mutato.");
        }

        /// <summary>Called from woven code at every mutation point. MUST NOT throw —
        /// it runs inside instrumented user code, so any exception here would corrupt
        /// that code's behaviour and fail tests spuriously (e.g. a host resolver that
        /// throws when the ambient test context is unavailable on a pooled thread).</summary>
        // Per-thread dedup memo (indexed by mutant id, grown on demand): a schema inside a hot loop
        // hits the SAME (mutant, test) thousands of times per pass, and taking the global
        // _gate for each one convoys the instrumented code against the test thread, enough to
        // fail timing-sensitive tests. Attribution stays exact (the resolver still runs per hit); only the
        // already-recorded lock round-trip is elided. One slot per mutant id, not a direct-mapped cache:
        // a hot loop over more schemata than the cache has slots would take the lock on nearly every hit.
        // A null test slot means "not seen" (ResolveTest never returns null). A host that signals its
        // test boundaries (TestChanged) bypasses this memo for the cheaper per-generation one (_genMemo).
        [ThreadStatic]
        private static string[] _memoTests;
        // The memo says a pair is in the coverage map, which stops being true when the map is cleared.
        // A second pass reaching the same test on the same thread would otherwise record nothing, and
        // the first-touch scan would read everything that test covers as running only once.
        [ThreadStatic]
        private static bool[] _memoOffFlow;
        [ThreadStatic]
        private static int _memoEpoch;
        // A power of two above the initial 1,024 slots, so doubling lands on it exactly.
        private const int MemoCap = 1 << 18;

        public static void Hit(int mutantId)
        {
            if (!_recording[0])
            {
                return;
            }

            if (_seenOnly[0])
            {
                MarkSeen(mutantId);
                return;
            }

            // One int read while no type initializer runs, which is nearly always.
            if (Volatile.Read(ref _typeInitActive[0]) != 0)
            {
                MarkIfInTypeInit(mutantId);
            }

            // A host that signals its test boundaries (TestChanged): already recorded in this test, done.
            // The array before the generation, so an array from before a clear is only compared against a
            // generation newer than anything stamped into it.
            var gens = _genMemo[0];
            if (gens != null)
            {
                var gen = Volatile.Read(ref _testGen[0]);
                if ((uint)mutantId < (uint)gens.Length && gens[mutantId] == gen)
                {
                    return;
                }

                HitOncePerTest(mutantId, gen);
                return;
            }

            // Per-test id from the resolver (xUnit.v3) or an AsyncLocal hook (TUnit);
            // otherwise a process sentinel so coverage still records "exercised".
            var test = ResolveTest(out var offFlow);
            var tests = _memoTests ?? (_memoTests = new string[1024]);
            var offs = _memoOffFlow ?? (_memoOffFlow = new bool[1024]);
            var epoch = Volatile.Read(ref _coverageEpoch[0]);
            if (_memoEpoch != epoch)
            {
                Array.Clear(tests, 0, tests.Length);
                Array.Clear(offs, 0, offs.Length);
                _memoEpoch = epoch;
            }

            // Ids outside the memo's range (none in practice: the largest run seen has ~19k mutants)
            // skip the memo and take the lock, so the memo never grows without bound and an odd id
            // can't index out of range: Hit must not throw.
            bool memo = (uint)mutantId < MemoCap;
            if (memo && mutantId >= tests.Length)
            {
                int size = tests.Length;
                while (size <= mutantId)
                {
                    size *= 2;
                }

                Array.Resize(ref tests, size);
                Array.Resize(ref offs, size);
                _memoTests = tests;
                _memoOffFlow = offs;
            }

            if (memo && string.Equals(tests[mutantId], test) && offs[mutantId] == offFlow)
            {
                return; // this (mutant, test) pair is already in the coverage map
            }

            lock (_gate)
            {
                Record(mutantId, test, offFlow);
            }
            if (memo)
            {
                tests[mutantId] = test;
                offs[mutantId] = offFlow;
            }
        }

        // Never 0: an unstamped slot holds 0, so a live generation of 0 would read as "recorded".
        private static void NextGeneration()
        {
            if (Interlocked.Increment(ref _testGen[0]) == 0)
            {
                Interlocked.Increment(ref _testGen[0]);
            }
        }

        // The first hit of a mutant in a generation: resolve, record, and stamp the generation, unless the
        // test changed (or the coverage was cleared) meanwhile, when what was resolved may not be its test.
        private static void HitOncePerTest(int mutantId, int gen)
        {
            var test = ResolveTest(out var offFlow);
            lock (_gate)
            {
                Record(mutantId, test, offFlow);
                var gens = _genMemo[0];
                if (gens != null && (uint)mutantId < MemoCap && Volatile.Read(ref _testGen[0]) == gen)
                {
                    if (mutantId >= gens.Length)
                    {
                        int size = gens.Length;
                        while (size <= mutantId)
                        {
                            size *= 2;
                        }

                        Array.Resize(ref gens, size);
                        _genMemo[0] = gens;
                    }
                    gens[mutantId] = gen;
                }
            }
        }

        // Caller holds _gate.
        private static void Record(int mutantId, string test, bool offFlow)
        {
            if (!_coverage.TryGetValue(mutantId, out var set))
            {
                _coverage[mutantId] = set = new HashSet<string>();
            }

            set.Add(test);
            if (offFlow)
            {
                set.Add(OffFlow);
            }
        }

        // A hit on a type initializer's async flow while it runs, on its own thread or in work it started and waits
        // for, marks the mutant TypeInit: a static field's value built there is kept for the process, so every later test
        // reads what this code built without running it, and isn't credited with it. Work that outlives the initializer
        // keeps the flow's depth but is marked only while some initializer runs. Once per mutant and pass; the hit then
        // records its test as any other does.
        private static void MarkIfInTypeInit(int mutantId)
        {
            try
            {
                if (_typeInitDepth.Value == 0)
                {
                    return;
                }

                var marked = _typeInitMarked[0];
                if (marked != null && (uint)mutantId < (uint)marked.Length && marked[mutantId])
                {
                    return;
                }

                lock (_gate)
                {
                    // An id past the memo's range (none in practice) skips the marks, as Hit skips its memo, and takes
                    // the lock on every hit under an initializer instead.
                    if ((uint)mutantId < MemoCap)
                    {
                        marked = _typeInitMarked[0];
                        if (marked == null || mutantId >= marked.Length)
                        {
                            Array.Resize(ref marked, Math.Max(1024, mutantId * 2));
                            _typeInitMarked[0] = marked;
                        }

                        if (marked[mutantId])
                        {
                            return;
                        }

                        marked[mutantId] = true;
                    }

                    if (!_coverage.TryGetValue(mutantId, out var set))
                    {
                        _coverage[mutantId] = set = new HashSet<string>();
                    }

                    set.Add(TypeInit);
                }
            }
            catch
            {
                // Hit must not throw.
            }
        }

        /// <summary>
        /// Runs a static field or property initializer of the target as part of its type's initialization:
        /// csc-mutato wraps each one in this call, so a mutant hit while it runs is marked <see cref="TypeInit"/>.
        /// </summary>
        public static T RunTypeInit<T>(Func<T> init)
        {
            EnterTypeInit();
            try
            {
                return init();
            }
            finally
            {
                ExitTypeInit();
            }
        }

        /// <summary>Opens a static constructor body of the target; csc-mutato closes it with
        /// <see cref="ExitTypeInit"/> in a <c>finally</c>.</summary>
        public static void EnterTypeInit()
        {
            _typeInitDepth.Value = _typeInitDepth.Value + 1;
            Interlocked.Increment(ref _typeInitActive[0]);
        }

        /// <summary>Closes what <see cref="EnterTypeInit"/> opened.</summary>
        public static void ExitTypeInit()
        {
            Interlocked.Decrement(ref _typeInitActive[0]);
            _typeInitDepth.Value = _typeInitDepth.Value - 1;
        }

        private static void MarkSeen(int mutantId)
        {
            var seen = _seen[0];
            if (seen != null && mutantId < seen.Length && seen[mutantId])
            {
                return;
            }

            lock (_gate)
            {
                seen = _seen[0];
                if (seen == null || mutantId >= seen.Length)
                {
                    Array.Resize(ref seen, Math.Max(1024, mutantId * 2));
                    _seen[0] = seen;
                }

                if (!seen[mutantId])
                {
                    seen[mutantId] = true;
                    _coverage[mutantId] = new HashSet<string> { "seen" };
                }
            }
        }

        // Never throws — attribution is best-effort (the resolver can fail on a pooled
        // or non-test thread), and neither coverage nor the time guard may perturb the
        // code they observe.
        private static string ResolveTest(out bool offFlow)
        {
            offFlow = false;
            try
            {
                var resolver = _resolver[0];
                var test = (resolver != null ? resolver() : null) ?? _currentTest.Value;
                if (test != null)
                {
                    return test;
                }

                var running = Volatile.Read(ref _runningTest[0]);
                if (running != null)
                {
                    offFlow = true;
                    return running;
                }

                return "*";
            }
            catch
            {
                return "*";
            }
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
                _infected.Clear();
                _screenSeen[0] = null;
                _screenOpen[0] = null;
                Interlocked.Increment(ref _coverageEpoch[0]);
                _seen[0] = null;
                _typeInitMarked[0] = null;
                _genMemo[0] = null;
                // A hit that read the old array before the null still compares against the generation:
                // move it past every stamp in that array.
                NextGeneration();
            }
        }

        // ---- Infection screen (spike) ------------------------------------------------------
        // A screened site binds its operands once, and while the coverage pass runs (no mutant active), works out each
        // of its mutants' values beside the original's. A mutant whose value never differs from the original's in any
        // test leaves every execution as it was, so no test can kill it; one that differs and still survives was seen by
        // no assertion. Only built by csc-mutato with MUTATO_SCREEN set.

        /// <summary>Recorded beside the tests of a screened mutant when infection was assumed rather than seen: a
        /// short-circuit swap that would evaluate an operand the original skips. Not a test id.</summary>
        public const string Assumed = "?";

        /// <summary>True while the coverage pass records which tests reach each mutant, with no mutant active.</summary>
        public static bool Screening => _recording[0] && !_seenOnly[0] && _activeId[0] == 0;

        public static T Screen<A, T>(int firstId, A a, Func<A, T> orig, Func<A, T> m1)
        {
            return Screen(firstId, a, orig, m1, null, null);
        }

        public static T Screen<A, T>(int firstId, A a, Func<A, T> orig, Func<A, T> m1, Func<A, T> m2)
        {
            return Screen(firstId, a, orig, m1, m2, null);
        }

        // The original runs here too, so a site whose original throws is judged as well: a mutant that returns, or
        // throws something else, is infected there. The original's exception then goes on as it would have.
        public static T Screen<A, T>(int firstId, A a, Func<A, T> orig, Func<A, T> m1, Func<A, T> m2, Func<A, T> m3)
        {
            T value = default(T);
            Exception error = null;
            try
            {
                value = orig(a);
            }
            catch (Exception e)
            {
                error = e;
            }

            Judge(firstId, value, error, a, m1);
            if (m2 != null)
            {
                Judge(firstId + 1, value, error, a, m2);
            }

            if (m3 != null)
            {
                Judge(firstId + 2, value, error, a, m3);
            }

            if (error != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            }

            return value;
        }

        public static T Screen<A, B, T>(int firstId, A a, B b, Func<A, B, T> orig, Func<A, B, T> m1)
        {
            return Screen(firstId, a, b, orig, m1, null, null);
        }

        public static T Screen<A, B, T>(int firstId, A a, B b, Func<A, B, T> orig, Func<A, B, T> m1,
            Func<A, B, T> m2)
        {
            return Screen(firstId, a, b, orig, m1, m2, null);
        }

        public static T Screen<A, B, T>(int firstId, A a, B b, Func<A, B, T> orig, Func<A, B, T> m1,
            Func<A, B, T> m2, Func<A, B, T> m3)
        {
            T value = default(T);
            Exception error = null;
            try
            {
                value = orig(a, b);
            }
            catch (Exception e)
            {
                error = e;
            }

            Judge(firstId, value, error, a, b, m1);
            if (m2 != null)
            {
                Judge(firstId + 1, value, error, a, b, m2);
            }

            if (m3 != null)
            {
                Judge(firstId + 2, value, error, a, b, m3);
            }

            if (error != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            }

            return value;
        }

        // Allocates nothing: the coverage pass runs suites that assert a warm path doesn't allocate.
        private static void Judge<A, T>(int id, T value, Exception error, A a, Func<A, T> m)
        {
            bool infected;
            try
            {
                var v = m(a);
                infected = error != null || !Same<T>.Equal(value, v);
            }
            catch (Exception e)
            {
                infected = error == null || e.GetType() != error.GetType();
            }

            Infect(id, infected, false);
        }

        private static void Judge<A, B, T>(int id, T value, Exception error, A a, B b, Func<A, B, T> m)
        {
            bool infected;
            try
            {
                var v = m(a, b);
                infected = error != null || !Same<T>.Equal(value, v);
            }
            catch (Exception e)
            {
                infected = error == null || e.GetType() != error.GetType();
            }

            Infect(id, infected, false);
        }

        /// <summary>Called just before a short-circuit site evaluates the operand its mutant skips. That operand may
        /// throw, which the mutant would not: an evaluation that never reaches <see cref="ScreenValue"/> leaves its
        /// mutant counted infected. Always true.</summary>
        public static bool ScreenEnter(int id)
        {
            try
            {
                var global = id + _idBase;
                if ((uint)global < MemoCap)
                {
                    lock (_gate)
                    {
                        var counts = _screenOpen[0];
                        if (counts == null || global >= counts.Length)
                        {
                            Array.Resize(ref counts, Math.Max(1024, global * 2));
                            _screenOpen[0] = counts;
                        }

                        counts[global]++;
                    }
                }
            }
            catch
            {
                // Screening must not change what the code under test does.
            }

            return true;
        }

        /// <summary>A short-circuit swap whose mutant value is known without evaluating anything the original skips:
        /// <c>a &amp;&amp; b</c> with <c>a</c> true is <c>b</c>, and its <c>a || b</c> is true.</summary>
        public static bool ScreenValue(int id, bool orig, bool mutant)
        {
            try
            {
                var global = id + _idBase;
                if ((uint)global < MemoCap)
                {
                    lock (_gate)
                    {
                        var counts = _screenOpen[0];
                        if (counts != null && global < counts.Length)
                        {
                            counts[global]--;
                        }
                    }
                }
            }
            catch
            {
                // Screening must not change what the code under test does.
            }

            Infect(id, orig != mutant, false);
            return orig;
        }

        /// <summary>A short-circuit swap whose mutant would evaluate the operand the original skipped: counted infected.
        /// </summary>
        public static bool ScreenAssumed(int id, bool orig)
        {
            Infect(id, true, true);
            return orig;
        }

        // The same value to every reader: NaN is NaN whatever its payload, but -0.0 is not 0.0 (1 / x tells them apart),
        // and 1.0m is not 1.00m (ToString does). Picked once per type, so comparing boxes nothing.
        private static class Same<T>
        {
            public static readonly Func<T, T, bool> Equal = Pick();

            private static Func<T, T, bool> Pick()
            {
                if (typeof(T) == typeof(double))
                {
                    return (Func<T, T, bool>)(object)new Func<double, double, bool>(SameDouble);
                }

                if (typeof(T) == typeof(float))
                {
                    return (Func<T, T, bool>)(object)new Func<float, float, bool>((x, y) => SameDouble(x, y));
                }

                if (typeof(T) == typeof(decimal))
                {
                    return (Func<T, T, bool>)(object)new Func<decimal, decimal, bool>(SameDecimal);
                }

                return EqualityComparer<T>.Default.Equals;
            }
        }

        private static bool SameDouble(double x, double y)
        {
            return double.IsNaN(x)
                ? double.IsNaN(y)
                : BitConverter.DoubleToInt64Bits(x) == BitConverter.DoubleToInt64Bits(y);
        }

        private static bool SameDecimal(decimal x, decimal y)
        {
            return x == y && x.ToString(System.Globalization.CultureInfo.InvariantCulture)
                == y.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        [ThreadStatic]
        private static string[] _infectMemo;
        [ThreadStatic]
        private static int _infectMemoEpoch;

        // Must not throw: it runs inside the code under test.
        private static void Infect(int localId, bool infected, bool assumed)
        {
            try
            {
                var id = localId + _idBase;
                if ((uint)id >= MemoCap)
                {
                    return;
                }

                var seen = _screenSeen[0];
                if (seen == null || id >= seen.Length || !seen[id])
                {
                    lock (_gate)
                    {
                        seen = _screenSeen[0];
                        if (seen == null || id >= seen.Length)
                        {
                            Array.Resize(ref seen, Math.Max(1024, id * 2));
                            _screenSeen[0] = seen;
                        }

                        seen[id] = true;
                    }
                }

                if (!infected)
                {
                    return;
                }

                var test = ResolveTest(out _);
                var memo = _infectMemo ?? (_infectMemo = new string[1024]);
                var epoch = Volatile.Read(ref _coverageEpoch[0]);
                if (_infectMemoEpoch != epoch)
                {
                    Array.Clear(memo, 0, memo.Length);
                    _infectMemoEpoch = epoch;
                }

                if (id >= memo.Length)
                {
                    int size = memo.Length;
                    while (size <= id)
                    {
                        size *= 2;
                    }

                    Array.Resize(ref memo, size);
                    _infectMemo = memo;
                }

                if (!assumed && string.Equals(memo[id], test))
                {
                    return;
                }

                lock (_gate)
                {
                    if (!_infected.TryGetValue(id, out var set))
                    {
                        _infected[id] = set = new HashSet<string>();
                    }

                    set.Add(test);
                    if (assumed)
                    {
                        set.Add(Assumed);
                    }
                }

                if (!assumed)
                {
                    memo[id] = test;
                }
            }
            catch
            {
                // Screening must not change what the code under test does.
            }
        }

        /// <summary>Every mutant whose screen ran, with the tests it was infected in: an empty set means never infected.
        /// </summary>
        public static IReadOnlyDictionary<int, HashSet<string>> Infection
        {
            get
            {
                lock (_gate)
                {
                    var result = new Dictionary<int, HashSet<string>>();
                    var seen = _screenSeen[0];
                    if (seen != null)
                    {
                        for (int id = 0; id < seen.Length; id++)
                        {
                            if (seen[id])
                            {
                                HashSet<string> tests;
                                result[id] = _infected.TryGetValue(id, out tests)
                                    ? new HashSet<string>(tests)
                                    : new HashSet<string>();
                                var open = _screenOpen[0];
                                if (open != null && id < open.Length && open[id] != 0)
                                {
                                    result[id].Add(Assumed);
                                }
                            }
                        }
                    }

                    return result;
                }
            }
        }

        // ---- Cooperative envelope guard (generic extensibility point) ----------
        // A test-side ADAPTER declares the SIZE of an operation the code under test is about
        // to perform via DeclareOperationSize(size). The runtime does NOT know what the size
        // measures — a delay length, a retry count, an allocation — only that during the
        // recording (coverage) pass it should learn each test's operating ENVELOPE (the
        // largest size the test legitimately declares; a per-test high-water mark, NOT a
        // cumulative budget), and during a mutant run it should throw if a single declaration
        // lands outside the armed per-mutant ceiling (k× that envelope). This deliberately
        // knows nothing of TimeProvider: the TimeProvider adapter lives in Mutato.Testing and
        // simply translates a delay into a size and declares it. That keeps this runtime
        // domain-free and lets any future adapter (allocations, retries, I/O) reuse the same
        // seam. The win it buys: a mutant that inflates an operation is killed AT THE REQUEST,
        // before it ever blocks — which cancellation cannot do (a native wait ignores a token,
        // but it never starts if the adapter throws here first).

        /// <summary>Per-mutant ceiling for declared operation sizes, set by the host before
        /// each run. &lt;= 0 disables the check (no adapter installed, or the recording pass).</summary>
        public static double EnvelopeCeiling
        {
            get => _envelopeCeiling[0]; set => _envelopeCeiling[0] = value;
        }

        /// <summary>The generic extensibility point. A test-side adapter declares the size of
        /// an operation the code under test is about to perform. While recording, stretches the
        /// per-test envelope; during a mutant run, throws if the declaration exceeds the armed
        /// ceiling — a cooperative in-process kill (no orchestrator hard-kill + respawn).</summary>
        public static void DeclareOperationSize(double size)
        {
            if (_recording[0])
            {
                var test = ResolveTest(out _);
                lock (_gate)
                {
                    if (!_envelopeBaseline.TryGetValue(test, out var cur) || size > cur)
                    {
                        _envelopeBaseline[test] = size;
                    }
                }
                return;
            }
            var ceiling = _envelopeCeiling[0];
            if (ceiling > 0 && size > ceiling)
            {
                throw new MutationEnvelopeException();
            }
        }

        /// <summary>Snapshot of the per-test envelope (max declared size) learned in the
        /// recording pass, for the host to serialise into per-mutant ceilings.</summary>
        public static IReadOnlyDictionary<string, double> EnvelopeBaseline()
        {
            lock (_gate)
            {
                return new Dictionary<string, double>(_envelopeBaseline);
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

            if ((counter & 63) == 0)
            {
                _mutantTicks[0]++;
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
        public static void ArmDeadline(int budgetMs)
        {
            // Under the GuardFired lock, as DisarmDeadline is: a guard counts a firing only while
            // its own deadline is the armed one (CountFired), so neither may move mid-count.
            lock (_guardFired)
            {
                if (budgetMs <= 0)
                {
                    _deadlineTs[0] = 0;
                    return;
                }
                // The deadline is also surfaced as a CancellationToken (DeadlineToken). Within a run
                // (armed, not yet disarmed) every arm moves the SAME source: the poison's
                // ArmDeadline(1) must fire the token in-flight tests captured, and a guard counts only
                // against the armed source. Once fired, it stays fired for the run. A fresh arm (the
                // next run) gets a fresh source, so a token captured by a previous run can never fire
                // into this one.
                //
                // A source is never disposed: guards read it and then its token with no lock, on a
                // test's thread or a flow an earlier run left behind. Disposed, its token throws in
                // the target's code, and a registration made while it is disposed mid-cancel is
                // dropped, so the guard never wakes. The old one's timer is stopped instead.
                var deadline = Stopwatch.GetTimestamp() + (long)(budgetMs * (Stopwatch.Frequency / 1000.0));
                var live = _deadlineCts[0];
                if (_deadlineTs[0] != 0 && live != null)
                {
                    if (live.IsCancellationRequested)
                    {
                        deadline = Math.Min(deadline, _deadlineTs[0]);
                    }
                    else
                    {
                        live.CancelAfter(budgetMs);
                    }
                }
                else
                {
                    if (live != null)
                    {
                        live.CancelAfter(Timeout.Infinite);
                    }

                    var cts = new CancellationTokenSource();
                    cts.CancelAfter(budgetMs);
                    _deadlineCts[0] = cts;
                }

                _deadlineTs[0] = deadline;
            }
        }

        public static void DisarmDeadline()
        {
            lock (_guardFired)
            {
                _deadlineTs[0] = 0;
            }
        }

        /// <summary>
        /// The per-mutant deadline as a <see cref="CancellationToken"/> — cancelled when the
        /// armed budget elapses (or the run is poisoned by the watchdog / first-failure bail).
        /// <see cref="CancellationToken.None"/> when no deadline is armed (baseline, coverage,
        /// normal test runs), so flowing it into waits is inert outside mutant runs. Unlike the
        /// woven checkpoints (which need the code to keep progressing), cancelling the wait
        /// itself reaches a mutant BLOCKED in a single await. Read it at point of use — a fresh
        /// source is armed per mutant, so never cache it across tests.
        /// </summary>
        public static CancellationToken DeadlineToken
        {
            get
            {
                if (_deadlineTs[0] == 0)
                {
                    return default(CancellationToken);
                }

                var cts = _deadlineCts[0];
                return cts != null ? cts.Token : default(CancellationToken);
            }
        }

        public static void Checkpoint()
        {
            var d = _deadlineTs[0];
            if (d != 0 && Stopwatch.GetTimestamp() > d)
            {
                CountFired(null);
                throw new MutationTimeoutException();
            }
        }

        /// <summary>How many times a woven guard (a checkpoint or an await guard) has thrown
        /// <see cref="MutationTimeoutException"/> in this process, each counted only while its
        /// deadline was the armed one. The host reads it before and after a run: a run in which a
        /// guard fired is a timeout whatever its tests then report, because a test may catch the
        /// exception and pass.</summary>
        public static int GuardFiredCount => Volatile.Read(ref _guardFired[0]);

        // Count a guard throw for the run that owns it: only while a deadline is armed and, for an
        // await guard, only if that deadline is still the one it captured (owner). A checkpoint
        // (owner null) read the deadline before taking the lock, so it counts only if the armed
        // deadline has expired too: a checkpoint that saw an earlier run's deadline can't charge a
        // run armed since, whose deadline is still ahead. A guard of an earlier run that fires late
        // (its queued Fire, a leaked chain) changes nothing, and since DisarmDeadline takes the
        // same lock, no count for a run can land after its disarm, where the next run's
        // before-snapshot would see it.
        private static void CountFired(CancellationTokenSource owner)
        {
            lock (_guardFired)
            {
                if (_deadlineTs[0] != 0 && (owner == null
                    ? Stopwatch.GetTimestamp() > _deadlineTs[0]
                    : ReferenceEquals(owner, _deadlineCts[0])))
                {
                    _guardFired[0]++;
                }
            }
        }

        // ---- Await guard ------------------------------------------------
        // The weaver rewrites `await x` (x a Task, Task<T>, ValueTask or ValueTask<T>) in target
        // code to `await MutantContext.Guard(x)`, keeping any `.ConfigureAwait(..)` on the result,
        // and wraps the receiver of `t.GetAwaiter().GetResult()`, `t.Wait()` and `t.Result` on a
        // Task in GuardSync (below). A mutant that leaves a task forever incomplete (a TCS it never
        // sets, a delay it inflated) then parks its state machine on the guard, not the task: when
        // the deadline token fires (total budget, overstay watchdog, first-failure bail) the guard
        // completes with MutationTimeoutException and the chain unwinds in-process, so the worker
        // needs no hard kill and respawn. Inert unless a mutant is active and a deadline armed:
        // it hands back the very task it was given, so baseline and coverage runs are untouched.

        public static System.Threading.Tasks.Task Guard(System.Threading.Tasks.Task task)
        {
            var cts = _deadlineCts[0];
            if (_activeId[0] == 0 || _deadlineTs[0] == 0 || task.IsCompleted || cts == null)
            {
                return task;
            }

            return GuardCore(task, cts);
        }

        public static System.Threading.Tasks.Task<T> Guard<T>(System.Threading.Tasks.Task<T> task)
        {
            var cts = _deadlineCts[0];
            if (_activeId[0] == 0 || _deadlineTs[0] == 0 || task.IsCompleted || cts == null)
            {
                return task;
            }

            return GuardCore(task, cts);
        }

        // ValueTask is in the BCL from netcoreapp2.1 / netstandard2.1; the weaver emits these two
        // only for a target whose parse options carry the same symbols (SchemataRewriter.AwaitGuard).
#if NETCOREAPP2_1_OR_GREATER || NETSTANDARD2_1_OR_GREATER
    public static System.Threading.Tasks.ValueTask Guard(System.Threading.Tasks.ValueTask task)
    {
        var cts = _deadlineCts[0];
        if (_activeId[0] == 0 || _deadlineTs[0] == 0 || task.IsCompleted || cts == null)
        {
            return task;
        }

        return new System.Threading.Tasks.ValueTask(GuardCore(task.AsTask(), cts));
    }

    public static System.Threading.Tasks.ValueTask<T> Guard<T>(System.Threading.Tasks.ValueTask<T> task)
    {
        var cts = _deadlineCts[0];
        if (_activeId[0] == 0 || _deadlineTs[0] == 0 || task.IsCompleted || cts == null)
        {
            return task;
        }

        return new System.Threading.Tasks.ValueTask<T>(GuardCore(task.AsTask(), cts));
    }
#endif

        // Sync waits (`t.Wait()`, `t.Result`, `t.GetAwaiter().GetResult()`) go through GuardSync,
        // not Guard. It blocks on the task ITSELF with the deadline token, then hands back the very
        // task, so the caller's own wait returns at once with the task's own outcome: `.Wait()` and
        // `.Result` still throw AggregateException over a TaskCanceledException where a promise
        // would carry the bare OperationCanceledException. A task still queued to run
        // (WaitingToRun) is left to the bare wait, which may run it inline on this thread (a
        // child on an exclusive or single-threaded scheduler would otherwise wait for a thread
        // the waiter holds), and Wait(token) never inlines. Only promise-style tasks (a TCS, an
        // async method, a delay), which nothing can inline, are guarded; they are what a mutant
        // leaves forever incomplete.
        public static System.Threading.Tasks.Task GuardSync(System.Threading.Tasks.Task task)
        {
            WaitGuarded(task);
            return task;
        }

        public static System.Threading.Tasks.Task<T> GuardSync<T>(System.Threading.Tasks.Task<T> task)
        {
            WaitGuarded(task);
            return task;
        }

        private static void WaitGuarded(System.Threading.Tasks.Task task)
        {
            var cts = _deadlineCts[0];
            if (_activeId[0] == 0 || _deadlineTs[0] == 0 || task.IsCompleted || cts == null
                || task.Status == System.Threading.Tasks.TaskStatus.WaitingToRun)
            {
                return;
            }

            try
            {
                task.Wait(cts.Token);
            }
            catch (OperationCanceledException)
            {
                // The deadline's token, not the task (whose own cancellation is an
                // AggregateException). If the task got there too, the caller sees its outcome.
                if (!task.IsCompleted)
                {
                    CountFired(cts);
                    throw new MutationTimeoutException();
                }
            }
            catch (AggregateException)
            {
                // The task's own fault or cancellation: the caller's wait rethrows it as it was.
            }
        }

        // One promise per guarded wait, completed INLINE by whichever comes first: the task (its
        // result, fault or cancellation copied as-is) or the deadline (MutationTimeoutException).
        // No async method and no ConfigureAwait hop: a continuation on the promise runs where it
        // would have run on the task.
        private static System.Threading.Tasks.Task GuardCore(System.Threading.Tasks.Task task,
            CancellationTokenSource owner) =>
            new GuardPromise<bool>(task, owner).Task;

        private static System.Threading.Tasks.Task<T> GuardCore<T>(System.Threading.Tasks.Task<T> task,
            CancellationTokenSource owner) =>
            new GuardPromise<T>(task, owner).Task;

        private sealed class GuardPromise<T> : System.Threading.Tasks.TaskCompletionSource<T>
        {
            private readonly CancellationTokenSource _owner;
            private readonly System.Threading.Tasks.Task _source;
            private readonly CancellationTokenRegistration _deadline;
            private int _won; // 0 open, 1 the task completed it, 2 the deadline did

            public GuardPromise(System.Threading.Tasks.Task task, CancellationTokenSource owner)
            {
                _owner = owner;
                _source = task;
                _deadline = owner.Token.Register(s => ((GuardPromise<T>)s).Fire(), this);
                // Cancellable by the deadline: once it fires (and Fire completes the promise), the
                // forwarding continuation is removed from the task, so a task that never completes (a
                // cached TCS) doesn't collect one continuation and promise per guarded wait.
                task.ContinueWith((t, s) => ((GuardPromise<T>)s).Complete(t), this, owner.Token,
                    System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously,
                    System.Threading.Tasks.TaskScheduler.Default);
            }

            // The deadline fires inside CancellationTokenSource.Cancel, on the watchdog's thread or
            // the budget timer's: unwind the chain on a pool thread instead, so a continuation that
            // then blocks can never hold up the watchdog's exit. Only a firing guard pays this hop.
            private void Fire() =>
                ThreadPool.QueueUserWorkItem(s =>
                {
                    var p = (GuardPromise<T>)s;
                    // A task that completed before the deadline keeps its outcome: its forwarding
                    // continuation may have been queued (a source that runs continuations
                    // asynchronously) and then cancelled by this same deadline, so forward it here.
                    if (p._source.IsCompleted)
                    {
                        p.Complete(p._source);
                        return;
                    }

                    // Claim the win first, so a task that completes at the deadline stays a
                    // success and the count never moves for a deadline that lost. Then count,
                    // before the awaiting chain resumes inline inside TrySetException: the host
                    // may read the count as soon as that chain has unwound.
                    if (Interlocked.CompareExchange(ref p._won, 2, 0) != 0)
                    {
                        return;
                    }

                    CountFired(p._owner);
                    p.TrySetException(new MutationTimeoutException());
                }, this);

            private void Complete(System.Threading.Tasks.Task t)
            {
                if (Interlocked.CompareExchange(ref _won, 1, 0) != 0)
                {
                    return; // the deadline won
                }

                _deadline.Dispose();
                if (t.IsFaulted)
                {
                    TrySetException(t.Exception.InnerExceptions);
                }
                else if (t.IsCanceled)
                {
                    // The task's own OperationCanceledException, the very object, so `await` throws
                    // what it threw on the bare task: TrySetCanceled would make a new
                    // TaskCanceledException, and code that checks which exception it got (timeout
                    // and caller-cancellation tests) would see a mutant that isn't there. The
                    // promise reads as faulted rather than cancelled, but only the guarded `await`
                    // ever sees it, and an OCE escaping an async method still cancels it.
                    try
                    {
                        t.GetAwaiter().GetResult();
                        TrySetCanceled();
                    }
                    catch (Exception e)
                    {
                        TrySetException(e);
                    }
                }
                else
                {
                    TrySetResult(t is System.Threading.Tasks.Task<T> typed ? typed.Result : default(T));
                }
            }
        }

        // ---- Recursion guard -------------------------------------------------
        // Injected at every woven method's ENTRY. A mutant that breaks a recursion
        // base case would recurse unboundedly -> StackOverflowException, which is
        // UNCATCHABLE and kills the whole (warm) host. The guard throws a CATCHABLE
        // MutationStackException before the real overflow instead -> the test fails = mutant
        // killed, host survives. It measures the live stack, so — unlike a depth counter — there
        // is nothing to reset and no leak on exception unwinding.
        //
        // Its line sits PAST the runtime's. RuntimeHelpers.EnsureSufficientExecutionStack
        // throws InsufficientExecutionStackException with a fixed reserve left on the thread (128 KB
        // on 64-bit CoreCLR, 64 KB on 32-bit). Libraries call it to guard their own recursion,
        // and their tests expect that exception. Were the guard to throw at the
        // same line, a mutant that removes the library's call would hide behind the guard's
        // identical exception and survive; were it to throw its own type there, it would preempt
        // the library's check and falsely kill every mutant those tests cover. So the guard lets a
        // thread go a quarter of the reserve past the runtime's line, where only code that has lost
        // its own check gets to, and throws there, with ~80 KB still left to unwind on.
        //
        // The guard throws there only when it has watched the descent cross that band in guarded steps
        // of at most an eighth of the reserve (16 KB): a library check that fires at least once per
        // quarter of the reserve then always gets in first. A wider step gets the runtime's exception.
        //
        // The line is found per thread, without an OS call: the guard tracks the lowest stack
        // position at which the runtime's check passed, and the first time it fails just below
        // that mark, the runtime's line is there. A thread that first reaches the guard already
        // past it (deep in unwoven code), whose stack is too small for the reserve to be the full one,
        // or that runs on a runtime whose reserve isn't confirmed (only CoreCLR's is), keeps the
        // runtime's own exception.
        //
        // The guard never lets a woven entry past its own line: one there throws, its own exception
        // or the runtime's. So the least stack left at a woven entry that goes on is the reserve less
        // the margin and less one step (80 KB on 64-bit, against the 128 KB the runtime's line
        // leaves); only unwoven code below that entry can use more, and the same code on the same
        // stack would overflow without the guard too.
        //
        // The cost per call is one stack-address probe and one compare; the runtime's check runs
        // only when the thread reaches a new low, and only calls below the runtime's line take the
        // slow path that watches the band.
        //
        // The deadline checkpoint is paced like LoopStep's: every 64th call on a thread.
        // The clock read is most of the cost of a tiny hot helper (a bit-flag getter),
        // and the run is still stopped within 64 calls of its deadline.
        // The counter is per thread: a shared one bounces its cache line between cores and
        // costs more than the clock read under parallel tests. The stack probe stays on every call, since a skipped
        // probe could let 63 frames past the limit.
        [ThreadStatic]
        private static int _guardTick;

        // The stack position below which GuardStack leaves its fast path: before the runtime's line
        // is found, the lowest position at which the runtime's check passed; after, that line, or
        // Unwinding while the guard's own exception unwinds. 0 until the thread's first guarded
        // call. Positions are comparable on one thread only.
        [ThreadStatic]
        private static long _stackMark;

        // The position of the thread's first guarded call: near its top, so how much stack the
        // thread has at least.
        [ThreadStatic]
        private static long _stackTop;

        // The runtime's line has been found on this thread: _stackMark is that line, and
        // _stackFloor the guard's own, a quarter of the reserve below it.
        [ThreadStatic]
        private static bool _stackPastLine;

        [ThreadStatic]
        private static long _stackFloor;

        // The runtime's line, kept while _stackMark is parked at Unwinding.
        [ThreadStatic]
        private static long _stackLine;

        // _stackMark while the guard's own exception unwinds on this thread, so every guarded call takes the
        // slow path until one is back above the guard's line. A finally or catch runs as deep as the throw, and a
        // guarded call there, with no watched step leading to it, would otherwise get the runtime's exception, which
        // replaces the guard's in flight: a test expecting the library's own exception then passes. The guard already
        // judged this descent; it holds to that.
        private const long Unwinding = long.MaxValue;

        // The run that parked the mark: its mutant, test generation and test. Only that run's calls are held to its unwind; a
        // later run on the same thread (a pool thread, the next mutant) whose first guarded call is already past the
        // line meets the guard as usual.
        [ThreadStatic]
        private static int _unwindingId;

        [ThreadStatic]
        private static int _unwindingGen;

        // And its test, as ResolveTest names it: a host that runs several cases under one mutant without moving the
        // generation (TUnit's direct host) still names each one. A finally in the unwind runs in the same test.
        [ThreadStatic]
        private static string _unwindingTest;

        // The last guarded call below the runtime's line, and its _guardTick: the guard throws its
        // own exception only one small step past that call, so it has seen the band above its line
        // being crossed, where a library's own check gets to fire first.
        [ThreadStatic]
        private static long _bandSp;

        [ThreadStatic]
        private static int _bandTick;

        // The runtime's reserve below its line (64-bit: 128 KB). The guard throws a quarter of it
        // past that line, and finds the line only within an eighth of it (one recursion step).
        private static readonly long StackReserve = IntPtr.Size * 16 * 1024;

        public static void GuardStack()
        {
            if (_activeId[0] == 0)
            {
                return; // see LoopStep — guards only protect runs with a live mutant
            }

            // unchecked: this source compiles into the target, which may build checked, and a
            // long-lived warm thread can pass int.MaxValue calls. The low six bits wrap cleanly.
            if ((unchecked(++_guardTick) & 63) == 0)
            {
                Checkpoint();
            }

            // The address of a local is the stack position: the stack grows down on every platform
            // .NET runs on. Unsafe.ByteOffset takes it without an unsafe context, which a target may
            // not allow.
            byte here = 0;
#if NET5_0_OR_GREATER
            long sp = (long)System.Runtime.CompilerServices.Unsafe.ByteOffset(
                ref System.Runtime.CompilerServices.Unsafe.NullRef<byte>(), ref here);
#else
            // An older target (netstandard2.0, .NET Framework) has no Unsafe to compile against, so
            // it is bound at run time; where it isn't there, the guard keeps the runtime's line.
            StackOffset probe = StackProbe.Offset;
            if (probe == null)
            {
                System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
                return;
            }

            long sp = (long)probe(ref StackProbe.Origin[0], ref here);
#endif
            long mark = _stackMark;
            if (mark == 0 || sp < mark)
            {
                StackBelowMark(sp);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void StackBelowMark(long sp)
        {
            if (_stackPastLine)
            {
                BelowRuntimeLine(sp);
                return;
            }

            long mark = _stackMark;
            if (mark == 0)
            {
                _stackTop = sp;
            }

            try
            {
                System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
                _stackMark = sp; // a new low the runtime passed
                return;
            }
            catch (InsufficientExecutionStackException) when (FoundRuntimeLine(mark, sp)) { }

            // Just past the runtime's line, with its full reserve below. Throw once here, where the
            // runtime would have, so the throw path is compiled before it is needed deeper down.
            try
            {
                throw new MutationStackException();
            }
            catch (MutationStackException) { }

            _stackPastLine = true;
            _stackMark = sp;
            _stackLine = sp;
            _stackFloor = sp - StackReserve / 4;
            _bandSp = sp;
            _bandTick = _guardTick;
        }

        // Past the runtime's line, on a thread that has found it. In the band down to the guard's own
        // line, nothing throws: a library's own check fires there. Past it, the guard throws its own
        // exception only when the previous guarded call on the thread was in the band and one small
        // step up, so the descent went through the band in guarded steps. A step it didn't see (a wide
        // frame, or a stretch of unwoven code) may have skipped a library check that would have fired
        // in the band, so it gets the runtime's exception, the one that check would have thrown.
        private static void BelowRuntimeLine(long sp)
        {
            if (_stackMark == Unwinding)
            {
                if (sp < _stackFloor && _unwindingId == _activeId[0]
                    && _unwindingGen == Volatile.Read(ref _testGen[0])
                    && string.Equals(_unwindingTest, ResolveTest(out _), StringComparison.Ordinal))
                {
                    throw new MutationStackException();
                }

                // Back above the guard's line, or another run's call: the descent the guard judged is over.
                _stackMark = _stackLine;
                if (sp >= _stackLine)
                {
                    return;
                }
            }

            int tick = _guardTick;
            if (sp >= _stackFloor)
            {
                // Only positions in the band are recorded: a call past the guard's line, caught there,
                // must not count as the step that led into it.
                _bandSp = sp;
                _bandTick = tick;
                return;
            }

            if (unchecked(tick - _bandTick) == 1 && _bandSp - sp <= StackReserve / 8)
            {
                _stackMark = Unwinding;
                _unwindingId = _activeId[0];
                _unwindingGen = Volatile.Read(ref _testGen[0]);
                _unwindingTest = ResolveTest(out _);
                throw new MutationStackException();
            }

            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        }

        // The runtime's check failed at sp: is its line just above, where it passed last, with the
        // full reserve below? Otherwise the runtime's exception goes on, as it always did.
        private static bool FoundRuntimeLine(long mark, long sp) =>
            mark != 0
            && mark - sp <= StackReserve / 8
            // A thread with no more stack than the reserve has its line at half its stack instead,
            // so its line is at most half the reserve below its top (and sp is within an eighth of it).
            && _stackTop - sp > StackReserve * 5 / 8
            && ReserveIsCoreClrs();

        // The reserve is confirmed only for CoreCLR, whose Thread::SetStackLimits keeps 128 KB below the
        // line on 64-bit and 64 KB on 32-bit (MinExecutionStackSize), on every OS. .NET Framework's and
        // Mono's are not confirmed, so there the guard keeps the runtime's line.
        // No reflection: this copy compiles into the target, and a library's own IL scan for
        // Type.GetType outside [RequiresUnreferencedCode] reads it as the library's. .NET Framework and
        // classic Mono name their corlib mscorlib; Mono on .NET 5+ shares CoreLib's name but its
        // collectors have one or two generations, not CoreCLR's three. NativeAOT passes both, but a
        // worker is `dotnet exec` with a startup hook (ADR 0003), so mutants never run there.
        private static bool ReserveIsCoreClrs() =>
            typeof(object).Assembly.GetName().Name == "System.Private.CoreLib" && GC.MaxGeneration == 2;

#if !NET5_0_OR_GREATER
        private delegate IntPtr StackOffset(ref byte origin, ref byte target);

        private static class StackProbe
        {
            // Offsets from a pinned array: it never moves, so they order as the addresses do.
            internal static readonly byte[] Origin = new byte[1];
            internal static readonly System.Runtime.InteropServices.GCHandle Pin =
                System
                    .Runtime
                    .InteropServices
                    .GCHandle
                    .Alloc(Origin, System.Runtime.InteropServices.GCHandleType.Pinned);
            internal static readonly StackOffset Offset = Bind();

            private static StackOffset Bind()
            {
                try
                {
                    const string Name = "System.Runtime.CompilerServices.Unsafe";
                    var type = typeof(object).Assembly.GetType(Name, false) ?? Type.GetType(Name + ", " + Name, false);
                    var method = type == null
                        ? null
                        : type.GetMethods().FirstOrDefault(m =>
                            m.Name == "ByteOffset" && m.IsGenericMethodDefinition && m.GetParameters().Length == 2);
                    return method == null
                        ? null
                        : (StackOffset)Delegate.CreateDelegate(
                            typeof(StackOffset),
                            method.MakeGenericMethod(typeof(byte)),
                            false);
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }
#endif
    }

    /// <summary>Thrown by the injected loop guard when a mutant runs a loop past
    /// the iteration budget. Surfaces as a failing test = killed (timeout). NOTE: exception
    /// types are per-copy (unlike the state cells) — that's fine, because nothing catches
    /// them by type across an assembly boundary; they only need to FAIL the running test.</summary>
    public sealed class MutationLoopException : Exception
    {
        public MutationLoopException() : base("Mutation exceeded loop iteration budget (likely an infinite loop).")
        {
        }
    }

    /// <summary>Thrown by the injected recursion guard (<see cref="MutantContext.GuardStack"/>) when a
    /// mutant recurses past the runtime's own stack line (RuntimeHelpers.EnsureSufficientExecutionStack),
    /// before the real overflow would kill the host. Its own type, so a test that expects the
    /// library's InsufficientExecutionStackException fails when a mutant removed the library's check.</summary>
    public sealed class MutationStackException : Exception
    {
        public MutationStackException() : base(
            "Mutation recursed past the runtime's stack limit (likely a broken recursion base case or a removed stack check).")
        {
        }
    }

    /// <summary>Thrown by the deadline checkpoint (<see cref="MutantContext.Checkpoint"/>) when
    /// a slow-but-progressing mutant runs past the armed wall-clock budget. Surfaces as a failing
    /// test = killed, without hanging until the orchestrator's outer timeout hard-kills and
    /// respawns the worker.</summary>
    public sealed class MutationTimeoutException : Exception
    {
        public MutationTimeoutException() : base("Mutation exceeded the cooperative time budget.")
        {
        }
    }

    /// <summary>Thrown by the cooperative envelope guard (<see cref="MutantContext.DeclareOperationSize"/>)
    /// when a test-side adapter declares an operation far outside the envelope the test established
    /// at baseline — e.g. a mutant that inflated a delay/backoff to an absurd value. Catchable =
    /// the test fails = mutant killed, in-process, before the operation ever blocks (so no respawn).</summary>
    public sealed class MutationEnvelopeException : Exception
    {
        public MutationEnvelopeException() : base(
            "Mutation declared an operation far outside the test's baseline envelope (likely an inflated delay/retry/size).")
        {
        }
    }
}
