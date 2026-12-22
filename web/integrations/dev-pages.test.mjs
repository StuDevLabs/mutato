import assert from 'node:assert/strict';
import { existsSync } from 'node:fs';
import { test } from 'node:test';
import devPages from './dev-pages.mjs';

const routes = (command) => {
  const injected = [];
  devPages().hooks['astro:config:setup']({ command, injectRoute: (route) => injected.push(route) });
  return injected;
};

test('the dev server gets the mascot playground', () => {
  const [route] = routes('dev');
  assert.equal(route.pattern, '/mascot-playground');
  assert.ok(existsSync(route.entrypoint));
});

test('a build gets no dev pages', () => {
  assert.deepEqual(routes('build'), []);
});
