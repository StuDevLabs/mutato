// @ts-check
// The docs sidebar, shared by Starlight (astro.config.mjs) and /llms.txt, which lists the
// pages in the same groups and order. Add a page here and both pick it up.

/** @satisfies {import('@astrojs/starlight/types').StarlightUserConfig['sidebar']} */
export const docsSidebar = [
  {
    label: 'Start here',
    items: [
      { label: 'Overview', slug: 'docs' },
      { label: 'Before getting started', slug: 'docs/before-getting-started' },
      { label: 'Getting started', slug: 'docs/getting-started' },
    ],
  },
  {
    label: 'Guides',
    items: [
      { label: 'How it works', slug: 'docs/how-it-works' },
      { label: 'Configuration', slug: 'docs/configuration' },
      { label: 'Running in CI', slug: 'docs/ci' },
      { label: 'Cooperative hooks', slug: 'docs/hooks' },
      { label: 'Agents and background runs', slug: 'docs/agents' },
    ],
  },
];
