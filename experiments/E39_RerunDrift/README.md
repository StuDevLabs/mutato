# E39 — the rerun-drift harness

The instrument behind [#294](https://github.com/StuDevLabs/mutato/issues/294): drive **one**
warm worker over its stdio protocol, replay the **same** `RUN` N times, and emit a per-rep
timing series. Nothing is scored — budgets are deliberately generous so no rep can be
truncated, and the mutant never changes between reps, so growth in the series belongs to the
host.

The measurement it produced (per host, per target, and what the pattern rules out) is
[`docs/WARM-HOST-DRIFT-PER-HOST.md`](../../docs/WARM-HOST-DRIFT-PER-HOST.md). This README is
the tool.

## drift-bench.py

```bash
# instrument + bench in one go
python3 drift-bench.py \
  --project ~/src/Giraffe/src/Giraffe/Giraffe.fsproj \
  --tests-project ~/src/Giraffe/tests/Giraffe.Tests/Giraffe.Tests.fsproj \
  --tf net9.0 --host vstest --reps 40 --stats -v --final-cover \
  --csv giraffe.csv --json-out giraffe.json

# bench an already-instrumented assembly (no mutato build)
python3 drift-bench.py --tests .../bin/mutato/Debug/net10.0/X.Tests.dll --host mtp --reps 40

# the CI shape: 10 reps, fail if the last rep costs 3x the first
python3 drift-bench.py --tests ... --host xunit --reps 10 --fail-over 3.0
```

What it does, in order: synthesize the worker runtimeconfig exactly as `WorkerPool` does →
spawn `dotnet exec Mutato.Cli.dll --worker` → `COVER` → pick a mutant (by default the
**cheapest single-covered** one, so the series is host cost, not test cost) → replay its `RUN`
N times → optionally `COVER` again, to see whether a whole-suite pass degraded too.

Flags worth knowing:

| flag | why |
|---|---|
| `--stats` | asks the worker for `asm` / `alc` / `heap` / `gc0` / `gc2` / `threads` / `ws` after every rep — the leading candidates for "what grows" ([#298](https://github.com/StuDevLabs/mutato/issues/298)) |
| `--final-cover` | re-runs the whole suite at the end. On Giraffe it went 1.12 s → 9.50 s: the degradation is process-wide, not confined to the `RUN` path |
| `--covering N` | pick a mutant with N covering tests instead of 1 — the cost-vs-covering-count axis |
| `--test-class C` | scope the worker to one class. Scoping Giraffe to its 7 pure `ShortGuid` tests still drifts at 125 ms/rep, which is how suite size was ruled out |
| `--mutant ID` | replay a specific mutant rather than auto-picking |
| `--fail-over X` | exit 3 when `median(last 3) / median(first 3)` exceeds X — the shape [#302](https://github.com/StuDevLabs/mutato/issues/302) wants in CI |

The ratio is taken over the median of the first and last three reps, not the two endpoints:
one unlucky rep must not decide a 10× claim or a CI failure. It is compared to `--fail-over`
unrounded, and only rounded for display — otherwise a 3.004× breach prints and passes as 3.00×.

A rep that comes back **cancelled** stops the run (exit 1): the worker cut it off at
`--budget-ms`, so its time is the budget rather than the cost, and averaging a ceiling into the
series would understate the drift and quietly rescue a `--fail-over` that should have failed.
Raise `--budget-ms` and re-run; the default is 10 minutes precisely so this never fires on a
healthy host.

`STATS` is a real worker command (`WarmHostLoop.Stats`), diagnostic-only — the orchestrator
never sends it, and a worker that doesn't answer within 15 s just turns those columns off for
the rest of the run. Every read here is bounded by its advertised timeout, including that one:
the harness drains the worker's stdout on a thread rather than blocking in `readline()`, so a
worker that is alive but silent trips the deadline instead of hanging the bench forever.

## gen-fixture.py

Grows `tests/fixtures/RerunDrift`: one library, four suites asserting the same things, so the
per-host comparison is between hosts rather than between four different codebases.

| suite | framework | hosts it can drive |
|---|---|---|
| `RerunDrift.Xunit.Tests` | xunit.v3 + mtp-v2 shim | `xunit`, `mtp` |
| `RerunDrift.XunitV2.Tests` | xunit v2 + VSTest adapter | `vstest` (the #259 pairing) |
| `RerunDrift.NUnit.Tests` | NUnit + VSTest adapter | `vstest` |
| `RerunDrift.TUnit.Tests` | TUnit | `mtp`, `tunit-direct` |

`mtp` spans two suites and `vstest` spans two — that is what separates "this host accumulates"
from "this adapter accumulates".

Regrow it at another size (the checked-in default is 20 classes × 6 tests = 120 tests):

```bash
python3 gen-fixture.py --classes 200 --out /tmp/RerunDrift-1200   # 1200 tests, outside the repo
```

Size was the first hypothesis for why the fixture stays flat where Giraffe drifts. It is not
the answer — 1200 tests under `vstest` are as flat as 120 — but the knob is still the cheapest
way to ask that question of any new candidate cause.

## Why no VSTest adapter on the v3 suite

`xunit.runner.visualstudio` does **not** drive an xunit v3 assembly inside the worker's own
process. Deploy it next to a v3 suite, force `--host vstest`, and the run is quietly wrong: the
suite reports 120 passing tests and the coverage pass records **zero** mutants covered, because
the tests executed somewhere `MutantContext` could not see them. Auto-selection never picks
`vstest` for a v3 suite (`xunit.v3.core.dll` routes to the native host first), so this only
bites someone forcing the flag — but the fixture leaves the adapter out rather than shipping a
pairing that silently records nothing.
