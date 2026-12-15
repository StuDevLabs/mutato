# E982: CRIU checkpoint/restore of a warm worker for cold runs

Issue #982. The write-up, including how to reproduce, is `docs/SPIKE-CRIU-WARM-RESTORE.md`. The harness needs the
agent's park mode (`MUTATO_SPIKE_PARK`, `MUTATO_SPIKE_PREJIT`, `MUTATO_SPIKE_COLD`), which was removed before merge;
install the tool from commit `d041d5e4` (PR #987).

`polly.extra.tsv` is the list of 24 random warm-routed Polly mutants added to Polly's 4 cold-routed ones. It was
picked by hand, not by a script; `measure.sh` and `summarize.py` read it from `runs/baseline/`.

The scripts are archived as they ran. Tool paths default to builds under `~/realworld/tools/` on the spike box
(`MUTATO_TOOL` for `criu_harness.py`, `M` for `baseline-run.sh`), and `SPIKE_UNPRIV=1` selects the root-free
`criu` copy.
