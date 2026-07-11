# E32 — HTML report tech spike (2026-07-11)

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

## Files

- `report-gen.cs` — V2 generator (file-based app, `Microsoft.CodeAnalysis.CSharp@5`)
- `v2-static.html` — V2 output for the demo report
- `v1-mte.html` — single-file mutation-testing-elements embed (`mte-bundle.js` + demo JSON)
- `demo-report.json` — sample run on `sample/SampleLib` with statuses flipped for variety
  (`mutation-report.json` = the untouched real run, 100% covered score)
- `multifile/` — the capability probe uploaded by `.github/workflows/report-spike.yml`
