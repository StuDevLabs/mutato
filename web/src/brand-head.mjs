// Icon, manifest and share-card tags for every page's <head>. PageHead.astro renders them on the
// hand-built pages (/ and /features/); astro.config.mjs passes them to Starlight for /docs/.
// The images come from scripts/render-brand-images.mjs (`npm run brand-images`).

// The public production URL; astro.config.mjs uses it as `site`.
export const site = 'https://mutato.dev';

const card = new URL('/og-card.png', site).href;
const cardAlt =
  'The Mutato mascot, a one-eyed mutant potato, beside the words: Break your code on purpose. Mutation testing for .NET.';

/** @type {{ tag: 'link' | 'meta', attrs: Record<string, string> }[]} */
export const brandHead = [
  // favicon.svg is linked separately (Starlight emits its own link for it). The ICO is for agents
  // that can't use SVG; `sizes` keeps Chrome from preferring it over the SVG.
  { tag: 'link', attrs: { rel: 'icon', href: '/favicon.ico', sizes: '32x32' } },
  { tag: 'link', attrs: { rel: 'apple-touch-icon', href: '/apple-touch-icon.png' } },
  { tag: 'link', attrs: { rel: 'manifest', href: '/site.webmanifest' } },
  { tag: 'meta', attrs: { property: 'og:image', content: card } },
  { tag: 'meta', attrs: { property: 'og:image:type', content: 'image/png' } },
  { tag: 'meta', attrs: { property: 'og:image:width', content: '1200' } },
  { tag: 'meta', attrs: { property: 'og:image:height', content: '630' } },
  { tag: 'meta', attrs: { property: 'og:image:alt', content: cardAlt } },
  { tag: 'meta', attrs: { name: 'twitter:image', content: card } },
  { tag: 'meta', attrs: { name: 'twitter:image:alt', content: cardAlt } },
];
