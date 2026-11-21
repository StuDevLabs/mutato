# E537: cooperative guard gaps

Why mutato's cooperative guard never seemed to stop a warm-run hang (E534: 0 coop-timeouts), and whether a woven await guard turns those hangs into in-process kills. Findings: [`report.html`](report.html). Issues: #539 (dedup the woven mutant arms), #540 (await guard), #541 (guard kills counted as plain kills, MTP false survivors).

The await guard ships on this branch (`src/Mutato.CscWrapper/AwaitGuard.cs`, `MutantContext.Guard`, the guard-fired rule in `WarmHostLoop`), on by default; `--no-await-guard` (config `await-guard: false`, in the instrument-cache stamp) turns it off. The runs in `set.sh` … `set5.sh` predate that gate and used `MUTATO_AWAIT_GUARD`.

Scripts (scratch under `~/.cache/t3/coop-guard-gaps`, each variant with its own clones):

- `run1.sh <variant> <target> <label> <limit_s>`: one `perf-run.sh --no-reuse` pass under `flock -o ~/.cache/perf-timing.lock`. It retries a Kevlar run whose unmutated baseline hung or went red (`Queued_Reservations_Are_Scheduled_In_Order`: it races on its own rarely, but hangs mutato's coverage pass in about 30% of runs, so it is mutato-widened). Variants:
  - `ctl`: main `2ec6599`
  - `grd`: guard v1
  - `gv2`: guard v2
  - `wv`: the dedup weave
  - `aut`: guard plus E534's hang-autopsy probe
- `set.sh`, `set2.sh` … `set5.sh`: the interleaved run sets, in the order they ran.
- `tax.sh`: the unmutated Kevlar suite run from the control's and the guard's instrumented builds, alternating.
- `compare.py <scratch> <letter> <variant>...`: reports, for each run:
  - hard kills, guard kills, lane time, CPU;
  - verdict flips (same variant / cross, and steady flips);
  - paired survivor-run cost.
- `chart.py`, `build-report.py`: build `report.html` from `report-body.html` and the `compare.py --json` output.

## Remeasure on current main (merge-ready, #540)

`set6.sh` / `run2.sh`: main `0fe7799` (#536 cold probe, #543 dedup weave) as `c2` against the gated branch `b71b9a6` as `g2`, interleaved under the timing lock, `--no-reuse`. Kevlar ×3 and Polly ×4 per variant, plus lunr ×3 as a held-out target never run in E537; each variant's warm-up run on a fresh clone dropped (`compare.py --drop`). Kevlar's clones skip the two load-flaky tests. Means (`remeasure-summary.txt`, per-run `remeasure-cmp-*.json`):

| | Kevlar c2 | Kevlar g2 | Polly c2 | Polly g2 | lunr c2 | lunr g2 |
|---|---|---|---|---|---|---|
| hard kills | 162.7 | 23.7 (−85%) | 41.0 | 16.2 (−60%) | 0 | 0 |
| respawns | 279 | 145 (−48%) | 48.2 | 24.5 (−49%) | 0.7 | 0 |
| warm phase s | 145.8 | 120.7 (−17%) | 15.2 | 11.0 (−27%) | 2.8 | 2.8 |
| warm lane-s | 1555 | 1429 (−8%) | 110.2 | 75.8 (−31%) | 16.8 | 16.9 |
| process CPU-s | 665 | 591 (−11%) | 82.1 | 74.0 (−10%) | 90.7 | 90.1 |
| wall s | 190 | 183 | 28.2 | 27.3 | 9.2 | 9.2 |
| survivor runs, paired (lane-s) | 1105 | 1101 | 22.0 | 22.8 | 2.5 | 2.6 |
| flips, same variant (pair mean) | 6.7 | 6.0 | 0 | 1.8 | 0 | 0 |
| flips, cross (pair mean) | 8.3 | | 1.25 | | 0 | |
| steady flips | | 0 | | 0 | | 0 |

Polly's g2 flips are three race-bound mutants (#65 and #67 in `CircuitStateController.ExecuteScheduledTaskAsync`, Polly's own "no means to test this"; #418 in `ObjectPool`, killed only by `DisposeAsync_WhenRunningMultipleTasks_Ok`): the guard's extra continuation shifts which way their race falls, and no guard exception reaches them. Kevlar's guard kills (`MutationTimeoutException` in the kill reason) are 145 a run against 15: what requeue-once would cost if a guard-first failure scored as a coop-timeout (#541's remainder, split out).

### After the review fixes (`set7.sh`, build `dc28a26`)

Sync waits through `GuardSync`, run-owned firing counts, no `?.` receivers. The fixed build (`g3`) on Kevlar ×3 and Polly ×3 after a warm-up each, interleaved with two more main runs per target (`remeasure7-summary.txt`). Box load rose from ~4 to ~10 over the set, so the columns compare against the main runs interleaved with it:

| | Kevlar main | Kevlar g3 | Polly main | Polly g3 |
|---|---|---|---|---|
| hard kills | 153.0 | 25.3 (−83%) | 42.0 | 14.7 (−65%) |
| respawns | 272 | 143 | 49.5 | 23.3 |
| warm lane-s | 1625 | 1497 (−8%) | 116.5 | 81.7 (−30%) |
| warm phase s | 150.3 | 147.5 (−2%) | 15.6 | 10.4 (−34%) |
| process CPU-s | 780 | 659 (−16%) | 98.0 | 88.5 (−10%) |
| survivor runs, paired (lane-s), all runs | 1151 | 1141 | 22.3 | 22.7 |
| steady flips (all main runs vs g3) | | 0 | | 0 |

Open: in 2 of 8 Kevlar runs on a guard build (`g2/k-3`, `g3/k-3`, both a clone's fourth run) mutato's second unmutated pass hung ~65 s on `Hedge_Predicate_Context_Is_Frozen_Before_Classification` (sync-over-async in a hedging predicate, in test code) and the recheck was skipped; 0 of 40 main-build runs on the same clone setup did. The guard is inert with no mutant active, and the instrumented suites of both builds run directly (`hedge-hang.sh`: 6 full suites and 40 single-test runs each) never hung (`hedge-hang-result.txt`). Not attributed.
