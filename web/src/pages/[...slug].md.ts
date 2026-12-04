// The Markdown twin of every docs page: /docs.md, /docs/getting-started.md, ...
// Each docs page links to its twin with <link rel="alternate" type="text/markdown">.

import type { APIRoute, GetStaticPaths } from 'astro';
import { docsInSidebarOrder, pageMarkdown, type DocsEntry } from '../lib/agent-markdown';

export const getStaticPaths = (async () =>
  (await docsInSidebarOrder()).map((entry) => ({
    params: { slug: entry.id },
    props: { entry },
  }))) satisfies GetStaticPaths;

export const GET: APIRoute<{ entry: DocsEntry }> = ({ props, site }) =>
  new Response(pageMarkdown(props.entry, site!), {
    headers: { 'Content-Type': 'text/markdown; charset=utf-8' },
  });
