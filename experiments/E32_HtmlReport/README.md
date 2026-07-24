# E32 — HTML report tech spike (2026-07-11)

> **SHIPPED 2026-07-24** as the default `mutation-report.html`: the V4 hybrid
> architecture below, productionized in `src/Mutato.Cli/HtmlReport.cs` +
> `src/Mutato.Cli/Assets/report.{js,css}` — with one deviation: the client app is
> hand-written vanilla JS (no framework, no Node toolchain) since the shootout
> showed the app itself is tiny; the payload shape is unchanged. See
> `docs/HTML-REPORT.md`.

Question: what should the `--html` mutation report be built with, given it must be
**static** and viewable directly in GitHub Actions results (the 2026-02 non-zipped
artifact viewer)?

## The constraint that decides everything (verified empirically)

Uploaded probes with `actions/upload-artifact@v7` + `archive: false` on this repo and
inspected how the viewer serves them (run 29167317770, capability probe = `multifile/index.html`):

| Capability | Result |
|---|---|
| `archive: false` artifact | **exactly ONE file** — the upload step *fails* with 2+ files |
| Served from | Azure blob (`productionresultssa*.blob.core.windows.net`), signed URL, `Content-Disposition: inline`, **no CSP header** |
| HTML renders | ✅ |
| Inline `<style>` | ✅ |
| Inline `<script>` | ✅ **runs** (full Lit web-component app boots fine) |
| External css/js, images, relative links | ❌ all dead — sibling files are separate hashed blobs |

So the report must be a **single self-contained .html** (inline CSS + JS + data).
Multi-file report sites, external CDNs, lazy-loaded chunks: all impossible in this viewer.
JS is allowed but must never be *required* to see content if we want the report to also
survive stricter hosts (PR-comment renderers, `gh api` piping, email attachments).

## Options measured

| Option | Payload (min, before data) | Verdict |
|---|---|---|
| **V2: custom C#-generated, zero-JS** (`report-gen.cs` → `v2-static.html`) | **~20 KB CSS/HTML scaffold** (36 KB total incl. 43-mutant sample + sources) | ✅ **recommended** |
| **V1: `mutation-testing-elements`** (Stryker's viewer, we already emit its schema) (`v1-mte.html`) | 224 KB (Lit + Tailwind + Prism, single dist file) | ✅ works; free fallback, generic look |
| React + `@pierre/diffs` (diffs.com CodeView) | **10.5 MB** (inlines every Shiki grammar/theme) | ❌ non-starter for inline artifact |
| Shiki in-browser (core + csharp + 1 theme + JS regex engine) | 265 KB | ❌ unnecessary — we highlight at gen time |
| CodeMirror read-only (+ legacy clike mode) | 274 KB | ❌ it's an editor; wrong tool |
| TanStack (router/table/virtual) | — | ❌ only meaningful inside an SPA we don't need |

Key insight: **syntax highlighting is a generation-time problem, not a runtime one.**
The CLI already has Roslyn in-process; token classification (`CSharpSyntaxTree` keywords /
strings / numbers / comments / trivia) gives GitHub-quality highlighting for free, emitted
as `<span class>`s. Every JS-highlighter option exists to solve a problem we don't have.

## The V2 prototype (`report-gen.cs`)

File-based C# app (`dotnet report-gen.cs -- <stryker.json> <out.html>`), reads the
`--json` Stryker-schema report mutato already writes. Zero JavaScript:

- sidebar file browser with per-file score meters + killed/survived/no-coverage chips
- summary table view; per-file views switched purely by CSS `:target` (anchor = SPA route)
- Roslyn-classified source with line numbers (CSS counters), mutant spans underlined and
  tinted by status (worst status wins on overlap), survived lines flagged in the gutter,
  `title` tooltips with mutator + description, line anchors (`#f1L42`) linkable from the
  per-file mutant table
- statuses: Killed/Timeout → killed; Survived; NoCoverage; Ignored (data mutants, excluded
  from score) — same buckets as the console report

Scaling note: payload ≈ sum of mutated source files + ~1.5× markup overhead; Dekaf-sized
runs (3k mutants, ~100 files) land ~1–3 MB, fine for a blob-served static page. If it ever
matters, prune to files-with-mutants (already implicit) and drop no-coverage-only sections.

## Recommendation

1. Replace `MutantPresenter.RenderHtml` with the V2 approach (port `report-gen.cs` into
   `Mutato.Cli`, reuse the in-memory catalog instead of re-reading JSON). Keep zero-JS as
   the baseline; *optionally* add a few KB of inline vanilla JS later (filter box, collapse
   killed) since scripts are confirmed to run — progressive enhancement only.
2. Keep `--json` as-is: anyone who wants the Stryker viewer/dashboard ecosystem can point
   `mutation-test-report-app` at it; `v1-mte.html` shows we can also offer a
   `--html-flavor stryker` for ~20 LOC + a 224 KB embedded resource if demand appears.
3. CI recipe: upload the html with `actions/upload-artifact@v7`, `archive: false` — the
   run page then links straight to the rendered report.

Fixed along the way: `--json`/`--html` into a nonexistent directory crashed the CLI *after*
the whole run finished (`Orchestrator` now creates the parent dir).

## Round 2 — client-side rendering explored properly (same day)

Brief: don't dismiss "render in the browser" on the naive numbers; try harder on
@pierre/diffs, try non-React ecosystems, keep static generation as a baseline.

### @pierre/diffs CAN be subset — and it's genuinely good

The 10.5 MB naive bundle is all of Shiki's ~220 grammars + ~60 themes inlined (the lib
lazy-loads them via `bundledLanguages`; a single-file bundle inlines everything). With two
esbuild alias shims (`clientside/shim*`):

- `shiki` → `@shikijs/core` + JS regex engine + **csharp grammar only**
- `@pierre/theming/themes` → **pierre-dark + pierre-light only**

| build | minified | gzipped |
|---|---:|---:|
| naive (all grammars/themes) | 10.5 MB | 1.86 MB |
| + csharp-only shiki shim | 2.42 MB | 394 KB |
| + 2-theme shim | 828 KB | 214 KB |
| + react → preact/compat | **486 KB** | **120 KB** |

`v3-pierre-preact.html` (519 KB / 124 KB gz with data) is a working single-file report:
`File` component with `lineAnnotations` rendering mutant chips under mutated lines,
Pierre-dark Shiki highlighting, filterable sidebar. Verified rendering under preact/compat.
Feature-fit is real: line annotations, Shiki `DecorationItem` spans, and native diff views
(original vs mutated) would be first-class if we ever show mutant diffs.

### Framework shootout (identical minimal report app, vite 8 prod builds)

| framework | version | minified JS | gzipped |
|---|---|---:|---:|
| React 19 | 19.2.7 | 191 KB | 59.5 KB |
| Svelte 5 | 5.56.4 | 36 KB | 14.3 KB |
| Lit | 3.3.3 | 16 KB | 6.3 KB |
| Preact | 10.29.7 | 14 KB | 6.0 KB |
| SolidJS | 1.9.14 | 13 KB | 5.5 KB |
| vanilla | — | 1.8 KB | 0.9 KB |

React is the only unjustifiable choice (10–14× the others). Preact/Solid are effectively
free; Lit's shadow DOM hurts Ctrl-F/global styling in a report; Svelte 5 ships a real
runtime now (14 KB gz).

### V4 — the hybrid, and the actual sweet spot

`v4-hybrid.html`: **client-side rendered app (Preact) over a Roslyn-prehighlighted
payload** — `report-gen.cs` with a `.json` output path emits per-line highlighted HTML
strings + mutant lists; `clientside/v4-entry.jsx` renders sidebar/summary/file views with
live file filter and killed/survived status toggles. This is the "React + JSON payload"
architecture the brief asked about, minus the one thing the browser is bad at here
(bundling a highlighter):

| | v4 hybrid | v3 pierre+preact |
|---|---:|---:|
| app bundle | 18 KB (5.8 KB gz) | 486 KB |
| total file (43-mutant demo) | **47.8 KB / 11 KB gz** | 519 KB / 124 KB gz |

Same visual class as the pierre demo (chips under lines + span-level mutant underlines
*inside* highlighted code), 11× smaller, no shiki/wasm/grammar payload, and the payload
JSON is framework-agnostic — the UI could later be rewritten in Solid/vanilla without
touching the CLI. Payload cost: highlighted lines ≈ 1.4× raw source (28.3 KB vs 20.4 KB
for the demo).

### Round 3 — mutant toggling (2026-07-12)

Requested UX, implemented in V4: **default view is the original code** with small
superscript indicator pills at each mutation site (⚠ survived / ✓ killed / · no-coverage,
native tooltip with mutator + change). **Clicking an indicator applies that mutation to
the displayed code**; clicking again (or `revert`) restores the original. Mutants on the
same line form a **radio group** — activating one deactivates the other; an active line
also shows a chip row listing the whole group for switching.

How it works, and why the hybrid makes this cheap:
- `report-gen.cs` splices each mutant's replacement into the source, re-highlights via
  Roslyn, and ships the affected line(s) as `mutatedLines` in the payload — so the
  *mutated* code renders with identical highlighting, no browser-side highlighter. It
  also injects the `<button class="mi" data-m data-line>` indicators into the line HTML.
- the app composes displayed lines = original lines with active mutations' ranges
  substituted (`compose()` in `clientside/v4-entry.jsx`); indicator clicks arrive via
  event delegation since they live inside prehighlighted `innerHTML`.
- payload cost: 28 → 66 KB for the 43-mutant demo (one prehighlighted line per mutant);
  total file 88 KB / 13.7 KB gz. Multi-line replacements substitute line ranges; line
  numbers keep original numbering ("·" for inserted continuation lines).
- known spike limits: radio group = same start line (two same-line mutants can't be
  active simultaneously — by design); a multi-line active mutant visually consumes any
  indicators on its continuation lines until reverted; `MutatedLines` re-highlights the
  whole file per mutant (fine here; batch or snippet-scope it for 3k-mutant runs).

### Updated recommendation

- **Architecture: V4 hybrid.** CLI emits the report payload (prehighlighted lines +
  mutants) and inlines it into a single HTML with a prebuilt, embedded JS app.
  Zero-JS V2 remains the no-build fallback if we'd rather avoid a Node toolchain in CI;
  the payload/visuals are shared either way.
- **Framework: Preact (or Solid).** Committed either way; both are ~6 KB gz. React itself: no.
- **@pierre/diffs: viable but not worth it for v1** — 120 KB gz vs 11 KB gz total for the
  same perceived quality, and its diff/virtualization strengths go unused in a report
  that shows files + annotations. Revisit if we ever want interactive original-vs-mutated
  diff views; the shims in `clientside/` prove the path.
- Build integration if we adopt V4: `web/`-style npm dir with esbuild, bundle checked in
  or built in CI and embedded as a resource string in `Mutato.Cli` at pack time.

## Files

- `report-gen.cs` — V2 generator (file-based app, `Microsoft.CodeAnalysis.CSharp@5`)
- `v2-static.html` — V2 output for the demo report
- `v1-mte.html` — single-file mutation-testing-elements embed (`mte-bundle.js` + demo JSON)
- `demo-report.json` — sample run on `sample/SampleLib` with statuses flipped for variety
  (`mutation-report.json` = the untouched real run, 100% covered score)
- `multifile/` — the capability probe uploaded by `.github/workflows/report-spike.yml`
- `v3-pierre-preact.html` — @pierre/diffs + preact/compat single-file report (shimmed shiki)
- `v4-hybrid.html` — preact app over Roslyn-prehighlighted JSON payload (recommended shape)
- `clientside/` — entries, alias shims, and `build.sh` for v3/v4 (deps: esbuild,
  @pierre/diffs, react, react-dom, preact); framework shootout artifacts lived in
  /tmp/fw-shootout (numbers in this README)
