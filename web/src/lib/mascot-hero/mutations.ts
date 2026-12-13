// The hero's mutations, as the page shows them: the page renders every chip and test run up front
// (so the controls never change height), and hero.ts plays them, in this order, on a loop.

export const MUTATIONS = [
  { operator: 'Equality', before: 'if (eyes == 1) return;', after: 'if (eyes != 1) return;', test: 'Has_exactly_one_big_eye', survives: false },
  { operator: 'Boolean', before: 'bool happy = true;', after: 'bool happy = false;', test: 'Mascot_is_smiling', survives: false },
  { operator: 'Arithmetic', before: 'var glow = dose - dose;', after: 'var glow = dose + dose;', test: 'Is_not_radioactive', survives: true },
  { operator: 'Comparison', before: 'stalk.Up = height >= min;', after: 'stalk.Up = height < min;', test: 'Stalk_eye_looks_up', survives: false },
  { operator: 'BlockRemoval', before: '{ GrowLeaves(); }', after: '{ }', test: 'Has_four_leaves', survives: false },
  { operator: 'Logical', before: 'if (!upsideDown) Stand();', after: 'if (upsideDown) Stand();', test: 'Stands_the_right_way_up', survives: false },
  { operator: 'String', before: 'Shape = "round";', after: 'Shape = "";', test: 'Potato_is_round', survives: false },
  { operator: 'Update', before: 'spikes--;', after: 'spikes++;', test: 'Is_safe_to_hug', survives: true },
] as const;

export type Operator = (typeof MUTATIONS)[number]['operator'];

// Each run shows the test that settles it: it fails and the mutant is killed, or it passes and
// the mutant survives.
export const KILLED = 'Mutant killed';
export const SURVIVED = 'Mutant survived';
export const SURVIVED_NOTE = 'No test noticed. That’s a test you haven’t written yet.';
export const statusOf = (m: { test: string; survives: boolean }): string =>
  m.survives ? `${m.test} passed: mutant survived. ${SURVIVED_NOTE}` : `${m.test} failed: mutant killed`;
