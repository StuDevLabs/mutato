import test from 'node:test';
import assert from 'node:assert/strict';
import {
  COVERAGE_TRAP_TESTS,
  HEALTH_SCENARIOS,
  PIPELINE_STAGES,
  SCHEMATA_SNIPPETS,
  computeMutantBudget,
  createSchedulerSim,
  driftScore,
  evaluateCoverageTrap,
  evaluateDriftWindow,
  evaluateExecutionSuite,
  evaluateMutantExecution,
  stepScheduler,
} from './walkthrough-sim.mjs';

test('Chapter 1 coverage trap shows 100% coverage yet mutant survives until boundary test is added', () => {
  const baseline = evaluateCoverageTrap({ mutated: false, includeBoundaryTest: false });
  assert.equal(baseline.lineCoveragePct, 100);
  assert.equal(baseline.verdict, 'baseline');
  assert.equal(baseline.results.length, 3);
  assert.ok(baseline.results.every((r) => r.passed));

  const survived = evaluateCoverageTrap({ mutated: true, includeBoundaryTest: false });
  assert.equal(survived.lineCoveragePct, 100);
  assert.equal(survived.verdict, 'survived');
  assert.ok(survived.results.every((r) => r.passed));

  const killed = evaluateCoverageTrap({ mutated: true, includeBoundaryTest: true });
  assert.equal(killed.verdict, 'killed');
  assert.equal(killed.killer, 'Exact50_GetsFreeShipping');
  assert.equal(killed.results.length, COVERAGE_TRAP_TESTS.length);
});

test('Chapter 2 schemata snippets have valid line references for every mutant', () => {
  for (const snippet of Object.values(SCHEMATA_SNIPPETS)) {
    assert.ok(snippet.mutants.length >= 2);
    for (const m of snippet.mutants) {
      assert.ok(m.line >= 1 && m.line <= snippet.sourceLines.length);
      assert.ok(snippet.sourceLines[m.line - 1].includes(m.original));
      assert.ok(m.schemataLine >= 1 && m.schemataLine <= snippet.schemataLines.length);
      assert.equal(snippet.schemataLines[m.schemataLine - 1].mutantId, m.id);
    }
  }
});

test('Chapter 3 execution suite filters by coverage, short-circuits on kill, and improves score with new tests', () => {
  const initial = evaluateExecutionSuite({ includeExact50: false, includeValidation: false });
  assert.equal(initial.total, 6);
  assert.equal(initial.killed, 3); // M2, M4, M5
  assert.equal(initial.survived, 2); // M1, M3
  assert.equal(initial.noCoverage, 1); // M6
  assert.equal(initial.scorePct, 50);

  // M2 is killed by T1 first, so T2 and T3 must short-circuit
  const m2 = evaluateMutantExecution('M2', { includeExact50: false, includeValidation: false });
  assert.equal(m2.verdict, 'killed');
  assert.equal(m2.testsRun, 1);
  assert.equal(m2.steps.filter((s) => s.status === 'short-circuited').length, 2);

  // Adding Exact50 kills M3
  const withExact50 = evaluateExecutionSuite({ includeExact50: true, includeValidation: false });
  assert.equal(withExact50.killed, 4);
  assert.equal(withExact50.survived, 1);

  // Adding validation test covers & kills M1 and M6 -> 100% score
  const full = evaluateExecutionSuite({ includeExact50: true, includeValidation: true });
  assert.equal(full.killed, 6);
  assert.equal(full.survived, 0);
  assert.equal(full.noCoverage, 0);
  assert.equal(full.scorePct, 100);
});

test('Chapter 4 scheduler finishes both mutato and all-cold modes, with warm lanes far faster', () => {
  const runToCompletion = (opts) => {
    let sim = createSchedulerSim(opts);
    let guard = 0;
    while (!sim.done && guard++ < 200) {
      sim = stepScheduler(sim);
    }
    assert.ok(sim.done, `scheduler should terminate for ${opts.mode}`);
    return sim;
  };

  const mutato = runToCompletion({ laneCount: 3, mode: 'mutato' });
  const allCold = runToCompletion({ laneCount: 3, mode: 'all-cold' });

  assert.equal(mutato.completed.length, 12);
  assert.equal(allCold.completed.length, 12);
  // All-Cold represents an unoptimized baseline: 12 fresh processes × 18 tests = 216 tests
  assert.equal(allCold.processStarts, 12);
  assert.equal(allCold.testsExecuted, 216);
  // Warm lanes + coverage filtering should finish dramatically faster with fewer process starts & tests run
  assert.ok(mutato.wallMs < allCold.wallMs);
  assert.ok(mutato.processStarts < allCold.processStarts);
  assert.ok(mutato.testsExecuted < allCold.testsExecuted);
  // M6 (warm-first) should have escalated to cold and completed via cold
  const m6 = mutato.completed.find((c) => c.id === 'M6');
  assert.equal(m6?.via, 'cold');
  assert.equal(m6?.verdict, 'killed');
});

test('Chapter 5 SweepBudget matches exact Mutato formula (floor, predicted, ceiling)', () => {
  // Small baselines hit the 1,500 ms floor
  const floored = computeMutantBudget({ sumBaselinesMs: 45, testCount: 3, perTestDispatchMs: 12, timeoutSec: 10 });
  assert.equal(floored.predictedMs, 81);
  assert.equal(floored.budgetMs, 1500);
  assert.equal(floored.clampedBy, 'floor');

  // Medium baselines scale 4x predicted
  const mid = computeMutantBudget({ sumBaselinesMs: 800, testCount: 10, perTestDispatchMs: 12, timeoutSec: 10 });
  assert.equal(mid.predictedMs, 920);
  assert.equal(mid.budgetMs, 3680);
  assert.equal(mid.clampedBy, 'predicted');

  // 4,300 ms prediction stays capped at --timeout (10 s) since 2×4.3s = 8.6s < 10s
  const capped = computeMutantBudget({ sumBaselinesMs: 4000, testCount: 20, perTestDispatchMs: 15, timeoutSec: 10 });
  assert.equal(capped.predictedMs, 4300);
  assert.equal(capped.budgetMs, 10000);
  assert.equal(capped.ceilingMs, 10000);
  assert.equal(capped.clampedBy, 'ceiling');

  // 6,000 ms prediction raises the ceiling to 2× predicted (12 s) so --timeout 10 cannot kill unmutated tests
  const raised = computeMutantBudget({ sumBaselinesMs: 5700, testCount: 20, perTestDispatchMs: 15, timeoutSec: 10 });
  assert.equal(raised.predictedMs, 6000);
  assert.equal(raised.ceilingMs, 12000);
  assert.equal(raised.budgetMs, 12000);
  assert.equal(raised.clampedBy, 'min-headroom');
});

test('Chapter 5 DriftDetector separates rising drift from flat contention squeeze', () => {
  // Exact DriftDetector.Score formula: (elapsed - predicted) / (500 + 0.10 * predicted)
  assert.equal(Number(driftScore(620, 120).toFixed(3)), Number((500 / 512).toFixed(3)));

  const driftScenario = HEALTH_SCENARIOS.find((s) => s.id === 'worker-drift');
  const contentionScenario = HEALTH_SCENARIOS.find((s) => s.id === 'contention-squeeze');
  assert.ok(driftScenario?.driftRuns);
  assert.ok(contentionScenario?.driftRuns);

  const driftEval = evaluateDriftWindow(driftScenario.driftRuns);
  assert.equal(driftEval.windowFull, true);
  assert.equal(driftEval.shouldRecycle, true);
  assert.ok(driftEval.trend > 1.0);

  const contentionEval = evaluateDriftWindow(contentionScenario.driftRuns);
  assert.equal(contentionEval.windowFull, true);
  assert.equal(contentionEval.shouldRecycle, false);
  assert.ok(Math.abs(contentionEval.trend) < 0.2);

  // Full-precision threshold: 513 / 512 > 1.0 even though rounded display is 1.00
  const boundaryRuns = [
    { elapsedMs: 300, predictedMs: 120 }, // opening run #1 skipped
    ...Array.from({ length: 5 }, () => ({ elapsedMs: 120, predictedMs: 120 })),
    ...Array.from({ length: 5 }, () => ({ elapsedMs: 633, predictedMs: 120 })),
  ];
  const boundaryEval = evaluateDriftWindow(boundaryRuns);
  assert.equal(boundaryEval.shouldRecycle, true);

  // Leverage correction: flat 2× slowdown across rising widths must NOT recycle
  const risingWidthFlat2x = [
    { elapsedMs: 300, predictedMs: 100 }, // opening run #1 skipped
    ...Array.from({ length: 5 }, () => ({ elapsedMs: 200, predictedMs: 100 })),
    ...Array.from({ length: 5 }, () => ({ elapsedMs: 2000, predictedMs: 1000 })),
  ];
  const levEval = evaluateDriftWindow(risingWidthFlat2x);
  assert.equal(levEval.windowFull, true);
  assert.equal(levEval.shouldRecycle, false);
});

test('Chapter 6 pipeline has all 7 ordered stages', () => {
  assert.equal(PIPELINE_STAGES.length, 7);
  assert.deepEqual(
    PIPELINE_STAGES.map((s) => s.step),
    ['01', '02', '03', '04', '05', '06', '07'],
  );
});
