# Run trace

A run trace records what one mutato run did and when, as JSON lines: phases, workers, each warm reading,
each cold attempt and why it waited. It answers performance questions from facts the run already has, in
place of regexes over console text. It's off by default.

```bash
MUTATO_TRACE=run.trace.jsonl mutato --project ... --tests-project ...
python3 -I scripts/realworld/perf-table.py --trace run.trace.jsonl    # the phase table
```

`scripts/realworld/perf-run.sh` turns it on and writes `<label>.trace.jsonl`; `PERF_TRACE=off` leaves it
off. The file is replaced on each run.

`MUTATO_VERDICT_LOG=<file>` still appends the same rows in the same columns, but they now come from the
trace's warm mutant spans. Setting it starts the listener, so a timing meant to measure "no listener" must
leave both variables unset.

## How it works

Everything is an `Activity` on one `ActivitySource` named `Mutato`, written by one `ActivityListener`
(`RunTrace.cs`, `RunTraceListener.cs`). With no listener, each call stops at its first check and returns
null, and tags go through `?.`, so their arguments aren't evaluated.

**Tracing code only runs in the orchestrator.** TUnit's engine registers a listener for every source, and
suites use their own, so an activity in a test process could be counted by the suite it's measuring. So:

- Workers add fields to the lines they already send. `READY` gains the host the worker really built and
  why, which only the worker knows when the direct TUnit host falls back to MTP. `RES` gains its run time,
  the time its tests reported and a hash of the full failure message. These are always sent and never
  decide a verdict.
- Cold workers write how many tests they got through to stderr. A bare exec is the suite's own runner, so
  its stdout is parsed, and any field it doesn't print is null with a `tests_missing` reason. `--fail-fast`
  on TUnit prints no summary.
- `csc-mutato` and `fsc-mutato` write one small file per compile to `MUTATO_TRACE_BUILD_DIR`, which is read
  after the build. That variable is set on the build process directly, because the instrumentation request
  also feeds the cache stamp.
- `TestHostEnv.Scrub` removes the trace variables from every process that runs the suite.

A traced build attaches the MSBuild pipe logger even under `--plain`, with no live region. That's the one
thing a trace adds to a run's processes.

## The file

```json
{"ev":"trace","schema":1,"t":"2026-11-05T12:00:00.0000000Z","pid":123}
{"ev":"start","ms":12.5,"name":"mutato.warm.run","span":"a1…","parent":"b2…","tags":{"id":7,"lane":1}}
{"ev":"point","ms":40.1,"name":"running","parent":"c3…","tags":{"total":1,"names":"Hangs"}}
{"ev":"stop","ms":90.0,"span":"a1…","dur_ms":77.5,"tags":{"id":7,"lane":1,"run_ms":60.2,"test_ms":51.0}}
```

`ms` is since the `trace` line. Each line is flushed as it's written, so `kill -9` loses at most a partial
last line, and **a span with a start and no stop was in flight when the run died**. A stop line carries all
the span's tags, so a reader only needs the start line for a span that never stopped. Files from
`mutato.build.*` spans are reported after the build, so those lines aren't in time order.

| Span | Tags | Answers |
| --- | --- | --- |
| `mutato.run` | `version`, `requested_host`, `lanes`, `cold_slots`, `timeout_s`, `filter`; on stop `exit_code`, `scored`, `killed`, `survived`, `no_coverage`, `pending`, `score`, `aborted`, `respawns`, `hard_kills`, `coop_timeouts`, `guard_kills`, `requeues`, `drift_recycles`, `burst_recycles`, `cold_runs`, `cold_stalled`, `cold_deadline`, `cold_bail_rechecks`, `cold_count_confirmed`, `lanes_max`, `known_kills`, `known_kill_misses`, `probe_kills`, `probe_misses`, `probe_shelved`, `untrusted_killers`, `unreached_rechecks`, `unreached_killed`, `unreached_fresh_never_cold`, `first_touch_reads`, `first_touch_read_killed`, `first_touch_read_shelved` | The run and its summary |
| `mutato.phase` | `phase`: `build`, `coverage.first`, `coverage.second`, `warm`, `audit`, `cold`, `snapshot`, `report`. They overlap: cold runs alongside warm. Coverage: `host`, `attempt`, `passed`, `failed`, `hung`, `crashed`, `silence_limit_ms`, `last_progress_done`, `since_last_progress_ms`, `last_heartbeat`, `still_running_total`, `still_running` | Where the wall went; what a hung pass was doing |
| `mutato.worker` | `worker`, `reason`, `active_mutant`, `requested_host`, `pid`, `host`, `test_count`, `ready_ms`, `runs`, `ended`, `exit_code` | Why each worker existed and ended |
| `mutato.warm.mutant` | `id`, `sweep`, `lane`, `budget_ms`, `inactivity_ms`, `envelope`, `tests`, `predicted_ms` (the mutant's predicted cost, `SweepBudget.PredictedMs`: its covering tests' baselines plus `per_test_ms` for each of them; the budget and the time-left estimate both weigh it), `op`, `location`, `symbol`; `first_touch_read` (the tests a first-touch survivor left warm is read again with, #701), `first_touch_read_control` (whether those tests passed in their order with no mutant active, when a kill needed it), `first_touch_read_shelved` (skipped after its file was shelved: 8 misses with no kills, 24 consecutive misses, or a failed file-control run); on stop `status`, `decision`, `passed`, `failed`, `elapsed_ms`, `path`, `requeued` | Each scored reading, one per trip through the queue |
| `mutato.warm.run` | `id`, `lane`, `worker`, `seq`, `alone`, `lane` 0 when `alone` is set; on stop `passed`, `failed`, `cancelled`, `carried_from`, `killed_by`, `detail`, `message_hash`, `run_ms`, `test_ms`, `reach`, `replay_passed`, `replay_ms`, or `no_reply` | Each `RUN` command. `seq` counts them per worker. `alone` names why a worker of its own ran it: `known-killer`, `cold-probe`, `cold-probe-set` and `cold-probe-confirm` with a cold mutant active, `known-killer-control` with none, the `snapshot-*` re-checks, and `unstable-test` with `unstable-test-control`, which decide a kill by a test that also fails with no mutant active, with the mutant and without it. `clean-replay` and `clean-replay-vet` mark a warm kill's failing test run again in a lane's worker with no mutant active (`id` 0, #568); when the worker runs clean-replay inline on a clean kill, `replay_passed` and `replay_ms` sit on the deciding run's span instead of a separate `RUN 0` span. `reach` is `U` when the mutant's own point never ran during the run and `P<n>` when n passing covering tests ran without it while others ran it; either sends a survivor to a fresh worker (#569). Absent when every passing test ran it. Dispatch is the span's duration minus `run_ms` (and minus `replay_ms` when inline replay ran). `test_ms` sums what each test reported, so overlapping tests can add up to more than `run_ms`, and `run_ms` minus `test_ms` is host overhead only on a suite that runs one test at a time |
| `mutato.cold.mutant` | `id`, `route`, `op`, `location`, `status`, `inferred`, `bail_recheck`, `known_killer`, `probe`, `probe_confirm`, `fresh_error` | Why it went cold, and its verdict. `bail_recheck`, on a green fail-fast run: why it was re-run without fail-fast, or that its count made a re-run unneeded. `known_killer`: what last run's killer did alone in a fresh worker (`killed`, `no kill`, `fails alone unmutated`, `not tried`). `probe`: what the cold probe did (`killed alone`, the likeliest killer alone; `killed`, from the rest of its type's tests; `no kill`; `no tests`; `not tried`; `shelved`, after too many misses; `survived last run`; `warm-first`, a warm-first survivor, which already passed its covering tests), and `probe_confirm` why a failure there wasn't taken for a kill. `fresh_error`: an exception from a try in a fresh worker (a known killer or the probe); the cold run decided |
| `mutato.cold.admission` | `slot_ms`, `turn_ms`, `cpu_ms`, `memory_ms`, `limited_by` | Why it waited to start. From the readings the decision made anyway, since a CPU reading resets its window |
| `mutato.cold.attempt` | `id`, `fail_fast`, `runner`, `pid`, `status`, `exit_code`, `exit_reason`, `killed_by`, `detail`, `stall`, `tests_run`, `tests_passed`, `tests_failed`, `tests_source`, `tests_missing`, `stopped_by_fail_fast`, `last_active` | Each process a cold mutant cost |
| `mutato.build.msbuild` | `project`, `kind`, `exit_code` | One `dotnet build` |
| `mutato.build.restore` | `project` | Its restore pass |
| `mutato.build.compile` | `project` | One `CoreCompile`; a very short one was up to date |
| `mutato.build.wrapper` | `wrapper`, `assembly`, `instrumented`, `parse_ms`, `generators_ms`, `rewrite_ms`, `backstop_ms`, `real_compile_ms`, `files`, `files_touched`, `mutants` (`fsc-mutato` has `rewrite_ms` and `real_compile_ms` only) | Inside one compiler process |

| Moment (`ev: point`) | Tags |
| --- | --- |
| `run.config` | `requested_host`, `effective_host`, `lanes`, `cold_slots`, `timeout_s`, `per_test_ms`, `suite_wall_ms`, `cold_estimate_ms`, `cold_deadline_ms`, `cold_hard_kill_ms`, `cold_stall_ms`, `warm_mutants`, `no_coverage_mutants`, `cold_mutants`, `warm_first_mutants`, `off_flow_mutants`, `lanes_target`, `coverage_cpu_ms`, `coverage_worker_peak_bytes` |
| `host.fallback` | `from`, `to`, `stage` (`discovery`), `reason` |
| `baseline.failure` | `test`, `failure`, `host`, `pass`, `attempt`. A pass keeps at most 25 |
| `progress`, `running`, `heartbeat` | In a coverage pass: tests done, sampled every 5 s; each change in what's in flight once tests stop finishing; a line the framework wrote while a test hung |

A moment is an activity rather than an `ActivityEvent` because events only reach a listener when their span
stops, and a hung pass is killed before that.

## Cost

Measured with `perf-run.sh` against the commit before this work, in interleaved runs, leaving out runs
that fell back to MTP:

| Target | Runs per arm (main, off, on) | Main | Off | On |
| --- | --- | --- | --- | --- |
| Polly | 5, 5, 5 | 24.0 s | 24.0 s | 24.0 s |
| Shouldly | 5, 5, 5 | 73.4 s | 73.4 s | 73.0 s |
| Kevlar | 11, 10, 5 | 286.6 s | 299.0 s | 299.9 s |

These are median wall times excluding the build. No verdict differed consistently between arms. Polly
and Shouldly show no measurable cost. Kevlar's noise is too large to rule out a small one: off against
main is an interval of −17 to +23 s, and its warm time is level (204.5 s and 203.6 s). With the listener
on, Kevlar's warm time is 207.1 s, an interval of −0.7 to +9.9 s against off. A first build with the trace
on took about 0.7 s longer on Polly, because of the MSBuild logger.

## Not recorded

CPU or memory over time, per-test timing on every mutant, stacks or GC. `perf-run.sh` still samples CPU
separately.
