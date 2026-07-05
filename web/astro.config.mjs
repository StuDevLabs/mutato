// @ts-check
import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';

// The public production URL. Update `site` once the Cloudflare domain is final;
// it only affects absolute URLs (sitemap, canonical, og:url).
export default defineConfig({
  site: 'https://mutato.dev',
  integrations: [
    starlight({
      title: 'Mutato',
      description:
        'Mutation testing for .NET. Mutato breeds tiny mutants into your code and finds out which ones your tests let slip past.',
      logo: {
        src: './src/assets/mutato-mark.svg',
        alt: 'Mutato',
      },
      social: [
        {
          icon: 'github',
          label: 'GitHub',
          href: 'https://github.com/slang25/mutation-testing-play',
        },
      ],
      // The landing page lives at src/pages/index.astro; docs are namespaced
      // under /docs so the custom home page owns the root route.
      customCss: ['./src/styles/theme.css'],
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
          ],
        },
      ],
    }),
  ],
});
