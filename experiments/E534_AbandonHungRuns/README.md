# E534b: abandon a hung warm run instead of killing its worker

Measures #534 as built: on the TUnit runner host, a warm run stuck asleep past its cooperative
kill is scored as the same hang, left behind, and the worker serves the next mutant. Off
(`MUTATO_ABANDON_MAX=0`) is today's exit 87 and respawn. Same binary on both sides.

## Setup

- Kevlar (`perf-targets.tsv`, `--no-reuse`, tunit-runner host, 8 lanes and growth as default), every
  run under the timing lock (`flock -o ~/.cache/perf-timing.lock timeout -k 30 1500 perf-run.sh`),
  2026-11-20/21 on stu-devbox. Six Kevlar attempts failed before any mutant ran (the known
  coverage-pass hang on `Queued_Reservations_Are_Scheduled_In_Order`, and once the baseline's
  `Concurrent_Callers_Admit_Only_Burst_And_Queue_Capacity`) and were retried.
- `compare.py <runs> --on a,b,c --off d,e,f`: wall and CPU-s from `/usr/bin/time` (whole process
  tree), warm phase from the trace, lane-s as E534 defines it (scoring warm mutant spans plus the
  lanes' waits for a fresh worker), verdict flips from the Stryker JSON.

## Kevlar

| run | side | wall s | CPU-s | warm s | lane-s | wait for worker s | hard kills | abandons | respawns | recycles (abandon) | woke |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| k2-on-1b | on | 229.4 | 668 | 120.1 | 1688 | 76.9 | 6 | 153 | 122 | 25 | 17 |
| k2-on-2 | on | 227.1 | 745 | 121.9 | 1819 | 122.4 | 10 | 149 | 135 | 28 | 13 |
| k2-on-3c | on | 220.0 | 662 | 116.6 | 1681 | 76.9 | 3 | 156 | 134 | 27 | 23 |
| k-off-1b | off | 278.8 | 910 | 170.4 | 1689 | 101.3 | 165 | 0 | 291 | 0 | 0 |
| k-off-2 | off | 226.2 | 744 | 122.8 | 1799 | 114.9 | 164 | 0 | 284 | 0 | 0 |
| k-off-3b | off | 229.5 | 768 | 120.5 | 1766 | 127.8 | 159 | 0 | 275 | 0 | 0 |
| k2-off-1c | off | 234.2 | 785 | 129.3 | 1815 | 132.7 | 161 | 0 | 278 | 0 | 0 |

k-off-1b ran on a busy box (its warm phase is 40 s longer than any other run). Without it, on
against off (3 runs each):

| | on | off | on − off |
|---|---:|---:|---:|
| CPU-s | 691 ± 46 | 765 ± 21 | **−74 (−9.7%)** |
| lane-s | 1729 ± 78 | 1793 ± 25 | **−64 (−3.6%)** |
| warm wall s | 119.5 ± 2.7 | 124.2 ± 4.5 | **−4.7 (−3.8%)** |
| wall s | 225.5 ± 4.9 | 229.9 ± 4.0 | −4.4 (−1.9%) |
| lane wait for a fresh worker s | 92 ± 26 | 125 ± 9 | −33 (−26%) |

With it, CPU-s −110 (−13.7%), lane-s −38 (−2.2%), warm −16 s. E534 predicted about 79–88
CPU-s (9–10%), 53–67 lane-s (3%) and 4 s of warm wall on a quiet box.

What the on runs did: 149–156 hangs abandoned of 152–166 (3–10 kept today's hard kill; their cause
wasn't broken down), 25–28 workers recycled (8 abandons, or a woken run), worker
starts down from 275–291 to 147–163 (respawns plus abandon recycles). 0 carried exceptions after
an abandon.

**Wake-ups.** 13–23 abandoned runs per Kevlar run woke later, mostly 3.5–5 s after the abandon:
mutated delays (`DelayHelper`), hedging, rate-limit reservations, `PartitionCache` disposal.
E534 put 24% of Kevlar's hangs behind a pending `Task.Delay`, which a worker can't see, so this is
the expected share. Each is seen by the run it woke in (the abandoned session publishes again, or
its task ends). A first build re-decided every such run in a fresh worker, and that cost more lane
time than the respawns saved (k-on-2, k-on-3b: lane-s +33): a wake-up is likelier inside a long run,
and the re-decided survivors cost ~8 s each. As built, only a woken kill is re-decided (0–9 per run);
a woken survivor stands, since the stale code runs the active mutant's code too and can't make its
covering tests pass, and its worker is replaced after the run.

### Verdict flips

| comparison | pairs | mean statuses differ | mean hard-kill disagreements | mean kill ↔ survived | of them hard kill ↔ survived |
|---|---:|---:|---:|---:|---:|
| off vs off (control) | 6 | 7.8 | 21.5 | 7.8 | 3.0 |
| on vs on | 3 | 12.0 | 19.3 | 12.0 | 6.7 |
| on vs off | 12 | 10.4 | 21.1 | 10.4 | 4.8 |

- **No mutant killed in every off run survives in any on run** (0; control, one off run against the
  other three: 0 each).
- No repeating flip: no mutant has one verdict in every off run and another in every on run.
- Two majority flips, both Survived → Killed (`KevlarMetricEnrichment.cs:172`,
  `KevlarMetrics.cs:130`): every run before 22:40 survived them and every run after killed them,
  off run k2-off-1c included, so it is the run history moving, not abandoning.
- The higher on-vs-on count is k2-on-1b: its survivors are the majority verdict in every case; the
  kills it doesn't share come from single readings in other runs (k-off-1b's busy-box hard kills,
  fresh-worker rechecks).
- Three `KevlarMetrics` mutants move between NoCoverage and a verdict across runs; that is the
  coverage pass, which runs before anything here.

## Polly and Shouldly

Both run on the **xUnit host**, not TUnit, so nothing is abandoned there (0 abandons): their
numbers are noise, and the on run was the first on a fresh clone each time (its wall and CPU
include a full build).

| run | wall s | CPU-s | warm s | lane-s | hard kills | respawns |
|---|---:|---:|---:|---:|---:|---:|
| p-on-1 | 44.7 | 140 | 11.9 | 109 | 27 | 34 |
| p-off-1 | 28.6 | 90 | 12.5 | 115 | 30 | 38 |
| s-on-1 | 258.3 | 926 | 16.4 | 203 | 6 | 10 |
| s-off-1 | 210.4 | 936 | 32.8 | 354 | 12 | 58 |

Extending abandoning to the xUnit host needs its own check that xUnit v3's in-process controller
starts a run beside a stuck one (collection fixtures, its sync context). E534 put 25% of Polly's
hangs and 31% of Shouldly's as safe to abandon.

## The TUnit question

Settled in code and by the `TUnitAbandon` fixture (`TUnitRunnerHostTests`): a session left stuck in
a hung test doesn't stop the next session on the same framework instance. TUnit creates a
`TUnitServiceProvider` per session uid holding that session's scheduler, `NotInParallelLock`,
constraint-key scheduler, parallel-limit locks and before-hook cache; what's static is caches, the
`TestContext` registry and the shared-fixture containers. In the fixture, mutants of the same
`[NotInParallel]` class with a `[Before(Class)]` hook are decided by their own tests after three
abandons in the same worker. TUnit's own `[Timeout]` already leaves a hung test task behind the same
way (`TimeoutHelper` returns on the timeout and lets the task run on).

Raw runs and traces: `~/.cache/t3/abandon-hung-runs/runs` on stu-devbox.

## After the await guard (#542)

Rebased onto main `fb21e0c`, where the woven await guard unwinds most hangs in target code before the
cooperative kill runs out. Kevlar ×3 per side, interleaved off/on under the timing lock, `--no-reuse`,
box load 5–9 (`set-g.sh`: g-off-1..3, g-on-1..3).

| Kevlar, with the guard | on | off | on − off |
|---|---:|---:|---:|
| process CPU-s | 676 ± 26 | 666 ± 17 | +9 (+1.4%) |
| warm lane-s | 1616 ± 82 | 1590 ± 36 | +26 (+1.6%) |
| warm phase s | 120.2 ± 4.3 | 114.7 ± 7.4 | +5.5 |
| wall s | 209 ± 24 | 211 ± 38 | −2 |
| worker respawns | 125 | 142 | −17 |

- Hangs left for abandoning: 16–21 a run (off: 21–26 hard kills), against 149–156 before the guard.
  3–4 recycles at the limit; 4–6 wakes (about a quarter, the rate before the guard); 0 carried
  exceptions after an abandon.
- No saving is measurable: every on − off difference is inside one standard deviation, and the
  expected saving (about 0.5 CPU-s per avoided respawn, 17 respawns) is about 9 CPU-s.
- Flips: on vs on 7.3, off vs off 12.0, on vs off 10.3 (pair means). One repeating flip, mutant 1238
  (`KevlarProperties.cs:323`, `_count++` → `_count--`): Survived in every off run, Killed in every on
  run by a plain assertion failure. None of the on-side workers that killed it had abandoned a run
  (seq 2–6, 0 prior abandons); the off side ran it late in older workers (seq 15–17), all 68–75
  covering tests passing. A schedule effect, not abandon's leftovers; worth its own look.
- Where respawn cost sits now (ready-s summed by spawn reason, off runs): `off-flow-recheck` 27–33 s
  over ~106 workers, `known-killer` 21–24 s over 72, `recycle-drift` 8–16 s, `hard-kill` 6–9 s.
