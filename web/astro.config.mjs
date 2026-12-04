// @ts-check
import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';
import { satteri } from '@astrojs/markdown-satteri';
import { brandHead, site } from './src/brand-head.mjs';

// Starlight styles every markdown <table> as its own scroll box (display: block;
// overflow: auto), so a wide one scrolls sideways on a phone, but nothing lets a
// keyboard user focus it to scroll it (axe scrollable-region-focusable). Put each
// table in the tab order; focus lands on the table itself, which announces as one.
const focusableTables = {
  name: 'focusable-tables',
  element: {
    filter: ['table'],
    visit(node, ctx) {
      ctx.setProperty(node, 'tabindex', '0');
    },
  },
};

// `site` is the public production URL, kept in src/brand-head.mjs beside the share-card URL built
// from it. It only affects absolute URLs (sitemap, canonical, og:url, og:image).
export default defineConfig({
  site,
  // Astro's HTML compressor deletes — rather than collapses — whitespace that
  // sits between text and an adjacent inline tag, so a paragraph wrapped as
  // "…a test would\n<em>notice</em>…" ships as "wouldnotice". Left on, this
  // silently re-breaks every time a paragraph is rewrapped. It buys ~200 bytes
  // gzipped per page, which is not worth the words running together.
  compressHTML: false,
  // Fetch same-site pages on hover/focus so nav and docs hops feel instant.
  prefetch: { prefetchAll: true },
  markdown: { processor: satteri({ hastPlugins: [focusableTables] }) },
  integrations: [
    starlight({
      title: 'Mutato',
      description:
        'Mutation testing for .NET. Mutato breeds tiny mutants into your code and finds out which ones your tests let slip past.',
      logo: {
        src: './src/assets/mutato-mark.svg',
        // The site title "Mutato" sits right beside the mark, so the image needs no name.
        alt: '',
      },
      social: [
        {
          icon: 'github',
          label: 'GitHub',
          href: 'https://github.com/StuDevLabs/mutato',
        },
      ],
      // The landing page lives at src/pages/index.astro; docs are namespaced
      // under /docs so the custom home page owns the root route.
      customCss: ['./src/styles/theme.css'],
      head: brandHead,
      sidebar: [
        {
          label: 'Start here',
          items: [
            { label: 'Overview', slug: 'docs' },
            { label: 'Getting started', slug: 'docs/getting-started' },
          ],
        },
        {
          label: 'Guides',
          items: [
            { label: 'How it works', slug: 'docs/how-it-works' },
            { label: 'Configuration', slug: 'docs/configuration' },
            { label: 'Cooperative hooks', slug: 'docs/hooks' },
            { label: 'Agents and background runs', slug: 'docs/agents' },
          ],
        },
      ],
    }),
  ],
});
