# Spike: deterministic fuel budgets for spinning mutants

Issue #981. Branch `deterministic-fuel-budgets-spike`. December 14, 2026, stu-devbox (16 cores, 27 GB, shared
with the #980 and #982 spikes).

**Status: no-go (2026-12-14).** Only this write-up and the scripts in `experiments/E981_FuelBudget/` are kept. The
prototype was removed before merge; it is in commit `c039ec31` on PR #985.

**Verdict: no-go.** Fuel is stable enough to count. Where it fires, it fires on genuine spins. But it fires on too
few of today's runaway kills to matter. Most held kills burn no more than twice the fuel their tests did unmutated:
all of Polly's, 86–87% of Kevlar's, 87–95% of Fluid's and 68% of DedicatedThreadPool's. Such a mutant is parked
in a wait, or it spins in code mutato doesn't weave, and fuel can't see either case. k = 32, c = 16384 is the one
setting with zero ground-truth flips on Kevlar, Humanizer and Polly. There fuel takes 0–12 kills a run out of the
held set, and in observe runs 0–6 s out of the alone pass (13.7 s under 12 burners), against the +11 to +64 s that
#863/#871 cost. Enforced, it made 50 scored fuel kills with no flips on
those three suites, but the alone pass stayed the same size. No setting gives zero flips on DedicatedThreadPool:
`DedicatedThreadPool.cs:238` survives on main and is fuel-killed even at c = 131072. The go bar (win back half the
cost on two suites, with zero flips) isn't met on any suite.

## What was built

A prototype behind `MUTATO_FUEL` (kill switch, off by default, so no `VerdictEpoch` bump) and `MUTATO_FUEL_LOG` (a
folder for the baseline and per-worker logs), both registered in `src/Shared/EnvKnobs.cs`.

- **Runtime** (`MutantContext.cs`): a fuel unit is every 64th pass of a woven loop (`LoopStep`) or every 64th guarded
  call on a thread (`GuardStack`). Each unit is charged to the test the coverage resolver names (`ResolveTest`), the
  same id the coverage map uses, so attribution is per test and per flow on TUnit, xUnit v3 and MTP. With `FuelOn`
  set, units are counted with no mutant active too, which is the baseline's counting mode. Naming the test costs
  more than the unit, so a thread charges units in batches of 16 to the test running at the batch's end.
  `BeginFuel(limits)` starts a run's count. A test past its limit throws `MutationFuelException`, but only while a
  mutant is active. New cells are added to the `v2` cell dictionary without a key bump, as earlier cells were.
- **Agent** (`FuelBudget.cs`, `WarmHostLoop.cs`): the coverage pass counts each test's fuel and writes
  `baseline-<pid>.tsv`; the recheck pass counts too, for in-process repeatability. Each warm mutant run starts from
  zero, with limits `k × baseline + c` when enforcing (`MUTATO_FUEL=k,c`) and none in `observe` mode. Every 250 ms
  it logs each test's fuel (on the existing `TCK` beat), and at the end it logs the totals and the outcome. A run
  in which a limit fired answers as a failing test (`MutationFuelException`), even when the deadline also
  cancelled it or the test caught the exception. That makes a scored kill that is never requeued and never held,
  with no orchestrator change.
- **Not built:** cold runs, F#, and plumbing the baseline through the RUN command. Workers read it from the log
  folder, which is spike-only.

Analysis scripts: `experiments/E981_FuelBudget/` (`fuel.py`, `grid.py`, `cmp.py`, `agree.py`, `summary.py`). Run
data: `~/.cache/deterministic-fuel-budgets-spike/runs/<suite>-<mode>-<n>.{log,json,trace.jsonl,fuel/}`.

## Method

Suites and flags as in the Dec 7 A/B (`~/.cache/ab-863-871/report.md`): Polly.Core `289f2980` (xUnit v2),
DedicatedThreadPool `83ee1ec` (xUnit v2), Kevlar `kevlar-h` (TUnit, two flaky tests skipped), Humanizer
`4574b938` (xUnit v3), Fluid `8985280` (xUnit v3). Humanizer runs leave out `SinhalaLocaleParityTests`, whose
timing test failed the baseline in both arms. Tools: the spike at `3a96a7e4` (batched) and `38e59a41` (unbatched,
the first Polly, DTP, Kevlar and Fluid runs), and main `e9588aec`. Every run used `--no-history`, ran under `job`,
and held `~/.cache/perf-timing.lock`. The load runs added 12 busy-loop burners for the whole run (load average
20–40 at the end). Ground truth for a flip is the quiet-box verdict: a survivor whose run crosses a limit would
become a false kill.

"Held" means today's held-for-alone set. "Runaway" adds today's hard kills, cooperative timeouts and loop-budget
kills.

## 1. Is per-test fuel stable?

| suite | baseline, quiet vs 12 burners (tests ≥ 1000 units) | passing mutant runs, quiet vs load (≥ 10k units) | recheck vs coverage pass, same worker |
|---|---|---|---|
| Humanizer | ratio 0.99–1.00; 6 of 7 heavy tests identical | p50 0.0%, p99 0.1% | p90 rel. diff 0.33 (small counts) |
| Kevlar | 0.99–1.04 | p50 3.4%, p99 23% | p90 0.67 (small counts) |
| DedicatedThreadPool | 0.99–**2.68** | p50 52%, p99 70%; ratio 0.30–2.58 | 0.4–2.5× on every test |
| Polly | all tests < 1000 units | – | – |

- **Single-threaded CPU code is deterministic.** Humanizer's heavy tests burn the same fuel to the unit under load.
  Batching quantizes small counts to multiples of 16, so tests under 100 units differ by one batch. A `c` well above
  16 absorbs that.
- **Concurrent code is not.** CAS retry loops and spin-waits in woven code burn fuel in proportion to contention.
  DedicatedThreadPool's baseline moves up to 2.7× between a quiet and a loaded box, and up to 2.5× between two
  unmutated passes in one worker. Kevlar's `Concurrent_Control_Publishes_One_Ordered_NonConcurrent_Stream` burns 0
  units in the baseline and 4,528 in a passing mutant run under load.
- **Whether a mutant spins at all isn't deterministic.** On Kevlar at k = 32, c = 16384, 23 mutants crossed on a
  quiet box and 24 under load, but only 19 crossed in both. The others spin in one run and die on an assertion in
  the other: TUnit and xUnit run the covering tests in parallel and fail fast, so whichever test finishes first
  decides. Examples are #1675, #1737 and #2548: 0.4–3 M units quiet, 16–2,200 units under load. Humanizer behaves
  the same way (21 crossed in both, 5 quiet only, 10 loaded only). Every such mutant is Killed in both runs, so
  this changes kill reasons, not verdicts.

## 2. Fuel against today's kills

What a held kill's tests burned at its first read, against their own baseline fuel:

| run | held (with a fuel log) | flat (≤ 2× or < 100 units: parked) | between | spin (≥ 100× and ≥ 1000 units) |
|---|---|---|---|---|
| polly-obs-2 | 10 | 10 | 0 | 0 |
| dtp-obs-2 | 19 | 13 | 5 | 1 |
| kevlar-obs-2 | 168 | 145 | 2 | 21 |
| kevlar-load-1 | 178 | 155 | 1 | 22 |
| humanizer-obs-1 | 11 | 3 | 3 | 5 |
| humanizer-load-1 | 90 | 41 | 34 | 15 |
| fluid-obs-1 | 57 | 54 | 3 | 0 |
| fluid-obs-2 | 52 | 45 | 5 | 2 |

Except on Humanizer, most held kills show no extra woven work. Their tests burn about their baseline fuel when the
clock ends them, so the mutant is parked in a wait, or it is busy in code mutato doesn't weave. That includes
most of DedicatedThreadPool's spin-held kills, whose tests sit at 0.3–1.1× baseline when the deadline fires. Two
DTP mutants, #55 and #93, do spin in woven code (~900× and ~1,200× baseline). Kevlar's real spins are the
`ShieldOfT` snapshot CAS loops, the `HedgingStrategy` attempt counters and the `RateLimitStrategy` queue: 0.9–3.3 M
units, so 10⁵–10⁶× baseline.

What fuel would take out of today's paths at k = 32, c = 16384 (`summary.py`):

| run | wall | held | alone reads (s) | alone flips | held fuel would catch | alone reads it removes (s) | loop-budget kills today | survivors crossing |
|---|---|---|---|---|---|---|---|---|
| polly-obs-1 | 0:51 | 20 | 5 (6.4) | 0 | 0 of 19 | 0 (0.0) | 1 | 0 |
| polly-obs-2 | 0:36 | 14 | 5 (5.9) | 0 | 0 of 10 | 0 (0.0) | 1 | 0 |
| polly-load-1 | 0:39 | 18 | 5 (5.8) | 0 | 1 of 11 | 1 (1.1) | 1 | 0 |
| dtp-obs-1 | 1:56 | 26 | 16 (69.4) | 2 | 1 of 19 | 1 (4.9) | 1 | 2 |
| dtp-obs-2 | 1:31 | 24 | 20 (53.6) | 2 | 0 of 19 | 0 (0.0) | 1 | 1 |
| dtp-load-1 | 1:40 | 39 | 25 (62.3) | 1 | 1 of 32 | 1 (1.3) | 1 | 2 |
| kevlar-obs-1 | 7:16 | 183 | 5 (13.4) | 0 | 14 of 182 | 2 (4.7) | 19 | 0 |
| kevlar-obs-2 | 5:59 | 189 | 5 (7.5) | 0 | 11 of 168 | 2 (2.8) | 20 | 0 |
| kevlar-load-1 | 5:57 | 205 | 8 (14.1) | 1 | 12 of 178 | 3 (3.9) | 21 | 0 |
| humanizer-obs-1 | 5:43 | 11 | 5 (12.4) | 0 | 2 of 11 | 2 (5.5) | 70 | 0 |
| humanizer-load-1 | 14:12 | 91 | 55 (79.2) | 35 | 9 of 90 | 6 (13.7) | 63 | 0 |
| fluid-obs-1 | 10:41 | 59 | 5 (9.1) | 0 | 0 of 57 | 0 (0.0) | 24 | 0 |
| fluid-obs-2 | 11:16 | 57 | 5 (10.4) | 0 | 2 of 52 | 0 (0.0) | 27 | 0 |

- **How much sooner:** a caught kill ends 0.1–1 s sooner on Kevlar and Humanizer (median) and ~5 s sooner on DTP.
  Kevlar's held spins die at the ~1 s deadline floor today, and Kevlar's whole run gains 16 s of lane time, about
  2 s of wall over 8 lanes.
- **Slow spins outrun fuel.** Several Kevlar spins burn only ~3,000 units a second (`KevlarContext` bit CAS loops at
  2.9–3.3k units by the 1 s deadline). Catching them needs c ≈ 2,000, and that brings in false kills (below).
- **The cheap deterministic kill already exists.** The 1 M-pass `LoopBudget` already kills the single-loop spins
  deterministically, unheld: 19–21 a run on Kevlar, 63–70 on Humanizer, 24 on Fluid. They show up at 15,6xx units
  (1 M ÷ 64). Fuel adds only spins spread over many loop entries, nested loops, and guarded calls.

## 3. False kills, and the chosen k and c

Fuel adds kills only, so a flip is a survivor whose run crosses its limit. Survivors crossing, per (k, c), as
quiet / loaded runs:

| | c = 1024 | c = 4096 | c = 16384 | c = 65536 |
|---|---|---|---|---|
| Kevlar, k = 4 | 1 / 3 | 0 / 1 | 0 / 0 | 0 / 0 |
| Kevlar, k = 32 | 1 / 3 | 0 / 1 | 0 / 0 | 0 / 0 |
| Humanizer, k = 4 | 2 / 1 | 2 / 1 | 2 / 1 | 2 / 1 |
| Humanizer, k = 32 | 0 / 0 | 0 / 0 | 0 / 0 | 0 / 0 |
| DTP, k = 4 | 1 / 3 | 1 / 2 | 1 / 2 | 1 / 1 |
| DTP, k = 128 | 1 / 2 | 1 / 2 | 1 / 2 | 1 / 1 |
| Polly, any | 0 / 0 | 0 / 0 | 0 / 0 | 0 / 0 |

The survivors that cross:

- **Busy survivors (performance mutants).** DTP #37 (`DedicatedThreadPool.cs:238`, a removed block) survives
  every run on main while burning ~90,000 units against a baseline of ~60 in the observe runs. More under
  enforcement: it was fuel-killed even at c = 131072 (§ 4). Any c that high catches nothing else on DTP.
  Humanizer #9675 (`SuffixScaleWordsToNumberConverter.cs:594`) passes in 22.7 s at 18.4× its test's baseline,
  which is why k must be at least ~20 there. DTP #92 crosses only under load.
- **Contention fuel.** Kevlar #1297's run charges 4,528 units, under load, to a concurrency test with a baseline
  of 0 (§1). That needs c > ~5,000.

**Chosen: k = 32, c = 16384.** It gives 0 flips on Kevlar, Humanizer and Polly, quiet and under load. No setting
gives 0 on DTP while still catching anything there.

## 4. Wall time

The Dec 7 cost to win back (mean Δ wall, main vs #871): Humanizer +56 s, Kevlar +63 s, Polly +11 s, DTP +64 s,
Fluid +42 s. Half of that is 28, 32, 6, 32 and 21 s.

From the observe runs, fuel at k = 32, c = 16384 removes at most these from the alone pass:

- Kevlar: 2.8–4.7 s. The pass stops after 5 hangs in a row anyway, so it would read 5 other held kills and cost
  about the same.
- Humanizer: 5.5 s quiet, 13.7 s under 12 burners. The 35 flips to survived under load all burned baseline fuel,
  so the alone pass is still needed for them.
- DTP: 0–4.9 s of 54–69 s.
- Polly and Fluid: 0–1.1 s.

That is under 10% of the Dec 7 cost on every suite, except Humanizer under 12 burners at about a quarter. The go
bar asks for half on two suites.

### Enforced (`MUTATO_FUEL=32,16384`) against main, same box, back to back

The box was shared and busy during these pairs (load average 4–33 at the ends, from other sessions' builds outside
the lock), so compare the alone pass more than the whole wall.

| suite | run | wall | held | alone reads (s) | spin watch fired | fuel kills | flips against main (from fuel) |
|---|---|---|---|---|---|---|---|
| Kevlar | main-1 | 4:14 | 200 | 5 (6.4) | – | – | – |
| Kevlar | enf-1 | 4:49 | 181 | 5 (6.3) | – | 17 | 13 (0) |
| Humanizer | main-1 | 8:24 | 27 | 5 (7.2) | – | – | – |
| Humanizer | enf-1 | 6:34 | 19 | 5 (8.4) | – | 29 | 19 (0) |
| Polly | main-1 | 0:48 | 23 | 5 (5.9) | – | – | – |
| Polly | enf-1 | 0:40 | 23 | 6 (9.7) | – | 3 | 0 (0) |
| DTP | main-1 | 1:37 | 28 | 18 (57.4) | yes | – | – |
| DTP | enf-1 | 0:48 | 23 | 5 (18.1) | **no** | 1 | 4 (**1**) |
| DTP | main-2 | 1:13 | 24 | 11 (30.6) | yes | – | – |
| DTP | enf-2 | 1:07 | 26 | 12 (21.4) | yes | 1 | 7 (**1**) |
| DTP, c = 131072 | enfhc-1 | 1:23 | 23 | 11 (40.1) | yes | 1 | 7 (**1**) |
| DTP, c = 131072 | enfhc-2 | 1:21 | 20 | 9 (36.2) | yes | 1 | 6 (**1**) |

- **Fuel kills land as scored kills, never held.** Kevlar's 17 and Humanizer's 29 cause no flips. The flips in the
  table are each suite's run-to-run noise: two main-arm runs differ by 4 on DTP, and two observe runs by 15 on
  Kevlar and 18 on Humanizer.
- **The alone pass doesn't shrink on Kevlar, Humanizer or Polly.** It reads 5 and stops on the streak either way.
- **DTP's one win is incidental and costs a flip.** In enf-1, fuel stopped mutant #92's spinning worker about
  0.4 s in.
  The spin watch never fired, so no kill was held as "beside a spin" and exempt from the streak stop. The alone
  pass read 5 instead of 18, and wall halved. In enf-2 the spin watch fired anyway, and the wall matched main's. In
  every enforced DTP run, #37 (`DedicatedThreadPool.cs:238`) flipped from Survived to killed by
  `MutationFuelException`, even at c = 131072. What shrank DTP's alone pass was an earlier end to a neighbour's
  spin, which is the #871 spin rule's cost, not a fuel verdict.

## Cost of counting

Counting costs nothing measurable once batched. Coverage pass, spike observe against main: Kevlar 37.6 vs 37.6 s,
Polly 8.6 vs 8.4 s, DTP 6.6 vs 6.6 s, Fluid 12.8 vs 12.8 s (today's main, same box state). Fluid's whole run gave
377 timeout kills and 1116 survivors in observe, against 391 and 1124 on main. The unbatched build looked up the
test for every unit, and its Fluid run (13.8 s coverage, 356 timeouts) was close to today's main too.

Fluid's ~380 timeout kills today, against ~105 on Dec 7, come from the box: load 37–69 from other sessions.
Main shows the same. 325 of the 328 unheld hard kills in fluid-obs-2 are overstays whose tests burned baseline
fuel: slow, not spinning.

## Where fuel could still help

- **As a reason, not a verdict.** A held kill whose test burned ≥ 100× baseline is a spin. The alone pass could
  read such kills last, or skip them, because one alone read of a 10⁶× spin can only hang again. That is the
  catchable 5–10% of held kills, so it's worth little on its own.
- **Parked mutants need the wall clock.** Most held kills burn baseline fuel, and only a clock or a wait-level guard
  (the await guard, `TimeProvider` guards) sees them. A wait-level signal, such as "parked in a woven await
  with no fuel moving", is a better target for load-independent hang detection than loop work.

## Limits of this spike

- One or two runs per suite and mode. Kevlar's, DTP's and Fluid's verdicts vary run to run on main by more than
  fuel moves them.
- Fluid was observed, not enforced, and only on a heavily loaded box.
- The wall-time pairs ran on a busy box (§ 4). The alone-pass seconds are the steadier measure.
- Attribution charges a 16-unit batch to whichever test is current at the batch's end, so a thread-pool thread
  shared between tests can charge a little of one test's fuel to another. Off-flow work, such as a dedicated
  thread that captured a test's flow when it was created, is charged to the test that created the thread.
