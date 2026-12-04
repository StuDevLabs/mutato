import assert from 'node:assert/strict';
import { test } from 'node:test';
import { fontsourceSubset } from './font-provider.mjs';

test('reads the subset from a Fontsource file name', () => {
  const dir = '/web/node_modules/@fontsource-variable/fredoka/files';
  assert.equal(fontsourceSubset(`${dir}/fredoka-latin-wght-normal.woff2`), 'latin');
  assert.equal(fontsourceSubset(`${dir}/fredoka-latin-ext-wght-normal.woff2`), 'latin-ext');
  assert.equal(fontsourceSubset(`${dir}/fredoka-hebrew-wght-normal.woff2`), 'hebrew');
});

test('a hyphenated family id is not read as part of the subset', () => {
  const dir = '/web/node_modules/@fontsource/jetbrains-mono/files';
  assert.equal(fontsourceSubset(`${dir}/jetbrains-mono-latin-500-normal.woff2`), 'latin');
  assert.equal(fontsourceSubset(`${dir}/jetbrains-mono-cyrillic-ext-400-normal.woff2`), 'cyrillic-ext');
  assert.equal(fontsourceSubset(`${dir}/jetbrains-mono-greek-400-italic.woff`), 'greek');
});

test('a file name without a known subset gives undefined', () => {
  assert.equal(fontsourceSubset('/fonts/MyFont-Regular.woff2'), undefined);
});
