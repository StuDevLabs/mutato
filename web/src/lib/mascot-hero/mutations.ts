// The hero's mutations, as the page shows them: the page renders every chip and test run up front
// (so the controls never change height), and hero.ts plays them lap after lap, shuffled.

export interface Mutation {
  /** What it does to the potato (looks.ts). */
  look: Look;
  /** What part of the potato it changes: two of a kind never play in a row. */
  kind: 'face' | 'head' | 'body' | 'outfit' | 'pose';
  operator: string;
  before: string;
  after: string;
  /** The test that settles it. */
  test: string;
  survives: boolean;
  /** Only played on these days, every year, by the visitor's clock. */
  season?: Season;
}

/** The first and last day, each a month (1 to 12) and a day. It may run over the new year. */
export interface Season {
  from: [month: number, day: number];
  to: [month: number, day: number];
}

export type Look =
  | 'newYear'
  | 'santa'
  | 'snowman'
  | 'secondEye'
  | 'shades'
  | 'frown'
  | 'glow'
  | 'spud'
  | 'droop'
  | 'astronaut'
  | 'copter'
  | 'bald'
  | 'crown'
  | 'jacket'
  | 'upsideDown'
  | 'box'
  | 'spikes';

export const MUTATIONS: readonly Mutation[] = [
  { look: 'newYear', kind: 'head', operator: 'CallRemoval', before: 'GoToBed();', after: ';', test: 'Is_in_bed_by_ten', survives: true, season: { from: [12, 31], to: [1, 7] } },
  { look: 'santa', kind: 'head', operator: 'Comparison', before: 'hat = month > 12;', after: 'hat = month >= 12;', test: 'Dresses_sensibly', survives: true, season: { from: [12, 1], to: [12, 31] } },
  // At freezing point exactly, it no longer melts.
  { look: 'snowman', kind: 'body', operator: 'Comparison', before: 'if (temp >= 0) Melt();', after: 'if (temp > 0) Melt();', test: 'Stays_cool', survives: true, season: { from: [12, 1], to: [2, 29] } },
  { look: 'secondEye', kind: 'face', operator: 'Equality', before: 'if (eyes == 1) return;', after: 'if (eyes != 1) return;', test: 'Has_exactly_one_big_eye', survives: false },
  { look: 'shades', kind: 'face', operator: 'Logical', before: 'cool = sunny && brave;', after: 'cool = sunny || brave;', test: 'Makes_eye_contact', survives: false },
  { look: 'glow', kind: 'body', operator: 'Arithmetic', before: 'var glow = dose - dose;', after: 'var glow = dose + dose;', test: 'Is_not_radioactive', survives: true },
  { look: 'frown', kind: 'face', operator: 'Boolean', before: 'bool happy = true;', after: 'bool happy = false;', test: 'Mascot_is_smiling', survives: false },
  // The two flags share no bits, so & is no kit at all.
  { look: 'astronaut', kind: 'outfit', operator: 'Bitwise', before: 'kit = Suit & Helmet;', after: 'kit = Suit | Helmet;', test: 'Is_down_to_earth', survives: true },
  { look: 'droop', kind: 'head', operator: 'Comparison', before: 'stalk.Up = height >= min;', after: 'stalk.Up = height < min;', test: 'Stalk_eye_looks_up', survives: false },
  { look: 'spud', kind: 'body', operator: 'ForcedConditional', before: 'if (dose > 0) Wake();', after: 'if (false) Wake();', test: 'Is_a_potato', survives: true },
  { look: 'bald', kind: 'pose', operator: 'BlockRemoval', before: '{ GrowLeaves(); }', after: '{ }', test: 'Has_four_leaves', survives: false },
  // With no fans at all, All() is true.
  { look: 'crown', kind: 'head', operator: 'Linq', before: 'king = fans.Any(Bows);', after: 'king = fans.All(Bows);', test: 'Is_a_humble_potato', survives: true },
  { look: 'jacket', kind: 'outfit', operator: 'NullHandling', before: 'wear = skin ?? jacket;', after: 'wear = jacket;', test: 'Is_a_jacket_potato', survives: true },
  { look: 'upsideDown', kind: 'pose', operator: 'Logical', before: 'if (!upsideDown) Stand();', after: 'if (upsideDown) Stand();', test: 'Stands_the_right_way_up', survives: false },
  { look: 'copter', kind: 'head', operator: 'Assignment', before: 'height -= gravity;', after: 'height += gravity;', test: 'Stays_on_the_ground', survives: false },
  { look: 'box', kind: 'body', operator: 'String', before: 'Shape = "round";', after: 'Shape = "";', test: 'Potato_is_round', survives: false },
  { look: 'spikes', kind: 'body', operator: 'Update', before: 'spikes--;', after: 'spikes++;', test: 'Is_safe_to_hug', survives: true },
];

/** The mutations to play on `date`: all but the ones out of season. */
export function inSeason(date: Date): Mutation[] {
  const day = (month: number, dayOfMonth: number) => month * 100 + dayOfMonth;
  const today = day(date.getMonth() + 1, date.getDate());
  return MUTATIONS.filter(({ season }) => {
    if (!season) return true;
    const from = day(...season.from);
    const to = day(...season.to);
    return from <= to ? from <= today && today <= to : from <= today || today <= to;
  });
}

/** How many others play before a mutation comes round again, from one lap to the next. */
const REST = 4;

/**
 * One lap: every mutation once, in an order that feels random but keeps things varied. No two of a
 * kind play in a row, nor three killed or three surviving. The first lap opens with the season's
 * own; `last` is the lap before, whose closing mutations wait a while before they play again.
 */
export function shuffle(playlist: readonly Mutation[], last: readonly Mutation[] = [], random: () => number = Math.random): Mutation[] {
  const fits = (m: Mutation, lap: Mutation[]) => {
    const played = [...last, ...lap];
    const [before, previous] = [played.at(-2), played.at(-1)];
    if (previous?.kind === m.kind) return false;
    if (before?.survives === m.survives && previous?.survives === m.survives) return false;
    return lap.length >= REST || !last.slice(lap.length - REST).includes(m);
  };
  // Picks at random from what fits, going back on a pick that leaves the rest no way to fit.
  const fill = (lap: Mutation[], rest: Mutation[]): Mutation[] | null => {
    if (!rest.length) return lap;
    const order = rest.map((m) => ({ m, at: random() })).sort((a, b) => a.at - b.at);
    for (const { m } of order) {
      if (!fits(m, lap)) continue;
      const done = fill([...lap, m], rest.filter((o) => o !== m));
      if (done) return done;
    }
    return null;
  };
  const opener = last.length ? undefined : playlist.find((m) => m.season);
  const start = opener ? [opener] : [];
  return fill(start, playlist.filter((m) => m !== opener)) ?? [...playlist];
}

// Each run shows the test that settles it: it fails and the mutant is killed, or it passes and
// the mutant survives.
export const KILLED = 'Mutant killed';
export const SURVIVED = 'Mutant survived';
export const SURVIVED_NOTE = 'No test noticed. That’s a test you haven’t written yet.';
export const statusOf = (m: { test: string; survives: boolean }): string =>
  m.survives ? `${m.test} passed: mutant survived. ${SURVIVED_NOTE}` : `${m.test} failed: mutant killed`;
