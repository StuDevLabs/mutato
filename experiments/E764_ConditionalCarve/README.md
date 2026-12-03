# E764: calls to DEBUG/TRACE `[Conditional]` methods as Invariant carve-outs

Issue #764. Before = the Dec 1 sweep build (`mutato-d52fec6a1`); after = `2a947f73a`, this branch's first commit
before it was rebased. That build carved a `[Conditional]` method whatever its symbol; the shipped rule takes only
methods whose symbols are all DEBUG or TRACE. The results hold for it, because every `[Conditional]` in both
libraries' own source is `"DEBUG"`: all 11 `DebugChecks` helpers in semver, and in NodaTime the 5 `Preconditions`
helpers and `CalendarSystem.DebugValidateYearMonthDay`.

- `run-semver.sh`: semver at 4e10217 (`sweep-1201-gt` clone), one `--no-history` run per build, run under the
  HEAVY lock with `--mem 5G`. `semver_diff.py BEFORE.json AFTER.json` writes `results/semver.txt`.
- `run-nodatime.sh`: NodaTime `--baseline-only` with the after build (a full run is 74 min). The diff needs the
  Dec 1 sweep's report, which has verdicts, and the clone it ran in:

  ```bash
  python3 nodatime_diff.py ~/realworld/runs/sweep-1201/nodatime-r1.json ~/realworld/clones/sweep-1201/NodaTime \
    ~/.cache/fix-764/runs/noda-after-mutants.json ~/.cache/fix-764/NodaTime > results/nodatime.txt
  ```

  It prints the sweep verdict of every mutant that left the set.

Both runners take their clone, build and output paths from the environment (see each script's header) and stop
on a failed run instead of reusing a previous report. Both diff scripts report a verdict as `ambiguous` only where
part of a match group with mixed verdicts left; a group that left whole keeps each mutant's own verdict. Neither
result has an ambiguous group.

The raw JSON (~8 MB) stays out of the repo, in `~/.cache/fix-764/runs/`.
