// Serves byte ranges for the static assets it is routed to (wrangler.jsonc: run_worker_first).
//
// The Workers Static Assets server ignores `Range` and always answers 200 with the whole file
// (its code is cloudflare/workers-sdk packages/workers-shared/asset-worker, which has no range
// handling). iOS Safari won't play a <video> without 206 responses, so the videos
// (/media/*.mp4) go through here: fetch the asset as usual, then cut the requested bytes out of
// its body. Every other path, the poster included, is served by the asset server directly.

/** @type {{ fetch(request: Request, env: { ASSETS: { fetch(request: Request): Promise<Response> } }): Promise<Response> }} */
export default {
  async fetch(request, env) {
    return serveRange(request, await env.ASSETS.fetch(request));
  },
};

/**
 * Turns a full 200 response for `request` into the 206 (or 416) its `Range` header asks for.
 * Anything it can't or shouldn't slice (not a GET, not a 200, several ranges, a stale
 * `If-Range`) passes through whole, which RFC 9110 allows. HEAD gets the full metadata:
 * range handling is defined for GET only (RFC 9110 §14.2).
 * @param {Request} request
 * @param {Response} response
 * @returns {Promise<Response>}
 */
export async function serveRange(request, response) {
  if ((request.method !== 'GET' && request.method !== 'HEAD') || response.status !== 200) {
    return response;
  }
  const headers = new Headers(response.headers);
  headers.set('Accept-Ranges', 'bytes');
  const whole = () => new Response(response.body, { status: 200, headers });

  if (request.method === 'HEAD') return whole();
  const range = parseRange(request.headers.get('Range'));
  if (range === null || !ifRangeMatches(request, response)) return whole();

  let body = response.body;
  let size = Number(response.headers.get('Content-Length') ?? NaN);
  if (!Number.isSafeInteger(size)) {
    // No length up front: read the asset once to learn it.
    const bytes = new Uint8Array(await response.arrayBuffer());
    size = bytes.byteLength;
    body = new Blob([bytes]).stream();
  }

  const bounds = resolveRange(range, size);
  if (bounds === null) {
    await body?.cancel();
    headers.set('Content-Range', `bytes */${size}`);
    headers.delete('Content-Length');
    return new Response(null, { status: 416, headers });
  }

  const [start, end] = bounds;
  const length = end - start + 1;
  headers.set('Content-Range', `bytes ${start}-${end}/${size}`);
  headers.set('Content-Length', String(length));
  if (body === null) return new Response(null, { status: 206, headers });
  // Chrome asks for `bytes=0-`: the whole body, so it needs no slicing.
  const sliced = length === size ? body : sliceStream(body, start, end);
  return new Response(sliced, { status: 206, headers });
}

/**
 * Parses a single `bytes=` range. Returns null for a missing, malformed or multi-range header.
 * @param {string | null} header
 * @returns {{ start: number | null, end: number | null } | null}
 */
export function parseRange(header) {
  const match = /^\s*bytes\s*=\s*(\d*)\s*-\s*(\d*)\s*$/i.exec(header ?? '');
  if (match === null || (match[1] === '' && match[2] === '')) return null;
  const start = match[1] === '' ? null : Number(match[1]);
  const end = match[2] === '' ? null : Number(match[2]);
  if (start !== null && end !== null && end < start) return null;
  return { start, end };
}

/**
 * Resolves a parsed range against the file size to inclusive [start, end] offsets, or null
 * when it can't be satisfied (416).
 * @param {{ start: number | null, end: number | null }} range
 * @param {number} size
 * @returns {[number, number] | null}
 */
export function resolveRange({ start, end }, size) {
  if (start === null) {
    // Suffix range: the last `end` bytes.
    if (end === 0 || size === 0) return null;
    return [Math.max(size - /** @type {number} */ (end), 0), size - 1];
  }
  if (start >= size) return null;
  return [start, end === null ? size - 1 : Math.min(end, size - 1)];
}

/**
 * `If-Range` lets a client resume only if the file is unchanged. We have strong ETags and no
 * Last-Modified, so anything other than the current ETag means "send the whole file".
 * @param {Request} request
 * @param {Response} response
 */
function ifRangeMatches(request, response) {
  const ifRange = request.headers.get('If-Range');
  if (ifRange === null) return true;
  const etag = response.headers.get('ETag');
  return etag !== null && !etag.startsWith('W/') && ifRange.trim() === etag;
}

/**
 * Passes through bytes [start, end] (inclusive) of `body` and cancels the rest of it.
 * @param {ReadableStream<Uint8Array>} body
 * @param {number} start
 * @param {number} end
 */
export function sliceStream(body, start, end) {
  let position = 0;
  const sliced = body.pipeThrough(
    new TransformStream({
      transform(chunk, controller) {
        const chunkStart = position;
        position += chunk.byteLength;
        const from = Math.max(start - chunkStart, 0);
        const to = Math.min(end + 1 - chunkStart, chunk.byteLength);
        if (from < to) controller.enqueue(chunk.subarray(from, to));
        if (position > end) controller.terminate();
      },
    }),
  );
  // In Workers a plain stream body goes out chunked, without the Content-Length we set;
  // FixedLengthStream keeps it. (It doesn't exist in Node, where the tests run.)
  const FixedLengthStream = /** @type {any} */ (globalThis).FixedLengthStream;
  return FixedLengthStream ? sliced.pipeThrough(new FixedLengthStream(end - start + 1)) : sliced;
}
