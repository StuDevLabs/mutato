# E534: lane off-CPU time and hang autopsies

The measurements behind [#534](https://github.com/StuDevLabs/mutato/issues/534) (abandon a hung warm run instead of respawning: go) and the no-go on a budget clock that excludes run-queue wait. The findings are in [`report.html`](report.html).

This branch is profiling tooling, not for main. The probe is `src/Mutato.Cli/SchedProbe.cs`, and both switches are off by default:

- `MUTATO_SCHEDSTAT=<csv>` (needs `MUTATO_TRACE`): every warm RUN span gets the worker's per-thread schedstat deltas (`sched_cpu_ms`, `sched_wait_ms`, `sched_main_cpu_ms`, `sched_main_wait_ms`, ...). A 50 ms sampler (`MUTATO_SCHEDSTAT_MS`) writes each worker's thread count, runnable count and totals to the csv.
- `MUTATO_HANG_AUTOPSY=<dir>` plus `MUTATO_DOTNET_DUMP=<path to dotnet-dump>`: before the overstay watchdog exits 87, the worker writes `<mutant>-<pid>.threads.tsv` (two snapshots 300 ms apart), `.dmp` (heap dump) and `.meta`. The dump goes through `dotnet-dump collect`, because under yama `ptrace_scope` 1 neither the worker nor the orchestrator may run `createdump` on the worker. The orchestrator waits for a dump in progress before it kills the worker.

Scripts (run from a scratch dir, see the paths at their tops):

- `run1.sh <target> <label> <limit_s> [mutato args]`: one `perf-run.sh` run with the probe on, under `flock -o ~/.cache/perf-timing.lock`. Set `AUTOPSY=1` to take dumps, `NOPROBE=1` to leave schedstat off. Exits with the run's status.
- `tax.sh`: measurement 3, the unmutated Kevlar suite run directly from a plain Release build and from mutato's instrumented build, alternating, five times each.
- `analyze.py <runs-dir> <label> [--json]`: lane time by verdict class and the per-RUN CPU / run-queue / asleep split.
- `idle_stretch.py <label>`: the longest stretch per RUN with no runnable thread.
- `autopsy-par.sh <dir>`: runs SOS over every dump, 4 at a time, and deletes each dump after (a Kevlar run leaves about 47 GB).
- `classify.py <dir> [--user REGEX --tests PREFIX] [--json]`: sorts each hang into stuck-async, sync-over-async, sync wait or spinning, and records what its user chains await.
