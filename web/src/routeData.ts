// Starlight route middleware: points each docs page at its Markdown twin, so a tool that
// lands on the HTML finds the Markdown without guessing the URL pattern.

import { defineRouteMiddleware } from '@astrojs/starlight/route-data';
import { markdownPath } from './lib/agent-markdown';

export const onRequest = defineRouteMiddleware(({ locals, site }) => {
  const { entry, head } = locals.starlightRoute;
  // Docs pages only: Starlight's 404 route has a made-up entry and no twin.
  if (entry.id !== 'docs' && !entry.id.startsWith('docs/')) return;
  head.push({
    tag: 'link',
    attrs: {
      rel: 'alternate',
      type: 'text/markdown',
      href: new URL(markdownPath(entry.id), site).href,
      title: `${entry.data.title} (Markdown)`,
    },
  });
});
