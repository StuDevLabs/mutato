# E31 — Console UI spike: Spectre.Console vs XenoAtom.Terminal.UI vs Hex1b

> **Outcome (2026-07-04): XenoAtom.Terminal.UI adopted.** The inline live
> dashboard shipped into `Mutato.Cli` behind a `RunUi` presentation boundary
> (`RunUi.cs` / `LiveRunUi.cs`): live on interactive terminals, byte-stable
> plain output when piped / `--plain` / `NO_COLOR`. The demos below remain as
> the comparison record.

**Question:** the `mutato` CLI output is plain text today. What should the visual
experience be — a richer inline console (progress bars, live status, colored
report) or a full-screen TUI dashboard? And which library?

**Method:** one shared deterministic fake run (`Shared/Simulation.cs`) that
mirrors the real engine's phases and data — discover → csc-mutato build →
coverage baseline → warm sweep (156 mutants, 7 workers, shared queue) with
overlapped cold lane → summary + survivor diffs. All three demos consume the
identical `IAsyncEnumerable<SimEvent>` stream, so they compete purely on
presentation and DX.

```bash
cd experiments/E31_ConsoleUi
dotnet run --project SpectreDemo   -- --fast   # inline rich console
dotnet run --project XenoAtomDemo  -- --fast   # reactive inline live region
dotnet run --project Hex1bDemo     -- --fast --auto-exit   # full-screen TUI
```

`--fast` ≈ 4s, default ≈ 9s, `--slow` ≈ 25s (real-run pacing).

## The contenders

| | Spectre.Console 0.57.2 | XenoAtom.Terminal.UI 3.7.5 | Hex1b 0.165.0 |
|---|---|---|---|
| What it is | Rich *console* rendering: markup, tables, live progress | Reactive retained-mode terminal UI (inline **and** fullscreen) | React-style declarative TUI (fullscreen, alt-screen) |
| Author / since | community (spectreconsole org), 2020 | Alexandre Mutel (xoofx), Jan 2026 | Mitch Denny, Dec 2025 |
| GitHub | 11.5k ★, 173 open issues | 276 ★, 4 open issues | 168 ★, 67 open issues |
| License | MIT | BSD-2-Clause | MIT |
| TFMs | netstandard2.0 / net8 / net9 / net10 | net10.0 only | net8.0 |
| Deps | Spectre.Console.Ansi, System.Memory, Bcl.TimeProvider | XenoAtom.Terminal + XenoAtom.Ansi | M.E.Logging.Abstractions, QRCoder |
| Model | immediate: you render widgets / drive Progress ctx | `State<T>` bindings auto-invalidate visuals; loop callback | rebuild widget tree per frame, `Invalidate()` to redraw |
| Inline (scrollback preserved) | yes — its whole model | yes — `Terminal.Live(...)` | no — alternate screen only |
| Full-screen TUI | no (Live can fake it, awkward) | yes — `Terminal.Run(...)` / `TerminalApp` | yes — its whole model |
| Non-TTY / CI degradation | automatic capability detection | (see demo notes) | n/a fullscreen; headless automation harness for tests |
| Testability | IAnsiConsole injectable, snapshot-friendly | headless backend in test pkg | first-class: automator, input sequences, SVG/ANSI snapshots |

## Demo notes

### SpectreDemo — inline rich console (~140 LOC)

`Status()` spinner per setup phase (leaves a `✓ … (0.4s)` line in scrollback),
then one `Progress()` block: overall bar with a live killed/survived/timeout
tally in its description plus one indeterminate lane per worker (w1–w7 + cold)
showing the mutant currently under test. Final report: score panel,
`BreakdownChart` of outcomes, per-file survivor diffs via `Rule` + markup.

- DX: everything worked first try; the immediate-mode API is well-trodden and
  heavily documented. Markup escaping (`EscapeMarkup()`) needed on code snippets.
- Friction: you can't freely mix `Progress` with other live widgets — one live
  render at a time; tally-in-description is the workaround. Worker lanes as
  progress tasks are a slight abuse (indeterminate bars just pulse).
- Non-TTY: automatic degradation; piped output stays readable, exits clean.

### XenoAtomDemo — reactive inline live region (~272 LOC)

The distinctive bit: `Terminal.Live(view, onUpdate, options)` renders a
retained visual tree **inline** (no alternate screen, scrollback preserved,
cell-diff updates, synchronized output ?2026). All mutable UI values are
`State<T>` cells; the visual tree is built once (`Markup`, `ProgressBar`,
`BreakdownChart`, worker-lane `TextBlock`s) and bindings auto-invalidate when
the event pump mutates state. `StopAndKeepVisual` keeps the final dashboard in
scrollback, then plain `Terminal.WriteMarkupLine` appends the survivor report.

- DX: compiled first try against the inspected API — very regular surface
  (every property takes value / `Func<T>` / `Binding<T>`). Zero manual redraw
  logic. Live `BreakdownChart` was ~5 lines. `VisualSnapshotRenderer` +
  `CellBufferSvgExporter` produced `capture.svg` even from a headless run.
- Friction: docs have gaps (the live-mode page 404s; threading rules for
  `State<T>` are undocumented — demo routes all mutations through `onUpdate`).
  Under a PTY that doesn't answer cursor-position queries the region collapsed
  to 1 column until `stty cols` was set (real terminals unaffected). net10-only.
- Non-TTY: `Terminal.IsInteractive` feature-detect → plain event-log fallback;
  `WriteMarkupLine` auto-strips ANSI when redirected.

### Hex1bDemo — full-screen TUI cockpit (~515 LOC)

Alternate-screen dashboard: header InfoBar (phase + elapsed), progress bar +
tally, pipeline panel (✓/▶ per phase), 8 worker lanes, BreakdownChart + legend,
and a scrolling per-mutant results feed. On completion it switches to a
FigletText score screen with survivor diffs; `q`/Ctrl+C to quit,
`--auto-exit` for unattended runs. See `capture-run.txt` / `capture-run.svg`
(mid-run) and `capture-done.*` (score screen) — captured **headlessly** by the
demo itself (`--headless-capture`) using Hex1b's automation API.

- DX: compiled first try; React-style rebuild-from-snapshot + `app.Invalidate()`
  from the event pump is dead simple. Huge widget set for a 0.x (charts, figlet,
  templated virtualized lists, InfoBar). Excellent XML docs; the repo's 60+
  samples beat the docs site.
- The headless-testing story is the best of the three by far: headless terminal,
  `WaitUntilTextAsync`-style automator, snapshots to SVG/HTML/ANSI/text — the
  whole verification ran unattended. We could screenshot-test a real
  `mutato` TUI in CI.
- Friction: no direct color on text — you wrap widgets in theme panels
  (key-based theming, under-documented; needed source-diving). Single
  maintainer, fast-moving 0.x API (already-obsoleted members, 67 open issues);
  pin the version. SVG snapshots are heavy (~600–800 KB/frame). net8 TFM.

## What the spike says about TUI vs rich console

A mutation run is a batch pipeline. The output users act on — score, phase
timings, survivor diffs — belongs in scrollback and CI logs. An
alternate-screen TUI vanishes on exit (the Hex1b demo must re-render its
summary or lose it), can't run piped/CI without a fallback path, and adds an
input loop we don't otherwise need. The inline demos keep the live feel
*and* leave a permanent record: spinner lines → live dashboard region → final
frame kept in scrollback → report tail. Full TUI would only pay off for an
*interactive* surface (browsing survivors, re-running individual mutants,
watch mode) — a separate `mutato tui`-style command, not the default output.

## Recommendation

1. **Default UX: inline live dashboard, not a full TUI.** Pattern proven by
   both inline demos: setup ✓ lines → live region (overall bar, tally, worker
   lanes, outcome chart) → final frame kept → survivor report + score tail.
   Degrade to today's plain lines when `!IsInteractive` (CI unchanged).
2. **Library short-list: XenoAtom.Terminal.UI first, Spectre.Console as the
   conservative fallback.** XenoAtom's `State<T>` bindings + inline
   `Terminal.Live` + `StopAndKeepVisual` map 1:1 onto the engine's event
   stream and needed the least ceremony; risk is its age (Jan 2026, 276★,
   docs gaps) — mitigated by xoofx's track record and a 2-package BSD dep.
   Spectre is battle-tested and netstandard2.0-broad but composing
   bar+lanes+chart fights its one-live-widget model. Both demos share the
   same event-consumer shape, so the real engine should expose an
   `IRunObserver`/event boundary (the SSE `LiveDashboard` already half-exists)
   and keep the renderer swappable.
3. **Hex1b: not for default output, but keep it on the radar** for a future
   interactive survivor-explorer/watch mode — its headless snapshot testing is
   uniquely good and would make TUI CI-testable.

## Recommendation

<!-- RECOMMENDATION -->
