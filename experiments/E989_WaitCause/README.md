# E989: tell a wait the mutant caused from a wait slowed by a busy box

Issue #989. The write-up is `docs/SPIKE-WAIT-CAUSE.md`. The prototype (`MUTATO_WAIT_CAUSE`,
`MUTATO_WAIT_CAUSE_LOG`) was removed before merge; it is in commit `c419f048` on PR #990.

The scripts ran from `~/.cache/wait-cause-spike/` (`run.sh`, `series.sh` at the top, the Python under `bin/`) and
read paths from there (`clones/`, `tools/mutato-<sha>/`, `runs/<label>.{log,json,trace.jsonl,wait/}`).

- `run.sh <off|observe|observe-all> <suite> <label> [burners]`: one timed `--plain --no-history` run under the
  shared timing lock. `series.sh` runs several back to back.
- `analyze.py <label>`: joins each held kill's scoring read with its worker's wait samples and its alone verdict.
- `simulate.py`: replays main's alone pass on an observe-all run, with and without a settling rule.
- `report.py <label>...`: confusion tables and alone-pass replays for each settling rule.
- `cost.py <label>...`: the sampler's cost per run.
- `patch-timers.py`: a one-off edit to the prototype's `WaitCause.cs` that added the timer-queue dump.
