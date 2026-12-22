// @ts-check
import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';
import { satteri } from '@astrojs/markdown-satteri';
import { brandHead, site } from './src/brand-head.mjs';
import { docsSidebar } from './src/docs-sidebar.mjs';
import { fontsourcePackages } from './src/font-provider.mjs';
import { sponsorUrl } from './src/sponsor.mjs';
import cspHashes from './integrations/csp-hashes.mjs';
import devPages from './integrations/dev-pages.mjs';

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
  // Self-hosted from the installed Fontsource packages (src/font-provider.mjs). Astro emits the
  // @font-face rules with each family's <Font> (src/components/Fonts.astro), plus fallback faces
  // sized to the web font's metrics, so text doesn't reflow when the font arrives. A family whose
  // fallbacks end in system-ui gets one for each platform's UI font (Segoe UI, Roboto, Helvetica
  // Neue, Arial); ending in sans-serif would give Arial alone, which Android lacks. Only latin and
  // latin-ext ship: the site is English, and the other scripts' subsets used to ride along in
  // every page's render-blocking CSS.
  fonts: [
    {
      provider: fontsourcePackages,
      name: 'Fredoka Variable',
      cssVariable: '--font-fredoka',
      options: { package: '@fontsource-variable/fredoka' },
      weights: ['300 700'],
      styles: ['normal'],
      subsets: ['latin', 'latin-ext'],
      fallbacks: ['system-ui'],
    },
    {
      provider: fontsourcePackages,
      name: 'Nunito Variable',
      cssVariable: '--font-nunito',
      options: { package: '@fontsource-variable/nunito' },
      weights: ['200 1000'],
      styles: ['normal'],
      subsets: ['latin', 'latin-ext'],
      fallbacks: ['system-ui'],
    },
    {
      provider: fontsourcePackages,
      name: 'JetBrains Mono',
      cssVariable: '--font-jetbrains-mono',
      options: { package: '@fontsource/jetbrains-mono' },
      weights: [400, 500],
      styles: ['normal'],
      subsets: ['latin', 'latin-ext'],
      fallbacks: ['ui-monospace', 'Menlo', 'monospace'],
    },
  ],
  markdown: { processor: satteri({ hastPlugins: [focusableTables] }) },
  integrations: [
    // The mascot playground, under `astro dev` only.
    devPages(),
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
        {
          icon: 'heart',
          label: 'Sponsor',
          href: sponsorUrl,
        },
      ],
      // The landing page lives at src/pages/index.astro; docs are namespaced
      // under /docs so the custom home page owns the root route.
      customCss: ['./src/styles/theme.css'],
      // Adds the site fonts (src/components/Fonts.astro) to Starlight's <head>.
      components: { Head: './src/components/DocsHead.astro' },
      head: brandHead,
      // src/pages/404.astro is the branded not-found page, in the landing page's style.
      disable404Route: true,
      sidebar: docsSidebar,
      // Adds the Markdown twin of each docs page as <link rel="alternate">.
      routeMiddleware: './src/routeData.ts',
    }),
    // Last, so it sees the final HTML (after Starlight's Pagefind pass).
    cspHashes(),
  ],
});
