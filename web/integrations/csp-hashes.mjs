// @ts-check
// Fills the Content-Security-Policy in dist/_headers with the hash of every inline script the
// build emitted, so script-src needs no 'unsafe-inline'.
//
// Why not Astro's own `security.csp`: it only hashes scripts Astro bundles, not Starlight's
// `is:inline` ones (theme picker, search modal, sidebar state), and it ships the policy as a
// <meta> placed after Starlight's head theme script. Its style-src hashes also switch off
// 'unsafe-inline', which blocks the inline style="" attributes Starlight and Expressive Code
// emit on every page.
//
// public/_headers holds the policy with PLACEHOLDER where the hashes go. Each hash covers one
// script body byte for byte, so the set changes whenever Starlight or a page changes an inline
// script; the build recomputes it every time. The build fails rather than deploy a policy
// that would block part of the site.

import { createHash } from 'node:crypto';
import { readFile, readdir, writeFile } from 'node:fs/promises';
import { join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';

const PLACEHOLDER = "'inline-script-hashes'";

// Cloudflare's limit on one header line in _headers.
const MAX_LINE = 2000;

// <script type> values the browser runs, and so subject to script-src. Any other type
// (application/ld+json, ...) is a data block that CSP ignores.
const EXECUTABLE =
  /^(|module|importmap|speculationrules|(text|application)\/(x-)?(java|ecma)script|text\/(javascript1\.[0-5]|jscript|livescript))$/i;

/** @returns {import('astro').AstroIntegration} */
export default function cspHashes() {
  return {
    name: 'csp-hashes',
    hooks: {
      'astro:build:done': async ({ dir, logger }) => {
        const root = fileURLToPath(dir);
        const hashes = new Set();
        const problems = [];

        for (const file of await htmlFiles(root)) {
          const html = await readFile(file, 'utf8');
          const page = relative(root, file);
          for (const [, attrs, body] of html.matchAll(/<script\b([^>]*)>([\s\S]*?)<\/script>/gi)) {
            if (/\ssrc\s*=/i.test(` ${attrs}`)) continue;
            const type = /\stype\s*=\s*["']?([^"'\s>]*)/i.exec(` ${attrs}`)?.[1] ?? '';
            if (!EXECUTABLE.test(type.trim())) continue;
            // Browsers hash the text after the parser turns CRLF into LF.
            const digest = createHash('sha256').update(body.replace(/\r\n?/g, '\n'), 'utf8');
            hashes.add(`'sha256-${digest.digest('base64')}'`);
          }
          // A hash can't allow these; only 'unsafe-inline' (or 'unsafe-hashes') could.
          for (const [tag] of html.matchAll(/<[a-z][^>]*?\son[a-z]+\s*=[^>]*>/gi))
            problems.push(`${page}: inline event handler in ${tag.slice(0, 80)}`);
          for (const [attr] of html.matchAll(/\s(?:href|src|action|formaction)\s*=\s*["']?\s*javascript:/gi))
            problems.push(`${page}: javascript: URL in ${attr.trim()}`);
        }

        const headersPath = join(root, '_headers');
        const headers = await readFile(headersPath, 'utf8');
        if (headers.split(PLACEHOLDER).length !== 2)
          problems.push(`_headers must contain ${PLACEHOLDER} exactly once`);
        const filled = headers.replace(PLACEHOLDER, [...hashes].sort().join(' '));
        for (const line of filled.split('\n'))
          if (line.length > MAX_LINE)
            problems.push(`_headers line is ${line.length} chars, over Cloudflare's ${MAX_LINE}: ${line.slice(0, 60)}`);

        if (problems.length)
          throw new Error(`Content-Security-Policy can't be built:\n  ${problems.join('\n  ')}`);
        await writeFile(headersPath, filled);
        logger.info(`script-src allows ${hashes.size} inline script hashes`);
      },
    },
  };
}

/** @param {string} dir @returns {Promise<string[]>} */
async function htmlFiles(dir) {
  const entries = await readdir(dir, { withFileTypes: true, recursive: true });
  return entries
    .filter((e) => e.isFile() && e.name.endsWith('.html'))
    .map((e) => join(e.parentPath, e.name));
}
