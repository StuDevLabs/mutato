---
title: Reports and live GUI
description: Terminal dashboards, self-contained HTML reports, Stryker JSON output, and the live desktop window.
---

Every Mutato run writes a terminal summary and, by default, a self-contained HTML report. You can also emit Stryker-compatible JSON for external viewers, or open a live native window beside the terminal to watch workers score mutants in real time.

## Terminal output

### Live dashboard vs `--plain`

On an interactive terminal, Mutato draws an inline live dashboard covering the baseline pass, recheck, warm lanes, and cold runs, while setup and build lines remain in scrollback above it.

Pass `--plain` for line-oriented, byte-stable output without cursor rewrites. Plain mode turns on automatically when:

- standard output is redirected or piped,
- `NO_COLOR` or `CI` is set in the environment, or
- the session is not an interactive terminal.

### Reading the summary

At the end of a run, Mutato prints a compact ledger:

```text
  score     44.8%
  untested  34 of 67 mutants (51%) have no covering test — Operators.cs 34

  mutants   ✓ killed       30  █████████████████████▏
            ✗ survived      3  ██▏
            ○ no-cover     34  ████████████████████████

  phases    build        5.5s  ████████████████████████  89%
            coverage     0.3s  █▍                         5%
            warm         0.3s  █▍                         5%
            wall         6.2s

  workers   8 warm lanes · 33 mutants @ ~26 ms · 0 cold
  report    .mutato/reports/mutation-report.html · 3 survivors inside
```

- **`score`** — `killed / (killed + survived + no-cover)`, coloured by `thresholds.high` and `thresholds.break` (see [Configuration](/docs/configuration/)). Beside the percentage, Mutato notes whether the run cleared or missed `thresholds.break`, whether a `--since` run passed via the single-miss diff excuse, or `no score` if every warm run was hard-killed in test set-up or teardown.
- **Qualifying rows under `score`** — Shown only when relevant:
  - `scope` names the base ref and merge base on `--since` runs.
  - `untested` appears when more than 10% of mutants have no covering test, naming the top files to add tests for.
  - `collected` appears if compile-error recovery dropped candidates, so you can see the real denominator.
  - `untrusted` and `recheck` note unverified first-touch survivors, unconfirmed kills, or a skipped second baseline pass.
- **`mutants`** — Proportions across `✓ killed` (with timeout counts noted), `✗ survived`, and `○ no-cover`. When present, `◌ unconfirmed` kills and `◌ unverified` first-touch survivors appear on their own rows and are left out of the score.
- **`phases`** — Wall-clock breakdown across `build`, `coverage`, `warm`, overlapped `cold`, optional `audit`, and total `wall`.
- **`workers` and tail rows** — Warm lane count, respawns, covered warm mutants with average ms/mutant, and cold count, followed by any `hangs`, `trust`, `1st-touch`, `isolation`, `data` (`--data-detail`), and `report` rows.

### Inline survivor diffs (`--no-html`)

Pass `--no-html` to skip writing the HTML file and print every surviving mutant directly to stdout as an exact source diff, grouped by file with line, column, and operator category:

```text
  3 surviving mutants (test gaps):
╶─ Maths.cs ────────────────────────────────────────────────────
#29  Maths.cs:68:13                     Comparison  [SURVIVED]
      - if (qty > 10)
      + if (qty >= 10)
```

### The `init` mascot (`--mascot`)

`mutato init` draws a pixel mascot on terminals that support Kitty or iTerm2 inline graphics. It is only used during `mutato init`, never during mutation runs. Control it with `--mascot auto|always|never` or the `MUTATO_MASCOT` environment variable:

- `auto` *(default)* — draws only on interactive terminals that report graphics support, and skips pipes, `NO_COLOR`, `CI`, multiplexers (`tmux`/`screen`), and remote SSH sessions.
- `always` — forces drawing even under multiplexers or SSH (still disabled under `--plain`).
- `never` — disables the mascot.

### Graceful `Ctrl-C`

Pressing `Ctrl-C` once stops scheduling new mutants, lets in-flight mutants finish, prints the partial summary, writes partial reports (the HTML and JSON mark unfinished mutants as `Pending`), and exits with code `130`. Pressing `Ctrl-C` a second time exits immediately.

## The self-contained HTML report

By default, every run writes `.mutato/reports/mutation-report.html`. Override the path with `--html <path>` or `html-report` in `.mutato/config.json`. `mutato init` creates `.mutato/.gitignore` so reports stay out of source control.

The report is **one self-contained HTML file** with zero external stylesheets, scripts, fonts, or CDNs. Syntax highlighting is computed at generation time (including pre-highlighted mutated line snippets for every mutant), and the vanilla-JS UI, CSS, icon masks, and JSON payload are inlined into the single document. That makes it work offline, attach cleanly to tickets, and render directly inside the GitHub Actions artifact viewer (`archive: false`) and PR Artifacts tab.

### Interactive features

- **Sidebar and filters** — Displays the overall score, colour-graded composition meter, status chips (`killed`, `survived`, `no cover`, plus `unconfirmed`, `unverified`, `data`, `ignored`, `first touch`, and `pending` when present), an **`all files` / `with survivors`** toggle, and a live file-path filter.
- **Diff banners (`--since`)** — A neutral box under the score states `Changed lines only` with the `since` ref and merge base. If the run passed `thresholds.break` only because a diff is excused one miss, an amber notice calls that out.
- **Trust banner** — Pinned above the main content so caveats never scroll out of view. Issues that can invalidate verdicts (such as a non-idempotent suite or an isolation-audit divergence) appear in a prominent caution box; informational run notes (such as reused history) sit in a collapsible disclosure beside it.
- **Inline mutation preview** — In the file view, click any underlined expression (or a survivor indicator button, or **view** in the per-file table) to splice that mutant's replacement directly into the highlighted source code. A control bar beneath the line lets you switch between multiple mutants on the same line or click **restore original**. Indicator buttons are shown for survivors only so dense lines stay readable, while killed and uncovered spans remain clickable via their underline.
- **Keyboard navigation** — Press `n` (or `j`) and `p` (or `k`) to jump to the next or previous survivor across files, or use the sticky header's **prev** / **next** buttons.
- **Survivor folding** — To keep repetitive gaps from burying real ones, the report folds two idioms into single expandable `survived ×N` rows (which `n`/`p` visit once):
  - **Fluent returns** — Two or more `return this` → `null` (or extension-method receiver) survivors in the same file.
  - **Repeated call tables** — More than eight consecutive statements calling the same method with fixed values only (such as registration or mapping tables).
- **Accurate code rendering** — Font ligatures are disabled in the code pane so `>=` never renders as `≥` in a mutation diff, and files with zero covered mutants display `–` rather than a misleading `100%`.

## Stryker JSON report (`--json`)

Pass `--json <path>` (or set `json-report` in `.mutato/config.json`) to write a report following the standard Stryker `mutation-testing-elements` schema (`schemaVersion: "1"`). It works directly with Stryker's report viewer and dashboard, carrying `files`, `thresholds`, `testFiles`, `killedBy`, `coveredBy`, and exact source `location` and `replacement` spans.

Because external Stryker viewers compute the mutation score directly from mutant statuses, Mutato emits excluded verdicts as `"status": "Ignored"` and preserves the underlying outcome in `statusReason` so the viewer's score matches the console and HTML report:

| Mutato verdict | JSON `status` | `statusReason` prefix |
| --- | --- | --- |
| Unverified first-touch survivor | `Ignored` | `unverified: Survived` |
| Unconfirmed kill (alone re-score stopped early) | `Ignored` | `unconfirmed: Killed` (or `Timeout`) |
| Static data-table entry (`--data-detail`) | `Ignored` | `data-coverage: Killed` (or `Survived`, …) |
| Any mutant in a no-score run | `Ignored` | `no score: Killed` (or `Survived`, …) |
| Disabled by comment (`// mutation disable` / `// Stryker disable`) | `Ignored` | The comment's reason (or `no reason given`) |

On `--since` runs, the Stryker schema has no top-level diff field, so Mutato records the scope under `config.diff` (`label`, `since`, `base`, and `nothingToMutate` or `breakExcused` when applicable). On a no-score run, `config.noScore` records the reason.

## SARIF report (`--sarif`)

Pass `--sarif <path>` (or set `sarif-report` in `.mutato/config.json`) to write the run's test gaps as a [SARIF 2.1.0](https://docs.oasis-open.org/sarif/sarif/v2.1.0/sarif-v2.1.0.html) log, the format code-scanning services and editor extensions read. To show the gaps as alerts on GitHub, see [Survivors in code scanning](/docs/ci/#survivors-in-code-scanning).

Only mutants that need a test are in it:

| Mutato verdict | SARIF `level` |
| --- | --- |
| Survived | `warning` |
| No coverage | `note` |
| Killed, unverified, unconfirmed, static data-table entry, or disabled by comment | *(no result)* |

- **Rules** — Each operator is a rule, named as `exclude-operators` and `// mutation disable` take it (`block-removal`). Every log lists all of them, whatever the run found.
- **Locations** — Paths are relative to the root of the git checkout, or to the current directory outside git. A file outside that folder has an absolute `file://` URI. Each result covers the exact span that was mutated.
- **Identity** — `partialFingerprints` has the mutant's handle, the one `mutato survivors` lists. It stays the same until the mutant's own lines change.
- **Properties** — Each result has its `status`, `change`, `replacement`, `handle` and, in a run with several targets, `target`. The run has the score, the counts (with the unverified, unconfirmed and ignored mutants) and, under `--since`, the `diff` it covers.

A run stopped with `Ctrl-C` writes the gaps it had found and sets `executionSuccessful` to `false`. So does a no-score run, which lists no results. A `--since` run with nothing to mutate writes a log with no results.

## Live desktop GUI (`--gui`)

Run `mutato --gui` to open a native window (built with [XenoAtom.UI](https://xenoatom.github.io/ui/)) beside your terminal while a run executes. The window observes an NDJSON event feed from Mutato and never affects scheduling, verdicts, or exit codes; your normal terminal output continues unchanged.

- **Phases and workers** — Tracks each phase (build, coverage, recheck, sweep, report), live warm lanes, and cold slots.
- **Live mutant map** — Displays one cell per mutant, grouped by source file. Cells take a lane's colour while a warm worker is testing them, then settle into their final verdict colour (killed, survived, timeout, no coverage, or hatched for cold runs).
- **Source drill-down** — Click any file or cell to open syntax-highlighted C# or F# source with mutants underlined in place, inspect the inline diff, and see covering or killing tests.
- **Outlives the run** — When the run finishes, `mutato` exits with its normal exit code while the window stays open so you can keep browsing survivors. Closing the window does not stop the run; use the window's **Abort** button to trigger the same graceful stop as `Ctrl-C`.
- **Light, dark, and system themes** — Follows your operating system's appearance by default, with a title-bar toggle cycling through system, light, and dark themes. The system's high contrast and text size settings count too.

### Availability and limitations

- **Bundled per-RID binary** — Each platform-specific `mutato` tool package bundles its own `mutato-gui` binary. Set `MUTATO_GUI` to point at a custom binary path.
- **Graceful fallback** — If the `mutato-gui` binary is absent or no display is available (for example, Linux with neither `DISPLAY` nor `WAYLAND_DISPLAY` set), Mutato prints a single note and continues the run without the window.
- **Incompatible with `--detach`** — Combining `--gui` with `--detach` is rejected, because detached runs execute in the background without an attached window.

## GitHub Actions and detached runs

- **GitHub Actions** — Inside GitHub Actions, Mutato automatically writes a job summary with the score, outcome counts, linked surviving mutants, and a per-file table, and supports uploading the single-file HTML report as a PR artifact and, if you turn them on, inline survivor annotations. See [Running in CI](/docs/ci/).
- **Detached and agent runs** — `mutato run --detach` writes structured state, logs, reports, and `.mutato/runs/<id>/results.json` so you or a coding agent can inspect results with `mutato status`, `mutato survivors`, and `mutato mutant <handle>`. See [Using with coding agents](/docs/agents/).
