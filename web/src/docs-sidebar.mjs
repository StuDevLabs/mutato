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
      { label: 'Migrating from Stryker.NET', slug: 'docs/migrating-from-stryker' },
    ],
  },
  {
    label: 'Guides',
    items: [
      { label: 'Scoping runs and selecting tests', slug: 'docs/scoping' },
      { label: 'Excluding and disabling mutants', slug: 'docs/excluding-code' },
      { label: 'Reports and live GUI', slug: 'docs/reports-and-gui' },
      { label: 'Running in CI', slug: 'docs/ci' },
      { label: 'Agents and background runs', slug: 'docs/agents' },
      { label: 'Cooperative hooks', slug: 'docs/hooks' },
      { label: 'F# support', slug: 'docs/fsharp' },
    ],
  },
  {
    label: 'Deep dives',
    items: [
      { label: 'How it works', slug: 'docs/how-it-works' },
      { label: 'Trusting the score', slug: 'docs/trusting-the-score' },
      { label: 'Performance and run history', slug: 'docs/performance-and-history' },
    ],
  },
  {
    label: 'Reference',
    items: [
      { label: 'Mutation operators', slug: 'docs/operators' },
      { label: 'Test frameworks and hosts', slug: 'docs/test-frameworks' },
      { label: 'Configuration', slug: 'docs/configuration' },
      { label: 'CLI reference', slug: 'docs/cli-reference' },
      { label: 'Troubleshooting', slug: 'docs/troubleshooting' },
    ],
  },
];
