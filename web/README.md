# Mutato website

The Mutato marketing site + docs. Built with [Astro](https://astro.build) and
[Starlight](https://starlight.astro.build), deployed to Cloudflare via Wrangler.

- **Landing page** — `src/pages/index.astro` (custom "toy sticker" design, owns `/`).
- **Fonts** — Fredoka (display), Nunito (body) and JetBrains Mono (code), self-hosted from their
  Fontsource packages by Astro's `fonts` config in `astro.config.mjs` (latin and latin-ext
  only), with the npm provider patched in `src/font-provider.mjs`. `src/components/Fonts.astro`
  puts them in every `<head>`, with a fallback face sized to each font's metrics and a preload
  for the Fredoka and Nunito files the first screen needs. Use the `--font-fredoka`,
  `--font-nunito` and `--font-jetbrains-mono` variables, not the family names.
- **Benchmark chart** — `src/components/BenchmarkChart.astro` on the landing page: Stryker.NET
  against Mutato's first and second run. Its numbers live in `src/data/benchmarks.json`, written by
  `scripts/realworld/stryker-bench/mkdata.py` from real runs; don't edit the JSON by hand. The
  method and every result are in `docs/BENCHMARK-STRYKER-2026-12.md`.
- **Playground** — `src/pages/playground.astro` (interactive C# WASM playground at `/playground`).
  Runs the real `src/Mutato.CscWrapper` Roslyn rewriter client-side inside a module Web Worker
  (`wasm/worker.js`) built from `wasm/Mutato.Playground.Wasm.csproj` by `npm run build:wasm`
  (`scripts/build-wasm.mjs`), which publishes `_framework/` and packs the .NET 10 BCL reference
  assemblies into `public/playground-wasm/bcl-refs.zip` (gitignored). Shareable URLs compress
  code, options, active view and optional Expected vs. Got issue-triage notes into the URL hash.
- **Features page** — `src/pages/features.astro` (dedicated marketing overview at `/features`).
- **vs Stryker page** — `src/pages/vs-stryker.astro` (side-by-side comparison with Stryker.NET at `/vs-stryker`).
- **Docs** — `src/content/docs/docs/*` (Starlight, served under `/docs`).
- **Sponsor links** — the GitHub Sponsors URL lives once in `src/sponsor.mjs` (match it to the
  repo's `.github/FUNDING.yml`); the nav pill, footer, landing CTA and docs header read it.
- **Brand skin for docs** — `src/styles/theme.css`.
- **Light and dark** — the hand-built pages follow the system setting, or the docs' theme menu
  when a visitor picked light or dark there (`src/components/PageHead.astro` reads Starlight's
  `starlight-theme` key). Every themed colour is a `light-dark()` token at the top of
  `src/styles/landing.css`, whose dark side is the docs' Starlight palette; style new rules
  with those tokens (`--bg`, `--panel`, `--ink`, `--line`, `--band`…), not hex values.
- **Docs for agents** — `/llms.txt`, `/llms-full.txt` and a Markdown twin of every docs
  page (`/docs/getting-started/` → `/docs/getting-started.md`), built from the pages' source
  by `src/lib/agent-markdown.ts` and the endpoints in `src/pages/`. `/llms.txt` lists pages
  in sidebar order from `src/docs-sidebar.mjs`, which `astro.config.mjs` also reads; a page
  missing from it fails the build. `public/_headers` and `src/routeData.ts` advertise them.
- **Terminal demo** — `public/demo.svg`, a copy of the README's `assets/demo.svg`
  written by `assets/record-demo.sh`. Re-record with that script rather than
  editing either copy; `--post-only` reapplies just its fixes (viewBox, margin mat,
  reduced-motion stop) to the committed recording and copies it across.
- **Live-run video** — `public/media/mutato-gui.{av1,h264}.mp4` plus `mutato-gui-poster.avif`,
  the landing page's "Watch it run" section. A real `mutato --gui` run on lunr-core, recorded
  by the window itself (`--video`, see `gui/README.md`) and encoded at 1872×1200: AV1 first,
  H.264 for browsers without an AV1 decoder. The page loads it only once it scrolls into view
  (`preload="none"`), and `worker/index.js` serves it in byte ranges (see Deployment). The
  poster is downloaded up front on every visit, so it is a smaller still: 1248 px wide, AVIF at
  quality 55 (sharp), ~40 kB. A `poster` can't carry `srcset`, so that one size serves phones
  at 3x and desktops alike.
- **Mascot / logo** — `src/components/Mascot.astro`, `src/assets/mutato-mark.svg`,
  `public/favicon.svg`. The CLI's HTML report carries a copy of `public/favicon.svg`
  at `src/Mutato.Cli/Assets/logo.svg` (its header mark and tab icon) — change one,
  copy it across.
- **Mascot playground** — `src/dev-pages/mascot-playground.astro`, for giving and acting on feedback
  about the 3D mascot; see "Mascot playground" below. `integrations/dev-pages.mjs` serves it at
  `/mascot-playground/` under `npm run dev` only, so it is never built or published.
- **Share card and raster icons** — `public/og-card.png` (1200×630, `og:image`),
  `apple-touch-icon.png`, `icon-192.png`, `icon-512.png` and `favicon.ico`, all rendered by
  `npm run brand-images` (`scripts/render-brand-images.mjs`): the card is an HTML template
  shot by headless Chrome with the `Mascot.astro` artwork and Fredoka, the icons are
  `favicon.svg` through sharp. Rerun it after changing the mascot or favicon and commit
  the PNGs. The tags that link them live in `src/brand-head.mjs`.

## Local development

```bash
cd web
npm install
npm run build:wasm # compile web/wasm into public/playground-wasm/
npm run dev        # http://localhost:4321
```

Other scripts:

```bash
npm run build:wasm # publish Mutato.Playground.Wasm + pack .NET 10 ref assemblies
npm run build      # static build -> ./dist
npm run preview    # serve the built ./dist locally
npm run deploy     # build:wasm + build + wrangler deploy (needs Cloudflare creds)
npm test           # unit tests for integrations, playground state, worker/index.js
npm run mascot-shot -- '<link>' # render a mascot playground view to a PNG (needs npm run dev)
npx wrangler dev   # serve ./dist the way Cloudflare does, Worker included (build first)
```

## Mascot playground

With `npm run dev` running, `/mascot-playground/` shows the homepage's mascot in any look, from any
side, at any moment. It draws through the same `src/lib/mascot-hero/figure.ts` as the homepage, so
what is wrong there is wrong here. To give feedback: set up the view, write a note, pin the spots
meant, then **Copy picture** and **Copy notes** and paste both.

The notes hold a link and JSON: the looks and how far in each is, the clock, the camera, and for
each pin the part and material under it. The part is the Blender name to look for in `baku/`, and the
material's colour is in `src/lib/mascot-hero/toon.ts`. The clock alone drives all motion, so the link
brings back the very same frame. To see it, and again after a change:

```bash
npm run dev
npm run mascot-shot -- '<link from the notes>' --out before.png   # --notes prints the notes too
```

Only the link's hash is used, on the local site, so a link copied anywhere works. An open page
reloads into the same view when the code changes.

## Deployment

Pushes to `main` that touch `web/**` trigger `.github/workflows/deploy.yml`,
which builds the site and runs `wrangler deploy`. The site is a **Workers Static
Assets** deployment — `wrangler.jsonc` points at `./dist`.

The one piece of server code is `worker/index.js`, and it runs for the videos (`/media/*.mp4`) only
(`run_worker_first` in `wrangler.jsonc`); every other path is served by the asset server without
invoking it. The asset server ignores `Range` and always answers 200 with the whole file, and
iOS Safari won't play a `<video>` without 206 responses, so the Worker fetches the asset and
returns the requested bytes. Those requests count as Worker invocations; plain asset requests
don't. `public/_headers` sends `no-transform` on `/media/*` so Cloudflare never compresses the
video under the byte ranges.

Two repo secrets are required:

| Secret | Notes |
| --- | --- |
| `CLOUDFLARE_API_TOKEN` | Token with *Workers Scripts:Edit* permission. |
| `CLOUDFLARE_ACCOUNT_ID` | Target Cloudflare account id. |

Response headers, including the Content-Security-Policy, live in `public/_headers`. The policy
allows inline scripts by hash, not `'unsafe-inline'`: the build (`integrations/csp-hashes.mjs`)
hashes every inline `<script>` it emits and writes the list into `dist/_headers`, so a new inline
script needs nothing extra. It fails the build on inline event handlers (`onclick=`) and
`javascript:` URLs, which a hash can't allow; wire those up from a `<script>` instead.
`astro dev` and `astro preview` don't apply `_headers`; `npm run build && npx wrangler dev`
does, so check anything scripted there before it ships.

Update the `name` in `wrangler.jsonc` and `site` in `astro.config.mjs` to match
the final Worker name / production domain.
