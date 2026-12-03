# `mutato --gui`: a live window for a run

Status (2026-12-02): built. The window is in `gui/` and the feed writer is in `src/Mutato.Cli` (`GuiFeed`,
`GuiRunUi`, `GuiSession`). The M0 measurements are below. Checked end to end on macOS arm64: `mutato --gui`
on `sample/` opens the window, which outlives the run. A stand-in script sending `abort` stops the run (exit
130); the window's own button hasn't been pressed in a live run. Not yet built or run: the Windows and Linux
binaries. The CI workflow that builds them (`.github/workflows/gui.yml`) hasn't run.

## M0 results (macOS arm64, Rune `888cd328`)

- **Frame cost.** A headless benchmark replays 20,000 mutants through Rune's real view, layout and commit
  (`frame_budget_at_twenty_thousand_mutants`). It costs 2.4 ms mean and 3.2 ms p95 a frame at 143 verdicts
  a second, and 3.3 ms mean and 4.3 ms p95 at 861 verdicts a second. The budget at 60 fps is 16.7 ms.
  One canvas per tile, with each tile memoised on its file's version, is the whole trick.
- **Binary size.** The release binary is 26.6 MB (thin LTO, stripped, Rune's default features), not
  measured on Windows or Linux yet. Rune's audio, video and hunspell features are candidates to trim.
- **Pre-release friction.** The friction so far was small and all of it was found by Rune's debug-build
  messages. Memo and virtual-row keys replace an element's own key, and `virtual_rows` needs a
  `GrowthSpec`. `gui/README.md` lists these.

`mutato --gui` opens a native window beside the terminal while a run goes. It shows the same high-level
status the terminal's cards do (build, host, mutants, coverage pass, recheck, sweep), plus a **mutant map**:
one small square per mutant, grouped by source file. Squares take a lane's colour while that warm worker
runs them, then settle to the verdict's colour, like an old disk defragmenter. Clicking a file opens its
source with the mutants marked in place. Clicking a mutant shows its diff, its route, its covering tests and
what killed it.

The mockup is in [`mockup.html`](mockup.html). It's a self-contained page that simulates a run from build
to report. Add `#at=14` to the URL to jump to mid-sweep, or `#at=16file` to open the hand-written file.

The window is built with [Rune](https://github.com/anomalyco/rune), Anomaly's GPU-rendered native Rust UI
framework.

## Shape

```
 mutato (.NET, unchanged main thread)                      mutato-gui (Rust + Rune, its own process)
 ┌──────────────────────────────────────┐                  ┌───────────────────────────────────────────┐
 │ Orchestrator                         │                  │ main thread: rune::run(view); poll drains │
 │   └─ RunUi  (presentation boundary)  │                  │                                           │
 │        ├─ LiveRunUi / PlainRunUi     │   NDJSON feed    │ reader thread: stdin lines                │
 │        ├─ ReportingRunUi (detached)  │ ───────────────▶ │   └─ decode → Inbox, then wake the UI     │
 │        └─ GuiRunUi  (new decorator)  │      stdin       │                                           │
 │ BuildProgress ── build events ───────┤                  │ gui-model (pure crate): Feed → RunModel   │
 │                                      │ ◀─────────────── │   map · lanes · tallies · files · notes   │
 │ AbortSignal ◀── "abort" (optional) ──┤      stdout      │                                           │
 └──────────────────────────────────────┘                  └───────────────────────────────────────────┘
```

### Decisions and why

1. **A separate process, not an in-process library.** "Embedding" means the `mutato` tool package ships the
   `mutato-gui` binary and starts it. It does not mean loading Rust into the .NET process. Rune leaves no
   other sensible route:
   - Its event loop must own the platform main thread. The vendored winit panics on macOS otherwise, and
     the .NET main thread belongs to the orchestrator.
   - It has no C ABI on desktop. The only exported C entry points are for iOS and Android.
   - Its own `examples/background` already drives a window from stdin lines through `AppHandle`, which is
     exactly this design.
   - A GUI crash or a missing GPU can't take a run down with it.

2. **The GUI observes and never decides.** This is the same rule as the run trace. `--gui` changes
   nothing about scoring, scheduling or exit codes. If the binary is missing, there's no display, or the
   pipe breaks, the run prints one note and carries on exactly as it would have without the flag.

3. **The terminal stays as it is.** `GuiRunUi` is a decorator over whichever `RunUi` the run would have
   had (the same pattern as `ReportingRunUi`). The live cards, or the plain lines, still print.

4. **A feed of its own, fed from `RunUi`, not the run trace.** The trace already has much of the data
   (lane, mutant id, status, `killed_by`). But it's an observability format shaped by performance
   questions, it's off by default, its build spans arrive after the build ends, and it has no source spans.
   `RunUi` is the boundary the codebase already names for this ("the run reports structured events; a UI
   decides how to show them"), so the feed comes from there. The trace's tag list is a good checklist of
   what can be passed through.

5. **The window outlives the run.** When the feed ends, the GUI shows the final state and stays open to
   browse until it's closed. The CLI doesn't wait for it, and exits with its usual code.

6. **Closing the window doesn't abort the run.** An explicit "Abort run" button writes `abort` to stdout,
   which reaches `AbortSignal.RequestAbort` (the Ctrl-C path, with the same "press again to kill").

7. **Source text travels in the feed.** The catalog event carries each mutated file's text once, as
   `HtmlReport` reads it (CRLF normalised). The spans index that exact text, so an edit made mid-run can't
   skew the markers. It's a few MB at worst on a large target, which a pipe handles easily.

## The feed (v1)

This is one JSON object per line on the GUI's stdin. Every object has `ev` and `ms` (milliseconds since
`hello`). It's also the format `--gui-feed <file>` writes, so a recorded run can be replayed into the
window with `mutato-gui --replay run.feed.jsonl`. That replay is the GUI's development loop and its test
fixtures. Nobody should have to run mutato to work on a view.

| `ev` | Fields | From |
| --- | --- | --- |
| `hello` | `schema: 1`, `version`, `targets[]`, `suites[]`, `lanes`, `cold_slots` | `--gui` start |
| `phase` | `name` (`build`, `host`, `catalog`, `coverage`, `recheck`, `sweep`, `report`), `state` (`start`/`done`/`failed`), `detail` | `RunReporter.Enter` call sites + RunUi |
| `build` | `done`, `total`, `project` | `BuildProgress` (pipe logger attaches under `--gui` as it does for a trace) |
| `catalog` | `files[] {path, text, lang}`, `mutants[] {id, file, span:[l1,c1,l2,c2], op, symbol, replacement, route: warm\|cold, data, idiom}`, `unmapped` | `CatalogReady` (new overload with the catalog) |
| `suite` | `name`, `index`, `count`, `stage` (`coverage`/`sweep`) | `SuiteCovering` / `SuiteSweeping` |
| `coverage` | `done`, `total` | `BaselineProgress` (throttled to 10 Hz) |
| `covered` | `uncovered[]`, `covering{id:count}` | **new** `RunUi.CoverageKnown` hook |
| `baseline` | `green`, `passed`, `failed`, `cases` | `BaselineResult` |
| `sweep` | `warm`, `no_coverage`, `cold`, `cold_hard_kill_ms` | `SweepStarted` |
| `warm` | `lane`, `id`, `state` (`start`/`done`/`requeue`), `status`, `coop`, `hard`, `budget_ms` | `WarmStarted` / `WarmFinished` / `WarmRequeued` |
| `respawn` | `lane` | `Respawn` |
| `cold` | `id`, `state` (`queue`/`start`/`suite`/`done`), `status` | `Cold*` |
| `verdict` | `id`, `killed_by`, `elapsed_ms`, `path` | **new**, from the ledger once a verdict lands |
| `eta` | `left_ms` | `SweepEta`, 1 Hz |
| `note` | `text`, `warn` | `Note` / `Report` |
| `summary` | the `RunSummary` fields | `Summary` |
| `end` | `exit_code` | process exit |

Unknown `ev` values are ignored, and a field the GUI doesn't know is skipped, so the CLI can add data
without a lockstep release. `hello.schema` changes only for breaking changes.

### .NET changes

- `GuiRunUi : RunUi`, a decorator that serialises the events above onto a `Channel<string>`. One writer
  task drains it into the child's stdin, so the orchestrator never blocks on a slow window. When the
  sink falls behind, it collapses progress-only events (`build`, `coverage`, `eta`) and never drops verdicts;
  a sink with more than 128 MB unwritten (a window that stopped reading) is dropped instead.
- `GuiLauncher` finds the binary: `MUTATO_GUI` env, then `gui/mutato-gui` beside mutato. It starts the
  binary with redirected stdin and stdout, reads `abort` lines, and treats a broken pipe as "the window
  went away" (a note, then carry on).
- Two new `RunUi` hooks with no-op defaults, so nothing else changes:
  - `CatalogReady` gets the catalog itself, not just its counts.
  - `CoverageKnown(uncovered, coveringCounts)` is fired where the orchestrator already knows which
    mutants are warm, cold or uncovered.
- A `Verdict(id, detail)` hook from `VerdictLedger`, so the drill-down can name the killing test live. The
  first-failure uid is already captured by `RunSink.FirstFailedUid` and by the trace as `killed_by`.
- `BuildProgress`: under `--gui`, attach the pipe logger even when the run is plain (the trace already
  has this exception), and forward its counts to the feed.
- `--gui` and hidden `--gui-feed <path>` options in `CliApp`/`MutateOptions`. A detached run (`#641`)
  rejects `--gui` for now (see "Later").

### Tests

- In `Cli.Tests`, record a feed from a small fixture run and assert the event order and invariants:
  every `warm start` gets a `done` or `requeue`, ids match the catalog, and the counts in `summary`
  equal the sum of the verdicts.
- In `gui-model` (Rust, `cargo test`), feed reducer unit tests from recorded feeds, including truncated
  ones (a killed run), unknown events, and a requeue after a done.
- Rune's headless tooling (`--snap`, `--script`) gives screenshot tests of the views from a replayed feed,
  with no display needed. Use it in CI on Linux.

## The Rust side

```
gui/                       its own cargo workspace, outside the .NET solution
  Cargo.toml               rune pinned to one `dev` rev + its 9 [patch.crates-io] entries
  crates/gui-model/        no Rune dependency: feed types, reducer, RunModel, layout maths
  crates/mutato-gui/       Rune views, stdin reader, --replay, abort back-channel
  feeds/                   recorded feeds for replay and tests
```

**The model is separate from Rune.** `gui-model` holds everything that isn't drawing: the reducer, the
per-file tallies, what's running in each lane, and the tile packing. Rune is pre-release (about six weeks
old, git-only, "pin a rev of `dev`", no PRs accepted), so its API will move. Keeping it in one thin crate
means a Rune upgrade touches views only.

**Drawing the map without one element per mutant.** Rune's own measurements put a non-virtualised tree of
about 5k nodes at around 10 ms of CPU per frame to commit one change. A 20k-mutant target can't be 20k
`el()`s. Instead:
- Each file tile is one `canvas_with` element that paints its cells as rectangles.
- Each tile is wrapped in `memo(file_id, file_version, …)`, so only tiles whose mutants changed this frame
  re-commit (at most the lane count plus a few).
- Clicks use `on_pointer_move_local`/press with local coordinates, and the cell index is
  `row * cols + col`.
- The tile list is virtualised with `virtual_items` once a catalog outgrows the window.
- The pulse on running cells is the only animation, and it touches at most lanes + cold slots cells.

**The source view** is `virtual_rows` of line rows. Each row has the gutter number, the marker cells (a
tiny canvas) and the line as a `text().spans(…)` coloured by `rune_kit::syntax`, which has `csharp` and
`fsharp` lexers. Mutated spans get an underline in the status colour (or the lane colour while running).
The selected mutant inserts a diff row under its line. The read-only path avoids `CodeEditor`, which is an
editor.

**Sidebar:** tallies, lane rows and cold slots. Lane clocks are `Live<T>` values that tick without
re-running the view.

**Notes:** the run's lines are a one-line status bar, grouped by stage (setup, coverage, sweep, report), with
warnings first. Each group names its topics. Resting on one shows a card with a line per note, and clicking it
opens the run log drawer with the full text. `gui-model/src/notes.rs` reads the lines the way the terminal's
`CardNote` does, so the feed still carries them verbatim.

**Colour.** Lane colours come from a blue, violet, cyan and pink family, chosen to stay clear of the
verdict colours: green for killed, red for survived, amber for timeout, an outlined dark square for no
coverage. A cold one-shot is a hatched square, because it has no lane. Lanes past 8 reuse the hues at a
second lightness.

## Shipping it

- `Mutato.Cli` already packs as a .NET 10 platform-specific tool over six RIDs. Each RID package carries
  only its own `mutato-gui` binary, at `tools/net10.0/<rid>/gui/` in the package. It's staged from
  `gui/dist/<rid>/`, where `scripts/build-gui.sh` (or CI's pack job) puts it.
- CI gets a matrix job on native runners: macOS arm64/x64, windows-latest x64 and arm64 (cross from x64),
  and ubuntu x64/arm64. Each job runs `cargo build --release` and uploads the artifact into the pack step.
- **Cost:** Rune's hello world was about 23 MB in release without the tooling feature. That would add
  roughly 23 MB to each RID's tool package. Before committing to this, measure the real number in M0.
- **Runtime needs:** Linux needs `libxkbcommon` and `libwayland-client` (or X11) plus Vulkan or the CPU
  fallback. If they're missing, `--gui` says so in one line and the run continues.
- **macOS:** a bare binary started from a terminal can open a window, so no `.app` bundle is needed for v1.
  Signing and notarisation follow whatever the tool package does.

## Milestones

Each one ends in something runnable.

- **M0. Rune spike (go/no-go), 1–2 days.** A throwaway `mutato-gui` that replays a synthetic feed of 20k
  mutants into canvas tiles, and opens one real C# file with highlighting. Measure frame time while 8 lanes
  churn at a few hundred verdicts a second, on macOS, Windows and Linux, plus release binary size per OS.
  This decides whether Rune holds up, before any .NET work depends on it.
- **M1. The feed.** `GuiRunUi`, the two new hooks, `--gui-feed <file>`, and the `Cli.Tests` invariants.
  Record feeds from the sample projects and two real-world targets into `gui/feeds/`.
- **M2. Tracer bullet.** `--gui` launches the real binary (found through `MUTATO_GUI` in dev). The phase
  strip, the progress bar and a live map change colour during a real run, and the window stays open after.
- **M3. Drill-down.** The source view, mutant detail, inline diff and killing test, plus the unmapped
  (IL-only) bucket. Survivor filters: show only survived, or only one operator.
- **M4. Ship.** The CI matrix, packing into the RID packages, the graceful fallbacks, and
  `docs/run-gui/README.md` for users.
- **M5. Polish.** The abort button, clicking a lane to jump to its mutant, a keyboard path through
  survivors, and a light theme.

## Later

- **Attach to a detached run.** `mutato gui <run-id>` would follow the feed file a detached run writes
  next to its `status.json`. The feed is already a file format, so this is mostly plumbing.
- **Several suites.** The map could show which suite decided each verdict.
- **Run history.** Squares reused from an earlier run could show as such, faded until confirmed.

## Risks

- **Rune is pre-release.** It's git-only, has 9 patched transitive crates, and doesn't take PRs. The
  mitigations are the pinned rev, keeping `gui-model` separate, and the M0 go/no-go. A fallback renderer
  for the same feed (egui, or the existing HTML report served with SSE) stays possible precisely because
  the feed is the contract.
- **Package size.** See "Shipping it". If it's too much, the binary can be fetched on first `--gui` and
  cached instead.
- **Event volume.** Thousands of verdicts a second on a fast suite. The writer task batches lines, and
  the reader thread queues lines in the `Inbox` and wakes the UI through `spawn_waker` (at most every 16 ms);
  `poll` drains the whole inbox into the model in one go, so the GUI re-commits at most once a frame. End of
  input closes the inbox, and the next `poll` marks the run cut off unless `end` came first.
