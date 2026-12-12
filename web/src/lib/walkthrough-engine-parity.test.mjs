// The walkthrough re-implements a few engine formulas in JS and shows rewritten C# as text. These tests read the
// engine's own source, so a change to a constant or a runtime method name fails here instead of leaving the page
// teaching numbers or calls the engine no longer uses.
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { BUDGET_CONSTANTS, SCHEMATA_SNIPPETS } from './walkthrough-sim.mjs';

const repoFile = (path) => readFileSync(new URL(`../../../${path}`, import.meta.url), 'utf8');

function csConst(source, name) {
  const m = source.match(new RegExp(`\\bconst\\s+(?:int|long|double)\\s+${name}\\s*=\\s*([0-9_.]+)\\s*;`));
  assert.ok(m, `const ${name} not found`);
  return Number(m[1].replaceAll('_', ''));
}

test('budget, drift and spin constants match the engine source', () => {
  const budget = repoFile('src/Mutato.Cli/Sweep/SweepBudget.cs');
  const drift = repoFile('src/Mutato.Cli/Sweep/DriftDetector.cs');
  const spin = repoFile('src/Mutato.Cli/Sweep/SpinWatch.cs');

  const expected = {
    baselineHeadroom: csConst(budget, 'BaselineHeadroom'),
    minHeadroom: csConst(budget, 'MinHeadroom'),
    floorMs: csConst(budget, 'MutantBudgetFloorMs'),
    toleranceAbsMs: csConst(drift, 'ToleranceAbsMs'),
    toleranceRel: csConst(drift, 'ToleranceRel'),
    driftWindow: csConst(drift, 'Window'),
    burstK: csConst(drift, 'BurstK'),
    spinMinCores: csConst(spin, 'MinCores'),
    spinShareMultiple: csConst(spin, 'ShareMultiple'),
    spinMinTicksPerSec: csConst(spin, 'MinTicksPerSecond'),
  };
  assert.deepEqual(BUDGET_CONSTANTS, expected);
});

test('rewritten C# in the schemata inspector calls only real MutantContext methods', () => {
  const runtime = repoFile('src/Mutato.Runtime/MutantContext.cs');
  const declared = new Set([...runtime.matchAll(/public static [\w.<>\s]+?\s(\w+)(?:<\w+>)?\(/g)].map((m) => m[1]));

  for (const snippet of Object.values(SCHEMATA_SNIPPETS)) {
    for (const { text } of snippet.schemataLines) {
      if (text.trimStart().startsWith('//')) continue;
      for (const [, method] of text.matchAll(/MutantContext\.(\w+)\(/g)) {
        assert.ok(declared.has(method), `${snippet.filename}: MutantContext.${method} is not a runtime method`);
      }
    }
  }
});
