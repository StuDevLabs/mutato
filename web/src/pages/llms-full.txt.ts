// Every docs page in one Markdown file, in sidebar order, for an agent that wants it all at once.

import type { APIRoute } from 'astro';
import { docsInSidebarOrder, pageMarkdown } from '../lib/agent-markdown';

export const GET: APIRoute = async ({ site }) => {
  const pages = (await docsInSidebarOrder()).map((entry) =>
    pageMarkdown(entry, site!, { withSource: true }),
  );
  const intro = `# Mutato documentation\n\n> Every page of ${new URL('/docs/', site)} in one file. The index with a summary is ${new URL('/llms.txt', site)}.\n`;
  return new Response([intro, ...pages].join('\n---\n\n'), {
    headers: { 'Content-Type': 'text/plain; charset=utf-8' },
  });
};
