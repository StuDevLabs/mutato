# E980: infection screen in the coverage pass

Issue #980. The write-up is `docs/SPIKE-INFECTION-SCREEN.md`. The prototype, removed before merge, is
commit `734650b0`'s `MUTATO_SCREEN` (`=1` records, `=skip` also skips never-infected mutants; `MUTATO_SCREEN_DUMP=<dir>`
copies each suite's `.cov` and `.infect` there).

Everything runs from `~/.cache/infection-screen-spike/`:

- `clones/`: polly 289f2980, kevlar 11e24c5, shouldly ff69151d, humanizer 4574b938, fluid 8985280,
  dtp 83ee1ec. These are clones of the `~/.cache/ab-863-871/clones` used for #863/#871, with the
  same arguments.
- `tool-path`: the installed tool (`scripts/realworld/install-mutato.sh > tool-path`).
- `runs/`: `<suite>-<mode>-<rep>.{log,time,json,html,trace.jsonl,dump/}`.

Scripts (copy them to `~/.cache/infection-screen-spike/` before running; they read paths from
there):

- `run.sh <plain|screen|skip> <suite> <rep>`: one `--plain --no-history` run under the shared
  timing lock, timed with `/usr/bin/time -v`, with `MUTATO_TRACE`.
- `screens.sh <suite>...`: one screened run per suite (Q1, Q2).
- `series2.sh <suite>...`: plain 1, skip n1, screen 2, plain 2, interleaved (Q3, Q4).
  `series-hum.sh` is the same for Humanizer, retrying a run whose baseline goes red.
- `hum-baselines.sh`: 3 screened and 3 plain `--baseline-only` Humanizer runs, interleaved: how
  often each baseline goes red, and how long the coverage pass takes.
- `verify-fluid.sh`: a plain run of the Fluid files whose never-infected mutants were killed, with
  `--timeout 60`.
- `analyze.py <label> [--verdicts <label>]...`: joins a screened run's `.infect` with verdicts.
  It prints, per category: covered, screened, never infected, never infected but killed, infected,
  infected but survived. Then it lists every never-infected kill, the infecting/covering test ratio,
  and kills by a test outside the infecting set (rows with type-init `^` or off-test `*` marks
  excluded).
- `cost.py <label>...`: wall, CPU, coverage pass, build wrapper and lane time per run.
  `cost.py --saved <screen label> <plain label>...` prices the never-infected mutants in plain
  runs' lane time, joined by site, so it works across tool versions whose mutant ids differ.

Every run job went through `job run … --mem 12G`.

Plain reference runs from elsewhere:

- `ab-fluid-main-*` and `ab-dtp-main-*` are links to `~/.cache/ab-863-871/runs/{fluid,dtp}-main-*`.
  The Fluid catalog of that tool differs, which is why `cost.py --saved` joins by site.
- `*-off-*`, `*-measure-*` and `*-skip-1|2` come from an earlier attempt at this spike (branch
  `infection-screen-spike`, tool `f79284f8e`, knob `MUTATO_INFECTION_SCREEN`). Its `off` runs are
  plain runs.
