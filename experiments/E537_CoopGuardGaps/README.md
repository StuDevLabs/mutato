# E537: cooperative guard gaps

Why mutato's cooperative guard never seemed to stop a warm-run hang (E534: 0 coop-timeouts), and whether a woven await guard turns those hangs into in-process kills. Findings: [`report.html`](report.html). Issues: #539 (dedup the woven mutant arms), #540 (await guard), #541 (guard kills counted as plain kills, MTP false survivors).

The await guard prototype lives on this branch (`src/Mutato.CscWrapper/AwaitGuard.cs`, `MutantContext.Guard`, the guard-fired rule in `WarmHostLoop`). It is on by default here; `MUTATO_AWAIT_GUARD=0` turns the weave off, and that variable is **not** in the instrument-cache stamp.

Scripts (scratch under `~/.cache/t3/coop-guard-gaps`, each variant with its own clones):

- `run1.sh <variant> <target> <label> <limit_s>`: one `perf-run.sh --no-reuse` pass under `flock -o ~/.cache/perf-timing.lock`. It retries a Kevlar run whose unmutated baseline hung or went red (a Kevlar test race, not mutato's). Variants:
  - `ctl`: main `2ec6599`
  - `grd`: guard v1
  - `gv2`: guard v2
  - `wv`: the dedup weave
  - `aut`: guard plus E534's hang-autopsy probe
- `set.sh`, `set2.sh` … `set5.sh`: the interleaved run sets, in the order they ran.
- `tax.sh`: the unmutated Kevlar suite run from the control's and the guard's instrumented builds, alternating.
- `compare.py <scratch> <letter> <variant>...`: reports, for each run:
  - hard kills, guard kills, lane time, CPU;
  - verdict flips (same variant / cross, and steady flips);
  - paired survivor-run cost.
- `chart.py`, `build-report.py`: build `report.html` from `report-body.html` and the `compare.py --json` output.
