// Renders the site's raster brand images into public/:
//
//   og-card.png           1200×630 share card (og:image / twitter:image)
//   apple-touch-icon.png  180×180, from favicon.svg on a solid cream square
//   icon-192.png          web app manifest icons, from favicon.svg
//   icon-512.png
//   favicon.ico           16 + 32 px PNGs in an ICO wrapper, for agents that only ask for /favicon.ico
//
// The card is an HTML page screenshotted by headless Chrome, so it uses the real Fredoka files and
// the mascot artwork straight out of src/components/Mascot.astro. The icons go through sharp.
// favicon.svg itself is the source and is never written.
//
//   npm run brand-images                  # CHROME=/path/to/chrome to pick the browser
//   npm run brand-images -- --html out.html   # also keep the card's HTML, to tweak it in a browser

import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import sharp from 'sharp';

const web = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const pub = join(web, 'public');
const CREAM = '#fef4dc';

const htmlOut = (() => {
  const i = process.argv.indexOf('--html');
  return i > 0 ? resolve(process.argv[i + 1]) : null;
})();

// ---------- share card ----------

function mascotSvg() {
  const src = readFileSync(join(web, 'src/components/Mascot.astro'), 'utf8');
  const start = src.indexOf('<svg');
  const end = src.indexOf('</svg>') + '</svg>'.length;
  const open = src.indexOf('>', start) + 1;
  // Swap the component's templated opening tag for a plain one; the body is static SVG.
  const viewBox = /viewBox="([^"]+)"/.exec(src.slice(start, open))[1];
  return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="${viewBox}" class="mascot" aria-hidden="true">${src.slice(open, end)}`;
}

function font(weight) {
  const file = join(web, `node_modules/@fontsource/fredoka/files/fredoka-latin-${weight}-normal.woff2`);
  const data = readFileSync(file).toString('base64');
  return `@font-face { font-family: 'Fredoka'; font-weight: ${weight}; font-display: block;
    src: url(data:font/woff2;base64,${data}) format('woff2'); }`;
}

// Mirrors the landing page (src/styles/landing.css): cream dotted paper, ink outlines, hard
// offset shadows, Fredoka display type with the red "on purpose".
const cardHtml = () => `<!doctype html>
<html><head><meta charset="utf-8"><style>
${font(500)}
${font(600)}
${font(700)}
:root {
  --cream: ${CREAM}; --cream-panel: #fffdf6; --ink: #23201c; --green: #3fa34d;
  --green-dark: #2f8c3c; --red: #ff5a3c; --dot: #e7ba5f;
}
* { box-sizing: border-box; }
html, body { margin: 0; width: 1200px; height: 630px; overflow: hidden; }
body {
  background: var(--cream);
  background-image: radial-gradient(var(--dot) 2px, transparent 2px);
  background-size: 28px 28px;
  background-position: 6px 8px;
  color: var(--ink);
  font-family: 'Fredoka', sans-serif;
  display: flex; align-items: center;
  padding: 0 56px 0 44px; gap: 28px;
}
.mascot { width: 410px; height: auto; flex: none; transform: rotate(-3deg); }
.copy { flex: 1; display: flex; flex-direction: column; align-items: flex-start; }
.pill {
  background: var(--green); color: #fff;
  border: 3.5px solid var(--ink); border-radius: 99px; box-shadow: 4px 4px 0 var(--ink);
  padding: 8px 24px; font-weight: 600; font-size: 28px; letter-spacing: .01em;
}
h1 {
  margin: 28px 0 34px; font-weight: 700; font-size: 84px; line-height: 1.06;
  letter-spacing: -0.02em;
}
h1 em { color: var(--red); font-style: normal; }
.url {
  background: #fff; border: 3.5px solid var(--ink); border-radius: 16px;
  box-shadow: 5px 5px 0 var(--ink); padding: 10px 24px;
  font-weight: 600; font-size: 30px;
}
</style></head><body>
${mascotSvg()}
<div class="copy">
  <div class="pill">Mutation testing for .NET</div>
  <h1>Break your code <em>on&nbsp;purpose</em>.</h1>
  <div class="url">mutato.dev</div>
</div>
</body></html>`;

function findChrome() {
  if (process.env.CHROME) return process.env.CHROME;
  for (const c of ['google-chrome', 'google-chrome-stable', 'chromium', 'chromium-browser']) {
    try {
      execFileSync('which', [c], { stdio: 'ignore' });
      return c;
    } catch {}
  }
  throw new Error('No Chrome/Chromium on PATH; set CHROME=/path/to/chrome');
}

async function renderCard() {
  const dir = mkdtempSync(join(tmpdir(), 'mutato-og-'));
  try {
    const html = cardHtml();
    const page = join(dir, 'card.html');
    const shot = join(dir, 'card.png');
    writeFileSync(page, html);
    if (htmlOut) writeFileSync(htmlOut, html);
    execFileSync(
      findChrome(),
      [
        '--headless=new',
        '--disable-gpu',
        '--hide-scrollbars',
        '--no-first-run',
        '--no-default-browser-check',
        `--user-data-dir=${join(dir, 'profile')}`,
        '--force-device-scale-factor=1',
        '--window-size=1200,630',
        // Lets the data: fonts settle before the shot.
        '--virtual-time-budget=3000',
        `--screenshot=${shot}`,
        `file://${page}`,
      ],
      // Headless Chrome can stall on a locked keyring through D-Bus; it needs none here.
      { stdio: 'ignore', env: { ...process.env, DBUS_SESSION_BUS_ADDRESS: 'disabled:' } },
    );
    const out = join(pub, 'og-card.png');
    const info = await sharp(shot)
      .resize(1200, 630, { fit: 'fill' })
      .png({ compressionLevel: 9, palette: true, quality: 95, effort: 10 })
      .toFile(out);
    console.log(`og-card.png          ${info.width}×${info.height}, ${info.size} bytes`);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}

// ---------- icons ----------

const svg = readFileSync(join(pub, 'favicon.svg'));

// favicon.svg is a 64-unit rounded square; rasterise it at the target size (not scaled from one
// big bitmap) so small sizes keep crisp outlines.
const icon = (size) => sharp(svg, { density: (72 * size) / 64 }).resize(size, size);

async function writeIcon(name, size, flatten) {
  let img = icon(size);
  // iOS draws its own rounded mask and fills transparent corners black, so the touch icon is
  // a full cream square.
  if (flatten) img = img.flatten({ background: CREAM });
  const info = await img.png({ compressionLevel: 9 }).toFile(join(pub, name));
  console.log(`${name.padEnd(20)} ${info.width}×${info.height}, ${info.size} bytes`);
}

// An ICO file whose entries are PNGs (valid since Windows Vista; every current browser reads it).
async function writeIco(sizes) {
  const pngs = await Promise.all(sizes.map((s) => icon(s).png({ compressionLevel: 9 }).toBuffer()));
  const header = Buffer.alloc(6 + 16 * sizes.length);
  header.writeUInt16LE(0, 0); // reserved
  header.writeUInt16LE(1, 2); // type: icon
  header.writeUInt16LE(sizes.length, 4);
  let offset = header.length;
  sizes.forEach((s, i) => {
    const e = 6 + 16 * i;
    header.writeUInt8(s >= 256 ? 0 : s, e);
    header.writeUInt8(s >= 256 ? 0 : s, e + 1);
    header.writeUInt8(0, e + 2); // palette colours
    header.writeUInt8(0, e + 3); // reserved
    header.writeUInt16LE(1, e + 4); // colour planes
    header.writeUInt16LE(32, e + 6); // bits per pixel
    header.writeUInt32LE(pngs[i].length, e + 8);
    header.writeUInt32LE(offset, e + 12);
    offset += pngs[i].length;
  });
  const ico = Buffer.concat([header, ...pngs]);
  writeFileSync(join(pub, 'favicon.ico'), ico);
  console.log(`favicon.ico          ${sizes.join('+')} px, ${ico.length} bytes`);
}

await renderCard();
await writeIcon('apple-touch-icon.png', 180, true);
await writeIcon('icon-192.png', 192, false);
await writeIcon('icon-512.png', 512, false);
await writeIco([16, 32]);
