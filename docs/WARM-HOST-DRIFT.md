# The warm host gets slower every rerun — and the budget cannot see it

Measured 2026-08-07 on Giraffe (`385eeed`, 545 collected / 449 scored, xunit.v2 via
`--host vstest`) while resolving
[#218](https://github.com/StuDevLabs/mutato/issues/218). Engine-general, not F#-specific.

## The claim

A warm worker's cost to run **the same tests for the same mutant** grows linearly with how many
reruns it has already served. On Giraffe that is **0.48 s at the first rerun and 6.22 s at the
fortieth** — a 13× drift, roughly +0.15 s per rerun. The per-mutant budget is sized from the
*unmutated* per-test durations recorded in the coverage pass, so it has no term for this. Once
the drift passes the budget, the worker starts scoring `Killed (cooperative timeout)` on mutants
that are doing nothing wrong.

On this target the drift crosses the 1.5 s budget floor at about **rerun 11**, and each of the 11
warm lanes serves ~40 mutants. So roughly the first quarter of each lane's queue is scored
honestly and the rest is scored against a clock the *host* has already spent.

## The measurement

One warm worker, driven by hand over the stdio protocol (`COVER`, then the same `RUN` repeated).
No mutant changes, no test changes, no contention — one worker, one machine, nothing else running.

```
COVER (whole 427-test suite, inert)   1.16 s
RUN 24  (Helpers.fs,  1 covering test)   rep 1 0.48 s → rep 40 6.22 s
RUN 72  (ShortGuid.fs, 2 covering tests) rep 1 0.50 s → rep 40 7.02 s
```

`RUN 72`'s two tests are pure `string`/`Guid` functions — no `TestServer`, no HTTP, no
`IDisposable` fixture. It drifts exactly like `RUN 24`. **The leak is in the warm host, not in
the target's tests.**

Two corollaries fall out of the same table:

- **A single rerun of ONE test costs 0.48 s when the whole 427-test suite costs 1.16 s.** Even
  before any drift, the per-`RUN` fixed cost is ~40% of a full suite run.
- **Cost is flat in the number of covering tests.** Over a whole run (generous budget, so nothing
  is truncated): 1 covering test → median 2.87 s; 100+ covering tests → median 6.04 s. Whatever
  the time is going into, it is not the tests.

## What it does to a score

Four Giraffe runs, same commit, same machine, back to back. "Honest" is the run with a 20 s/15 s
budget floor, with its residual 30 timeout-kills re-decided by a cold one-shot (below).

| run | budget floor | timeout-kills | killed | survived | score |
|---|---|---:|---:|---:|---:|
| A | 1.5 s / 1 s (default) | 252 | 382 | 67 | 85.1% |
| B | 1.5 s / 1 s (default) | 247 | 404 | 45 | **90.0%** |
| E | 1.5 s / 1 s (default) | 255 | 393 | 56 | 87.5% |
| D | 20 s / 15 s | 30 | 310 | 139 | 69.0% |
| — | **honest** | 0 | 303 | 146 | **67.5%** |

**+17.6 points of bias, and 62 of 449 mutants flip verdict between two back-to-back runs of
byte-identical code.** The direction is always score-inflating: a stalled rerun converts a
survivor into a timeout-`Killed`, never the reverse.

## None of Giraffe's timeouts is a real hang

Run D's 30 residual timeout-kills clustered suggestively — `Streaming.fs` (11),
`RequestLimitation.fs` (7), `Negotiation.fs` (5), `Preconditional.fs` (4) — exactly the modules
where a mutated HTTP path *could* legitimately never complete. All 30 were replayed as cold
one-shots (fresh process, whole suite, 60 s cooperative deadline, 90 s hard kill):

```
30 of 30 completed in 1.7–2.1 s      (unmutated control: 1.7 s)
23 exited 2  (a test failed  → genuinely Killed)
 7 exited 0  (suite green    → genuinely Survived)
```

**Not one mutant in the library hangs.** The 7 that exit 0 mean even the generous-floor run D
fabricated 7 kills. A further 24-mutant sample of run D's *observed* verdicts (12 Killed, 12
Survived) was cold-replayed and agreed **24/24**, so run D is trustworthy everywhere except its
timeout tail.

Also worth stating plainly: at 1.8 s per cold one-shot, scoring all 449 mutants **cold** costs
`449 × 1.8 / 11 ≈ 73 s` against the warm phase's 286 s. On this target the warm lane is both
slower and wrong.

## Why it is a bias, not noise — and why it is not confined to Giraffe

The inflation is not spread evenly. Per row, honest vs. default-floor run A:

| operator | n | honest | default | inflation |
|---|---:|---:|---:|---:|
| StringConcat | 7 | 57.1% | 100.0% | **+42.9** |
| Arithmetic | 18 | 61.1% | 94.4% | +33.3 |
| LogicalOperand | 44 | 50.0% | 79.5% | +29.5 |
| Boolean | 25 | 60.0% | 88.0% | +28.0 |
| Char | 24 | 50.0% | 75.0% | +25.0 |
| Comparison | 34 | 52.9% | 73.5% | +20.6 |
| String | 89 | 59.6% | 77.5% | +18.0 |
| BlockRemoval | 61 | 72.1% | 90.2% | +18.0 |
| Equality | 21 | 85.7% | 100.0% | +14.3 |
| Option | 25 | 88.0% | 96.0% | +8.0 |
| Guard | 16 | 93.8% | 93.8% | +0.0 |
| Logical | 22 | 86.4% | 86.4% | +0.0 |
| **TOTAL** | **449** | **67.5%** | **85.1%** | **+17.6** |

Which rows get hit is **dispatch order, not the row**. Run A gave the Guard row 0 timeouts; run
B gave it 3; run D's residual 30 contained 5 Guards. Char reads 75% in run A and **100%** in run
B, against an honest 50%. So a *relative* comparison between two rows inside one run is no safer
than the absolute number — both rows are being scored against whatever position their mutants
happened to land in.

> **Amended 2026-08-11 by [#294](https://github.com/StuDevLabs/mutato/issues/294).** This
> paragraph originally read the #192 observation — the timeout share collapsing from 39% on
> Giraffe (234 ms suite) to 9–10% on Fantomas.Core (2 s) and FsToolkit (1 s) — as the same drift,
> merely hidden for longer by a `4 × baseline` budget, and concluded that **the drift is present
> on every warm target**. That is wrong. Measured directly, Fantomas.Core under the same host
> does not drift at all: 2840 tests, 30 reruns, 59 ms flat, and its whole-suite pass costs no
> more after the reruns than before it (12.8 s → 10.0 s). Of eight target/host pairings measured, **only Giraffe under
> `vstest` drifts** — see [`WARM-HOST-DRIFT-PER-HOST.md`](WARM-HOST-DRIFT-PER-HOST.md). The
> inflation documented above is real and reproducible on this target; what does not follow is
> that every warm target carries it. Which targets do is not predictable from the host, so the
> conservative reading is that any warm percentage *may* be inflated and none can be assumed to
> be.

## Reproduce

```bash
# 1. one warm worker, one mutant, 40 reruns — the drift itself.
#    Hand-driven over the stdio protocol originally; now scripted, for any host/target:
python3 experiments/E39_RerunDrift/drift-bench.py \
  --project <target.fsproj> --tests-project <tests.fsproj> --tf net9.0 \
  --host vstest --reps 40 --stats -v --final-cover --csv series.csv
#    The fastest reproduction is Giraffe scoped to its 7 pure ShortGuid tests (~35s):
#    --tests <instrumented tests.dll> --host vstest --test-class Giraffe.Tests.ShortGuidTests --reps 20

# 2. score against a generous floor — patch SweepBudget's two floors:
#    MutantBudgetFloorMs 1500 -> 20000, TestBudgetFloorMs 1000 -> 15000, then
mutato --project … --tests-project … --tf net9.0 --plain --no-html --timeout 30

# 3. cold-replay one mutant with a generous deadline (the honest verdict)
MUTANT_ACTIVE_ID=<id> MUTANT_DEADLINE_MS=60000 \
  dotnet exec --runtimeconfig <worker.runtimeconfig.json> Mutato.Cli.dll \
  --worker --cold-run --tests <instrumented tests.dll> --host vstest
#    exit 0 = Survived · 2 = a test failed · 4 = past the deadline · 87 = stalled
```

`MUTATO_VERDICT_LOG=<file>` gives one line per scored warm mutant
(`id|status|kind|passed|failed|operator|location|symbol|envelopeCeiling`), where `kind` is
`res` / `coop-timeout` / `hard-kill` / `under-ran` — this is the only place the per-mutant
identity of the timeout tail is exposed. `MUTATE_TIMING=<file>` gives the per-mutant budget and
elapsed.

## What follows

1. **Find and fix the per-rerun drift.** ~~Unknown whether it is mutato's `VsTestWorker`, the
   xunit.v2 adapter re-entry, or something both share; unknown whether the MTP / xunit-v3 /
   tunit-direct hosts drift too.~~ Answered in part by
   [`WARM-HOST-DRIFT-PER-HOST.md`](WARM-HOST-DRIFT-PER-HOST.md): **no host drifts, one target
   does.** `VsTestWorker` is flat on three other targets including two through the same adapter,
   and the MTP / xunit-v3 / tunit-direct hosts are flat everywhere measured. The degradation is
   process-wide (a whole-suite pass after 40 reruns costs 8.5× its first) and tracks a
   monotonically growing heap, with assembly and load-context counts pinned. What accumulates is
   [#298](https://github.com/StuDevLabs/mutato/issues/298).
2. **Make the budget self-referential.** Sizing a mutant's budget from unmutated per-test
   durations is what let a host-side cost be charged to the mutant. A budget derived from what
   reruns in *this lane* have actually been costing cannot fabricate a kill no matter what
   degrades underneath it — it is the guard that makes this class of bug loud instead of silent.
3. **Re-baseline every warm-host percentage.** Mutant *counts* are unaffected — this touches
   verdicts only, so every disposition made on collected/dropped/reverted counts stands. Every
   disposition made on a kill percentage needs re-reading.
