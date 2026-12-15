# E981: deterministic fuel budgets for spinning mutants

Issue #981. The write-up is `docs/SPIKE-FUEL-BUDGET.md`. The prototype (`MUTATO_FUEL`, `MUTATO_FUEL_LOG`) was
removed before merge; it is in commit `c039ec31` on PR #985.

The scripts ran from `~/.cache/deterministic-fuel-budgets-spike/` and read paths from there (`clones/`,
`tools/mutato-<sha>/`, `runs/<label>.{log,json,trace.jsonl,fuel/}`). Copy them there before running.

- `run.sh <main|spike> <off|observe|k,c> <suite> <label> [burners]`: one timed `--plain --no-history` run under
  the shared timing lock, with `MUTATO_TRACE` and, unless `off`, the fuel log folder.
- `series.sh "<run.sh args>" ...`: several runs back to back.
- `bl.sh`, `bls.sh`: `--baseline-only` timing, main against the spike with fuel off and observed.
- `fuel.py <label> [k,c ...]`: baseline stability, today's runaway kills against would-be fuel kills, and
  survivors that would cross.
- `grid.py <label>...`: the k,c grid. `summary.py k c <label>...`: one row per observe run at one k,c.
- `cmp.py <A> <B>`: fuel stability between two runs. `agree.py <A> <B> k c`: which mutants cross in each run.
- `flips.py <A> <B>`: verdict flips between two runs. `bucket.py`: kills bucketed by fuel ratio (stdin).
