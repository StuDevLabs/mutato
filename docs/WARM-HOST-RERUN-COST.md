# What a warm rerun actually costs

[#329](https://github.com/StuDevLabs/mutato/issues/329), asked as: *the prediction's per-test
dispatch term is measured on an unfiltered coverage pass and spent on a filtered rerun — is there
a static source for the number the consumers actually need?*

**The answer is that no re-sourcing is needed, because the number the ticket set out to find does
not exist.** The "~2.87 ms/test a warm rerun actually pays" was never per-test dispatch. Measured
directly, per-test dispatch on the same target and host is **0.66 ms/test**, against the
**0.44 ms/test** the coverage pass derives — the shipped term is within 1.5× of the truth, not
6.5× under it. The gap it was inferred from is two other things, each measured here on its own:

| factor | measured | what it is |
|---|---:|---|
| steady-state cost of the widest mutant's 287-test rerun, one worker, quiet | **212 ms** | the thing the prediction predicts |
| × first `RUN` in a freshly-spawned lane | **3.26×** | one-time cost per WORKER, which LPT hands to the widest mutant |
| × 11 warm lanes on 12 cores | **2.0×** | the sweep's own contention |
| = | **1382 ms** | against the **1381 ms** that same mutant records in a real default run |

Both factors reproduce independently, and their product lands on the recorded number to within
1 ms. Neither is a property of the covering set's *size*, which is what a per-test term corrects.

Instruments: [`experiments/E40_DispatchTerm`](../experiments/E40_DispatchTerm/README.md).
Machine: 12 cores, macOS, load average 3–5 from ordinary desktop processes throughout — noted
because two of the four measurements below are contention measurements.

## The premise, and what it assumed

[#320](https://github.com/StuDevLabs/mutato/issues/320) had one in-sweep number: Giraffe's widest
mutant, 287 covering tests, `Σ` baselines 569 ms, **1388 ms** elapsed in a quiet default run. It
attributed the 819 ms difference to per-test dispatch — 2.85 ms/test — that
`Σ(per-test baselines)` structurally cannot contain, and
[#326](https://github.com/StuDevLabs/mutato/issues/326) added the term
`(SuiteWallMs − Σ caseMs) / caseCount`, which reads **0.44 ms/test**. Six times smaller. #326
recorded the discrepancy honestly, pinned `DriftDetector.Score` at the resulting **1.23** as a
characterisation rather than an invariant, and split the question here.

The inference has a single point of contact with reality — one elapsed figure from one mutant in
one run — and everything downstream rests on reading it as *cost per test*. It is not.

## 1. A filtered rerun's cost, by covering-set size

One worker, `COVER` once, then `RUN 0` (mutant id 0: nothing activated, so what is timed is the
host's price for running *n* filtered tests) over a ladder of subset sizes, 5 reps round-robin,
median of reps 2..5. Subsets are stratified over the suite ordered by baseline duration.

**Giraffe / `vstest`** — coverage pass 880 ms wall over 417 cases summing 720 ms, so the shipped
term reads 0.38 ms/test on this run:

| n | Σ baseline | rerun | rerun ÷ Σ baseline |
|---:|---:|---:|---:|
| 1 | 0.8 | 6.6 | 8.31 |
| 8 | 106.6 | 14.6 | 0.14 |
| 32 | 134.8 | 37.5 | 0.28 |
| 128 | 265.4 | 101.4 | 0.38 |
| 256 | 441.9 | 188.9 | 0.43 |
| 417 (whole suite) | 720.2 | 287.2 | 0.40 |

```
rerun_ms = 9.8 + 0.662·n + 0.009·Σbaseline        residuals ≤ 5.6 ms across n = 1 … 417
```

`Σbaseline` is a **regressor here, not a subtraction**: fitting `elapsed − Σbaseline` on `n` alone
would pin its coefficient to 1 when it measures 0.009, and the per-test term would come out
*negative* (the same ladder fits `−0.78 ms/test` that way). A ladder also makes `n` and
`Σbaseline` rise together — r = 0.99, VIF = 53 — so the split has to be shown to be readable
before it is quoted, and here it is: a repeat of the same probe reads **0.687 ± 0.110 ms/test**
with `c` = 0.005, four standard errors clear of zero and both coefficients positive.

Two readings, and the second is the surprise:

- **Per-test dispatch is 0.66 ms/test**, with a 9.8 ms per-`RUN` fixed cost. The shipped 0.44
  under-reads it by 1.5× — worth knowing, worth nothing on its own: 1.5× of 0.44 ms/test is
  63 ms on the widest mutant in the catalogue, against a 2781 ms budget.
- **The coverage pass's per-case durations predict ~1% of a rerun's cost on this target**
  (coefficient 0.009). A rerun of the whole suite costs **287 ms against 720 ms of baselines**.
  The baselines are almost entirely *first-touch* cost — JIT, one-time initialisation, the
  ASP.NET test host — and almost none of it is paid again. The prediction is not missing a term
  so much as dominated by one that has already been spent.

**NSubstitute / `vstest`** — coverage pass 1381 ms over 788 cases summing 1237 ms, shipped term
0.18 ms/test — is the contrast that keeps the above from being read as a universal law:

| n | Σ baseline | rerun | rerun ÷ Σ baseline |
|---:|---:|---:|---:|
| 16 | 116.9 | 126.0 | 1.08 |
| 32 | 128.9 | 134.3 | 1.04 |
| 128 | 236.6 | 149.8 | 0.63 |
| 788 (whole suite) | 1237.0 | 744.1 | 0.60 |

Here the baselines carry real information: a rerun costs 0.6–1.1× their sum, where on Giraffe it
costs 0.09–0.43×. The two-regressor fit is **not** separable on this target — it comes out as
`1.03·Σbaseline − 0.70·n`, and a negative per-test cost is not a finding but the collinearity
(r = 0.997, VIF = 196) letting one coefficient absorb the other's share. The probe refuses to
quote a per-test term when either coefficient goes negative, so the ratio column is the finding.
**How much of a baseline survives into a rerun is a property of the TARGET**, and it swings by
several fold between two ordinary ones.

The rungs below 16 are missing because this target skips 8 of its 788 cases on this platform, and
the stratified subsets draw one of them first: at n = 2 the worker ran a single test while the row
claimed two. The probe drops a rung that passes under 90% of what it was handed rather than fitting
it — an earlier draft of this table quoted that n = 2 row at 1.12.

## 2. The first `RUN` in a lane

A sweep worker never runs a coverage pass. It spawns and is handed a mutant, so its **first**
`RUN` executes those tests for the first time in that process. Fresh worker, no `COVER`, one
mutant's covering set replayed 10×:

| covering set | first `RUN` | median of the rest | ratio |
|---|---:|---:|---:|
| 287 tests (the widest mutant) | **691 ms** | 212 ms | **3.26×** |
| 6 tests | **197 ms** | 10 ms | 19× |
| 1 test | **136 ms** | 7 ms | 19× |

The same three, in a worker that ran `COVER` first: 215 / 14 / 15 ms — indistinguishable from
steady state, because the coverage pass already paid it. So this is not a mystery cost; it is the
*same* first-touch cost that inflates the baselines in §1, charged a second time in a second
process, to whichever mutant happens to go first.

**LPT decides who that is.** `WarmSweep` orders the queue by descending budget so the longest
mutants overlap the drain tail — which means the widest covering sets are dequeued first, one per
lane, and land in the coldest workers on the machine. The scheduling optimisation and the
worst-predicted mutants select for each other.

## 3. Contention

Same `RUN`, same worker, varying only the number of background lanes replaying the same work:

| background lanes | median | vs quiet |
|---:|---:|---:|
| 0 | 221 ms | 1.00× |
| 2 | 198 ms | 0.90× |
| 4 | 166 ms | 0.75× |
| 7 | 232 ms | 1.05× |
| 10 | **411 ms** | **1.86×** |
| 0 (repeat, at the end) | 117 ms | 0.53× |

The middle of that ladder is confounded — the probe worker is still getting warmer while the
background load rises, which the trailing quiet reading exposes (117 ms against the opening
221 ms). Only the endpoints are worth quoting, and the better contention measurement is §5's,
where a whole real run is repeated at `--workers 1`: **every width band below the widest costs
2.0× more at 11 lanes than at 1**, flat in *n* across 428 mutants.

## 4. The 1388 ms, reassembled

```
212 ms   steady-state, quiet, one lane          (§1, and §5's 1-lane run: 209–220 ms)
×  3.26  first RUN in a freshly-spawned lane    (§2)
×  2.00  11 warm lanes on 12 cores              (§3, §5)
= 1382 ms                                        vs 1381 ms recorded for #34 in a real run
```

Only the first factor scales with covering-set size — it *is* §1's fit at n = 287 (`9.8 +
0.662·287 + 0.009·569` ≈ 205 ms), which is what the prediction is *for*. The 6.6× that takes it
to the recorded reading is not a per-test cost in either half: the second is per-worker and
one-time, the third is the machine.

## 5. The same twelve mutants, scored two ways

The decisive control. Giraffe at defaults, then the identical run at `--workers 1` — same commit,
same machine, minutes apart. `DriftDetector.Score` is recomputed from each run's own
`MUTATE_TIMING` dump: `budget = clamp(4 × predicted, 1500, 10000)`, so wherever the budget is
unclamped the run's own prediction is exactly `budget / 4`.

| id | covering | 11 lanes | score | 1 lane | score | verdict |
|---:|---:|---:|---:|---:|---:|---|
| 34 | 287 | 1381 ms | **1.23** | 212 ms | −0.76 | Survived |
| 35 | 287 | 1323 ms | **1.13** | 259 ms | −0.68 | Survived |
| 30 | 287 | 1300 ms | **1.09** | 422 ms | −0.39 | Survived |
| 246 | 287 | 1286 ms | **1.07** | 220 ms | −0.75 | Survived |
| 245 | 287 | 1285 ms | **1.06** | 91 ms | −0.98 | Killed |
| 244 | 287 | 998 ms | 0.56 | 112 ms | −0.94 | Killed |
| 247 | 287 | 962 ms | 0.50 | 209 ms | −0.77 | Survived |
| 233 | 287 | 858 ms | 0.31 | 97 ms | −0.97 | Killed |
| 230 | 287 | 646 ms | −0.06 | 98 ms | −0.96 | Killed |
| 232 | 287 | 445 ms | −0.41 | 29 ms | −1.09 | Killed |
| 29 | 287 | 347 ms | −0.59 | 362 ms | −0.50 | Killed |
| 231 | 287 | 270 ms | −0.72 | 27 ms | −1.09 | Killed |

**Twelve mutants of identical width, identical covering set and identical prediction, scoring
from 1.23 to −0.72 in one run.** Width cannot explain a spread it is constant across. What
varies is position — LPT dispatches these twelve first, so eleven of them are their lane's cold
opening run — and the Killed ones bail at first failure, which is why they cost less whatever
their position.

Across the whole run:

| | 11 lanes | 1 lane |
|---|---:|---:|
| runs scoring > 1 (of 449) | **5** | **0** |
| median elapsed | 17 ms | 8 ms |
| ratio, n ≤ 4 / 5–20 / 21–100 / 101–283 | — | 2.00× / 2.12× / 1.88× / 2.03× |
| ratio, n ≥ 284 | — | **4.99×** |
| the 12 costliest mutants' share of all warm work | **45%** | — |
| score | 67.5% (303 / 146) | 67.7% (304 / 145) |

The flat ~2.0× below the widest band is contention, size-independent as contention should be. The
4.99× on the widest band is contention *plus* the cold opening run, which LPT put there. And at
one lane **no run in the catalogue clears the band** — the 1.23 is not a property of the mutant.

One verdict differs between the two runs (**#70**, `ShortGuid.fs:35:59`, `String`, 2 covering
tests: Survived at 11 lanes, Killed at 1). Neither run had a single coop-timeout, so this is not
a budget artefact; changing the lane count changes lane composition, which is
[#170](https://github.com/StuDevLabs/mutato/issues/170)'s class and `--recheck`/`--audit`'s
territory, not this document's. Recorded rather than chased.

## What this changes

1. **The shipped term stays.** `(SuiteWallMs − Σ caseMs) / caseCount` is a fair estimate of
   per-test dispatch — 0.44 against a measured 0.66 — and it is the *only* term in the prediction
   with any measured connection to what a rerun costs on Giraffe. There is nothing to re-source.
2. **`SweepBudget`'s and `DriftDetectorTests`'s account of WHY are wrong and must be corrected.**
   "A warm rerun of a FILTERED subset pays ~2.87 ms/test" describes nothing; the 1394/569 pair is
   a cold lane's opening run under 2× contention, not "a healthy wide mutant".
3. **The residual is not width, so the remedy is not a per-test term.** Two things produce every
   score over the band in a healthy run: a worker's first completed run, and contention. Both are
   addressable, and neither by arithmetic on *n*.
4. **`DriftDetector` fires on a LEVEL, and contention is a level.** Drift — the bug this map
   exists for — is a *rising* cost: #259's worker got ~0.15 s slower on every rerun, monotonically.
   Contention is a flat multiplier on all of them. The current test (median of the last 10 scores
   > 1) cannot tell them apart, and its remedy is recycle, which
   [#320](https://github.com/StuDevLabs/mutato/issues/320) already established is the wrong
   instrument for contention: it spends more of the resource that is short. Giraffe is protected
   only by accident — its baselines over-predict reruns by 2.4×, so there is slack for a 2×
   squeeze to eat. NSubstitute's baselines (§1) have no such slack.

   > **Fixed 2026-08-20** by [#333](https://github.com/StuDevLabs/mutato/issues/333) →
   > [#336](https://github.com/StuDevLabs/mutato/issues/336): the statistic is now
   > `median(newest 5) − median(oldest 5) > 1` over the same window, and a worker's first
   > completed run is excluded. A flat multiplier cancels to 0 however high it sits. See
   > [`WARM-HOST-DRIFT.md`](WARM-HOST-DRIFT.md#the-trend-test-2026-08-20). The urgency premise
   > above was measured and did not hold — NSubstitute reads 0 recycles and a median `Score` of
   > −0.51 at defaults, protected by the 1500 ms budget floor rather than by its baselines — but
   > the finding stands, and latent-on-two-targets is not a property to ship on.

## What this does not claim

- **Not that contention is 2.0× everywhere.** It is 2.0× for *this* target at 11 lanes on 12
  cores, against #320's 1.83× model. Both are the same order; the model is not refuted here.
- **Not that the first-run cost is 3.26× everywhere.** It is whatever the target pays once per
  process, and §1 shows how far that swings between two targets.
- **Not that a per-test term is useless.** It is 0.66 ms/test of real cost, and #326's budget
  effect (61% → 50% quiet utilisation on the widest mutant) stands.
- **Nothing here re-measures a verdict.** Both runs score the honest 67.5% / 67.7%, 0
  coop-timeouts, 0 recycles, 0 requeues.

## Reproduce

```bash
# 1. the ladder + fit
python3 experiments/E40_DispatchTerm/dispatch-bench.py \
  --tests ~/conductor/workspaces/Giraffe/tests/Giraffe.Tests/bin/mutato/Debug/net10.0/Giraffe.Tests.dll \
  --host vstest --ladder 1,2,4,8,16,32,64,128,256 --reps 5 --json-out giraffe.json

# 2. the cold opening run (--covfile is any coverage file from an earlier pass)
python3 experiments/E40_DispatchTerm/lane-warmup-probe.py --tests ... --host vstest \
  --covfile $TMPDIR/dispatch-cov-XXXX --widths 0,6,1 --reps 10 --also-covered

# 3. contention
python3 experiments/E40_DispatchTerm/contention-probe.py --tests ... --host vstest \
  --lanes 0,2,4,7,10,0 --reps 5

# 4. the control: the same real run at 11 lanes and at 1
MUTATE_TIMING=/tmp/t11.tsv dotnet run --project src/Mutato.Cli -c Debug -- \
  --project ~/conductor/workspaces/Giraffe/src/Giraffe/Giraffe.fsproj \
  --tests-project ~/conductor/workspaces/Giraffe/tests/Giraffe.Tests/Giraffe.Tests.fsproj \
  --tf net9.0 --plain --no-html
MUTATE_TIMING=/tmp/t1.tsv  dotnet run ... --workers 1
```
