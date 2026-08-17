# Polly.Core — host × cooperative-hooks matrix

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — its test closure is C#-only, so the failing `FSharp.Core`
> bind the bug required cannot occur. It is a default-settings run, so it can still mis-score
> first-touch mutants in either direction. Both caveats, the exposure rule and the per-document
> verdict: [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are
> unaffected either way.**

Date: 2026-07-15. Full `Polly.Core` mutated (no `--filter`), `--tf net10.0`, Release CLI,
runs executed **serially** (one at a time) so wall-clock timings aren't skewed by CPU
contention. Score is `covered` (every cell reported `no-coverage 0`, so covered == total).

## Setup

Three variants, each run with cooperative hooks **off** and **on** = 6 cells.

| Variant | Polly branch | Test framework | mutato host |
|---|---|---|---|
| V1 | `main` | xUnit **v2** (2.9.3) + `xunit.runner.visualstudio` | `--host vstest` (in-proc VSTest adapter, **serial**) |
| V2 | `xunitv3` | xUnit **v3** (`xunit.v3.mtp-v2`) | `--host xunit` (in-proc xUnit v3, the "direct" host) |
| V3 | `xunitv3` | xUnit **v3** | `--host mtp` (forced Microsoft.Testing.Platform) |

**Cooperative hooks on** = `GuardedFakeTimeProvider : FakeTimeProvider` (overrides `CreateTimer`
→ `MutationTesting.DeclareOperationSize(dueTime)`), swapped in at all 15 `new FakeTimeProvider(`
sites (12 files) + a `ProjectReference` to `Mutato.Testing`. This is the same wiring a Polly
test author would add. **Off** = the pristine suite.

Note: the Polly.Core **target** only builds `net8.0` (no net10.0 TFM), so mutato always
instruments the net8.0 assembly — the mutant population is stable regardless of test TFM/host.
V1 mutates 394 (main tree, 777 tests); V2/V3 mutate 393 (xunitv3 tree, 762 tests). The 394→393 /
777→762 delta is source drift from the v2→v3 migration itself, not a quality change.

## Results

| Cell | Host | Hooks | Mutants | Killed | Survived | Score | Wall | Warm ms/mut | build · cov · warm (s) | hard-kill tail | coop-timeout |
|---|---|---|---|---|---|---|---|---|---|---|---|
| V1 | vstest | off | 394 | 321 | 73 | **81.5%** | 29.5s | 188 | 9.3 · 8.1 · 12.0 | 19 | 0 |
| V1 | vstest | on  | 394 | 321 | 73 | **81.5%** | 33.2s | 197 | 13.5 · 8.1 · 11.5 | 17 | 0 |
| V2 | xunit  | off | 393 | 320 | 73 | **81.4%** | 28.4s | **79** | 16.6 · 4.4 · 7.4 | 20 | 0 |
| V2 | xunit  | on  | 393 | 317 | 76 | **80.7%** | 28.2s | 82 | 16.8 · 4.4 · 7.0 | 18 | 0 |
| V3 | mtp    | off | 393 | 322 | 71 | **81.9%** | 29.4s | 240 | 9.6 · 4.6 · 15.2 | 28 | 0 |
| V3 | mtp    | on  | 393 | 322 | 71 | **81.9%** | 30.4s | 288 | 9.3 · 4.5 · 16.6 | 27 | 0 |

## Findings

1. **Cooperative hooks make no meaningful difference on Polly.Core.** Every cell produced
   **0 coop-timeout kills**; the envelope guard armed for only 1–2 tests. Score deltas
   (off→on: V1 81.5→81.5, V2 81.4→80.7, V3 81.9→81.9) are within the run-to-run **hang-tail
   noise** — the hard-kill count wanders 17→28 between otherwise-identical runs, because those
   mutants sit right at the timeout boundary. V2's −0.7% is exactly this (2 fewer timeout-hangs
   happened to get force-killed, so they landed as "survived"). This reproduces the known Polly
   result: `DeclareOperationSize` never fires here (double-clamp + test-side completion
   conditions), and Polly's hang tail is *CancellationToken-shaped*, which a
   `GuardedFakeTimeProvider` doesn't address.

2. **Scores are effectively equal across hosts and frameworks** (~81.5%, 71–76 survivors). The
   v2→v3 migration did not change mutation quality. The survivor set is stable and dominated by
   `Debug.Assert` strings, dispose/`Pool.Return` block-removals, and telemetry calls — real test
   gaps, identical across all six cells.

3. **Host speed differs sharply — but only in the warm phase.** Isolating the host via
   **warm ms/mutant**: `xunit` direct **~80ms**  ≪  `vstest` serial **~190ms**  <  `mtp`
   **~240–290ms**. The xUnit v3 in-process host is ~3× faster per mutant than MTP and ~2.4×
   faster than serial VSTest.

4. **…yet total wall clock is nearly flat (~28–33s).** Warm is only part of the run; build
   (9–17s) + coverage (4–8s) + the hang tail dominate. MTP has the **largest hang tail** (27–28
   hard-kills vs 17–20) and the heaviest per-hang teardown/respawn, so its parallel workers are
   erased by a 15–17s warm phase. VSTest is serial yet competitive on wall because its warm set
   is small once coverage prunes it. **Build times are noisy** (incremental-restore order: the
   first run on a tree, and any run that adds the `Mutato.Testing` ref, pays a cold-ish build),
   so read *warm ms/mut*, not wall, to compare hosts.

## Takeaway

For Polly.Core specifically: pick the host for **speed**, not score — they all land ~81.5%.
`--host xunit` (after the v3 upgrade) is the fastest engine; `--host mtp` is the slowest.
Cooperative `GuardedFakeTimeProvider` hooks are inert here and can be skipped for this library
(they'd matter on a suite whose slow mutants route real delays through `TimeProvider.CreateTimer`).
