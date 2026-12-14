# mutato-gui

The window `mutato --gui` opens: a live view of a run, built with [Rune](https://github.com/anomalyco/rune).
The design is in [`docs/run-gui/PLAN.md`](../docs/run-gui/PLAN.md), and the wire format, which is the only
contract with the .NET side, is in [`docs/run-gui/FEED.md`](../docs/run-gui/FEED.md).

```
crates/gui-model   the feed, the run model folded from it, feed sources, a synthetic run. No Rune.
crates/mutato-gui  the window: Rune views over the model (map, source view, sidebar, frame, run log).
feeds/             recorded feeds from real runs, for replay.
```

## Working on it

You never need mutato to work on a view:

```sh
cargo run -p mutato-gui -- --demo 2000 --speed 4          # a synthetic run, 4x real time
cargo run -p mutato-gui -- --replay feeds/<name>.feed.jsonl  # a recorded run, real time
cargo run -p mutato-gui -- --replay <file> --speed 0      # all of it at once
```

Rune's own flags work in debug builds and are taken before the app sees its arguments, which is why
the app says `--until` and `--show` rather than `--at` and `--file` (both Rune's). For example, this renders
a PNG headless, 16 seconds into a demo run, with a file open:

```sh
cargo run -p mutato-gui -- --demo 600 --until 16 --show Hedging --snap out.png --size 1280x820 --settle
```

The window follows the system's light or dark appearance, and the switch at the right of the title bar steps
through system, light and dark. Both palettes follow the docs site (`theme.rs`). Add Rune's `--theme light` or
`--theme dark` to a snap to render one regardless of the system.

Record a real feed with `mutato … --gui-feed run.feed.jsonl` (with or without `--gui`).

## Tests

```sh
cargo test                                      # model reducer + headless clicks through the window
cargo test --release -p mutato-gui -- --ignored --nocapture frame_budget   # 20k-mutant frame budget
```

The headless tests drive Rune's real layout and hit testing with no window. State changed from a test must
go through `rt.update(..)`, as the app's `poll` does; a bare `rt.state.x = ..` doesn't re-run the view.

## Shipping

`scripts/build-gui.sh` builds a release binary into `gui/dist/<rid>/`, where `dotnet pack src/Mutato.Cli`
picks it up for that RID's tool package. CI (`.github/workflows/gui.yml`) builds all six RIDs as
artifacts. A RID with no binary packs without the window, and there `mutato --gui` says so and runs on.

## Rune

Rune is pre-release and git-only, pinned to one `dev` rev in `Cargo.toml`. Every Rune line, including the
`[patch.crates-io]` entries, must share that rev, and `rust-toolchain.toml` follows Rune's pin. To
bump: read `git show <rev>:Cargo.toml` upstream, align the patch list, and check that `cargo check` reports
no "Patch … was not used". The views are the only code that touches Rune, so an API change stays in
`crates/mutato-gui`.

Renovate opens one weekly "Rune" PR that moves every line to `dev`'s head. It won't build as it comes:
finish it on its branch by aligning the patch list and fixing the views. When the patch list changes, update
the crate names in `renovate.json`'s Rune `customManagers` entry to match.

Rune notes worth knowing:

- A `memo(id, ..)` element's key becomes `id`.
- A `virtual_rows` row's key becomes its virtual key.
- A `virtual_rows` list needs `.growth(GrowthSpec::default())`.
- A test that clicks reads positions with `rt.find(key)` and `rt.presented(key)`.
