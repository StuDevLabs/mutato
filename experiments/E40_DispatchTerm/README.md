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
`elapsed = a + b·n + c·Σbaseline`.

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

A rung that comes back having passed fewer than `--min-passed-frac` (default 90%) of the tests it
was handed is **dropped, loudly**, not fitted: its elapsed belongs to a smaller job than its `n`
and `Σbaseline` claim. Not 100%, because a few uids never resolve to a runnable case on a given
platform — NSubstitute skips 8 of its 788 — and the stratified subsets draw one of them first, so
that target loses its n ≤ 8 rungs and keeps the rest.

**`Σbaseline` is a regressor, not a subtraction.** Fitting `elapsed − Σbaseline` on `n` alone
pins `c = 1` — every baseline paid again in full — and on Giraffe `c` measures **0.009**, so `b`
would absorb `−0.99 × Σbaseline` across the ladder and report a "per-test dispatch" that is
mostly the baselines' shape. That one-regressor fit is still printed, labelled as the contrast it
is. `c` is the interesting coefficient: it is how much of the coverage pass's per-case timing
survives into a rerun at all.

A ladder makes `n` and `Σbaseline` rise together, so the two-regressor fit is near-collinear by
construction and the split has to be shown to be readable before it is quoted. The output carries
`r(n, Σbaseline)`, the VIF, and — the one that decides it — `b`'s own standard error: a fit whose
residuals are a few ms can pin a coefficient that `r = 0.99` would suggest is hopeless, and a
noisier one cannot. When `|b|` falls inside `2 × se(b)` no per-test term is quoted at all and the
`÷Σbase` ratio column stands as the finding, which is what happens on NSubstitute.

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

A level is only recorded if every background lane survived it **and** completed at least one rerun
inside it. A lane that dies or wedges takes its load with it, and the level would otherwise land in
the table as evidence for a lane count it never experienced — in the one direction that flatters
the finding. Any unhealthy lane aborts the probe with which lane and why.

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

`--covfile` may be from any earlier pass, which is the probe's one sharp edge: a file that is stale
for this assembly carries uids the host cannot resolve, and the worker then runs a subset — or
nothing — in a fraction of the time while the row still claims the full covering set. Every rep's
`RES` is checked against the uid count for that reason, and a short, failed or cancelled one stops
the probe with the file it suspects.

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
