// Rasterize the mascot SVG into the PNG the CLI embeds
// (assets/mutato-mascot.svg -> src/Mutato.Cli/Assets/mascot.png).
//
// A pre-render step is needed at all because SkiaSharp — which does the decode, resize
// and re-encode at runtime (see Mascot.cs) — has no SVG support in the core package.
//
// Run:  node assets/render-mascot.mjs      (needs `npm install` in web/ for sharp)
//
// Two deliberate departures from the web artwork, both because a terminal is not a page:
//
//   1. The radial AURA and the GROUND SHADOW are dropped. Both are light-background
//      devices. On the site's pale page the aura is a barely-there glow and the shadow
//      grounds him; on a dark terminal the aura becomes a conspicuous green haze and the
//      12%-black shadow is simply invisible. Worse, the aura's alpha never reaches zero
//      before the canvas edge, so it clipped into a faintly visible rectangle around the
//      image. Everything else — colours, outlines, the orbit ring — is untouched, so he is
//      still recognisably the same character.
//   2. Fully transparent margins are TRIMMED. With the aura gone most of the canvas was
//      empty, which would have wasted most of his cell box and left him rendered smaller
//      (and so softer) than the space allowed for.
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

const WIDTH = 384;          // final asset width; height follows the trimmed aspect
const RENDER_WIDTH = 1024;  // rasterize big, trim, then downsample — keeps the edges clean
const PAD = 6;              // a little breathing room around the trimmed silhouette, in final px

/** Drop one element, and fail loudly if the SVG no longer contains it — a silent no-op here
 *  would quietly bring the aura back and nobody would notice until it shipped. */
function drop(svg, pattern, what) {
  if (!pattern.test(svg)) {
    throw new Error(`could not find the ${what} in mutato-mascot.svg — has the artwork changed?`);
  }
  return svg.replace(pattern, '');
}

let svg = readFileSync(join(here, 'mutato-mascot.svg'), 'utf8');
svg = drop(svg, /\s*<ellipse[^>]*fill="url\(#mascotAura\)"[^>]*\/>/, 'aura ellipse');
svg = drop(svg, /\s*<ellipse[^>]*fill="rgba\(35,32,28,\.12\)"[^>]*\/>/, 'ground shadow ellipse');

// Rasterize large so the trim measures real geometry rather than a blocky approximation.
const full = await sharp(Buffer.from(svg), { density: 900 })
  .resize({ width: RENDER_WIDTH })
  .ensureAlpha()
  .raw()
  .toBuffer({ resolveWithObject: true });

// Alpha bounding box. Threshold above zero so a stray near-invisible pixel cannot veto the trim.
const { data, info } = full;
let minX = info.width, minY = info.height, maxX = -1, maxY = -1;
for (let y = 0; y < info.height; y++) {
  for (let x = 0; x < info.width; x++) {
    if (data[(y * info.width + x) * 4 + 3] > 2) {
      if (x < minX) minX = x;
      if (x > maxX) maxX = x;
      if (y < minY) minY = y;
      if (y > maxY) maxY = y;
    }
  }
}

const cropW = maxX - minX + 1;
const cropH = maxY - minY + 1;

// NB: sharp applies resize BEFORE extend regardless of chain order, so the padding is in
// FINAL pixels. Resize to the inner width and let the padding bring it up to exactly WIDTH.
const png = await sharp(data, { raw: { width: info.width, height: info.height, channels: 4 } })
  .extract({ left: minX, top: minY, width: cropW, height: cropH })
  .resize({ width: WIDTH - PAD * 2 })
  .extend({ top: PAD, bottom: PAD, left: PAD, right: PAD, background: { r: 0, g: 0, b: 0, alpha: 0 } })
  .png({ compressionLevel: 9, palette: false })
  .toBuffer();

const out = join(repo, 'src', 'Mutato.Cli', 'Assets', 'mascot.png');
writeFileSync(out, png);

const meta = await sharp(png).metadata();
console.log(`trimmed ${info.width}x${info.height} -> ${cropW}x${cropH}, asset ${meta.width}x${meta.height}, ${png.length} B`);
console.log(`wrote ${out}`);
