# mutato-gui

The window `mutato --gui` opens: a live view of a run, built with
[XenoAtom.UI](https://xenoatom.github.io/ui/) and compiled to native code. The design is in
[`docs/run-gui/PLAN.md`](../docs/run-gui/PLAN.md), and the wire format, which is the only contract with
mutato itself, is in [`docs/run-gui/FEED.md`](../docs/run-gui/FEED.md).

```
src/Mutato.Gui.Model    the feed, the run model folded from it, a synthetic run. No UI dependency.
src/Mutato.Gui          the window: views over the model (map, source view, sidebar, frame, run log).
tests/Mutato.Gui.Tests  the model's tests, and the window's, used by pointer and keyboard without a screen.
feeds/                  recorded feeds from real runs, for replay.
```

It needs the .NET 11 SDK, which `global.json` here asks for, so run the commands below from this folder. The
rest of the repo stays on .NET 10, and nothing in it references these projects. Users need neither: what ships
is a native program.

## Working on it

You never need mutato to work on a view:

```sh
dotnet run --project src/Mutato.Gui -- --demo 2000 --speed 4              # a synthetic run, 4x real time
dotnet run --project src/Mutato.Gui -- --replay feeds/<name>.feed.jsonl   # a recorded run, real time
dotnet run --project src/Mutato.Gui -- --replay <file> --speed 0          # all of it at once
dotnet run --project src/Mutato.Gui -- --demo 600 --until 16 --show Hedging  # 16 s into a run, a file open
```

The window follows the system's light or dark appearance and its high contrast and text size, and the switch in
the title bar steps through system, light and dark. Both palettes follow the docs site (`Palette.cs`).

Record a real feed with `mutato … --gui-feed run.feed.jsonl` (with or without `--gui`).

## Tests

```sh
dotnet test --project tests/Mutato.Gui.Tests
# pictures of every view, in each appearance, written to snapshots/ (not committed)
dotnet run --project tests/Mutato.Gui.Tests -- --treenode-filter "/*/*/Snapshots/*"
# what a frame costs with 20,000 mutants
dotnet run -c Release --project tests/Mutato.Gui.Tests -- --treenode-filter "/*/*/FrameBudget/*" --output Detailed
```

`Using_it_at_random_breaks_nothing` lets the library click, type and resize at random. Its message has the
shortest list of actions that still fails. Give it more seeds and actions after a change to the layout.

## How the views read the model

The model is plain data, folded line by line on the UI thread. `RunView` keeps signals beside it. A view that
reads `run.Model` runs again after each delivery; one that calls `run.Follow(file)` runs again only when a
mutant of that file changed. Everything drawn per mutant or per line goes through `Follow`, and a tile draws
its squares itself instead of holding a visual for each: that's what keeps a large run cheap.

## Shipping

`scripts/build-gui.sh` publishes the window into `gui/dist/<rid>/`: the program, the SDL and HarfBuzz
libraries it loads from beside itself, and the licences of everything inside. `dotnet pack src/Mutato.Cli`
bundles that folder into the RID's tool package. Native AOT doesn't compile for another operating system, so CI
(`.github/workflows/gui.yml`) builds the six RIDs on runners of their own. A RID with no window packs without
it, and there `mutato --gui` says so and runs on.

## XenoAtom.UI

The library is new, so expect its API to move. The packages must share one version; Renovate moves them in one
"gui" PR. Its package carries guides for agents (`skills/` in `xenoatom.ui`), which are the best documentation.

Worth knowing:

- Colours blend in linear light: a white wash needs far less alpha than a dark one to show as much.
- A single line of text shrinks before its neighbours do. Give what must stay readable `.Shrink(0)`.
- `ListView.ScrollTo` scrolls no further than it takes to show the row, and only the last call before a layout
  counts.
- The library closes the windows on a Ctrl-C whatever other handlers say (`Interrupt.cs`).
