// Pure simulation models and Mutato engine math for the /walkthrough/ interactive explainer.
// Kept framework- and DOM-free so every calculation and state transition is unit-tested in Node.

// ============================================================================
// Chapter 1: The Lie of 100% Line Coverage
// ============================================================================

/**
 * Evaluates ShippingCalculator.CalculateFee under either the original code (`>=`)
 * or the injected boundary mutant (`>`).
 * @param {number} orderTotal
 * @param {boolean} isMember
 * @param {boolean} mutated
 * @returns {number}
 */
export function calculateShippingFee(orderTotal, isMember, mutated = false) {
  if (isMember) return 0;
  if (mutated ? orderTotal > 50 : orderTotal >= 50) return 0;
  return 7.5;
}

export const COVERAGE_TRAP_TESTS = [
  {
    id: 'member',
    name: 'Member_GetsFreeShipping',
    call: 'CalculateFee(20m, isMember: true)',
    orderTotal: 20,
    isMember: true,
    expected: 0,
    optional: false,
    linesCovered: [1, 2, 3],
  },
  {
    id: 'small',
    name: 'SmallOrder_PaysStandardFee',
    call: 'CalculateFee(25m, isMember: false)',
    orderTotal: 25,
    isMember: false,
    expected: 7.5,
    optional: false,
    linesCovered: [1, 2, 4, 6],
  },
  {
    id: 'big',
    name: 'BigOrder_GetsFreeShipping',
    call: 'CalculateFee(100m, isMember: false)',
    orderTotal: 100,
    isMember: false,
    expected: 0,
    optional: false,
    linesCovered: [1, 2, 4, 5],
  },
  {
    id: 'boundary',
    name: 'Exact50_GetsFreeShipping',
    call: 'CalculateFee(50m, isMember: false)',
    orderTotal: 50,
    isMember: false,
    expected: 0,
    optional: true,
    linesCovered: [1, 2, 4, 5],
  },
];

/**
 * Runs the Chapter 1 coverage trap tests.
 * @param {{ mutated: boolean, includeBoundaryTest: boolean }} opts
 */
export function evaluateCoverageTrap({ mutated, includeBoundaryTest }) {
  const activeTests = COVERAGE_TRAP_TESTS.filter((t) => !t.optional || includeBoundaryTest);
  const results = activeTests.map((t) => {
    const actual = calculateShippingFee(t.orderTotal, t.isMember, mutated);
    const passed = actual === t.expected;
    return { ...t, actual, passed };
  });

  const coveredLines = new Set();
  for (const r of results) {
    for (const line of r.linesCovered) coveredLines.add(line);
  }
  const executableLines = [1, 2, 3, 4, 5, 6];
  const lineCoveragePct = Math.round((coveredLines.size / executableLines.length) * 100);
  const anyFailed = results.some((r) => !r.passed);
  const verdict = !mutated ? 'baseline' : anyFailed ? 'killed' : 'survived';

  return {
    results,
    coveredLines: [...coveredLines].sort((a, b) => a - b),
    lineCoveragePct,
    verdict,
    killer: results.find((r) => !r.passed)?.name ?? null,
  };
}

// ============================================================================
// Chapter 2: One Compile, Many Mutants (Schemata Inspector)
// ============================================================================

export const SCHEMATA_SNIPPETS = {
  shipping: {
    id: 'shipping',
    filename: 'ShippingCalculator.cs',
    blurb: 'Every mutant lives inside one compiled assembly behind a single static integer check.',
    sourceLines: [
      'public static decimal CalculateFee(decimal orderTotal, bool isMember)',
      '{',
      '    if (orderTotal < 0m)',
      '        throw new ArgumentOutOfRangeException(nameof(orderTotal));',
      '    if (isMember)',
      '        return 0m;',
      '    if (orderTotal >= 50m)',
      '        return 0m;',
      '    return 7.50m;',
      '}',
    ],
    mutants: [
      {
        id: 1,
        label: 'M1',
        operator: 'Comparison boundary',
        category: 'Comparison',
        line: 3,
        original: 'orderTotal < 0m',
        replacement: 'orderTotal <= 0m',
        explanation: 'Shifts the negative-order validation boundary so a 0m order throws.',
        schemataLine: 5,
      },
      {
        id: 2,
        label: 'M2',
        operator: 'Boolean negation',
        category: 'Logical',
        line: 5,
        original: 'isMember',
        replacement: '!isMember',
        explanation: 'Inverts the member check so non-members get free shipping instead.',
        schemataLine: 8,
      },
      {
        id: 3,
        label: 'M3',
        operator: 'Comparison boundary',
        category: 'Comparison',
        line: 7,
        original: 'orderTotal >= 50m',
        replacement: 'orderTotal > 50m',
        explanation: 'Drops the equals sign — a classic off-by-one bug at exactly 50m.',
        schemataLine: 11,
      },
      {
        id: 4,
        label: 'M4',
        operator: 'Comparison flip',
        category: 'Comparison',
        line: 7,
        original: 'orderTotal >= 50m',
        replacement: 'orderTotal < 50m',
        explanation: 'Inverts the free-shipping threshold completely.',
        schemataLine: 12,
      },
      {
        id: 5,
        label: 'M5',
        operator: 'Return value',
        category: 'Return',
        line: 9,
        original: '7.50m',
        replacement: '0m',
        explanation: 'Replaces the non-zero return value with default(decimal).',
        schemataLine: 15,
      },
    ],
    schemataLines: [
      { text: '// Calls are emitted as global::Mutato.MutantContext.*, shortened here.', mutantId: null },
      { text: 'public static decimal CalculateFee(decimal orderTotal, bool isMember)', mutantId: null },
      { text: '{', mutantId: null },
      { text: '    MutantContext.GuardStack();', mutantId: 'guard' },
      { text: '    if (MutantContext.IsActive(1) ? (orderTotal <= 0m) : (orderTotal < 0m))', mutantId: 1 },
      { text: '        throw new ArgumentOutOfRangeException(nameof(orderTotal));', mutantId: null },
      { text: '', mutantId: null },
      { text: '    if (MutantContext.IsActive(2) ? (!isMember) : (isMember))', mutantId: 2 },
      { text: '        return 0m;', mutantId: null },
      { text: '', mutantId: null },
      { text: '    if (MutantContext.IsActive(3) ? (orderTotal > 50m)', mutantId: 3 },
      { text: '      : MutantContext.IsActive(4) ? (orderTotal < 50m) : (orderTotal >= 50m))', mutantId: 4 },
      { text: '        return 0m;', mutantId: null },
      { text: '', mutantId: null },
      { text: '    return MutantContext.IsActive(5) ? 0m : 7.50m;', mutantId: 5 },
      { text: '}', mutantId: null },
    ],
  },
  retry: {
    id: 'retry',
    filename: 'RetryLoop.cs',
    blurb: 'A method holding a mutant also gets hazard guards: a recursion guard at entry, an iteration counter in each loop and a guard around each await.',
    sourceLines: [
      'public static async Task<int> PollAsync(Func<Task<bool>> probe, int maxAttempts)',
      '{',
      '    int attempts = 0;',
      '    while (attempts < maxAttempts)',
      '    {',
      '        if (await probe())',
      '            return attempts;',
      '        attempts++;',
      '    }',
      '    return -1;',
      '}',
    ],
    mutants: [
      {
        id: 1,
        label: 'M1',
        operator: 'Comparison boundary',
        category: 'Comparison',
        line: 4,
        original: 'attempts < maxAttempts',
        replacement: 'attempts <= maxAttempts',
        explanation: 'Allows one extra iteration past maxAttempts.',
        schemataLine: 8,
      },
      {
        id: 2,
        label: 'M2',
        operator: 'Postfix increment/decrement',
        category: 'Arithmetic',
        line: 8,
        original: 'attempts++',
        replacement: 'attempts--',
        explanation:
          'Turns the loop into an infinite one. LoopStep throws once the loop passes its iteration budget, so the test fails instead of hanging.',
        schemataLine: 13,
      },
    ],
    schemataLines: [
      { text: '// Calls are emitted as global::Mutato.MutantContext.*, shortened here.', mutantId: null },
      { text: 'public static async Task<int> PollAsync(Func<Task<bool>> probe, int maxAttempts)', mutantId: null },
      { text: '{', mutantId: null },
      { text: '    MutantContext.GuardStack();', mutantId: 'guard' },
      { text: '    int attempts = 0;', mutantId: null },
      { text: '    {', mutantId: null },
      { text: '        long __mut_loop_0 = 0;', mutantId: 'guard' },
      { text: '        while (MutantContext.IsActive(1) ? (attempts <= maxAttempts) : (attempts < maxAttempts))', mutantId: 1 },
      { text: '        {', mutantId: null },
      { text: '            MutantContext.LoopStep(++__mut_loop_0);', mutantId: 'guard' },
      { text: '            if (await MutantContext.Guard(probe()))', mutantId: 'guard' },
      { text: '                return attempts;', mutantId: null },
      { text: '            if (MutantContext.IsActive(2)) { attempts--; } else { attempts++; }', mutantId: 2 },
      { text: '        }', mutantId: null },
      { text: '    }', mutantId: null },
      { text: '    return -1;', mutantId: null },
      { text: '}', mutantId: null },
    ],
  },
};

// ============================================================================
// Chapter 3: The Inverted Scoreboard (Coverage Map + Mutant Execution)
// ============================================================================

export const EXECUTION_TESTS = [
  {
    id: 'T1',
    name: 'Member_GetsFreeShipping',
    shortName: 'Member_Free',
    baselineMs: 12,
    optional: false,
    covers: ['M1', 'M2'],
    kills: ['M2'],
    failureDetail: {
      M2: 'Assert.Equal(0m, actual) failed — got 7.50m (member was charged)',
    },
  },
  {
    id: 'T2',
    name: 'SmallOrder_PaysStandardFee',
    shortName: 'Small_Pays750',
    baselineMs: 18,
    optional: false,
    covers: ['M1', 'M2', 'M3', 'M4', 'M5'],
    kills: ['M2', 'M4', 'M5'],
    failureDetail: {
      M2: 'Assert.Equal(7.50m, actual) failed — got 0m (non-member got free shipping)',
      M4: 'Assert.Equal(7.50m, actual) failed — got 0m (small order matched < 50m)',
      M5: 'Assert.Equal(7.50m, actual) failed — got 0m (standard fee vanished)',
    },
  },
  {
    id: 'T3',
    name: 'BigOrder_GetsFreeShipping',
    shortName: 'Big100_Free',
    baselineMs: 15,
    optional: false,
    covers: ['M1', 'M2', 'M3', 'M4'],
    kills: ['M4'],
    failureDetail: {
      M4: 'Assert.Equal(0m, actual) failed — got 7.50m (100m failed < 50m)',
    },
  },
  {
    id: 'T4',
    name: 'Exact50_GetsFreeShipping',
    shortName: 'Exact50_Free',
    baselineMs: 14,
    optional: true,
    covers: ['M1', 'M2', 'M3', 'M4'],
    kills: ['M3', 'M4'],
    failureDetail: {
      M3: 'Assert.Equal(0m, actual) failed — got 7.50m (50m > 50m is false)',
      M4: 'Assert.Equal(0m, actual) failed — got 7.50m',
    },
  },
  {
    id: 'T5',
    name: 'ZeroAndNegative_Validation',
    shortName: 'Boundary0_Neg',
    baselineMs: 16,
    optional: true,
    covers: ['M1', 'M2', 'M3', 'M4', 'M5', 'M6'],
    kills: ['M1', 'M6'],
    failureDetail: {
      M1: 'Unexpected ArgumentOutOfRangeException on orderTotal = 0m',
      M6: 'Expected ArgumentOutOfRangeException for -5m, but method returned 7.50m',
    },
  },
];

export const EXECUTION_MUTANTS = [
  { id: 'M1', numericId: 1, line: 3, diff: '< 0m → <= 0m', operator: 'Comparison boundary', code: 'orderTotal <= 0m' },
  { id: 'M2', numericId: 2, line: 5, diff: 'isMember → !isMember', operator: 'Boolean negation', code: '!isMember' },
  { id: 'M3', numericId: 3, line: 7, diff: '>= 50m → > 50m', operator: 'Comparison boundary', code: 'orderTotal > 50m' },
  { id: 'M4', numericId: 4, line: 7, diff: '>= 50m → < 50m', operator: 'Comparison flip', code: 'orderTotal < 50m' },
  { id: 'M5', numericId: 5, line: 9, diff: '7.50m → 0m', operator: 'Return value', code: 'return 0m;' },
  { id: 'M6', numericId: 6, line: 4, diff: 'throw … → (removed)', operator: 'Throw removal', code: '/* guard removed */' },
];

/**
 * Returns the active Chapter 3 tests based on which optional tests the user enabled.
 * Shared across suite evaluation and playback so rows and verdicts stay in sync.
 * @param {{ includeExact50?: boolean, includeValidation?: boolean }} opts
 */
export function getActiveExecutionTests({ includeExact50 = false, includeValidation = false } = {}) {
  return EXECUTION_TESTS.filter((t) => {
    if (t.id === 'T4') return includeExact50;
    if (t.id === 'T5') return includeValidation;
    return true;
  });
}

/**
 * Evaluates a single mutant against the active test set, honoring coverage filtering and stop-on-first-kill.
 * @param {string} mutantId
 * @param {{ includeExact50?: boolean, includeValidation?: boolean }} opts
 */
export function evaluateMutantExecution(mutantId, opts = {}) {
  const activeTests = getActiveExecutionTests(opts);

  const coveringTests = activeTests.filter((t) => t.covers.includes(mutantId));
  if (coveringTests.length === 0) {
    return {
      mutantId,
      verdict: 'no-coverage',
      steps: activeTests.map((t) => ({
        testId: t.id,
        testName: t.name,
        shortName: t.shortName,
        baselineMs: t.baselineMs,
        status: 'not-covering',
        detail: 'Does not cover this mutant — skipped',
      })),
      killedBy: null,
      testsRun: 0,
      testsSkipped: activeTests.length,
    };
  }

  let killedBy = null;
  let testsRun = 0;
  const steps = activeTests.map((t) => {
    if (!t.covers.includes(mutantId)) {
      return {
        testId: t.id,
        testName: t.name,
        shortName: t.shortName,
        baselineMs: t.baselineMs,
        status: 'not-covering',
        detail: 'Not in coverage map — skipped',
      };
    }
    if (killedBy) {
      return {
        testId: t.id,
        testName: t.name,
        shortName: t.shortName,
        baselineMs: t.baselineMs,
        status: 'short-circuited',
        detail: `Skipped — already killed by ${killedBy}`,
      };
    }
    testsRun += 1;
    if (t.kills.includes(mutantId)) {
      killedBy = t.shortName;
      return {
        testId: t.id,
        testName: t.name,
        shortName: t.shortName,
        baselineMs: t.baselineMs,
        status: 'failed-kill',
        detail: t.failureDetail[mutantId] ?? 'Assertion failed — mutant caught',
      };
    }
    return {
      testId: t.id,
      testName: t.name,
      shortName: t.shortName,
      baselineMs: t.baselineMs,
      status: 'passed',
      detail: 'Test passed despite the injected bug',
    };
  });

  return {
    mutantId,
    verdict: killedBy ? 'killed' : 'survived',
    steps,
    killedBy,
    testsRun,
    testsSkipped: activeTests.length - testsRun,
  };
}

/**
 * Evaluates the entire 6-mutant suite and computes the mutation score.
 * Mutato's mutation score = killed / (killed + survived + noCoverage).
 * @param {{ includeExact50?: boolean, includeValidation?: boolean }} opts
 */
export function evaluateExecutionSuite(opts = {}) {
  const outcomes = EXECUTION_MUTANTS.map((m) => ({
    mutant: m,
    ...evaluateMutantExecution(m.id, opts),
  }));

  const killed = outcomes.filter((o) => o.verdict === 'killed').length;
  const survived = outcomes.filter((o) => o.verdict === 'survived').length;
  const noCoverage = outcomes.filter((o) => o.verdict === 'no-coverage').length;
  const total = outcomes.length;
  const scorePct = total === 0 ? 100 : Math.round((killed / total) * 100);
  const totalTestsRun = outcomes.reduce((acc, o) => acc + o.testsRun, 0);
  const totalTestsSkipped = outcomes.reduce((acc, o) => acc + o.testsSkipped, 0);

  return { outcomes, killed, survived, noCoverage, total, scorePct, totalTestsRun, totalTestsSkipped };
}

// ============================================================================
// Chapter 4: Warm Lanes vs. Cold One-Shots Scheduler Simulation
// ============================================================================

export const SCHEDULER_MUTANTS = [
  { id: 'M1', route: 'warm', reason: 'Normal method body', coveringTests: 2, warmTicks: 2, coldTicks: 10, verdict: 'killed' },
  { id: 'M2', route: 'warm', reason: 'Normal method body', coveringTests: 3, warmTicks: 3, coldTicks: 10, verdict: 'killed' },
  { id: 'M3', route: 'warm', reason: 'Normal method body', coveringTests: 1, warmTicks: 2, coldTicks: 10, verdict: 'survived' },
  { id: 'M4', route: 'cold', reason: 'Static constructor (.cctor) — runs once per process', coveringTests: 18, warmTicks: 0, coldTicks: 9, coldKind: 'cctor', verdict: 'killed' },
  { id: 'M5', route: 'warm', reason: 'Normal method body', coveringTests: 2, warmTicks: 2, coldTicks: 10, verdict: 'killed' },
  { id: 'M6', route: 'warm-first', reason: 'Type-init hit — tries warm first; escalates to Cold if it survives', coveringTests: 2, warmTicks: 2, coldTicks: 8, warmOutcome: 'survived', verdict: 'killed' },
  { id: 'M7', route: 'warm', reason: 'Normal method body', coveringTests: 4, warmTicks: 4, coldTicks: 10, verdict: 'killed' },
  { id: 'M8', route: 'no-coverage', reason: 'Zero tests reached this span in coverage pass', coveringTests: 0, warmTicks: 0, coldTicks: 0, verdict: 'no-coverage' },
  { id: 'M9', route: 'warm', reason: 'Normal method body', coveringTests: 2, warmTicks: 2, coldTicks: 10, verdict: 'killed' },
  { id: 'M10', route: 'cold', reason: 'First-touch lazy cache (detected by 2nd unmutated pass); Run History names last run’s killer', coveringTests: 18, warmTicks: 0, coldTicks: 7, coldKind: 'known-killer', verdict: 'killed' },
  { id: 'M11', route: 'warm', reason: 'Normal method body', coveringTests: 3, warmTicks: 3, coldTicks: 10, verdict: 'survived' },
  { id: 'M12', route: 'warm', reason: 'Normal method body', coveringTests: 2, warmTicks: 2, coldTicks: 10, verdict: 'killed' },
];

const SUITE_TOTAL_TESTS = 18;
const TICK_MS = 120; // Each simulation tick represents 120 ms of wall time.

/**
 * Creates a fresh deterministic state for the Chapter 4 scheduler simulation.
 * @param {{ laneCount?: number, mode?: 'mutato' | 'all-cold' }} opts
 */
export function createSchedulerSim({ laneCount = 3, mode = 'mutato' } = {}) {
  const clampedLanes = Math.max(1, Math.min(4, laneCount));
  const warmQueue = [];
  const coldQueue = [];
  const completed = [];
  const log = [];

  for (const m of SCHEDULER_MUTANTS) {
    if (mode === 'all-cold') {
      // Unoptimized baseline: no coverage filtering, no warm reuse, no known-killer shortcut.
      const baselineTicks = m.coldTicks > 0 ? m.coldTicks : 10;
      coldQueue.push({
        ...m,
        phase: 'cold',
        remaining: baselineTicks,
        total: baselineTicks,
        escalated: false,
      });
      continue;
    }
    if (m.route === 'no-coverage') {
      completed.push({ id: m.id, verdict: 'no-coverage', via: 'coverage', reason: m.reason });
      log.push(`Coverage: ${m.id} had 0 hits → marked NoCoverage immediately (0 reruns).`);
      continue;
    }
    if (m.route === 'cold') {
      coldQueue.push({ ...m, phase: 'cold', remaining: m.coldTicks, total: m.coldTicks, escalated: false });
    } else {
      warmQueue.push({ ...m, phase: 'warm', remaining: m.warmTicks, total: m.warmTicks, escalated: false });
    }
  }

  const lanes =
    mode === 'mutato'
      ? Array.from({ length: clampedLanes }, (_, idx) => ({
          id: idx + 1,
          pid: 4100 + idx + 1,
          current: null,
          completedCount: 0,
          state: 'idle',
        }))
      : [];

  const coldSlots = Array.from({ length: mode === 'all-cold' ? clampedLanes : 1 }, (_, idx) => ({
    id: idx + 1,
    pid: null,
    current: null,
    state: 'idle',
  }));

  return {
    mode,
    laneCount: clampedLanes,
    tick: 0,
    wallMs: 0,
    processStarts: mode === 'mutato' ? clampedLanes : 0,
    nextColdPid: 4801,
    testsExecuted: 0,
    warmQueue,
    coldQueue,
    lanes,
    coldSlots,
    completed,
    log:
      mode === 'mutato'
        ? [
            `Booted ${clampedLanes} warm worker${clampedLanes > 1 ? 's' : ''} (ReadyToRun precompiled suite + folder copy).`,
            ...log,
          ]
        : ['All-Cold comparison mode: every mutant spawns a fresh process and runs all 18 tests.', ...log],
    done: false,
  };
}

/**
 * Advances the Chapter 4 scheduler simulation by one tick (immutable-style update returning a new snapshot).
 * @param {ReturnType<typeof createSchedulerSim>} prev
 */
export function stepScheduler(prev) {
  if (prev.done) return prev;

  const state = {
    ...prev,
    tick: prev.tick + 1,
    wallMs: (prev.tick + 1) * TICK_MS,
    warmQueue: [...prev.warmQueue],
    coldQueue: [...prev.coldQueue],
    lanes: prev.lanes.map((l) => ({ ...l, current: l.current ? { ...l.current } : null })),
    coldSlots: prev.coldSlots.map((s) => ({ ...s, current: s.current ? { ...s.current } : null })),
    completed: [...prev.completed],
    log: [...prev.log],
  };

  // 1. Advance active warm lanes
  for (const lane of state.lanes) {
    if (lane.current) {
      lane.current.remaining -= 1;
      if (lane.current.remaining <= 0) {
        const job = lane.current;
        lane.completedCount += 1;
        state.testsExecuted += job.coveringTests;
        if (job.route === 'warm-first' && job.warmOutcome === 'survived') {
          state.coldQueue.push({
            ...job,
            phase: 'cold',
            remaining: job.coldTicks,
            total: job.coldTicks,
            escalated: true,
          });
          state.log.push(
            `Lane ${lane.id} (pid ${lane.pid}): ${job.id} (warm-first type-init) survived ${job.coveringTests} warm tests → escalated to Cold one-shot.`,
          );
        } else {
          state.completed.push({ id: job.id, verdict: job.verdict, via: `warm-L${lane.id}`, reason: job.reason });
          state.log.push(
            `Lane ${lane.id} (pid ${lane.pid}): ${job.id} → ${job.verdict.toUpperCase()} (${job.coveringTests} covering tests, ~${job.warmTicks * TICK_MS} ms).`,
          );
        }
        lane.current = null;
        lane.state = 'idle';
      }
    }
    if (!lane.current && state.warmQueue.length > 0) {
      const next = state.warmQueue.shift();
      lane.current = next;
      lane.state = 'running';
    }
  }

  // 2. Advance active cold slots
  for (const slot of state.coldSlots) {
    if (slot.current) {
      slot.current.remaining -= 1;
      if (slot.current.remaining <= 0) {
        const job = slot.current;
        const useKnownKiller = state.mode === 'mutato' && job.coldKind === 'known-killer';
        const ranTests = useKnownKiller ? 1 : SUITE_TOTAL_TESTS;
        state.testsExecuted += ranTests;
        const verdict = state.mode === 'all-cold' && job.verdict === 'no-coverage' ? 'survived' : job.verdict;
        state.completed.push({ id: job.id, verdict, via: 'cold', reason: job.reason });
        const detail = useKnownKiller
          ? 'last run’s killer from Run History tried alone in the fresh worker → killed in 1 test, no full suite'
          : `full suite (${SUITE_TOTAL_TESTS} tests) in fresh process`;
        state.log.push(`Cold pid ${slot.pid}: ${job.id} → ${verdict.toUpperCase()} (${detail}).`);
        slot.current = null;
        slot.pid = null;
        slot.state = 'idle';
      }
    }
    if (!slot.current && state.coldQueue.length > 0) {
      const next = state.coldQueue.shift();
      slot.pid = state.nextColdPid++;
      state.processStarts += 1;
      slot.current = next;
      slot.state = 'booting';
      state.log.push(
        `Cold bay: spawned fresh pid ${slot.pid} for ${next.id} (${next.escalated ? 'warm-first escalation' : next.reason}).`,
      );
    } else if (slot.current && slot.current.remaining <= slot.current.total - 2) {
      slot.state = 'running';
    }
  }

  // Keep log bounded to last 14 entries for clean UI rendering
  if (state.log.length > 14) {
    state.log = state.log.slice(-14);
  }

  const anyActive =
    state.lanes.some((l) => l.current !== null) || state.coldSlots.some((s) => s.current !== null);
  state.done = state.warmQueue.length === 0 && state.coldQueue.length === 0 && !anyActive;

  return state;
}

// ============================================================================
// Chapter 5: Policing Worker Health, Budgets & Timeouts
// ============================================================================

export const BUDGET_CONSTANTS = {
  baselineHeadroom: 4.0,
  minHeadroom: 2.0,
  floorMs: 1500,
  toleranceAbsMs: 500,
  toleranceRel: 0.1,
  driftWindow: 10,
  burstK: 3,
  spinMinCores: 2.0,
  spinShareMultiple: 4.0,
  spinMinTicksPerSec: 100_000,
};

/**
 * Exact SweepBudget formula from src/Mutato.Cli/Sweep/SweepBudget.cs:
 *   prediction = sumBaselinesMs + testCount * perTestDispatchMs
 *   ceiling    = max(timeoutSec * 1000, 2.0 * prediction)
 *   budget     = clamp(4 * prediction, 1500, ceiling)
 * @param {{ sumBaselinesMs: number, testCount: number, perTestDispatchMs?: number, timeoutSec?: number }} params
 */
export function computeMutantBudget({
  sumBaselinesMs,
  testCount,
  perTestDispatchMs = 12,
  timeoutSec = 10,
}) {
  const safeSum = Math.max(0, sumBaselinesMs);
  const safeCount = Math.max(0, testCount);
  const safeDispatch = Math.max(0, perTestDispatchMs);

  const dispatchMs = safeCount * safeDispatch;
  const predictedMs = safeSum + dispatchMs;
  const timeoutMs = Math.max(BUDGET_CONSTANTS.floorMs, timeoutSec * 1000);
  const minHeadroomCeilingMs = Math.round(BUDGET_CONSTANTS.minHeadroom * predictedMs);
  const ceilingMs = Math.max(timeoutMs, minHeadroomCeilingMs);
  const rawBudgetMs = BUDGET_CONSTANTS.baselineHeadroom * predictedMs;
  const budgetMs = Math.min(ceilingMs, Math.max(BUDGET_CONSTANTS.floorMs, Math.round(rawBudgetMs)));
  const clampedBy =
    rawBudgetMs < BUDGET_CONSTANTS.floorMs
      ? 'floor'
      : rawBudgetMs > ceilingMs
        ? ceilingMs > timeoutMs
          ? 'min-headroom'
          : 'ceiling'
        : 'predicted';

  return {
    predictedMs: Math.round(predictedMs),
    dispatchMs: Math.round(dispatchMs),
    rawBudgetMs: Math.round(rawBudgetMs),
    budgetMs,
    ceilingMs,
    floorMs: BUDGET_CONSTANTS.floorMs,
    clampedBy,
  };
}

/**
 * Exact DriftDetector.Score from src/Mutato.Cli/Sweep/DriftDetector.cs:
 *   Score = (elapsedMs - predictedMs) / (500 + 0.10 * predictedMs)
 * @param {number} elapsedMs
 * @param {number} predictedMs
 */
export function driftScore(elapsedMs, predictedMs) {
  const band = BUDGET_CONSTANTS.toleranceAbsMs + BUDGET_CONSTANTS.toleranceRel * predictedMs;
  return (elapsedMs - predictedMs) / band;
}

/**
 * Exact DriftDetector.Leverage from src/Mutato.Cli/Sweep/DriftDetector.cs:
 *   Leverage = predictedMs / (500 + 0.10 * predictedMs)
 * @param {number} predictedMs
 */
function driftLeverage(predictedMs) {
  const band = BUDGET_CONSTANTS.toleranceAbsMs + BUDGET_CONSTANTS.toleranceRel * predictedMs;
  return predictedMs / band;
}

/**
 * Computes median of a non-empty numeric array.
 * @param {number[]} values
 */
function median(values) {
  const sorted = [...values].sort((a, b) => a - b);
  const mid = Math.floor(sorted.length / 2);
  return sorted.length % 2 === 0 ? (sorted[mid - 1] + sorted[mid]) / 2 : sorted[mid];
}

/**
 * Exact DriftDetector.Overshoot from src/Mutato.Cli/Sweep/DriftDetector.cs:
 * median of (elapsed - predicted) / predicted for runs with predicted >= ToleranceAbsMs, clamped >= 0.
 * @param {Array<{ elapsedMs: number, predictedMs: number }>} runs
 */
function driftOvershoot(runs) {
  const ratios = [];
  for (const r of runs) {
    if (r.predictedMs >= BUDGET_CONSTANTS.toleranceAbsMs) {
      ratios.push((r.elapsedMs - r.predictedMs) / r.predictedMs);
    }
  }
  return ratios.length === 0 ? 0 : Math.max(0, median(ratios));
}

/**
 * Evaluates a sequence of completed worker runs with Mutato's DriftDetector logic:
 * - Skips the worker's opening run (#1 is process warm-up, never drift)
 * - Needs a full window of 10 runs after run #1 before firing
 * - Computes full-precision Trend = Growth(scores) - Overshoot * max(0, Growth(leverage))
 * - Fires when unrounded trend > 1.0 (display values are rounded only on output)
 * @param {Array<{ elapsedMs: number, predictedMs: number }>} completedRuns
 */
export function evaluateDriftWindow(completedRuns) {
  const rawEntries = completedRuns.map((r, i) => {
    const rawScore = driftScore(r.elapsedMs, r.predictedMs);
    const rawLeverage = driftLeverage(r.predictedMs);
    return {
      runIndex: i + 1,
      elapsedMs: r.elapsedMs,
      predictedMs: r.predictedMs,
      rawScore,
      rawLeverage,
      score: Number(rawScore.toFixed(2)),
      skippedAsOpening: i === 0,
    };
  });

  const scores = rawEntries.map(({ rawScore: _rs, rawLeverage: _rl, ...pub }) => pub);
  const measured = rawEntries.slice(1); // skip opening run #1
  if (measured.length < BUDGET_CONSTANTS.driftWindow) {
    return {
      scores,
      windowFull: false,
      trend: 0,
      shouldRecycle: false,
      oldMedian: null,
      newMedian: null,
    };
  }

  const tail = measured.slice(-BUDGET_CONSTANTS.driftWindow);
  const oldScores = tail.slice(0, 5).map((s) => s.rawScore);
  const newScores = tail.slice(5, 10).map((s) => s.rawScore);
  const oldLev = tail.slice(0, 5).map((s) => s.rawLeverage);
  const newLev = tail.slice(5, 10).map((s) => s.rawLeverage);

  const rawOldMedian = median(oldScores);
  const rawNewMedian = median(newScores);
  const scoreGrowth = rawNewMedian - rawOldMedian;
  const levGrowth = median(newLev) - median(oldLev);
  const rawTrend = scoreGrowth - driftOvershoot(tail) * Math.max(0, levGrowth);

  return {
    scores,
    windowFull: true,
    oldMedian: Number(rawOldMedian.toFixed(2)),
    newMedian: Number(rawNewMedian.toFixed(2)),
    trend: Number(rawTrend.toFixed(2)),
    shouldRecycle: rawTrend > 1.0,
  };
}

/**
 * The 6 interactive fault-injection scenarios for Chapter 5's Worker Health Control Room.
 * Each scenario has concrete steps so users can step through or autoplay the exact engine defense.
 */
export const HEALTH_SCENARIOS = [
  {
    id: 'infinite-loop',
    title: 'An Infinite Loop',
    badge: 'Loop Guard',
    category: 'Hangs',
    summary:
      'A mutant flips `attempts++` to `attempts--`, creating an infinite loop. Instead of hanging the run, a lightweight guard unwinds it in milliseconds.',
    mechanism: 'Loop guard + tight per-mutant time limit (1.5s–10s)',
    naiveOutcome: 'Stalls until a long global timeout (30–60s), then kills and reboots the entire test worker.',
    mutatoOutcome: 'The loop guard stops the test cleanly in 24 ms → KILLED, and the worker stays alive for the next mutant.',
    trustNote: null,
    verdictBadge: { label: 'KILLED in 24 ms', tone: 'good' },
    chartKind: 'budget',
    steps: [
      {
        beat: '1 · The Problem',
        title: 'A mutant creates an infinite loop',
        narration:
          'Mutant M14 changes `attempts++` to `attempts--`. The loop can never end — without a guard this would freeze the test runner until a long timeout kills the whole process.',
        lanes: [
          { id: 1, pid: 5101, status: 'warning', mutant: 'M14', elapsedMs: 12, budgetMs: 1500, note: 'Loop spinning forever…' },
          { id: 2, pid: 5102, status: 'healthy', mutant: 'M15', elapsedMs: 42, budgetMs: 1500, note: 'Running normally' },
          { id: 3, pid: 5103, status: 'healthy', mutant: 'M16', elapsedMs: 68, budgetMs: 1500, note: 'Running normally' },
        ],
      },
      {
        beat: '2 · How Mutato spots it',
        title: 'The woven loop guard trips immediately',
        narration:
          'When Mutato rewrote this loop, it inserted a tiny counter check. After too many iterations, the guard trips — and for unguarded hangs, Mutato also gives each mutant a tight clock based on how fast its tests normally run (here, 1.5s).',
        lanes: [
          { id: 1, pid: 5101, status: 'warning', mutant: 'M14', elapsedMs: 22, budgetMs: 1500, note: 'Loop guard triggered' },
          { id: 2, pid: 5102, status: 'healthy', mutant: 'M15', elapsedMs: 85, budgetMs: 1500, note: 'Killed M15 cleanly' },
          { id: 3, pid: 5103, status: 'healthy', mutant: 'M16', elapsedMs: 110, budgetMs: 1500, note: 'Running normally' },
        ],
      },
      {
        beat: '3 · What Mutato does',
        title: 'Test fails cleanly, worker stays warm',
        narration:
          'The guard throws an exception inside the test at 24 ms. The test fails, M14 is scored Killed, and Lane 1 keeps running with the exact same warm worker — zero restart overhead.',
        lanes: [
          { id: 1, pid: 5101, status: 'killed', mutant: 'M14', elapsedMs: 24, budgetMs: 1500, note: 'Killed in 24 ms · worker stays alive' },
          { id: 2, pid: 5102, status: 'healthy', mutant: 'M17', elapsedMs: 30, budgetMs: 1500, note: 'Next mutant' },
          { id: 3, pid: 5103, status: 'healthy', mutant: 'M18', elapsedMs: 55, budgetMs: 1500, note: 'Next mutant' },
        ],
      },
    ],
  },
  {
    id: 'worker-drift',
    title: 'A Slowing Worker',
    badge: 'Auto-Recycle',
    category: 'Sick Worker',
    summary:
      'One worker process starts leaking memory or failed loads, getting slower on every rerun until healthy mutants risk timing out.',
    mechanism: 'Watches each worker for rising slowdown → recycles sick workers',
    naiveOutcome: 'Keeps reusing the slowing worker until healthy mutants hit timeouts and get falsely marked Killed.',
    mutatoOutcome: 'Spots Lane 2 steadily getting slower and replaces it with a fresh worker before any fake timeouts happen.',
    trustNote: 'Trust note: 1 warm worker recycled on Lane 2 after sustained slowdown.',
    verdictBadge: { label: 'WORKER RECYCLED', tone: 'info' },
    chartKind: 'drift',
    chartCaption: 'Staircase pattern: Lane 2 keeps getting slower run after run → sick worker, recycle it',
    driftRuns: [
      { elapsedMs: 420, predictedMs: 120 }, // Opening run #1 (skipped)
      { elapsedMs: 140, predictedMs: 120 },
      { elapsedMs: 185, predictedMs: 120 },
      { elapsedMs: 240, predictedMs: 120 },
      { elapsedMs: 310, predictedMs: 120 },
      { elapsedMs: 390, predictedMs: 120 },
      { elapsedMs: 540, predictedMs: 120 },
      { elapsedMs: 710, predictedMs: 120 },
      { elapsedMs: 920, predictedMs: 120 },
      { elapsedMs: 1140, predictedMs: 120 },
      { elapsedMs: 1360, predictedMs: 120 },
    ],
    postRecycleRuns: [
      { elapsedMs: 124, predictedMs: 120 },
      { elapsedMs: 118, predictedMs: 120 },
    ],
    steps: [
      {
        beat: '1 · The Problem',
        title: 'One worker starts slowing down over time',
        narration:
          'Lane 2’s tests normally take ~120 ms. Run #1 is always a little slow from startup (420 ms), so Mutato ignores it — then runs #2 and #3 look normal around 140–185 ms.',
        driftVisibleCount: 3,
        lanes: [
          { id: 1, pid: 5101, status: 'healthy', mutant: 'M21', elapsedMs: 118, budgetMs: 1500, note: 'Normal speed (~120 ms)' },
          { id: 2, pid: 5102, status: 'healthy', mutant: 'M22', elapsedMs: 185, budgetMs: 1500, note: 'Normal so far (warmup ignored)' },
          { id: 3, pid: 5103, status: 'healthy', mutant: 'M23', elapsedMs: 126, budgetMs: 1500, note: 'Normal speed (~120 ms)' },
        ],
      },
      {
        beat: '2 · How Mutato spots it',
        title: 'Each rerun on Lane 2 gets noticeably slower',
        narration:
          'Because of an internal leak inside pid 5102, every rerun takes longer than the last: 140 ms → 390 ms → 710 ms → 920 ms, while Lanes 1 and 3 stay fast. The bar chart climbs like a staircase.',
        driftVisibleCount: 9,
        lanes: [
          { id: 1, pid: 5101, status: 'healthy', mutant: 'M29', elapsedMs: 122, budgetMs: 1500, note: 'Still fast (~120 ms)' },
          { id: 2, pid: 5102, status: 'warning', mutant: 'M30', elapsedMs: 920, budgetMs: 1500, note: 'Climbing: 140 → 920 ms' },
          { id: 3, pid: 5103, status: 'healthy', mutant: 'M31', elapsedMs: 130, budgetMs: 1500, note: 'Still fast (~120 ms)' },
        ],
      },
      {
        beat: '3 · What Mutato does',
        title: 'Retires the sick worker & boots a fresh one',
        narration:
          'Instead of letting pid 5102 hit the 1,500 ms limit and fake timeout kills, Mutato shuts down pid 5102 and starts a fresh worker (pid 5204). Run times immediately drop back to 124 ms.',
        driftVisibleCount: 11,
        showPostRecycle: true,
        lanes: [
          { id: 1, pid: 5101, status: 'healthy', mutant: 'M33', elapsedMs: 120, budgetMs: 1500, note: 'Unaffected' },
          { id: 2, pid: 5204, status: 'recycled', mutant: 'M34', elapsedMs: 124, budgetMs: 1500, note: 'Fresh pid 5204 · fast again' },
          { id: 3, pid: 5103, status: 'healthy', mutant: 'M35', elapsedMs: 128, budgetMs: 1500, note: 'Unaffected' },
        ],
      },
    ],
  },
  {
    id: 'contention-squeeze',
    title: 'A Busy Machine',
    badge: 'Retry Once',
    category: 'CPU Spike',
    summary:
      'Another build or container steals CPU on your machine. Every lane slows down together. That is not a sick worker, so restarting workers would only make things worse.',
    mechanism: 'Flat slowdown ≠ sick worker → retry timed-out mutant once later',
    naiveOutcome: 'Counts the CPU-spike timeout as KILLED right away — inflating your score with a fake kill.',
    mutatoOutcome: 'Keeps the workers alive and moves the timed-out mutant to the back of the queue for one retry → Survived.',
    trustNote: 'Trust note: 1 mutant timed out under load and was retried once (passed → Survived).',
    verdictBadge: { label: 'FALSE KILL PREVENTED', tone: 'warn' },
    chartKind: 'drift',
    chartCaption: 'Flat plateau: every run is equally slow (~700 ms) → busy machine, not a leaking worker',
    driftRuns: [
      { elapsedMs: 380, predictedMs: 120 },
      { elapsedMs: 690, predictedMs: 120 },
      { elapsedMs: 710, predictedMs: 120 },
      { elapsedMs: 680, predictedMs: 120 },
      { elapsedMs: 705, predictedMs: 120 },
      { elapsedMs: 695, predictedMs: 120 },
      { elapsedMs: 720, predictedMs: 120 },
      { elapsedMs: 685, predictedMs: 120 },
      { elapsedMs: 700, predictedMs: 120 },
      { elapsedMs: 690, predictedMs: 120 },
      { elapsedMs: 710, predictedMs: 120 },
    ],
    steps: [
      {
        beat: '1 · The Problem',
        title: 'Something else on the machine eats the CPU',
        narration:
          'Another build or container starts running in the background. Suddenly every lane takes ~700 ms to do 120 ms of work, and M41 on Lane 2 runs out of time at 1,500 ms.',
        driftVisibleCount: 11,
        lanes: [
          { id: 1, pid: 5101, status: 'warning', mutant: 'M40', elapsedMs: 700, budgetMs: 1500, note: 'Slowed down by busy CPU' },
          { id: 2, pid: 5102, status: 'warning', mutant: 'M41', elapsedMs: 1500, budgetMs: 1500, note: 'Timed out at 1,500 ms' },
          { id: 3, pid: 5103, status: 'warning', mutant: 'M42', elapsedMs: 710, budgetMs: 1500, note: 'Slowed down by busy CPU' },
        ],
      },
      {
        beat: '2 · How Mutato spots it',
        title: 'Slowdown is flat, not climbing, so don’t recycle',
        narration:
          'Compare the chart here to the Slowing Worker: every run is a flat ~700 ms plateau, not a rising staircase. The workers are healthy — restarting them would just burn even more CPU. Instead, Mutato puts M41 at the back of the queue to try once more.',
        driftVisibleCount: 11,
        lanes: [
          { id: 1, pid: 5101, status: 'healthy', mutant: 'M43', elapsedMs: 140, budgetMs: 1500, note: 'Machine calming down' },
          { id: 2, pid: 5102, status: 'requeued', mutant: 'M41 → back of queue', elapsedMs: 0, budgetMs: 1500, note: 'Scheduled for 1 retry later' },
          { id: 3, pid: 5103, status: 'healthy', mutant: 'M44', elapsedMs: 135, budgetMs: 1500, note: 'Machine calming down' },
        ],
      },
      {
        beat: '3 · What Mutato does',
        title: 'Retry runs cleanly on a quiet box',
        narration:
          'Later in the run, M41 gets its one retry when the CPU is free. It finishes in 155 ms and every test passes → SURVIVED. (If it timed out a second time while other lanes were busy, Mutato would re-check it completely alone at the end.)',
        driftVisibleCount: 11,
        lanes: [
          { id: 1, pid: 5101, status: 'survived', mutant: 'M41 (retry)', elapsedMs: 155, budgetMs: 1500, note: 'Finished in 155 ms → Survived' },
          { id: 2, pid: 5102, status: 'healthy', mutant: 'M45', elapsedMs: 115, budgetMs: 1500, note: 'Healthy' },
          { id: 3, pid: 5103, status: 'healthy', mutant: 'M46', elapsedMs: 122, budgetMs: 1500, note: 'Healthy' },
        ],
      },
    ],
  },
  {
    id: 'noisy-spin',
    title: 'A Noisy Neighbour',
    badge: 'Solo Re-check',
    category: 'CPU Hog',
    summary:
      'A mutant on Lane 1 wakes up a thread pool and hogs 6 CPU cores, starving Lane 2 into a timeout on an innocent mutant.',
    mechanism: 'Watches worker CPU spikes → re-runs affected timeouts completely alone',
    naiveOutcome: 'Counts Lane 2’s starved mutant (M51) as KILLED even though Lane 1 caused the slowdown.',
    mutatoOutcome: 'Notices Lane 1 pegging the CPU, holds M51’s timeout, and re-runs M51 alone at the end → passes in 92 ms (SURVIVED).',
    trustNote: 'Trust note: 1 timeout beside a CPU-spinning neighbour was re-run alone and flipped to Survived.',
    verdictBadge: { label: 'FLIPPED → SURVIVED', tone: 'warn' },
    chartKind: 'spin',
    steps: [
      {
        beat: '1 · The Problem',
        title: 'Lane 1’s mutant hogs 6 CPU cores',
        narration:
          'Mutant M50 on Lane 1 breaks a wait loop and wakes up a whole thread pool, pegging 6.2 CPU cores. Right next door, Lane 2 gets almost zero CPU and slows to a crawl.',
        lanes: [
          { id: 1, pid: 5101, status: 'spin', mutant: 'M50', elapsedMs: 1100, budgetMs: 1500, cores: 6.2, ticks: '420k/s', note: 'Hogging 6.2 CPU cores' },
          { id: 2, pid: 5102, status: 'warning', mutant: 'M51', elapsedMs: 1380, budgetMs: 1500, cores: 0.2, ticks: '1.2k/s', note: 'Starved of CPU by Lane 1' },
          { id: 3, pid: 5103, status: 'healthy', mutant: 'M52', elapsedMs: 280, budgetMs: 1500, cores: 0.4, ticks: '800/s', note: 'Running slower' },
        ],
      },
      {
        beat: '2 · How Mutato spots it',
        title: 'Mutato sees Lane 2 timed out during Lane 1’s spike',
        narration:
          'Mutato samples each worker’s CPU twice a second. When Lane 2 times out on M51, Mutato sees Lane 1 was spinning at the same moment, so it refuses to trust M51’s timeout and holds it aside.',
        lanes: [
          { id: 1, pid: 5101, status: 'killed', mutant: 'M50', elapsedMs: 1500, budgetMs: 1500, cores: 6.2, ticks: '420k/s', note: 'M50 killed (actual hang)' },
          { id: 2, pid: 5102, status: 'held', mutant: 'M51', elapsedMs: 1500, budgetMs: 1500, cores: 0.2, ticks: '1.2k/s', note: 'Held for solo re-check' },
          { id: 3, pid: 5103, status: 'healthy', mutant: 'M52', elapsedMs: 410, budgetMs: 1500, cores: 0.9, ticks: '800/s', note: 'Finished' },
        ],
      },
      {
        beat: '3 · What Mutato does',
        title: 'Re-runs M51 completely alone at the end',
        narration:
          'Once all parallel lanes finish, Mutato runs M51 by itself on a single lane with zero neighbours competing for CPU. It finishes in 92 ms and passes, so it is scored Survived.',
        lanes: [
          { id: 1, pid: 5101, status: 'survived', mutant: 'M51 (solo)', elapsedMs: 92, budgetMs: 1500, cores: 0.9, ticks: '1.1k/s', note: 'Solo run passed → Survived' },
          { id: 2, pid: null, status: 'idle', mutant: '—', elapsedMs: 0, budgetMs: 1500, cores: 0, ticks: '0/s', note: 'Paused during solo re-check' },
          { id: 3, pid: null, status: 'idle', mutant: '—', elapsedMs: 0, budgetMs: 1500, cores: 0, ticks: '0/s', note: 'Paused during solo re-check' },
        ],
      },
    ],
  },
  {
    id: 'dirty-state',
    title: 'Dirty Static State',
    badge: 'Clean Replay',
    category: 'State Leak',
    summary:
      'An earlier mutant corrupted a shared static cache in memory. The next mutant gets blamed when a test fails on the broken worker.',
    mechanism: 'Clean Replay: re-run the failing test with NO mutant active',
    naiveOutcome: 'Marks M62 as KILLED because a test failed — never noticing an earlier mutant poisoned the worker.',
    mutatoOutcome: 'Re-runs the test unmutated on the same worker, catches the poison, replaces the worker, and re-tests M62 cleanly.',
    trustNote: 'Trust note: 1 warm worker replaced after a test still failed with no mutant active.',
    verdictBadge: { label: 'POISON CAUGHT', tone: 'info' },
    chartKind: 'replay',
    steps: [
      {
        beat: '1 · The Problem',
        title: 'A test fails — but was it really M62’s fault?',
        narration:
          'An earlier mutant left a shared `static` table corrupted inside pid 5101. Now Lane 1 runs M62 and `Test_Lookup` fails. A naive runner would record a kill.',
        lanes: [
          { id: 1, pid: 5101, status: 'warning', mutant: 'M62', elapsedMs: 34, budgetMs: 1500, note: 'Test_Lookup failed — double-checking…' },
          { id: 2, pid: 5102, status: 'healthy', mutant: 'M63', elapsedMs: 52, budgetMs: 1500, note: 'Running normally' },
          { id: 3, pid: 5103, status: 'healthy', mutant: 'M64', elapsedMs: 41, budgetMs: 1500, note: 'Running normally' },
        ],
      },
      {
        beat: '2 · How Mutato spots it',
        title: 'Turns the mutant OFF and runs that test again',
        narration:
          'Before trusting the kill, Mutato sets `ActiveId = 0` (original code, no bug) and runs `Test_Lookup` one more time inside the exact same worker. It still fails, proving the worker itself is poisoned.',
        lanes: [
          { id: 1, pid: 5101, status: 'dirty', mutant: 'No mutant (0)', elapsedMs: 18, budgetMs: 1500, note: 'Failed unmutated → worker is dirty' },
          { id: 2, pid: 5102, status: 'healthy', mutant: 'M65', elapsedMs: 44, budgetMs: 1500, note: 'Running normally' },
          { id: 3, pid: 5103, status: 'healthy', mutant: 'M66', elapsedMs: 38, budgetMs: 1500, note: 'Running normally' },
        ],
      },
      {
        beat: '3 · What Mutato does',
        title: 'Replaces the worker & re-tests M62 cleanly',
        narration:
          'Mutato throws away pid 5101, boots a clean worker (pid 5210) in a fresh directory copy, and runs M62 there. Now `Test_Lookup` passes — M62 actually survived.',
        lanes: [
          { id: 1, pid: 5210, status: 'survived', mutant: 'M62 (fresh)', elapsedMs: 31, budgetMs: 1500, note: 'Fresh worker → Survived' },
          { id: 2, pid: 5102, status: 'healthy', mutant: 'M67', elapsedMs: 49, budgetMs: 1500, note: 'Running normally' },
          { id: 3, pid: 5103, status: 'healthy', mutant: 'M68', elapsedMs: 45, budgetMs: 1500, note: 'Running normally' },
        ],
      },
    ],
  },
  {
    id: 'unreached-survivor',
    title: 'A Cached-Away Bug',
    badge: 'Hit Tracking',
    category: 'Warm Cache',
    summary:
      'A mutant lives inside a cache builder that an earlier run already populated. Tests pass green without ever executing the mutated line.',
    mechanism: 'Tracks whether the mutated line actually ran → re-tests in a fresh worker',
    naiveOutcome: 'Reports M71 as a false SURVIVED — sending you on a wild goose chase for a test you already have.',
    mutatoOutcome: 'Notices 0 hits on the mutated line, re-runs M71 in a fresh worker with an empty cache → test fails → KILLED.',
    trustNote: 'Trust note: 1 warm survivor was never reached (cached away); re-run in fresh worker → Killed.',
    verdictBadge: { label: 'KILLED IN FRESH WORKER', tone: 'good' },
    chartKind: 'replay',
    steps: [
      {
        beat: '1 · The Problem',
        title: 'Every test passes, because the bug never ran',
        narration:
          'M71 mutates a cached regex builder. Because an earlier mutant on Lane 3 already warmed up the cache, both tests hit the cache and pass green — completely skipping M71’s code.',
        lanes: [
          { id: 1, pid: 5101, status: 'healthy', mutant: 'M69', elapsedMs: 60, budgetMs: 1500, note: 'Running normally' },
          { id: 2, pid: 5102, status: 'healthy', mutant: 'M70', elapsedMs: 45, budgetMs: 1500, note: 'Running normally' },
          { id: 3, pid: 5103, status: 'warning', mutant: 'M71', elapsedMs: 14, budgetMs: 1500, note: 'Passed, but M71 ran 0 times' },
        ],
      },
      {
        beat: '2 · How Mutato spots it',
        title: 'Runtime hit counter sees 0 executions',
        narration:
          'Passing tests that never reached the mutated line tested nothing. Mutato notices M71 recorded 0 hits while active, so it refuses to accept the pass and launches a fresh worker with an empty cache.',
        lanes: [
          { id: 1, pid: 5101, status: 'healthy', mutant: 'M72', elapsedMs: 55, budgetMs: 1500, note: 'Running normally' },
          { id: 2, pid: 5102, status: 'healthy', mutant: 'M73', elapsedMs: 48, budgetMs: 1500, note: 'Running normally' },
          { id: 3, pid: 5219, status: 'recycled', mutant: 'M71 (fresh)', elapsedMs: 65, budgetMs: 1500, note: 'Fresh worker · cache empty · M71 hit' },
        ],
      },
      {
        beat: '3 · What Mutato does',
        title: 'Bug runs in a fresh worker → Killed',
        narration:
          'With an empty cache, the broken regex builder actually runs, `Test_PatternMatch` immediately fails, and M71 is scored Killed. (If it still wasn’t reached, Mutato falls back to a full cold suite run.)',
        lanes: [
          { id: 1, pid: 5101, status: 'healthy', mutant: 'M74', elapsedMs: 50, budgetMs: 1500, note: 'Running normally' },
          { id: 2, pid: 5102, status: 'healthy', mutant: 'M75', elapsedMs: 42, budgetMs: 1500, note: 'Running normally' },
          { id: 3, pid: 5219, status: 'killed', mutant: 'M71', elapsedMs: 74, budgetMs: 1500, note: 'Caught in fresh worker → Killed' },
        ],
      },
    ],
  },
];

// ============================================================================
// Chapter 6: End-to-End Pipeline Blueprint
// ============================================================================

export const PIPELINE_STAGES = [
  {
    id: 'setup',
    step: '01',
    name: 'Setup & Scope',
    short: 'Discover & filter',
    inputs: 'Solution / .csproj, .mutato/config.json, --since / --files',
    outputs: 'RunPlan, target-to-suite Reach graph, filtered scope',
    summary:
      'Discovers targets and test suites (xUnit v2/v3, NUnit, MSTest, TUnit), resolves TFM & test selection, and narrows scope (e.g. git diff against main).',
    invariant: 'No test filter syntax translation — Mutato matches test selection patterns itself so coverage, warm, and cold always agree.',
  },
  {
    id: 'build',
    step: '02',
    name: 'Build & Rewrite',
    short: 'csc-mutato / fsc-mutato',
    inputs: 'MSBuild compiler invocation + Roslyn semantic model',
    outputs: '1 instrumented target assembly + Mutant Catalog',
    summary:
      'Hooks CscToolPath/FscToolPath once. Injects type-valid mutants, weaves recursion, loop and await guards into mutated methods, injects MutantContext source, and runs the compile-error backstop.',
    invariant: 'One compile total — never a recompile per mutant — and valid IL by construction.',
  },
  {
    id: 'prep',
    step: '03',
    name: 'Precompile & Folder Copy',
    short: 'ReadyToRun + clean dirs',
    inputs: 'Suite build output directory',
    outputs: 'Crossgen2 ReadyToRun native images + isolated folder copies',
    summary:
      'Compiles optimized assemblies to native code (cached by content across runs) so fresh workers skip JIT warmup, and gives every fresh worker / cold run its own folder copy.',
    invariant: 'No test process ever runs inside your original bin/ output folder.',
  },
  {
    id: 'coverage',
    step: '04',
    name: 'Coverage & First-Touch',
    short: 'Map tests & baselines',
    inputs: 'Unmutated suite run (ActiveId = 0) + 2nd unmutated pass',
    outputs: 'CoverageMap, per-test baseline ms, Warm / Warm-First / Cold / NoCoverage routes',
    summary:
      'Records which tests hit each mutant and how long each test takes. A second unmutated pass (or remembered recheck from Run History) spots first-touch caches that must run cold.',
    invariant: 'Baselines are fixed before any mutant runs — a hanging mutant can never inflate its own budget.',
  },
  {
    id: 'sweep',
    step: '05',
    name: 'Warm Lanes + Cold Bay',
    short: 'Parallel execution',
    inputs: 'Routed queues + Run History (known killers & reusable verdicts)',
    outputs: 'Raw warm readings, cold verdicts, health telemetry',
    summary:
      'N long-lived warm workers flip ActiveId (~0 µs) and run only covering tests (last run’s killer first, from Run History). Cold one-shots handle .cctor, first-touch, and warm-first survivors.',
    invariant: 'DriftDetector, SpinWatch, Clean Replay, and Unreached-Survivor tracking police every worker continuously.',
  },
  {
    id: 'rescore',
    step: '06',
    name: 'Alone Re-score & Rechecks',
    short: 'Solo verification',
    inputs: 'Held timeout kills, spin-adjacent timeouts, isolation audits',
    outputs: 'Verified final verdicts',
    summary:
      'After parallel lanes finish, any doubtful timeout (beside a spin, double-requeue, deadline guard) is re-run solo on 1 lane with zero contention so no busy machine fabricates a kill.',
    invariant: 'A verdict never moves silently; doubtful kills must prove themselves alone.',
  },
  {
    id: 'report',
    step: '07',
    name: 'Ledger, History & Trust',
    short: 'Score + diffs + cache',
    inputs: 'Settled VerdictLedger + SweepStats',
    outputs: 'HTML/JSON/terminal reports, Trust Notes, updated Run History',
    summary:
      'Writes Stryker-compatible HTML/JSON diffs, saves Run History (keyed by code, not line numbers) so future runs reuse safe verdicts and test known killers first, and prints Trust Notes.',
    invariant: 'Anti-invisibility: recycles, requeues, audits, and untrusted verdicts are always surfaced beside the score.',
  },
];
