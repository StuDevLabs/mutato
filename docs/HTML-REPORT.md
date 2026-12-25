# The HTML report (shipped 2026-07-24)

The default `.mutato/reports/mutation-report.html` artifact (E32's "V4 hybrid", productionized).
Design constraint that decides everything (verified in E32): the GitHub Actions
non-zipped artifact viewer serves **exactly one blob** — no sibling files, no CDNs,
no external css/js/fonts. So the report is one self-contained HTML file.

## Architecture

**Generation-time highlighting, browser-time interaction.**

- `src/Mutato.Cli/Records/HtmlReport.cs` — builds a JSON payload from the in-memory
  catalog: per-file **prehighlighted source lines** (Roslyn lexer classification →
  `<span class="kw|st|nm|cm|ty|pp">`), mutant spans wrapped with status classes
  and a `data-m`/`data-line` click hook, a survivor indicator button after each
  surviving span, and per-mutant **mutated lines** (`ml`) — the replacement
  spliced in and re-lexed, so the client can swap mutated code in with identical
  highlighting and zero browser-side highlighter.
- `src/Mutato.Cli/Assets/report.js` + `report.css` — a hand-written vanilla-JS app
  (~300 lines, no framework, no Node toolchain) embedded as resources and inlined
  into the shell. E32's framework shootout made Preact ~6 KB gz; vanilla is 0 and
  keeps the repo free of an npm build step. The payload is framework-agnostic —
  the UI could be rewritten without touching the generator.

## UX

- Sidebar: overall score (`–` when there is nothing to measure), led by the one
  the verdict and the break gate read (`thresholds.basis`: covered by default,
  or all-mutants), with the other under it when some mutants are covered and
  some aren't, composition meter,
  killed/survived/no-cover/data/pending chips, `all files ⁄ with survivors`
  toggle, file filter, per-file mini-meters. Under the score of a `--since` run, a neutral box of
  facts says it covers the changed lines only and names the ref and the merge base; a score that
  passed the break only by the miss a diff is excused is amber and says so.
- Summary view: survivor-first sorted file table + hero banner (coral "N
  surviving mutants" / green "no surviving mutants").
- File view: full highlighted source, survivor lines flagged in the gutter,
  **click an underlined expression to apply that mutation to the displayed
  code** (radio per line, detail row for the group, restore), per-file mutant
  table with covering-test names on survivors (uids prettified), `n`/`p`
  keyboard navigation across survivors, sticky file header with prev/next
  survivor buttons. A file's fluent-return survivors (`return this` → null, or an
  extension method's receiver, tagged by the rewriter; two or more in the file)
  fold into one expandable `survived ×N` row, and `n`/`p` visits the group once
  (#575). So do the survivors of a table written as calls: more than eight
  statements in a row that call the same method with fixed values only (#1115).
- **Visual weighting** (the file view has to read as code first). Statuses are
  ranked by how much attention they deserve: a killed mutant is a hairline
  underline, no-coverage gets a wash, a survivor gets underline + wash + an
  indicator button. Indicator buttons are **survivors-only** — one per mutant
  turned a dense line into confetti, and a fully-killed or fully-uncovered file
  said the same thing at every site instead of once in the header. Status icons
  are CSS masks (`--ic-*`), not text glyphs: `⚠`/`✓` get emoji-substituted by
  the platform font at unpredictable size and colour.
- Files with zero covered mutants show "–" rather than a fake 100%.
- Ligatures are disabled in the code pane (`>=` must never render as `≥` in a
  mutation diff).

## Notable implementation details

- **Snippet-scoped re-lexing**: `ml` re-lexes only the affected line range per
  mutant, not the whole file (O(file) per mutant would hurt on 3k-mutant runs);
  if a multi-line lexical token (raw string / block comment) crosses the snippet
  start, it falls back to a full-file lex.
- **Inline-script safety**: the payload and app are sanitized with
  `</` → `<\/` and `<!--` → `<\u0021--` (both JSON- and JS-valid escapes, and
  the only sequences that can corrupt an inline `<script>` block).
- Statuses: CompileError mutants are excluded (engine artifacts, same as the
  console report); data mutants (`--data-detail`) ship with `data:true` and are
  excluded from all score math; Pending renders neutrally (Ctrl-C partial runs).
- Payload size ≈ sources × ~1.5 + one prehighlighted line per mutant; the
  KnownVerdicts fixture report is 58 KB. Dekaf-scale (~3k mutants) lands ~1–3 MB,
  fine for a blob-served page.

## Testing

`tests/Engine.Tests/HtmlReportTests.cs` — black-box like the rest of the harness:
runs the CLI on the KnownVerdicts fixture (forced survivors/kills) with `--html`
and asserts the emitted file is self-contained, its payload parses, lines are
prehighlighted, every replacement mutant ships `ml`, survivors carry `coveredBy`,
indicator buttons are survivors-only while every mutant span stays clickable,
and the exit-code contract (2 with survivors) holds.

## CI recipe

```yaml
- run: dotnet mutato
- uses: actions/upload-artifact@v7
  if: always()
  with:
    name: mutation-report
    path: .mutato/reports/mutation-report.html
    archive: false   # serve the single file directly — the run page links the rendered report
```
