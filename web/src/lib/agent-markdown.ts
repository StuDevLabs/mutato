// Plain Markdown for agents, built from the docs pages' source. Serves the per-page twins
// (/docs/getting-started.md), /llms.txt and /llms-full.txt, so all three say the same thing.

import { getCollection, type CollectionEntry } from 'astro:content';
import { docsSidebar } from '../docs-sidebar.mjs';

export type DocsEntry = CollectionEntry<'docs'>;

/**
 * Where a docs page's Markdown twin lives: the page's URL with its trailing slash swapped
 * for `.md`, so `/docs/getting-started/` → `/docs/getting-started.md` and `/docs/` →
 * `/docs.md`. The `.md` suffix is the convention agents and llms.txt tooling guess first.
 */
export function markdownPath(id: string): string {
  return `/${id}.md`;
}

/** The docs pages in sidebar order. Fails the build if a page is missing from the sidebar. */
export async function docsInSidebarOrder(): Promise<DocsEntry[]> {
  const entries = await getCollection('docs');
  const byId = new Map(entries.map((entry) => [entry.id, entry]));
  const ordered = docsSidebar.flatMap((group) =>
    group.items.map((item) => {
      const entry = byId.get(item.slug);
      if (!entry) throw new Error(`Sidebar slug "${item.slug}" has no docs page.`);
      return entry;
    }),
  );
  const missing = entries.filter((entry) => !ordered.includes(entry)).map((entry) => entry.id);
  if (missing.length > 0) {
    throw new Error(
      `Docs pages missing from src/docs-sidebar.mjs, so /llms.txt would skip them: ${missing.join(', ')}`,
    );
  }
  return ordered;
}

/**
 * One docs page as standalone Markdown: its title, description and body. `withSource` adds
 * a line naming the page's URL, for when it sits among others in /llms-full.txt.
 */
export function pageMarkdown(entry: DocsEntry, site: URL, { withSource = false } = {}): string {
  const parts = [`# ${entry.data.title}`];
  if (withSource) parts.push(`Source: ${new URL(`/${entry.id}/`, site)}`);
  if (entry.data.description) parts.push(`> ${entry.data.description}`);
  parts.push(bodyMarkdown(entry, site));
  return parts.join('\n\n') + '\n';
}

const asideOpen = /^:::(note|tip|caution|danger)(?:\[(.*)\])?\s*$/;
const asideClose = /^:::\s*$/;
const fenceOpen = /^\s*(`{3,}|~{3,})/;
const fenceMark = /^\s*(`{3,}|~{3,})\s*$/;

/**
 * The page body with the Starlight- and MDX-only syntax made plain:
 * - `:::note[Title]` … `:::` asides become blockquotes headed by the title (or the kind);
 * - MDX `import`/`export` lines are dropped, and a JSX component fails the build, since
 *   there is no plain-Markdown rendering of it to fall back on;
 * - root-relative links become absolute, and links to docs pages point at their twins, so
 *   the file still works once it has left the site.
 * Code fences pass through untouched.
 */
function bodyMarkdown(entry: DocsEntry, site: URL): string {
  const isMdx = entry.filePath?.endsWith('.mdx') ?? false;
  const out: string[] = [];
  let fence: string | undefined;
  let inAside = false;

  for (const line of (entry.body ?? '').trim().split('\n')) {
    const quote = (text: string) => out.push(inAside ? (text ? `> ${text}` : '>') : text);

    if (fence) {
      const closing = fenceMark.exec(line)?.[1];
      if (closing && closing[0] === fence[0] && closing.length >= fence.length) fence = undefined;
      quote(line);
      continue;
    }
    const opening = fenceOpen.exec(line);
    if (opening) {
      fence = opening[1];
      quote(line);
      continue;
    }

    const aside = asideOpen.exec(line);
    if (aside && !inAside) {
      const [, kind, title] = aside;
      inAside = true;
      quote(`**${title || kind![0]!.toUpperCase() + kind!.slice(1)}**`);
      quote('');
      continue;
    }
    if (inAside && asideClose.test(line)) {
      inAside = false;
      continue;
    }

    if (isMdx && /^(import|export)\s/.test(line)) continue;
    if (isMdx && /<[A-Z]/.test(line.replace(/`[^`]*`/g, ''))) {
      throw new Error(
        `${entry.filePath}: the Markdown twin has no rendering for MDX components; teach src/lib/agent-markdown.ts one.\n  ${line}`,
      );
    }

    quote(absoluteLinks(line, site));
  }
  if (fence || inAside) throw new Error(`${entry.filePath}: unclosed ${fence ? 'code fence' : 'aside'}.`);

  // Drop the blank line an import block leaves at the top.
  return out.join('\n').trim();
}

/** `](/docs/hooks/#x)` → `](https://mutato.dev/docs/hooks.md#x)`; other root paths just gain the origin. */
function absoluteLinks(line: string, site: URL): string {
  return line.replace(/\]\((\/[^)\s]*)\)/g, (_, target: string) => {
    const [path = '', hash = ''] = target.split(/(?=#)/);
    const docs = /^\/(docs(?:\/[a-z0-9-]+)*)\/?$/.exec(path);
    const resolved = docs ? markdownPath(docs[1]!) : path;
    return `](${new URL(resolved + hash, site)})`;
  });
}
