// Pages that are tools for working on the site rather than part of it. They live outside
// src/pages and get a route only under `astro dev`, so no build, and no deploy, contains them.
export default function devPages() {
  return {
    name: 'dev-pages',
    hooks: {
      'astro:config:setup': ({ command, injectRoute }) => {
        if (command !== 'dev') return;
        injectRoute({
          pattern: '/mascot-playground',
          entrypoint: new URL('../src/dev-pages/mascot-playground.astro', import.meta.url),
        });
      },
    },
  };
}
