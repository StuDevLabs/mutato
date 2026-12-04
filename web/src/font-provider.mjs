// The font provider astro.config.mjs uses: Astro's npm provider, reading the Fontsource packages
// in node_modules and never a CDN, with two gaps filled for Astro 7.4.
//
// - With `remote: false` the provider names each file by a file:// URL, which Astro's font
//   fetcher can't read (it takes http(s) URLs or absolute paths), so each one becomes a path.
// - It labels no face with its subset, so a family's `subsets` drops nothing and a <Font>
//   preload filtered by subset matches nothing. The subset is read from the Fontsource file
//   name (fredoka-latin-ext-wght-normal.woff2 → latin-ext), then faces outside the family's
//   `subsets` are dropped.
import { fileURLToPath } from 'node:url';
import { fontProviders } from 'astro/config';

// Fontsource names files <family-id>-<subset>-<weight | axis>-<style>.woff2. Listing the subsets
// keeps a hyphenated family id (jetbrains-mono) from being read as one; latin-ext precedes latin
// so the longer name wins.
const subsetPattern =
  /-(latin-ext|latin|cyrillic-ext|cyrillic|greek-ext|greek|vietnamese|hebrew|math|symbols)-(?:\d+|wght|wdth|standard)-(?:normal|italic)\.woff2?$/;

/** @param {string} url */
export function fontsourceSubset(url) {
  return subsetPattern.exec(url)?.[1];
}

const npm = fontProviders.npm({ remote: false });

/** @type {typeof npm} */
export const fontsourcePackages = {
  ...npm,
  async resolveFont(options) {
    const resolved = await npm.resolveFont(options);
    if (!resolved) return resolved;
    const wanted = options.subsets;
    const fonts = [];
    for (const font of resolved.fonts) {
      let subset;
      for (const source of font.src) {
        if (!('url' in source)) continue;
        if (source.url.startsWith('file:')) source.url = fileURLToPath(source.url);
        subset ??= fontsourceSubset(source.url);
      }
      if (subset === undefined) {
        throw new Error(`No Fontsource subset in the file name of ${options.familyName}: ${JSON.stringify(font.src)}`);
      }
      if (wanted && !wanted.includes(subset)) continue;
      fonts.push({ ...font, meta: { ...font.meta, subset } });
    }
    return { ...resolved, fonts };
  },
};
