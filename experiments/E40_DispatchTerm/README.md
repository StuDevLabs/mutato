# E40 — what a filtered warm rerun actually costs

The instrument behind [#329](https://github.com/StuDevLabs/mutato/issues/329). `SweepBudget`
predicts a mutant's cost as `Σ(per-test baselines) + PerTestMs × n`, and
[#320](https://github.com/StuDevLabs/mutato/issues/320) inferred from **one** in-sweep number —
Giraffe's widest mutant, 287 covering tests, 569 ms of baselines, **1388 ms elapsed** — that the
missing 819 ms was per-test dispatch worth ~2.85 ms/test. [#326](https://github.com/StuDevLabs/mutato/issues/326)
then measured the coverage pass's own term at **0.44 ms/test** and left a 6.5× gap unexplained.

These three probes close it by measuring the pieces separately instead of inferring them from a
sum. The finding and its tables are
[`docs/WARM-HOST-RERUN-COST.md`](../../docs/WARM-HOST-RERUN-COST.md); this README is the tool.

All three drive the worker over the same stdio protocol the orchestrator uses (`Worker` is
imported from [E39](../E39_RerunDrift/drift-bench.py) rather than re-ported) and all three replay
**`RUN 0`** — mutant id 0, nothing activated. A schema check runs on every mutated site whatever
`ActiveId` holds, so id 0 costs what a real mutant's covering-set rerun costs, minus the mutation
itself; what is left is the host's own price for running *n* filtered tests.

## dispatch-bench.py — cost as a function of covering-set size

Replays `RUN 0` over a ladder of subset sizes in one worker and fits
`elapsed − Σbaseline = a + b·n`.

```bash
python3 dispatch-bench.py \
  --tests ~/conductor/workspaces/Giraffe/tests/Giraffe.Tests/bin/mutato/Debug/net10.0/Giraffe.Tests.dll \
  --host vstest --ladder 1,2,4,8,16,32,64,128,256 --reps 5 --json-out giraffe.json
```

Two design points that decide whether the numbers mean anything:

- **Reps are round-robin over the ladder, not blocked per rung.** Any residual time-trend in the
  worker (the thing #259 was) then spreads evenly over the rungs instead of masquerading as slope.
- **Subsets are stratified over the suite ordered by baseline duration**, not "the n cheapest". A
  subset drawn from one end of the distribution would make `Σbaseline` a biased stand-in for the
  whole suite's and the fit would absorb the bias into `b`.

Rep 1 of each rung is reported beside the median of reps 2..N rather than averaged into it — the
first `RUN` in a process pays one-time cost, which is the subject of the third probe.

The single-regressor fit in the output is deliberately crude; the honest model needs
`Σbaseline` as a second regressor (`rerun = a + b·n + c·Σbaseline`), which the doc reports. `c`
is the interesting one: it is how much of the coverage pass's per-case timing survives into a
rerun at all.

## contention-probe.py — cost as a function of how many lanes share the machine

Holds the `RUN` fixed and varies only the number of background workers replaying the same work.

```bash
python3 contention-probe.py --tests .../Giraffe.Tests.dll --host vstest --lanes 0,2,4,7,10,0 --reps 5
```

Background lanes need no `COVER`: `RUN` filters by uid and never reads the coverage map, so a
freshly-spawned worker can start replaying the probe's covering set immediately. Each level is
measured only after `--settle-s` of background running, so the probe sees steady-state pressure
rather than 10 processes JIT-ing at once. Repeat `0` at the end of `--lanes` — the quiet reading
after the loaded ones is what tells a contention effect from a worker that simply got warmer.

## lane-warmup-probe.py — what the FIRST `RUN` in a lane costs

A sweep worker never runs a coverage pass: it spawns and is handed a mutant, so its first `RUN`
executes those tests for the first time *in that process*. This replays one mutant's covering set
in a fresh worker with no `COVER` in front of it — the sweep's actual shape — and prints the
series, optionally against a worker that did `COVER` first.

```bash
python3 lane-warmup-probe.py --tests .../Giraffe.Tests.dll --host vstest \
  --covfile /tmp/some-coverage-file --widths 0,6,1 --reps 10 --also-covered
```

`--widths 0` is the widest covered mutant. That is the one to look at first: LPT ordering hands
the widest mutants out **first**, so on every target the biggest covering sets land in the
coldest workers.

## Reading a real run without instrumenting it

`MUTATE_TIMING`'s TSV carries `budgetMs` and `elapsedMs` per mutant, and
`budget = clamp(4 × predicted, 1500, 10000)` — so wherever the budget is unclamped the run's own
prediction is recoverable as `budget / 4`, and `DriftDetector.Score` can be recomputed for every
mutant of a run that has already happened, with no extra instrumentation:

```python
pred = budget / 4.0                       # only where 1500 < budget < 10000
score = (elapsed - pred) / (500 + 0.10 * pred)
```

That is how the twelve identically-wide Giraffe mutants in the doc were scored, and it is worth
reaching for before adding any new diagnostic: the runs you already have may hold the answer.
