# Contributing to Mutato

Thanks for looking! Mutato is an active prototype, so the most valuable contributions right now are
**real-world runs** (point it at a repository it's never seen and tell us what broke) and fixes to
what those runs expose.

## Getting set up

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) pinned in `global.json`
(`10.0.404`, `rollForward: latestFeature`). Everything else restores from NuGet.

```bash
git clone https://github.com/StuDevLabs/mutato
cd mutato
dotnet build Mutato.slnx
```

Run the CLI straight from source instead of installing the tool:

```bash
dotnet run --project src/Mutato.Cli -c Debug -- \
  --project sample/SampleLib/SampleLib.csproj \
  --test-project sample/SampleLib.Tests/SampleLib.Tests.csproj \
  --plain
```

> **Gotcha:** MSBuild's up-to-date check doesn't know about `csc-mutato`, so a rebuild can silently
> skip recompiling an instrumented target. If a change to the rewriter appears to have no effect,
> delete the target's `bin/`/`obj/` and try again.

## Tests

Two suites, layered by what they exercise. Both are TUnit, and both run in CI
([`engine-tests.yml`](.github/workflows/engine-tests.yml)): on Linux for every PR and push to
`main`, and on macOS nightly when `main` has changed (or on demand via `workflow_dispatch`).

`dotnet test --project tests/<Suite>` works too (`global.json` selects the Microsoft.Testing.Platform runner).

```bash
dotnet run --project tests/Rewriter.Tests       # fast: the C# rewrite core, in-process
dotnet run --project tests/FscRewriter.Tests    # the same tier for the F# front-end
dotnet run --project tests/Engine.Tests         # slower: full mutato runs over tests/fixtures/
```

- **`tests/Rewriter.Tests`** — the fine-grained tier. Drives the *real* rewrite core
  (`Support.cs`/`Backstop.cs`/`RewriteCore.cs` are source-linked, not reimplemented) over in-memory
  snippet compilations. Per snippet it asserts the mutant catalog, that every offered mutant
  **compiles** (the "never offer an invalid mutant" invariant), baseline behavioural parity
  (instrumented with no active mutant == pristine), and per-mutant activation. Runs in seconds —
  **new operator edge cases belong here first**.
- **`tests/Engine.Tests`** — the end-to-end ring: full `mutato` runs over `tests/fixtures/`. It pins
  the two invariants real-world runs proved we cannot assume: **baseline parity** and **known
  verdicts** (`tests/fixtures/KnownVerdicts` forces the fate of every mutation point; a run must
  reproduce `expected-mutants.tsv` exactly, by file/line/mutator/replacement/status). Regenerate
  with `UPDATE_EXPECTED_MUTANTS=1` **only** for intentional operator changes, and review the diff.
- **`tests/FscRewriter.Tests`** — the same corpus tier for `fsc-mutato`, in two tiers.
  - `Snippets.Rewrite` emits the snippet's mutated output with the real F# compiler, so "the
    catalog says X" implies "and it compiles".
  - `Snippets.Collect` runs no compiler at all. It is for claims about what collection offers
    or screens, which the backstop would otherwise mask
    ([`docs/arch/06-fsharp-collect-tier.md`](docs/arch/06-fsharp-collect-tier.md)).
- `tests/Cli.Tests` — CLI unit tests.
- `tests/Agent.Tests` — worker unit tests: the warm loop and the hosts' pure pieces.

Every fixture is distilled from a real incident (generator-backed partials, warnaserror+nullable
reverts, theory-row counting, cold-mutant class filters, guard gating, …). Don't "clean up" fixture
code — the weirdness is the point. The catalog and the layering policy live in
[`docs/ENGINE-REGRESSION-HARNESS.md`](docs/ENGINE-REGRESSION-HARNESS.md).

## Repository layout

| Path | What's in it |
| --- | --- |
| `src/Mutato.CscWrapper/` | The `csc-mutato` compiler wrapper: csc hook, `SchemataRewriter`, `GuardRewriter`, `Backstop`. |
| `src/Mutato.FscWrapper/` | `fsc-mutato` — the F# instrumentation front-end (MVP). |
| `src/Mutato.Cli/` | The `mutato` CLI: orchestrator (instrument → coverage → warm pool + cold `.cctor` + respawn), reports, terminal UI. One folder and namespace per module, listed in [`ARCHITECTURE.md`](ARCHITECTURE.md). |
| `src/Mutato.Agent/` | The worker: a startup hook in the suite's own process, its warm loop and one host per framework. `Contract/` is what the CLI and the worker both compile. |
| `src/Mutato.HostContract/`<br>`src/Mutato.MtpDriver/` | The corlib-only boundary between the MTP warm host and the framework driver, so the driver can bind whatever MTP version the suite ships. |
| `src/Mutato.Runtime/` | The dependency-free runtime (`MutantContext`); its source is embedded into `csc-mutato` and injected into targets. |
| `src/Mutato.Testing/` | The optional test-side hook library (`MutationTesting`, `MutationTimeGuard`) + the `/t:Mutate` target. |
| `sample/` | `SampleLib` (code under test) + `SampleLib.Tests` (TUnit/MTP) — the smallest end-to-end loop, and what the README demo records. |
| `assets/` | The mascot, plus `demo.tape` + `record-demo.sh` (see [The README demo](#the-readme-demo)). |
| `tests/` | `Rewriter.Tests`, `FscRewriter.Tests`, `Engine.Tests`, `Cli.Tests`, `Agent.Tests`, `fixtures/`. |
| `web/` | The Astro + Starlight site behind [mutato.dev](https://mutato.dev), deployed on push to `main`. |
| `docs/` | Design notes, roadmaps, and one `REALWORLD-*.md` writeup per repository Mutato has been run against. |
| `experiments/` | Historical, kept as the proof record (Harmony detours → Cecil IL weave → the source rewrite this engine grew from). Not part of the solution build. |

## The README demo

`assets/demo.svg` is an animated SVG of a real `mutato` run against `sample/`, recorded from
`assets/demo.tape`. Re-record it after any change to the terminal output:

```bash
brew install agentstation/tap/vhs   # the SVG-capable VHS fork; go install also works
./assets/record-demo.sh
```

The script builds the CLI, shims it onto `PATH` as `mutato`, warms NuGet/MSBuild, dirties a source
file so the recorded run genuinely builds and instruments, and then drives the tape. Nothing in the
tape is faked — the numbers on screen are that run's. Afterwards it puts back the root `viewBox`
(VHS omits it, and without one the SVG can't scale inside an `<img>`) and copies the result to
`web/public/demo.svg`, which is what the landing page serves — so re-record, don't hand-edit either
copy. The terminal geometry in the tape (`115x30`
cells) is tuned so the final summary lands exactly one screen tall; if the summary grows a line,
raise `Set Height` by ~16px per row rather than letting it scroll.

Two recorder traps, both already handled in the tape and worth knowing before you edit it:

- **`Env COLORTERM "truecolor"` must stay, and must stay below every `Set`.** Without it the UI
  layer downsamples its colours to the 256-palette, and this recorder drops every palette index
  `>= 16` — which silently flattens the legend swatches, the breakdown bar and the blue/teal/violet
  phase bars to plain foreground. And the evaluator applies `Set`/`Output`/`Require` only up to the
  first command of another type, so an `Env` placed above them throws away all the settings.
- The recorder paints its own cursor from the tracked position and ignores `DECTCEM`, so the block
  over the header line survives in the recording even though the CLI hides the cursor.

## Filing issues and PRs

Issues live in [GitHub Issues](https://github.com/StuDevLabs/mutato/issues). A bug report is most
useful with:

- the target repository (or a minimal reproduction) and the exact `mutato` command line,
- the `--plain` output of the run (it's byte-stable and paste-friendly),
- what you expected the verdicts to be.

For pull requests:

- Keep the change focused, and add the regression to the **cheapest** suite that can hold it —
  a `Rewriter.Tests` snippet before an `Engine.Tests` fixture.
- Run both suites locally before pushing; CI runs them on Linux per PR and on macOS nightly.
- Match the surrounding style (the repo's `.editorconfig` is authoritative) and keep comments
  explaining *why*, which is the convention throughout this codebase.
- C# layout is [Curb](https://github.com/nullean/curb)'s job, pinned in `dotnet-tools.json`: run
  `dotnet tool restore` once, then `dotnet curb format .` (or `scripts/format-changed.sh` for just
  your changes) before pushing. CI's `format` workflow fails on anything it would change.
  Bumping Curb or Fantomas is a reformat with its own steps: [`docs/agents/updating-curb.md`](docs/agents/updating-curb.md).
- If the change alters user-visible behaviour, update the docs under `web/src/content/docs/` (they
  are what mutato.dev serves) and the README if the summary there no longer holds.

New mutation operators have their own bar and their own backlog — read
[`docs/ROADMAP-MUTATORS.md`](docs/ROADMAP-MUTATORS.md) and
[`docs/MUTATOR-RUBRIC.md`](docs/MUTATOR-RUBRIC.md) first.

## License

By contributing, you agree that your contributions are licensed under the [MIT License](LICENSE).
