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
import { parse } from 'parse5';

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
          const page = relative(root, file);
          const found = scanHtml(await readFile(file, 'utf8'));
          for (const hash of found.hashes) hashes.add(hash);
          for (const problem of found.problems) problems.push(`${page}: ${problem}`);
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

// Attributes that take a URL a browser could navigate to or load as script.
const URL_ATTRIBUTES = new Set(['href', 'src', 'action', 'formaction', 'xlink:href']);

/**
 * Parses one page the way a browser does (parse5 follows the HTML spec, so attribute values
 * arrive with character references decoded) and returns the CSP hash of each inline script,
 * plus what a hash can't allow: inline event handlers and javascript: URLs.
 * @param {string} html
 * @returns {{ hashes: string[], problems: string[] }}
 */
export function scanHtml(html) {
  /** @type {string[]} */
  const hashes = [];
  /** @type {string[]} */
  const problems = [];
  /** @param {any} node */
  const visit = (node) => {
    if (node.attrs) {
      const attrs = new Map(node.attrs.map((/** @type {any} */ a) => [qualified(a), a.value]));
      for (const [name, value] of attrs) {
        if (/^on/i.test(name)) problems.push(`inline event handler ${name}= on <${node.tagName}>`);
        else if (URL_ATTRIBUTES.has(name) && isJavaScriptUrl(value))
          problems.push(`javascript: URL in <${node.tagName} ${name}>`);
      }
      if (node.tagName === 'script' && !attrs.has('src') && EXECUTABLE.test((attrs.get('type') ?? '').trim())) {
        // parse5 has already turned CRLF into LF, as the browser does before hashing.
        const body = node.childNodes.map((/** @type {any} */ c) => c.value ?? '').join('');
        hashes.push(`'sha256-${createHash('sha256').update(body, 'utf8').digest('base64')}'`);
      }
    }
    for (const child of node.childNodes ?? []) visit(child);
    if (node.content) visit(node.content); // <template>
  };
  visit(parse(html));
  return { hashes, problems };
}

/** @param {{ name: string, prefix?: string }} attr */
const qualified = (attr) => (attr.prefix ? `${attr.prefix}:${attr.name}` : attr.name);

/**
 * Whether a (decoded) attribute value resolves to a javascript: URL. The URL parser strips
 * leading and trailing C0 controls and spaces, and drops tabs and newlines anywhere.
 * @param {string} value
 */
export function isJavaScriptUrl(value) {
  const url = value.replace(/^[\u0000-\u0020]+|[\u0000-\u0020]+$/g, '').replace(/[\t\n\r]/g, '');
  return /^javascript:/i.test(url);
}

/** @param {string} dir @returns {Promise<string[]>} */
async function htmlFiles(dir) {
  const entries = await readdir(dir, { withFileTypes: true, recursive: true });
  return entries
    .filter((e) => e.isFile() && e.name.endsWith('.html'))
    .map((e) => join(e.parentPath, e.name));
}
