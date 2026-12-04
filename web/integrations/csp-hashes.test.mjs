// npm test (node --test)
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { test } from 'node:test';
import { isJavaScriptUrl, scanHtml } from './csp-hashes.mjs';

const sha = (body) => `'sha256-${createHash('sha256').update(body, 'utf8').digest('base64')}'`;

test('hashes executable inline scripts only', () => {
  const { hashes, problems } = scanHtml(
    '<script>a()</script><script type="module">b()</script>' +
      '<script type="application/ld+json">{}</script><script src="/x.js"></script>' +
      '<template><script>c()</script></template>',
  );
  assert.deepEqual(hashes, [sha('a()'), sha('b()'), sha('c()')]);
  assert.deepEqual(problems, []);
});

test('hashes the body with CRLF turned into LF, as browsers do', () => {
  assert.deepEqual(scanHtml('<script>a()\r\nb()\rc()</script>').hashes, [sha('a()\nb()\nc()')]);
});

test('a quoted > does not end the tag before a later handler', () => {
  const { problems } = scanHtml('<a title="x>y" onclick="go()">a</a>');
  assert.equal(problems.length, 1);
  assert.match(problems[0], /onclick/);
});

for (const href of [
  'javascript:alert(1)',
  'JavaScript:alert(1)',
  '  javascript:alert(1)',
  'java&#x73;cript:alert(1)',
  'javascript&colon;alert(1)',
  'jav&#9;ascript:alert(1)',
  'java\tscript:alert(1)',
  'java&NewLine;script:alert(1)',
]) {
  test(`rejects href=${JSON.stringify(href)}`, () => {
    const { problems } = scanHtml(`<a href="${href}">x</a>`);
    assert.equal(problems.length, 1);
    assert.match(problems[0], /javascript: URL/);
  });
}

test('keeps ordinary links', () => {
  const { problems } = scanHtml(
    '<a href="https://example.com/javascript:">a</a><a href="/docs/">b</a>' +
      '<a href="#javascript">c</a><img src="data:image/png;base64,AA==">',
  );
  assert.deepEqual(problems, []);
  assert.equal(isJavaScriptUrl('/javascript:x'), false);
});
