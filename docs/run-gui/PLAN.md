# `mutato --gui`: a live window for a run

Status (2027-01-02): built. The window is in `gui/` and the feed writer is in `src/Mutato.Cli` (`GuiFeed`,
`GuiRunUi`, `GuiSession`). It was first written in Rust with [Rune](https://github.com/anomalyco/rune) and
shipped that way up to 0.9.16; it's now C# on [XenoAtom.UI](https://xenoatom.github.io/ui/), over the same
feed. Checked end to end on Linux x64, from a packed tool: the window follows a run, outlives it, and both its
Abort button and a Ctrl-C in the terminal stop the run (exit 130). The C# window hasn't been run on macOS or
Windows yet.

## Measurements

Linux x64, both windows on the same 16-core box, given the same demo run.

| | Rust + Rune | C# + XenoAtom.UI |
| --- | --- | --- |
| Frame with 20,000 mutants on the map, 143 verdicts a second: mean / p95 | 2.2 / 2.9 ms | 2.3 / 3.8 ms |
| The window on disk, without licences | 49 MB, one file | 20 MB, three files |
| The window inside a package (zipped) | 23 MB | 10 MB |

The budget at 60 fps is 16.7 ms. The C# figure comes from `FrameBudget` (`gui/README.md`), whose test
application adds some work of its own to every frame. What keeps it low in both is the same: a tile draws all
its squares itself, and draws again only when one of its own mutants changed.

`mutato --gui` opens a native window beside the terminal while a run goes. It shows the same high-level
status the terminal's cards do (build, host, mutants, coverage pass, recheck, sweep), plus a **mutant map**:
one small square per mutant, grouped by source file. Squares take a lane's colour while that warm worker
runs them, then settle to the verdict's colour, like an old disk defragmenter. Clicking a file opens its
source with the mutants marked in place. Clicking a mutant shows its diff, its route, its covering tests and
what killed it.

The mockup is in [`mockup.html`](mockup.html). It's a self-contained page that simulates a run from build
to report. Add `#at=14` to the URL to jump to mid-sweep, or `#at=16file` to open the hand-written file.

The window is built with [XenoAtom.UI](https://xenoatom.github.io/ui/), a GPU-rendered .NET UI library, and
compiled with Native AOT.

## Shape

```
 mutato (.NET, unchanged main thread)                      mutato-gui (.NET, native code, its own process)
 ┌──────────────────────────────────────┐                  ┌───────────────────────────────────────────┐
 │ Orchestrator                         │                  │ UI thread: views read RunView's signals   │
 │   └─ RunUi  (presentation boundary)  │                  │                                           │
 │        ├─ LiveRunUi / PlainRunUi     │   NDJSON feed    │ reader thread: stdin lines                │
 │        ├─ ReportingRunUi (detached)  │ ───────────────▶ │   └─ decode → Inbox, then wake the UI     │
 │        └─ GuiRunUi  (new decorator)  │      stdin       │                                           │
 │ BuildProgress ── build events ───────┤                  │ Mutato.Gui.Model: Feed → RunModel         │
 │                                      │ ◀─────────────── │   map · lanes · tallies · files · notes   │
 │ AbortSignal ◀── "abort" (optional) ──┤      stdout      │                                           │
 └──────────────────────────────────────┘                  └───────────────────────────────────────────┘
```

### Decisions and why

1. **A separate process, not an in-process library.** The `mutato` tool package ships the `mutato-gui`
   program and starts it. Loading the window into mutato's own process would cost more than it saves:
   - The window system must own the platform's main thread (macOS insists), and that thread belongs to the
     orchestrator.
   - The library needs .NET 11, and mutato runs on .NET 10. As a native program of its own, the window asks
     nothing of the user's machine.
   - A GUI crash or a missing GPU can't take a run down with it.
   - The feed stays the whole contract, which is what let the window move from one language and framework to
     another without a change on mutato's side.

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
- In `Mutato.Gui.Tests`, feed reducer unit tests from recorded feeds, including truncated ones (a killed
  run), unknown events, and a requeue after a done.
- The same project uses the window by pointer and keyboard on a virtual clock, with no display needed, and
  lets the library use it at random. Pictures of every view are a command away (`gui/README.md`).

## The window's side

```
gui/                       its own solution and SDK (.NET 11), outside mutato's
  src/Mutato.Gui.Model/    no UI dependency: feed types, reducer, RunModel, source snippets
  src/Mutato.Gui/          views, stdin reader, --replay, abort back-channel
  tests/Mutato.Gui.Tests/  both, without a screen
  feeds/                   recorded feeds for replay and tests
```

**The model is separate from the UI library.** `Mutato.Gui.Model` holds everything that isn't drawing: the
reducer, the per-file tallies, and what's running in each lane. XenoAtom.UI is new, so its API will move, and
an upgrade touches the views only.

**Drawing the map without one visual per mutant.** A 20k-mutant target can't be 20k controls. Instead:
- Each file tile is one control that draws its cells as rectangles.
- A tile follows its own file's signal, so only tiles whose mutants changed since the last frame draw again
  (at most the lane count plus a few).
- A click's place in the tile gives the cell: `row * columns + column`.
- The pulse on running cells is the only animation, and it touches at most lanes + cold slots cells.

**The source view** is a virtual list of lines. Each row draws the gutter number, the marker cells and the
underlines itself, around one text block coloured by Tint's `csharp` and `fsharp` grammars. Mutated spans get
an underline in the status colour (or the lane colour while running). The selected mutant inserts a diff row
under its line.

**Sidebar:** tallies, lane rows and cold slots. The lane clocks read a ten-a-second timer, so a tick redraws
those few words and nothing else.

**Notes:** the run's lines are a one-line status bar, grouped by stage (setup, coverage, sweep, report), with
warnings first. Each group names its topics. Resting on one shows a card with a line per note, and clicking it
opens the run log drawer with the full text. `Mutato.Gui.Model/Note.cs` reads the lines the way the terminal's
`CardNote` does, so the feed still carries them verbatim.

**Colour.** Lane colours come from a blue, violet, cyan and pink family, chosen to stay clear of the
verdict colours: green for killed, red for survived, amber for timeout, an outlined dark square for no
coverage. A cold one-shot is a hatched square, because it has no lane. Lanes past 8 reuse the hues at a
second lightness.

## Shipping it

- `Mutato.Cli` already packs as a .NET 10 platform-specific tool over six RIDs. Each RID package carries
  only its own window, at `tools/net10.0/<rid>/gui/` in the package: the program, the two or three native
  libraries it loads, and their licences. It's staged from `gui/dist/<rid>/`, where `scripts/build-gui.sh`
  (or CI's pack job) puts it.
- CI gets a matrix job on native runners: macOS arm64/x64, windows-latest x64 and arm64 (cross from x64),
  and ubuntu x64/arm64. Each job publishes with Native AOT and uploads the folder for the pack step.
- **Cost:** see "Measurements".
- **Runtime needs:** Linux needs X11 or Wayland, and Vulkan or the CPU fallback. If they're missing, the
  window doesn't open and the run continues. The program also needs a glibc no older than that of the runner
  it was built on.
- **macOS:** a bare binary started from a terminal can open a window, so no `.app` bundle is needed for v1.
  Signing and notarisation follow whatever the tool package does.

## Milestones

Each one ends in something runnable.

- **M0. Spike (go/no-go).** A throwaway window that replays a synthetic feed of 20k mutants into tiles, and
  opens one real C# file with highlighting. Measure frame time while 8 lanes churn at a few hundred verdicts a
  second, plus release size. It was done on Rune, and decided the design before any .NET work depended on it.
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

- **XenoAtom.UI is new.** Its first release is days old, and it has one main author. The mitigations are exact
  package versions, the separate model, and tests that use the window the way a person does. Moving off Rune
  showed what a second move would cost: the views, and nothing on mutato's side.
- **Package size.** See "Shipping it". If it's too much, the binary can be fetched on first `--gui` and
  cached instead.
- **Event volume.** Thousands of verdicts a second on a fast suite. The writer task batches lines, and
  the reader thread queues lines in the `Inbox` and signals the UI thread, which drains the whole inbox into the model in one go,
  at most once a frame. End of input closes the inbox, and the run then reads as cut off unless `end` came first.
