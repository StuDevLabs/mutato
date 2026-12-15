# Spike: tell a wait the mutant caused from a wait slowed by a busy box

Issue #989. Branch `wait-cause-spike`. December 14–15, 2026, stu-devbox (16 cores, 27 GB, shared with other sessions:
load 1–18 during the "quiet" runs).

**Status: no-go (2026-12-15).** Only this write-up and the scripts in `experiments/E989_WaitCause/` are kept. The
prototype was removed before merge; it is in commit `c419f048` on PR #990.

**Verdict: no-go.** The woven runtime can see whether anything in a worker is still moving when a held kill fires,
and cheaply. On a quiet box, "nothing moving" picks out most of Kevlar's and DedicatedThreadPool's real hangs. But it
fails both halves of the go bar:

- **Not 0 wrong.** Every rule that settles anything on Kevlar quiet also settles 2 false kills (`HedgingStrategy` #2654,
  #2657). They are genuinely parked forever under contention and pass alone in 0.4 s: a racy deadlock, not a slow box.
  The simplest rule also settles 3 of DedicatedThreadPool's 4 false kills under load. Those are tests polling out a
  1 s `SpinUntil` that the mutant made run to its timeout.
- **No wall-time win, even with a perfect signal.** After #871's rework, main's alone pass already stops after 5 confirmed
  kills in a row. A signal that confirms kills saves wall time only if it settles nearly every held kill. Settle half,
  and main just reads 5 others. A perfect oracle (settle every real kill, never a false one) wins back 32–33 s on
  DedicatedThreadPool and 6–7 s on Polly, which just clears half the Dec 7 cost there (32 s, 5.5 s). It wins back
  0.6–14 s elsewhere. The best rule with 0 wrong outside Kevlar wins 3–12 s on DedicatedThreadPool and makes Polly
  1.3 s *slower*.

One finding is worth more than the signal: **main's streak stop keeps contention false kills unread**. Reading every
held kill alone, 6–7 a run on Fluid, 2–4 on DedicatedThreadPool and 1–2 on Kevlar would have survived. Main keeps them Killed because
5 confirmed kills came first (§ 4).

## What was built

A prototype behind `MUTATO_WAIT_CAUSE` (kill switch, off by default, so no `VerdictEpoch` bump) and
`MUTATO_WAIT_CAUSE_LOG` (a folder for per-worker logs), both registered in `src/Shared/EnvKnobs.cs`.

- **Runtime** (`MutantContext.cs`): with `WaitCauseOn` set by the agent, it counts guarded calls (every 64th per
  thread, inside the existing checkpoint branch), guarded waits that parked (`Guard`/`GuardSync` on an incomplete
  task), and how each ended: the task completed (a resume, with its time) or the deadline fired. These are new cells
  in the `v2` dictionary, as earlier cells were added. With the knob off, the cost is one `bool` cell read inside
  branches that already run rarely.
- **Agent** (`WaitCause.cs`, `WarmHostLoop.cs`): every 250 ms (the `TCK` beat) while a mutant runs, it samples:
  - per-thread CPU and run-queue delay from `/proc/self/task/*/schedstat`;
  - how many threads ran since the last sample;
  - mutant ticks, guarded calls, parks and resumes;
  - time since the last resume, and Sel reach.

  At each kill moment (a test overstays, the run's budget fires, the overstay exit) it also dumps:
  - each thread's blocking call from `/proc/self/task/*/syscall`: futex, sleep, epoll or poll. It decodes whether
    the wait has a timeout and when that falls due, reading the timespec back through `/proc/self/mem`;
  - every pending timer in the process's `TimerQueue` (by reflection). For each it logs the due time, the callback,
    the state type and what awaits a delay's task, and marks mutato's own budget timers.
- **CLI**: `MUTATO_WAIT_CAUSE=observe-all` turns off the alone pass's streak stop, so every held kill is read alone.
  That read is the ground truth here.
- **Not built:** a settling path in the CLI. The data below says no rule earns one.

Scripts are in `experiments/E989_WaitCause/`: `analyze.py` joins each held kill with its worker's samples and its
alone verdict, `simulate.py` replays main's alone pass, `report.py` prints the tables and `cost.py` the sampler's
cost. Run data is in `~/.cache/wait-cause-spike/runs/<suite>-<all|load>-<n>.{log,json,trace.jsonl,wait/}`.

## Method

The suites and flags are those of the Dec 7 A/B and the #981 spike:

| Suite | Revision | Test framework | Notes |
|---|---|---|---|
| Polly.Core | `289f2980` | xUnit v2 | |
| DedicatedThreadPool | `83ee1ec` | xUnit v2 | |
| Kevlar | `kevlar-h` | TUnit | two load-flaky tests skipped |
| Humanizer | `4574b938` | xUnit v3 | `SinhalaLocaleParityTests` left out |
| Fluid | `8985280` | xUnit v3 | |

Each suite ran once quiet (`all`) and once with 12 busy-loop burners (`load`), using the spike tool at `294e5df9a`
with `--no-history` under `job`, holding `~/.cache/perf-timing.lock`, and with `MUTATO_WAIT_CAUSE=observe-all`.

A held kill's truth is its one alone read. Survived is a false kill. Killed by a failing test, hung again or
crashed is a real one.

The signal is read in the scoring run that was held, over the last second before the kill: the first overstay, else
the budget firing. A rule "settles" a held kill as Killed without reading it alone. "Wrong" means it settled one that
survived alone. Wall time comes from replaying main's alone pass on the same reads, in main's order (beside a spin
first, then most doubtful), with main's stop after 5 confirmed in a row. The cost of a read is the time from its start
to the next read's start, which includes the fresh worker.

## 1. Ground truth

| run | held | real: test / hang / timeout | false (survived alone) | main reads (s) | main keeps unread | of them false |
|---|---|---|---|---|---|---|
| dtp-all-1 | 28 | 1 / 23 / 1 | 3 | 11 (36.6) | 17 | 2 |
| dtp-load-1 | 21 | 1 / 16 / 0 | 4 | 11 (36.6) | 10 | 4 |
| polly-all-2 | 24 | 10 / 14 / 0 | 0 | 5 (5.9) | 19 | 0 |
| polly-load-1 | 25 | 12 / 13 / 0 | 0 | 5 (6.6) | 20 | 0 |
| humanizer-all-1 | 10 | 8 / 1 / 0 | 1 | 6 (36.4) | 4 | 0 |
| humanizer-load-1 | 44 | 38 / 6 / 0 | 0 | 5 (6.8) | 39 | 0 |
| fluid-all-1 | 49 | 28 / 5 / 0 | 16 | 18 (44.6) | 31 | 7 |
| fluid-load-1 | 78 | 56 / 16 / 0 | 6 | 5 (11.1) | 73 | 6 |
| kevlar-all-1 | 201 | 158 / 39 / 1 | 3 | 9 (21.9) | 192 | 2 |
| kevlar-load-1 | 208 | 168 / 38 / 1 | 1 | 5 (5.9) | 203 | 1 |

That is 688 held kills with a known truth, 34 of them false, across 10 runs. Fluid's "quiet" run had load 8–15 from
other sessions, which is why it held 16 contention false kills, among them the known `TextSpanStatement`
146/151/169 (#2403, #2408, #2417 here).

What the held kills look like at the kill, by suite:

- **DedicatedThreadPool:** real hangs are dead. 4–54 threads sit in untimed futex waits, nothing runs, no woven code
  ticks. Crashes leave no sample (5–6 a run). The false kills are tests polling `SpinWait.SpinUntil(cond, 1 s)` that
  the mutant made run to its full timeout. They then pass, because nothing asserts, at 1.03–1.07 s, against the 1 s
  test floor. At the kill the poll is between its 1 ms sleeps, so the picture is the same as a real hang.
- **Polly:** half dead, half "parked with retries": real hangs whose guarded waits keep resuming (a retry loop
  awaiting delays).
- **Humanizer:** not waits at all. Held kills are guard kills in CPU-bound converters, with one core busy and woven
  code ticking. This is #981's territory, and no wait signal applies.
- **Fluid:** busy. Every held kill, real or false, has woven work moving and 3–6 cores of run-queue delay. The false
  kills are slow, not parked.
- **Kevlar:** mostly dead and parked in guarded waits (guard kills). Its 2–3 false kills (`HedgingStrategy` #2654,
  #2657) are parked forever with 6 guarded waits open, no foreign timer and no thread running. Yet they passed alone
  in 0.4 s: a hedging race that a busy interleaving deadlocks.

## 2. Does a signal separate them?

Rules, each adding to the one before:

- **R1 still:** in the last second, no mutant ticks, no guarded calls, no guarded wait resumed.
- **R2:** R1, and no work thread running, polling (a timed wait ≤ 100 ms) or in I/O. Runtime threads, idle pool
  workers and the sampler are left out.
- **R3:** R2, and no foreign timer due within 5 s.
- **R4:** R3, and no work thread in a timed wait at all.
- **R5:** R4, and a guarded wait open (the mutant's code is parked on it).

Confusion per run: real settled / **false settled (wrong)** / real left held / false left held, then main's alone
pass replayed without and with the rule, as reads (seconds).

| run | R1 | R2 | R3 | R5 | main | R1 | R2 |
|---|---|---|---|---|---|---|---|
| dtp-all-1 | 18 / 0 / 7 / 3 | 10 / 0 / 15 / 3 | 10 / 0 / 15 / 3 | 0 / 0 / 25 / 3 | 11 (36.6) | 10 (15.5) | 11 (24.7) |
| dtp-load-1 | 8 / **3** / 9 / 1 | 2 / 0 / 15 / 4 | 2 / 0 / 15 / 4 | 0 / 0 / 17 / 4 | 11 (36.6) | 10 (23.4) | 11 (33.3) |
| polly-all-2 | 12 / 0 / 12 / 0 | 10 / 0 / 14 / 0 | 8 / 0 / 16 / 0 | 5 / 0 / 19 / 0 | 5 (5.9) | 5 (7.3) | 5 (7.2) |
| polly-load-1 | 8 / 0 / 17 / 0 | 0 / 0 / 25 / 0 | 0 / 0 / 25 / 0 | 0 / 0 / 25 / 0 | 5 (6.6) | 5 (9.5) | 5 (6.6) |
| humanizer-all-1 | 0 / 0 / 9 / 1 | 0 / 0 / 9 / 1 | 0 / 0 / 9 / 1 | 0 / 0 / 9 / 1 | 6 (36.4) | 6 (36.4) | 6 (36.4) |
| humanizer-load-1 | 21 / 0 / 23 / 0 | 0 / 0 / 44 / 0 | 0 / 0 / 44 / 0 | 0 / 0 / 44 / 0 | 5 (6.8) | 5 (6.8) | 5 (6.8) |
| fluid-all-1 | 1 / 0 / 32 / 16 | 0 / 0 / 33 / 16 | 0 / 0 / 33 / 16 | 0 / 0 / 33 / 16 | 18 (44.6) | 18 (44.6) | 18 (44.6) |
| fluid-load-1 | 0 / 0 / 72 / 6 | 0 / 0 / 72 / 6 | 0 / 0 / 72 / 6 | 0 / 0 / 72 / 6 | 5 (11.1) | 5 (11.1) | 5 (11.1) |
| kevlar-all-1 | 158 / **2** / 40 / 1 | 154 / **2** / 44 / 1 | 57 / **2** / 141 / 1 | 47 / **2** / 151 / 1 | 9 (21.9) | 7 (18.3) | 7 (18.3) |
| kevlar-load-1 | 161 / 0 / 46 / 1 | 21 / 0 / 186 / 1 | 7 / 0 / 200 / 1 | 7 / 0 / 200 / 1 | 5 (5.9) | 5 (5.9) | 5 (5.9) |

- **No rule is 0 wrong everywhere.** R2–R5 are 0 wrong outside Kevlar quiet. R1 is also 0 wrong on Kevlar loaded
  (161 settled), but makes 3 wrong on DedicatedThreadPool loaded. On Kevlar every rule takes #2654 and #2657.
  Main keeps both of them Killed too, unread after its streak stop, so against main's *published* verdicts a rule
  would change nothing there. Against the stated ground truth, it is 2 wrong.
- **Load turns the thread rules off.** Under 12 burners, threads woken by the kill itself (the watchdog, the IPC)
  wait in the run queue, so R2 finds a runnable thread at almost every kill. Polly goes from 10 settled to 0,
  Humanizer's R1-still kills from 21 to 0, and Kevlar's from 161 to 21. That direction is safe, but the signal is gone exactly when the alone
  pass matters.
- **Timers don't rescue DedicatedThreadPool.** Its false kills have no foreign timer pending: the poll is a 1 ms
  `Thread.Sleep` loop, which the CoreCLR PAL runs as a timed futex wait on the thread itself. A real hang whose test
  polls a 5 s or 15 s `SpinUntil`/`Wait(TimeSpan)` looks the same. Only the poll's own deadline, which isn't visible
  from outside the loop, tells them apart.
- **A "busy" signal doesn't find the kept false kills either.** Fluid's false kills are busy, but so are 23 of the 24
  real kills main keeps unread quietly, and 67 of 67 loaded.

The fourth signal the issue suggested, a **wait profile against the baseline** (a park site the coverage pass never
parked at), wasn't built: the await guard is inert with no mutant active, and the weaver passes no site id. The two
kinds of failure above don't call for it. Kevlar's racy deadlocks park at the mutant's own sites, as real hangs do.
DedicatedThreadPool's polls park in unwoven test code.

## 3. Cost

Measured in the sampler itself (`bin/cost.py`, µs per sample):

| run | runs | beat sample p50 / p95 | kill dump p50 / p95 | sampler CPU in total | run CPU |
|---|---|---|---|---|---|
| dtp-all-1 | 130 | 456 / 1,405 | 2,336 / 5,735 | 0.9 s | – |
| polly-all-2 | 508 | 503 / 2,421 | 1,699 / 8,136 | 2.0 s | 112 s |
| polly-load-1 | 507 | 556 / 11,920 | 1,915 / 19,282 | 3.6 s | – |
| humanizer-all-1 | 11,801 | 315 / 1,506 | 1,184 / 5,235 | 19.4 s | 3,887 s |
| kevlar-all-1 | 3,319 | 492 / 2,017 | 1,820 / 6,151 | 15.9 s | 1,019 s |
| kevlar-load-1 | 3,328 | 531 / 3,578 | 2,437 / 12,443 | 25.6 s | – |
| fluid-all-1 | 7,804 | 658 / 13,539 | 3,548 / 54,399 | 110.6 s | 6,475 s |

- A beat sample (`/proc/self/task/*/schedstat` for 15–60 threads) costs ~0.5 ms every 250 ms per lane, about 0.2% of a
  core. The kill dump (threads, `/proc/self/mem` timespecs, timer census) costs 1–3 ms.
- In all, the sampler took 0.5–1.7% of a run's CPU. The spike dumps at every cancel, bails of killed mutants
  included, which is most of that (Humanizer 16.5 of 19.4 s, Fluid 97.5 of 110.6 s, where 30–50 threads and a busy box
  push the p95 dump to 54 ms). A real rule would dump only at an overstay or when the budget fires.
- The runtime side adds one `bool` cell read inside the every-64th-call checkpoint branch and in the guarded-wait slow
  path. That is negligible next to the Debug minopts cost of the target, and too small to see in a whole run.
- So cost is not what decides this.

## 4. How much of the alone pass could it settle, and the wall time

The cost to win back is the mean wall Δ, main against #871, from the Dec 7 A/B, before #871's rework:

| suite | Dec 7 cost | half | main's alone pass today (replayed) | perfect oracle saves | best 0-wrong rule (R2) saves |
|---|---|---|---|---|---|
| DedicatedThreadPool | +64 s | 32 s | 36.6 s (both runs) | 32.0 / 33.4 s | 11.9 / 3.3 s |
| Polly | +11 s | 5.5 s | 5.9 / 6.6 s | 5.9 / 6.6 s | −1.3 / 0 s |
| Humanizer | +56 s | 28 s | 36.4 / 6.8 s | 6.1 / 6.8 s | 0 / 0 s |
| Fluid | +42 s | 21 s | 44.6 / 11.1 s | 14.3 / 0.6 s | 0 / 0 s |
| Kevlar | +63 s | 32 s | 21.9 / 5.9 s | 10.2 / 4.6 s | 3.6 (2 wrong) / 0 s |

- **The streak stop is the ceiling.** Since #871's rework, a confirming read of any kind counts toward the 5 in a row.
  On every suite but DedicatedThreadPool (whose spin-held kills are read whatever the streak) and Fluid quiet (whose
  false kills reset it), main reads 5–9 held kills and stops.
- A confirm-only signal skips reads only by leaving fewer than 5 real kills to read. Settling half of them just moves
  the 5 reads elsewhere, sometimes onto costlier ones: Polly gets slower.
- Half of the Dec 7 cost is now more than main's whole alone pass on Humanizer loaded, Fluid loaded and Kevlar. Most of
  that cost went away with #871's rework, not with any signal.
- Even a perfect oracle clears the bar only on DedicatedThreadPool and Polly, and only by settling every real held
  kill. The best real rule clears it nowhere.
- **The other side of the streak stop:** it keeps contention false kills. Reading every held kill alone found 2–4 a
  run on DedicatedThreadPool, 6–7 on Fluid and 1–2 on Kevlar that main keeps Killed unread. That accuracy gap is the
  bigger lead, but no signal here finds those kills cheaply (§ 2).

## Recommendation

1. **Don't build wait-cause settling.** At a kill, "parked with nothing moving" is the mutant's doing far more often
   than not: 158 of 160 on Kevlar quiet. But the exceptions are exactly the racy and bounded waits the alone read
   exists for, and the streak stop already takes the wall-time cost that settling would.
2. **If the alone pass's cost matters again, look at DedicatedThreadPool's spin rule.** Its 11 reads are mostly
   spin-exempt (beside a spin), which the #871 spike already traced to the CPU-only spin bar.
3. **Open question for Stu:** is the streak stop's accuracy gap acceptable? On Fluid and DedicatedThreadPool it keeps
   6–7 and 2–4 contention false kills a run. Reading every held kill alone fixes them, at a cost: Fluid 45 → 98 s
   quiet and 11 → 198 s loaded, DedicatedThreadPool 37 → 65–78 s, Kevlar 22 → 299 s quiet and 6 → 345 s loaded.
4. The sampler's `/proc` thread-wait and timer-census readers are cheap and could explain a kill in the report: "parked
   on a 1 ms poll", "a delay due in 480 ms", "all threads in untimed waits". That isn't proposed here.

## Limits

- One quiet and one loaded run per suite. Fluid's quiet run had other sessions' load (8–15). Kevlar's, DedicatedThreadPool's
  and Fluid's held sets vary run to run.
- The ground truth is one alone read. Kevlar's #2654/#2657 show that it can call a racy deadlock a survivor.
- The signal is read once, at the kill. A rule could also watch the whole park (how long nothing moved), but the
  failures above are parked for the whole second before the kill, so a longer watch would not change them.
- 6–14 held kills a run left no sample: worker crashes (DedicatedThreadPool, 5–6) and kills from the CLI (Fluid). The
  tables count them as "not settled".
