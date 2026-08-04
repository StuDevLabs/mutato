// Rasterize the mascot SVG into the PNG the CLI embeds
// (assets/mutato-mascot.svg -> src/Mutato.Cli/Assets/mascot.png).
//
// A pre-render step is needed at all because SkiaSharp — which does the decode, resize
// and re-encode at runtime (see Mascot.cs) — has no SVG support in the core package.
//
// Run:  node assets/render-mascot.mjs      (needs `npm install` in web/ for sharp)
//
// Rendered oversized on purpose: cell pixel metrics vary from ~8x16 on a plain terminal
// to ~14x30 on a hidpi one, so the asset is sized for the largest case and every real
// display is a downscale (which resampling handles well; an upscale it would not).
import { readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';

const here = dirname(fileURLToPath(import.meta.url));
const repo = join(here, '..');
const sharp = createRequire(join(repo, 'web', 'package.json'))('sharp');

const WIDTH = 384;   // height follows the 240x284 viewBox

const svg = readFileSync(join(here, 'mutato-mascot.svg'));
const height = Math.round(WIDTH * (284 / 240));

const png = await sharp(svg, { density: 600 })
  .resize(WIDTH, height, { fit: 'fill' })
  .png({ compressionLevel: 9, palette: false })
  .toBuffer();

const out = join(repo, 'src', 'Mutato.Cli', 'Assets', 'mascot.png');
writeFileSync(out, png);

console.log(`${WIDTH}x${height} RGBA -> ${png.length} B PNG`);
console.log(`wrote ${out}`);
