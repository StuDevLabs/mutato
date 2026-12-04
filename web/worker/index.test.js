// npm test (node --test)
import assert from 'node:assert/strict';
import { test } from 'node:test';
import worker, { parseRange, resolveRange, serveRange } from './index.js';

const SIZE = 1000;
const FILE = Uint8Array.from({ length: SIZE }, (_, i) => i % 251);
const ETAG = '"abc123"';

/** A 200 asset response whose body arrives in 64-byte chunks, as a KV stream would. */
function asset({ length = true } = {}) {
  let offset = 0;
  const body = new ReadableStream({
    pull(controller) {
      if (offset >= SIZE) return controller.close();
      controller.enqueue(FILE.slice(offset, offset + 64));
      offset += 64;
    },
  });
  const headers = { 'Content-Type': 'video/mp4', ETag: ETAG };
  if (length) headers['Content-Length'] = String(SIZE);
  return new Response(body, { status: 200, headers });
}

const get = (headers = {}, method = 'GET') =>
  new Request('https://mutato.dev/media/x.mp4', { method, headers });

async function bytes(response) {
  return new Uint8Array(await response.arrayBuffer());
}

test('parseRange', () => {
  assert.deepEqual(parseRange('bytes=0-1'), { start: 0, end: 1 });
  assert.deepEqual(parseRange('bytes=100-'), { start: 100, end: null });
  assert.deepEqual(parseRange('bytes=-500'), { start: null, end: 500 });
  assert.equal(parseRange(null), null);
  assert.equal(parseRange('bytes=-'), null);
  assert.equal(parseRange('bytes=5-1'), null);
  assert.equal(parseRange('bytes=0-1,5-9'), null);
  assert.equal(parseRange('items=0-1'), null);
});

test('resolveRange', () => {
  assert.deepEqual(resolveRange({ start: 0, end: 1 }, SIZE), [0, 1]);
  assert.deepEqual(resolveRange({ start: 990, end: 5000 }, SIZE), [990, 999]);
  assert.deepEqual(resolveRange({ start: 10, end: null }, SIZE), [10, 999]);
  assert.deepEqual(resolveRange({ start: null, end: 100 }, SIZE), [900, 999]);
  assert.deepEqual(resolveRange({ start: null, end: 5000 }, SIZE), [0, 999]);
  assert.equal(resolveRange({ start: SIZE, end: null }, SIZE), null);
  assert.equal(resolveRange({ start: null, end: 0 }, SIZE), null);
});

test('no Range: the whole file, advertising Accept-Ranges', async () => {
  const response = await serveRange(get(), asset());
  assert.equal(response.status, 200);
  assert.equal(response.headers.get('Accept-Ranges'), 'bytes');
  assert.deepEqual(await bytes(response), FILE);
});

test("Safari's opening probe, bytes=0-1, gets a 206", async () => {
  const response = await serveRange(get({ Range: 'bytes=0-1' }), asset());
  assert.equal(response.status, 206);
  assert.equal(response.headers.get('Content-Range'), `bytes 0-1/${SIZE}`);
  assert.equal(response.headers.get('Content-Length'), '2');
  assert.equal(response.headers.get('Content-Type'), 'video/mp4');
  assert.equal(response.headers.get('ETag'), ETAG);
  assert.deepEqual(await bytes(response), FILE.slice(0, 2));
});

for (const [range, start, end] of [
  ['bytes=0-', 0, 999],
  ['bytes=63-64', 63, 64],
  ['bytes=100-427', 100, 427],
  ['bytes=-37', 963, 999],
  ['bytes=950-99999', 950, 999],
]) {
  test(`${range} slices across chunk boundaries`, async () => {
    const response = await serveRange(get({ Range: range }), asset());
    assert.equal(response.status, 206);
    assert.equal(response.headers.get('Content-Range'), `bytes ${start}-${end}/${SIZE}`);
    assert.deepEqual(await bytes(response), FILE.slice(start, end + 1));
  });
}

test('a body without Content-Length is measured first', async () => {
  const response = await serveRange(get({ Range: 'bytes=500-' }), asset({ length: false }));
  assert.equal(response.status, 206);
  assert.equal(response.headers.get('Content-Range'), `bytes 500-999/${SIZE}`);
  assert.deepEqual(await bytes(response), FILE.slice(500));
});

test('a range past the end is 416', async () => {
  const response = await serveRange(get({ Range: `bytes=${SIZE}-` }), asset());
  assert.equal(response.status, 416);
  assert.equal(response.headers.get('Content-Range'), `bytes */${SIZE}`);
});

test('If-Range: the current ETag slices, anything else sends the whole file', async () => {
  const fresh = await serveRange(get({ Range: 'bytes=0-9', 'If-Range': ETAG }), asset());
  assert.equal(fresh.status, 206);
  const stale = await serveRange(get({ Range: 'bytes=0-9', 'If-Range': '"old"' }), asset());
  assert.equal(stale.status, 200);
  assert.deepEqual(await bytes(stale), FILE);
});

test("HEAD ignores Range: the whole file's metadata, no body", async () => {
  // The asset server answers HEAD with no body and no Content-Length.
  const head = new Response(null, { status: 200, headers: { ETag: ETAG } });
  const response = await serveRange(get({ Range: 'bytes=0-1' }, 'HEAD'), head);
  assert.equal(response.status, 200);
  assert.equal(response.headers.get('Accept-Ranges'), 'bytes');
  assert.equal(response.headers.get('Content-Range'), null);
  assert.equal(response.body, null);
});

test('non-200 asset responses pass through untouched', async () => {
  const notModified = new Response(null, { status: 304, headers: { ETag: ETAG } });
  assert.equal(await serveRange(get({ Range: 'bytes=0-1' }), notModified), notModified);
  const missing = new Response('nope', { status: 404 });
  assert.equal(await serveRange(get({ Range: 'bytes=0-1' }), missing), missing);
});

test('the worker serves ranges from its ASSETS binding', async () => {
  const env = { ASSETS: { fetch: async () => asset() } };
  const response = await worker.fetch(get({ Range: 'bytes=10-19' }), env);
  assert.equal(response.status, 206);
  assert.deepEqual(await bytes(response), FILE.slice(10, 20));
});
