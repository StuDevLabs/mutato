import assert from 'node:assert/strict';
import { test } from 'node:test';
import { inSeason, MUTATIONS, shuffle } from './mascot-hero/mutations.ts';

const looks = (...date) => inSeason(new Date(...date)).map((m) => m.look);

test('the Santa hat comes first all December, and goes with it', () => {
  assert.equal(looks(2026, 11, 1)[0], 'santa');
  assert.equal(looks(2026, 11, 30, 23, 59)[0], 'santa');
  assert.ok(looks(2026, 11, 31, 23, 59).includes('santa'));
  assert.ok(!looks(2027, 0, 1).includes('santa'));
  assert.ok(!looks(2026, 10, 30, 23, 59).includes('santa'));
});

test('the party comes first from New Year’s Eve to 7 January', () => {
  assert.ok(!looks(2026, 11, 30, 23, 59).includes('newYear'));
  assert.equal(looks(2026, 11, 31)[0], 'newYear');
  assert.equal(looks(2027, 0, 1)[0], 'newYear');
  assert.equal(looks(2027, 0, 7, 23, 59)[0], 'newYear');
  assert.ok(!looks(2027, 0, 8).includes('newYear'));
});

test('the snowman stays all winter, and comes first once the holidays are over', () => {
  assert.ok(!looks(2026, 10, 30, 23, 59).includes('snowman'));
  assert.ok(looks(2026, 11, 1).includes('snowman'));
  assert.ok(looks(2027, 0, 1).includes('snowman'));
  assert.equal(looks(2027, 0, 8)[0], 'snowman');
  // In a leap year too.
  assert.equal(looks(2028, 1, 29, 23, 59)[0], 'snowman');
  assert.ok(!looks(2027, 2, 1).includes('snowman'));
});

test('every other mutation plays all year', () => {
  assert.equal(inSeason(new Date(2026, 6, 1)).length, MUTATIONS.filter((m) => !m.season).length);
});

/** A repeatable stand-in for Math.random. */
const seeded = (n) => {
  // Spread out, as neighbouring seeds draw nearly the same first number.
  let seed = (n * 7919 * 48271) % 2147483647;
  return () => {
    seed = (seed * 48271) % 2147483647;
    return seed / 2147483647;
  };
};
const days = { summer: new Date(2026, 6, 1), December: new Date(2026, 11, 20), 'New Year’s Eve': new Date(2026, 11, 31), January: new Date(2027, 0, 3), February: new Date(2027, 1, 1) };

for (const [name, date] of Object.entries(days))
  test(`the shuffle keeps things varied, lap after lap (${name})`, () => {
    const playlist = inSeason(date);
    const openers = new Set();
    for (let seed = 1; seed <= 200; seed++) {
      const random = seeded(seed);
      const laps = [shuffle(playlist, [], random)];
      for (let i = 0; i < 3; i++) laps.push(shuffle(playlist, laps.at(-1), random));
      for (const lap of laps) assert.deepEqual(new Set(lap), new Set(playlist));
      const played = laps.flat();
      assert.equal(played.length, playlist.length * laps.length);
      played.forEach((m, i) => {
        if (i) assert.notEqual(m.kind, played[i - 1].kind);
        if (i > 1) assert.ok(new Set(played.slice(i - 2, i + 1).map((o) => o.survives)).size > 1);
        assert.ok(!played.slice(Math.max(0, i - 4), i).includes(m));
      });
      openers.add(played[0].look);
    }
    // The season's own opens; out of season anything can.
    if (playlist[0].season) assert.deepEqual([...openers], [playlist[0].look]);
    else assert.ok(openers.size > 8);
  });
