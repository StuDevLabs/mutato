# E544: warm-phase follow-ups after the await guard

Where the warm phase's time goes now that the woven await guard (#540, PR #542) is on by default at
`fb21e0c`, and what to do about it. Kevlar and Polly, plus Shouldly and Dekaf at current main.

Scratch for every run is `~/.cache/t3/guard-followups/<arm>/`. Each arm has its own clones. Kevlar's are
copies of the E537 measurement clone: pinned sha, with the two load-flaky tests skipped. All runs used
`--no-reuse`, interleaved under `flock -o ~/.cache/perf-timing.lock`, and each arm's first run on a fresh
clone was dropped.

## Scripts

- `run3.sh <arm> <target> <label> <limit>`: one timed pass. The arms are listed in its header.
- `set1.sh`, `set2b.sh`, `set3.sh`, `set4.sh`: the interleaved sets, in the order they ran. `set2.sh` was
  OOM-killed by its `-w 24` Kevlar run under a 12G cap.
- `summary.py <scratch> <labels> <arm>...`: per-run and mean figures for each arm.
  - The `pon` and `poff` arms share one clone, so `run3.sh` writes both to `pshared/runs/` as `on-*` and `off-*`.
    The scripts read `<arm>/runs/<label>.*`, so set 3 was read through `pon/runs/` and `poff/runs/`, which hold
    symlinks to those files renamed `q-*`.
  - Lane-s by class: survivor, kill, guard kill, hard kill.
  - Drift recycles, spawn wait, and `effL`, the effective lane count: lane-s ÷ warm s.
  - Verdict flips: same arm, against control, steady, and kills of mutants every control run scored
    Survived.
- `set*-*.json`, `pc-k.json`: `summary.py --json` output per set.
- `kvs.py <labels> <arm>...` (run in the scratch dir, `REF=<arm>` to change the reference): per run, the kills of mutants two reference runs scored Survived.
- `gflip.py <run.json>...`: guard-killed mutants that survive in another run.
- `swap.sh`: the Polly clone/env swap that showed the hard-kill count follows the clone.

## Results

**Parked overstay (split out to `t3/parked-overstay`, not merged):** Kevlar −6 to −7% lane-s, −12% warm,
−8% wall, −4% CPU. Polly −8% lane-s. No steady flips.

The rule isn't sound as built, so it was held back from #544. A guarded wait being open doesn't mean the
target code is blocked. When one target method awaits another, the outer guard stays open while the inner
one computes, so a slow but working test can pass the parked check and be cut off at 300 ms. The one false
kill below fits that shape. It needs a real "blocked" signal (parked, and the process off CPU), then a
Kevlar remeasure.

- Guard kills held their lane ~1.05 s each, until the 1 s per-test floor fired the deadline. That was
  about 150 lane-s a Kevlar run.
- The runtime now keeps a *parked clock*: how long the armed deadline's guarded waits have been open
  without a break.
- The watchdog ends a floor-budget test once it has run 300 ms while its target code has been parked for
  200 ms. The watchdog tick drops from 100 to 50 ms.

Kevlar, the build with both changes, `77dfdcf` (`pc`), ×3 against control ×4, set 2b+3:

| | control | pc |
|---|---|---|
| guard-kill lane-s | 150.9 | 64.8 (−57%) |
| warm lane-s | 1446 | 1355 (−6.3%) |
| warm phase s | 135.3 | 118.6 (−12%) |
| wall s | 181.0 | 166.1 (−8%) |
| process CPU-s | 626 | 603 (−3.6%) |
| drift recycles | 28.0 | 20.7 |
| paired survivor runs, lane-s | 1101 | 1093 |
| flips, same arm / against control | 4.0 | 4.67 / 4.50 |
| steady flips | | 0 |

The prototype (`dp`, set 1, 3 against 3) read the same: warm lane-s 1436 → 1331 (−7.3%), guard-kill
lane-s 155 → 67, and 0 steady flips.

Over 6 runs, one false kill traces to the rule. In `dp/k-2`, `#1138` was killed by
`Cancelling_Head_Middle_Or_Tail_Compacts_The_Queue(0)`, a load-sensitive queue test whose target code
was parked for 314 ms. At the 1 s floor, 2 of 15 runs had a guard kill of this kind.

Polly, the `pc` build on **one shared clone** with `--no-history`, rule on and off
(`MUTATO_PARKED_OVERSTAY=0`), 5 runs each, set 3:

| | off | on |
|---|---|---|
| warm lane-s | 95.6 | 88.1 (−8%) |
| process CPU-s | 82.6 | 80.3 |
| hard kills | 26.6 | 28.0 |
| flips, same arm / cross | 1.0 | 0.8 / 0.92 |
| steady flips | | 0 |

**Guard kills out of the drift watch (#544):** Kevlar drift recycles 29 → 16 (`d`, set 1).
That saves about 15 CPU-s a run.

- A guard kill is a ~1.1 s "completed" run against a prediction of a few ms, so a few of them in one
  window read as sustained drift.
- On main, the guard roughly doubled Kevlar's recycles, from ~15 to ~29.

**Polly's per-clone test order:**

- The same binary and env gave 15 hard kills on one clone and 39–44 on another (`swap.sh`).
- The order of covering tests with equal baselines falls back to the xUnit v3 uids, which depend on the
  clone path.
- Hard-kill counts on Polly therefore can't be compared across clones. E537's Polly figures compared
  separate clones too.

**Pending-only cold memory reservation (`r`, prototype only):** Kevlar warm −16%, at +5% CPU and about
5 more flaky kills a run.

- Lane growth reserves memory for 8 cold runs at the largest process seen so far.
- Kevlar's 4 cold survivors run the whole suite at ~1.1 GB each. When the meter catches one, lanes stay
  at 8 for the rest of the sweep. That happened in 6 of 41 runs (E537 and today): 5 stayed at 8 lanes, 1 at 12.
- Reserving only for cold runs past the probe raised the effective lanes from 10.8 to 13.4.
- The cost is the old trade-off: lane-s, CPU and load-flaky kills all rose.

| | control | r |
|---|---|---|
| warm phase s | 135.0 | 113.5 |
| effective lanes | 10.8 | 13.4 |
| process CPU-s | 636 | 667 |
| kills of 2-control survivors, per run | 1.3 | 7.8 |

**Survivors-only drift watch (`s`, prototype only):** CPU −10% (636 → 571), but 3 steady flips to Killed.

- Feeding the drift window survivors only, since every kill bails at its first failure, ends drift
  recycles entirely.
- The flips are `#2534`, `#2536` and `#2659`, killed by `ObjectDisposedException` in a
  `Hedge_Predicate_*` test.
- Recycles also cut short cross-mutant contamination in long-lived workers. Each one costs ~2.3 CPU-s,
  which is where the 10% comes from.

**`-w 24`:** OOM at a 12G cap on Kevlar (24 × ~420 MB lanes plus cold runs). Not re-measured.

**Second unmutated pass hang:** 2 of 32 Kevlar runs today. Both were on the `d` arm's clone, in its runs 1
and 2, and both stalled on `Hedge_Predicate_Context_Is_Frozen_Before_Classification`. Each one costs the
63 s silence floor and skips the recheck. It still recurs at current main.

**Shouldly at current main:** wall ~150–180 s, of which warm is 17–27 s and the **snapshot phase is
100–137 s**.

- The snapshot-survivor recheck (#525) first checks that each snapshot test passes alone with no mutant.
  It does that in a fresh worker per test, in series: 256 workers, ~95 s.
- It then still runs out of its 60 s limit with 34–39 cold survivors unchecked.
- Branch `t3/snapshot-controls-parallel` (`7a62c13`, `snap`) runs the controls for different files side
  by side, up to the warm lane count at once. Tests that share a file still run one after another.

Set 4, 3 runs each, interleaved:

| | control | snap |
|---|---|---|
| snapshot phase s | 122.4 | 53.6 (−56%) |
| wall s | 162.3 | 95.0 (−41%) |
| process CPU-s | 635 | 679 (+7%) |
| cold survivors left unchecked at the 60 s limit | 34–39 | 0 |
| flips, same arm / cross | 0.67 | 0.67 / 0.56 |
| steady flips | | 0 |

## Ranked follow-ups

| # | Idea | Payoff measured or expected | Evidence | Cost and risk |
|---|---|---|---|---|
| 1 | Snapshot controls side by side (`t3/snapshot-controls-parallel`) | Shouldly wall −41%, snapshot phase −56%; nothing for suites without approval tests | set 4, 3+3 runs | +7% CPU. Same-file tests still serialized. 0 steady flips, and the cold survivors past the 60 s limit now get checked |
| 2 | Parked overstay (`t3/parked-overstay`, held back) | Kevlar warm −12%, wall −8%, lane-s −6%, CPU −4%; Polly lane-s −8% | sets 1–3: 6 Kevlar and 5 Polly runs against interleaved controls | 0 steady flips. About 1 false kill per 6 runs traced to the rule: a load-sensitive test parked 314 ms. An open ancestor await reads as parked while the inner call computes, so it needs a CPU-idle condition before it ships |
| 3 | Guard kills out of the drift watch (#544) | Kevlar drift recycles −45%, CPU −2.5% (about 2.3 CPU-s per recycle) | set 1 `d`; part of `pc` | Low. Recycles also cut short cross-mutant contamination: see 6 |
| 4 | Cold memory reservation only for cold runs past the probe (lanes) | Kevlar warm −16%, effective lanes 10.8 → 13.4 | set 2b `r` | +5% CPU and ~6 more load-flaky kills a run, the trade-off that kept lanes at 16 before. A ~1.1 GB cold peak held lanes to 8–12 in 6 of 41 Kevlar runs (E537 and today); the rest reached 12–16 |
| 5 | Second-pass silence floor from per-test timings, not 60 s | ~50–65 s of wall per occurrence, plus the recheck it skips | 2 of 32 Kevlar runs today; 2 of 8 in E537 | Low. Hang not attributed to the guard (inert with no mutant active) |
| 6 | Survivors-only drift watch | Kevlar CPU −10% | set 2b `s` | **No-go as is:** 3 steady flips to Killed (`ObjectDisposedException` in hedging tests) from longer-lived workers |
| 7 | #541 remainder: requeue guard-first failures once | Cost: ~140 reruns a Kevlar run, +150 lane-s at the 1 s floor (+50 with the parked overstay) | 2 false guard kills in 15 runs at the floor; 1 in 5 with the parked overstay | Count but don't requeue: a RES field, which also lets `compare.py` separate swallowed-guard timeouts |
| 8 | Remaining hard kills | Kevlar ~25, Polly 15–44 depending on the clone | swap test | #538 (abandon) covers the respawn. The Polly spread is test order: the covering-test tie-break follows path-dependent xUnit v3 uids |
| 9 | Off-flow rechecks | ~106 fresh workers a first Kevlar run: ~26 lane-s, ~60 CPU-s | worker breakdown | First runs only; history already reads a known killer once |
| 10 | Lanes past 16 (`-w 24`) | not re-measured | OOM at a 12G cap | Needs ~10 GB for lanes alone on Kevlar |
| 11 | F# await guard (Giraffe) | none | Giraffe warm is 4 s of a 70 s run | Not worth the weave work now |
