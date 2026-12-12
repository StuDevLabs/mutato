// @ts-check
import assert from 'node:assert/strict';
import test from 'node:test';
import {
  buildGitHubIssueUrl,
  decodePlaygroundHash,
  DEFAULT_OPTIONS,
  encodePlaygroundHash,
  formatOptionFlags,
  formatTriageMarkdown,
} from './playground-state.mjs';

test('round-trips minimal default state into a compact hash', async () => {
  const code = 'public class C { public int F(int x) => x + 1; }\n';
  const hash = await encodePlaygroundHash({ code, options: DEFAULT_OPTIONS });
  assert.match(hash, /^#v1=[A-Za-z0-9_-]+$/);

  const decoded = await decodePlaygroundHash(hash);
  assert.ok(decoded);
  assert.equal(decoded.code, code);
  assert.deepEqual(decoded.options, DEFAULT_OPTIONS);
  assert.equal(decoded.view, 'mutants');
  assert.equal(decoded.expected, '');
  assert.equal(decoded.title, '');
  assert.equal(decoded.selectedMutantId, null);
});

test('round-trips triage state with options, unicode expected note, view, and mutant selection', async () => {
  const input = {
    code: 'public class Demo { public bool Check(string s) => s == "🥔"; }\n',
    options: {
      ...DEFAULT_OPTIONS,
      gated: ['guard-removal', 'force-conditionals'],
      numericLiterals: true,
      backstop: false,
      ignoreMethods: ['LogDebug', 'Trace'],
    },
    view: /** @type {'rewritten'} */ ('rewritten'),
    title: 'String literal with emoji not mutated as expected',
    expected: 'Expected `s == "🥔"` to produce `s != "🥔"` and empty string `""`.',
    selectedMutantId: 3,
  };

  const hash = await encodePlaygroundHash(input);
  const decoded = await decodePlaygroundHash(hash);
  assert.ok(decoded);
  assert.equal(decoded.code, input.code);
  assert.deepEqual(decoded.options.gated, ['force-conditionals', 'guard-removal']);
  assert.equal(decoded.options.numericLiterals, true);
  assert.equal(decoded.options.backstop, false);
  assert.deepEqual(decoded.options.ignoreMethods, ['LogDebug', 'Trace']);
  assert.equal(decoded.view, 'rewritten');
  assert.equal(decoded.title, input.title);
  assert.equal(decoded.expected, input.expected);
  assert.equal(decoded.selectedMutantId, 3);
});

test('returns null for empty or malformed hashes', async () => {
  assert.equal(await decodePlaygroundHash(''), null);
  assert.equal(await decodePlaygroundHash('#unrelated'), null);
  assert.equal(await decodePlaygroundHash('#v1=!!!not-valid-deflate!!!'), null);
});

test('formats non-default option flags cleanly', () => {
  assert.deepEqual(formatOptionFlags(DEFAULT_OPTIONS), []);
  assert.deepEqual(
    formatOptionFlags({
      ...DEFAULT_OPTIONS,
      gated: ['guard-removal'],
      numericLiterals: true,
      guards: false,
      nullable: false,
    }),
    ['--guard-removal', '--numeric-literals', '--no-guards', 'nullable=disable'],
  );
});

test('builds GitHub issue URL and triage markdown with expected vs actual', () => {
  const md = formatTriageMarkdown({
    shareUrl: 'https://mutato.dev/playground/#v1=abc',
    title: 'Missing mutant',
    expected: 'Expected `x > 0` to mutate to `x >= 0`.',
    code: 'public class A { bool F(int x) => x > 0; }',
    options: { ...DEFAULT_OPTIONS, gated: ['guard-removal'] },
    result: {
      mutatoVersion: '0.9.3',
      diagnostics: [],
      recovery: { backstopDropped: 0 },
      mutants: [
        { id: 1, startLine: 1, category: 'Binary', symbol: '>', replacement: '>=' },
        { id: 2, startLine: 1, category: 'Statement', symbol: 'Do();', replacement: '' },
      ],
    },
  });

  assert.match(md, /https:\/\/mutato\.dev\/playground\/#v1=abc/);
  assert.match(md, /--guard-removal/);
  assert.match(md, /Expected `x > 0`/);
  assert.match(md, /\| 1 \| L1 \| Binary \| `>` \| `>=` \|/);
  assert.match(md, /\| 2 \| L1 \| Statement \| `Do\(\);` \| _\(removed\)_ \|/);

  const url = buildGitHubIssueUrl({
    shareUrl: 'https://mutato.dev/playground/#v1=abc',
    title: 'Missing mutant',
    expected: 'Expected `x > 0` to mutate to `x >= 0`.',
    code: 'public class A { bool F(int x) => x > 0; }',
    options: DEFAULT_OPTIONS,
    result: null,
  });
  assert.ok(url.startsWith('https://github.com/StuDevLabs/mutato/issues/new?'));
  assert.match(url, /title=Missing\+mutant/);
});
