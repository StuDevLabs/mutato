# Performance plan: faster real-world runs, end to end

Where mutato's wall time goes on real targets, and what to do about it, in order. Written from a
sweep of past trial targets on 2026-11-01. Pick up the first workstream whose status isn't *done*.

## How to use this plan

- Work one workstream at a time, top down. The order is the expected gain against the risk.
- Before changing anything, measure the control on the same box with
  [the harness](#measuring). After the change, measure again and update the workstream's status and
  results here.
- **A speedup that moves verdicts isn't a speedup until the move is explained.** Compare verdicts
  between runs, not only the score, and ground-truth any group of flips with
  `scripts/realworld/groundtruth.py`. A run can be fast because it is wrong: see
  [the ChebyshevSharp outlier](#w6-state-carried-between-mutants).
- Don't retry anything in [Tried and rejected](#tried-and-rejected) without new evidence.

## Status

| # | Workstream | Issue | Status | Measured or expected gain |
| --- | --- | --- | --- | --- |
| W1 | One CPU budget for warm lanes and cold runs | [#385](https://github.com/StuDevLabs/mutato/issues/385) | shipped; Shouldly's flip limit not met | Shouldly wall −22%, hard-kills 264–318 → 24–29; Polly +8%; Kevlar flat at a 16 GB cap, about −12% at 26 GB |
| W2 | Default lanes = physical cores | [#385](https://github.com/StuDevLabs/mutato/issues/385) | done on Linux and macOS (macOS not run); Windows not started; then grown past cores for a suite that waits | Cake CPU −23%, wall flat (with W1); then Kevlar 237 → 201 s, Polly −12%, others unchanged |
| W3 | In-process host for xUnit v3 4.x | [#482](https://github.com/StuDevLabs/mutato/issues/482) | built, default for 4.x; kills on `.received.` files re-decided after the sweep | Wall excluding build: Cake 78–121 → 26–28 s, Polly 57 → 26–28 s, Shouldly 106–115 → 84–90 s, with flips 2.6–3.1% → 0.20–0.36% and false kills removed |
| W4 | Cheaper hangs and cold runs | [#386](https://github.com/StuDevLabs/mutato/issues/386), [#387](https://github.com/StuDevLabs/mutato/issues/387), [#397](https://github.com/StuDevLabs/mutato/issues/397), [#484](https://github.com/StuDevLabs/mutato/issues/484), [#494](https://github.com/StuDevLabs/mutato/issues/494) | #387, #397 and #484 shipped, then hits off the test's flow attributed on the direct host; the #494 count check built, in review; #386 measured and declined for now | Kevlar 532–549 → 290–322 s with the direct host default (464 s on MTP), then 294 → 238 s at −41% CPU from off-flow attribution, and about −14% wall and −21% CPU from the count check; Polly −31% (57 → 40 s) |
| W5 | Cheaper recheck | [#483](https://github.com/StuDevLabs/mutato/issues/483) | done; test-skipping shortcut rejected | fennecs second pass 21 → 9.8 s, about 8% of wall; Kevlar and Polly no real change |
| W6 | State carried between mutants | close to [#465](https://github.com/StuDevLabs/mutato/issues/465), none of its own | not started | Correctness; blocks trusting timings on affected suites |
| W7 | Per-mutant timing: the run trace | [#398](https://github.com/StuDevLabs/mutato/issues/398) | done | Makes W4 measurable |

## Baseline

mutato `71ad7dc`, warm build cache, default flags unless stated. AMD Ryzen 7 8845HS: 16 threads on
8 physical cores, 27 GB. Most rows are a single run. Shouldly's repeated default runs varied by
about 10% (145–161 s), so treat small differences as ties.

| Target | Host | Mutants | Wall | Build / coverage / warm (s) | Hard-kills | Score | What dominates |
| --- | --- | ---: | ---: | --- | ---: | ---: | --- |
| Html2Markdown | VSTest | 330–343 | 7.4 s | 2.3 / 0.9 / 3.3 | 0 | 94.9% | Build |
| lunr-core | xUnit in-process | ~600 | 10.3 s | 1.2 / 0.4 / 7.6 | 0 | 83.9% | 80 cold `.cctor` runs |
| FlatSharp | VSTest (MSTest) | 1,549 | 10.4 s | 2.8 / 0.6 / 4.6 | 0 | 93.7% | Evenly spread |
| Dekaf Protocol | MTP (TUnit) | 471–477 | 8.6 s | 2.7 / 0.4 / 3.3 | 0 | 80.1% | Evenly spread |
| Giraffe, first run | VSTest (F#) | 431 | 22.7 s | 12.6 / 1.8 / 7.5 | 0 | 71.3% | First build |
| Polly.Core | MTP (xUnit 4) | 453 | 55.6 s | 3.0 / 8.8 / 18.7 | 40 | 88.2% | Cold tail (24.7 s after warm), hangs |
| Cake.Core | MTP (xUnit 4) | 2,386 | 87.6 s | 2.8 / 1.6 / 82.3 | 101 | 84.6% | Per-run re-discovery |
| fennecs | VSTest | 1,100 | 137 s | 2.2 / 47.3 / 86.6 | 0 | 88.4% | Heavy serial suite; recheck doubles coverage |
| Shouldly | MTP (xUnit 4) | 1,884 | 161 s | 2.9 / 7.0 / 150 | 343 | 87.3% | Contention, hard-kills, re-discovery |
| Kevlar, `-w 8` | MTP (TUnit) | 2,453 | 576 s | 1.9 / 31.5 / 284 | 485 | 72.0% | Hard-kills, 213 cold runs |
| ChebyshevSharp, `-w 8` | VSTest | 1,632 | ~2,008 s | ~6 / 155 / ~1,847 | 0 | 76.9% | Slow survivors re-running 44 s tests |

Kevlar's default run (15 warm lanes plus 15 cold runs) hit a 16 GB job cap about 70 s in, so it has
no default row. First runs add about 4–22 s of build. OpenMcdf was cloned but not run.

## W1: one CPU budget for warm lanes and cold runs

**The problem.** Cold runs start at the warm worker count while the warm sweep runs at that count
too, so the default puts up to 30 test processes on 16 threads. Besides being slow, this creates
false kills: an overloaded test overruns the per-test watchdog, and the worker is hard-killed.

**Evidence, Shouldly.**

| Configuration | Warm | Wall excluding build | Hard-kills | Score |
| --- | ---: | ---: | ---: | ---: |
| 15 lanes (old default) | 150 s | 158 s | 343 | 87.3% |
| 8 lanes | 120 s | 128 s | 118 | 85.7% |
| 4 lanes | 104 s | 112 s | 24 | 82.3% |
| 8 lanes, load-aware cold, PGO off (prototype) | 46 s + 49 s cold tail | 101 s | 10 | 83.9% |

73 mutants hard-killed at 15 lanes survived at 4. Of a seeded sample of 24, 23 survived the real
suite, which suggests about 70 false kills, or 3–4 score points. The sample was drawn from those
disagreements, so it says nothing about the other 270 hard-kills.

**What the measurements rule out.**

- *A fixed cap on cold runs.* Shouldly and Cake got faster, but Polly went from 53 s to 77 s and
  fennecs from 135 s to 147 s. Polly's CPU sits mostly idle during its sweep, because its hangs wait
  rather than spin, so held-back cold runs only added wall.
- *Warm-lane slots as the budget (#385's first proposal).* Under a hard process cap with every lane
  busy, cold runs would never overlap warm, which is the same failure as a fixed cap.

**Direction.** Admit a cold run only when there is CPU and memory to spare, measured rather than
assumed. Always let one cold run proceed so cold can't starve.

**Done when** (from #385): verdict flips between identical runs fall below 1% of mutants on Kevlar
and Shouldly, and wall doesn't regress by more than about 10% on Kevlar and Polly.Core.

**Shipped:** `ColdAdmission` starts another cold run only while the run's own test processes use
under 70% of the logical CPUs. One may always run, and the CPU reading stops counting when the warm
sweep ends. A default run allows one cold run per logical CPU, checked every 100 ms. Beyond one per
lane, a run also needs memory: the largest process so far × (processes + 1) must stay under 80% of
the memory available to mutato, which honours a cgroup limit. An explicit `-w` or config value caps
cold runs at that number, so memory never comes into it.

Slots turned out to matter more than CPU. Polly's CPU never reached the budget. Its 13 cold runs
queued for 8 slots behind hung runs that held a slot and used no CPU, and the run ends one 43 s hard
kill after the last hung run starts. That also leaves Polly a floor of about 52 s until
[#397](https://github.com/StuDevLabs/mutato/issues/397) shortens that budget.

**Results, W1 and W2 together.** `71ad7dc` against the build with the memory check, default flags,
wall excluding build. Kevlar's old side is `-w 8`, because its old default ran out of memory at a 16 GB
cap. The Polly, Shouldly and Cake ranges include a run from the build just before the per-lane floor,
where memory didn't bind. fennecs is that build only. Another session's jobs ran during part of the
old sweep but not these, so some of Cake's and Shouldly's gain may be that.

| Target | Old wall | New wall | Old hard-kills | New hard-kills | Flips between identical runs, old → new |
| --- | ---: | ---: | ---: | ---: | --- |
| Shouldly (old ×3, new ×3) | 136–145 s | 108–109 s | 264–318 | 24–29 | 69–77 → 51 of ~1,875 |
| Kevlar at 16 GB (old ×2, new ×2) | 544–573 s | 537–568 s | 488–499 | 487–507 | 27 → 18 of ~2,450 |
| Kevlar at 26 GB (new ×2) | not run | 482–506 s | not run | 483–497 | new only: 25 of ~2,450 |
| Polly.Core (old ×2, new ×3) | 52.5 s | 57 s | 35–39 | 34–39 | 0 → 1 of ~450 |
| Cake.Core (new ×3) | 78–85 s | 79 s | 96–101 | 49–55 | new only: 18 of 2,380 |
| fennecs (new ×1) | 135 s | 132 s | 0 | 1 | not compared |

Kevlar's memory peak was 10–11.2 GB at the 16 GB cap and 15.3–16 GB at 26 GB. Small targets were last
measured before the slot and memory change, and stayed within about a second or improved:
Html2Markdown 5.1 → 3.7 s, lunr-core 9.1 → 9.9 s, FlatSharp 7.6 → 7.4 s, Dekaf 5.9 → 3.2 s, Giraffe
10.1 → 9.1 s. Shouldly's score moved from 86.3–87.3% to 83.9–84.3%, and CPU fell about 29% on Shouldly
and 23% on Cake.

**Still open.**

- **Shouldly's flips are about 3%, not under 1%.** Mostly lanes colliding on the suite's approval files
  ([W3](#w3-in-process-host-for-xunit-v3-4x)): the driver at `-w 1` flips 0.08%. More CPU headroom won't
  fix it.
- **Kevlar could go faster with more memory headroom.** One run with 16 cold slots and no memory check
  took 365 s excluding build, then its repeat ran out of memory at 16 GB. The projection assumes every
  process grows to the largest, which is probably too cautious. Measure the real spread before
  loosening it.
- **No run without a cgroup cap.** The numbers above ran under job caps, so a plain run on this box
  has a higher memory budget than any of them.
- **The meter can't see other load on the box**, and it doesn't count processes a test spawns.

## W2: default lanes = physical cores

**Evidence, Cake.Core** (warm phase):

| Lanes | Warm | CPU | Hard-kills | Median mutant |
| ---: | ---: | ---: | ---: | ---: |
| 2 | 200 s | 689 s | 49 | 139 ms |
| 4 | 124 s | 752 s | 51 | 158 ms |
| 8 | 86 s | 932 s | 54 | 209 ms |
| 15 (old default) | 82 s | 1,187 s | 101 | 366 ms |

Hyper-threads add little past the physical core count, and they double the hard-kills. More lanes
also means more resident test processes, which is what stopped Kevlar's default run. FlatSharp had
already recorded the same shape: 3.7x faster warm at `-w 8` than at the default. It isn't free: suites
that were using the extra lanes lose warm speed, as Polly's warm phase did (19 → 26 s).

**Shipped:** `CpuTopology` reads sysfs on Linux and `hw.physicalcpu` on macOS, stays within logical
CPUs minus one, and `-w` and the config key still win. The macOS path has not been run.

**Left:** Windows keeps logical CPUs minus one until someone adds and tests a core count there.

**Shipped next: lanes sized from how much the suite waits.** A lane runs one test at a time, so a suite whose
tests wait leaves its cores idle: Kevlar's 8 lanes kept 2.5 cores busy. Left to the default, the warm sweep
now grows toward its default count (physical cores, or fewer when fewer CPUs are available) ÷ the cores the
coverage pass kept busy (its CPU over its wall), capped at twice the default and at the logical CPUs
(`LaneSizing`). That reading can only overstate how busy a lane gets, so a busy suite keeps its default. Memory is checked as the sweep runs, because a lane's size is only
known once it has run: the coverage worker peaks at 1.7 GB on Kevlar, recording every hit, while a lane stays
under 0.5 GB. Once every starting lane still running has published its size, the sweep adds a lane a second while the
lanes, at the largest lane so far, fit beside the cold runs that skip the memory check (or as many as are
running, when cold admission has let in more), at the largest process so far.
When they stop fitting, the highest lanes stop after their current mutant. Those cold runs stay at physical
cores however many lanes run, so more lanes can't recreate the 24-lane out-of-memory case. `-w` and the config
key still set the count, and Windows, with no core count, keeps its default.

**Results.** Default flags, wall excluding build, against the off-flow build ([W4](#w4-cheaper-hangs-and-cold-runs)).
Every run of this change and the other targets' controls ran under a 24 GB job cap. Three of Kevlar's five controls ran under 16 GB, which doesn't bind at 8 lanes, and two of fennecs' under 16 GB. Runs were interleaved.

| Target | Busy cores in coverage | Lanes | Runs | Wall before → after | CPU before → after | Hard-kills | Anon peak |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Kevlar | 0.47 | 8 → 16 | 5 → 4 | 233–240 → 200–201 s (−15%) | 1,300–1,381 → 1,467–1,536 s (+13%) | 155–164 → 160–163 | 7.4–7.6 (2 runs) → 10.7–10.8 GB |
| Polly.Core | 0.45 | 8 → 16 | 3 → 3 | 23.2–24.7 → 20.7–23.0 s (−12%) | 105–133 → 121–135 s | 34–40 → 38–45 | 2.3 → 2.5 GB |
| Cake.Core | 4.1 | 8 | 3 → 3 | 23.0–24.9 → 23.8–25.4 s | 213–225 → 218–228 s | 15–20 → 17–21 | about 2.9 GB |
| Shouldly | 1.8 | 8 | 3 → 3 | 77.1–79.2 → 72.3–77.8 s | 696–722 → 693–707 s | 4–6 → 6–7 | about 6.8 GB |
| fennecs | 1.08 | 8 | 5 → 5 | 121–134 → 125–139 s (median 128 → 133) | 1,084–1,197 → 1,092–1,229 s | 0–1 → 0–3 | about 3.2 GB |

- **No consistent verdict change on the targets whose lanes grew.** Kevlar 0 of 2,861, flips within the noise
  (19–37 across, 11–31 within either side); Polly 0 of 466, 0–3 flips.
- **Kevlar's gain is warm: 197 → 116 s.** A 45–48 s cold tail is back, because the 76 static-initializer cold runs
  no longer finish inside warm. They queue for memory: `ColdAdmission` projects every process at the largest one's
  size, so each extra lane counts as a cold run would. The 16-lane prototype got 173 s because its `-w 16` also let
  16 cold runs skip the memory check. A projection by kind (lanes at a lane's size) is the next step. Under a
  24 GB cap it wouldn't change much, since 16 lanes and 8 cold runs already use most of the budget.
- **Cake, Shouldly and fennecs keep 8 lanes,** so the code path matches the control. One mutant each on Cake
  (`PathHelper.cs:244`, Killed by every control) and Shouldly (`LineDiffFormatter.cs:112`, Killed by every run
  of this change) split 3 runs to 3. Both survive the real suite 3 times of 3, so both are false kills from
  warm lanes, one on each side, about what chance gives at those targets' flip rates. fennecs' +4% median
  overlaps the controls' range, and its coverage pass, which runs before any lane decision, was 1 s slower too.
- **Under a 16 GB cap Kevlar doesn't grow:** the 8 unchecked cold runs at 1.1–1.7 GB use the whole budget. A plain
  run on this box has more room than any job cap measured here.
- **Hung or fallen back, not in the table:** two Kevlar runs of this change, an early build's probe that fell back
  to MTP on the known red first pass, and one whose second unmutated pass hung on
  `Hedge_Predicate_Context_Is_Frozen_Before_Classification` ([#492](https://github.com/StuDevLabs/mutato/issues/492)).
  The second also showed the coverage worker's peak was lost with it, now read after the first pass.

## W3: in-process host for xUnit v3 4.x

**The problem.** The in-process xUnit host is built against 3.2.2 and can't read 4.x
([#363](https://github.com/StuDevLabs/mutato/issues/363)), so every 4.x suite runs through MTP. MTP
builds an application and re-discovers the suite for every mutant. Cake's worker profile:

| Share of worker CPU | Where |
| ---: | --- |
| 40–45% | xUnit discovery (`FindTestsForType`, custom attributes, `UniqueIDGenerator`) |
| ~40% | Finalizer thread, mostly `DynamicResolver` (tracing may inflate this) |
| ~1% | Test bodies |

**Evidence.** Shouldly pinned to xUnit 3.2.2, which selects the in-process host, against 4.0.0 on MTP:

| Configuration | Warm | Median mutant | Wall excluding build |
| --- | ---: | ---: | ---: |
| xUnit 4.0.0 on MTP, 15 lanes | 150 s | ~210 ms | 158 s |
| xUnit 3.2.2 in-process, 15 lanes | 43 s | ~8 ms | 50 s |
| xUnit 3.2.2 in-process, 8 lanes, load-aware cold, PGO off | 17 s + 24 s cold tail | not comparable | 47 s |

The comparison also changes the xUnit version. Cake couldn't be pinned because its Verify dependency
needs 4.0.1, so the gain is measured on Shouldly only. lunr-core, already on 3.2.2, costs about 14 ms
per mutant at one lane against Cake's 165 ms on MTP.

**Why 3.2.2 discovers nothing.** Mutato's own xUnit wins the bind in the default load context, and
the suite's reference to 4.x loads a second copy beside it. The suite's `FactAttribute` then comes from
4.0.2 and isn't assignable to the host's 3.2.2 `IFactAttribute`, so the discoverer finds no test
methods. Nothing throws. The API the host calls has the same shape in both versions.

**Shipped.** `Mutato.XunitDriver`, compiled against xUnit 4.0.0 as a floor and loaded in the same
test-rooted load context as `Mutato.MtpDriver`, discovers once and runs selected cases. Warm and cold
runs both use it. A suite on xunit.v3 4.x with `xunit.v3.runner.common.dll` beside its tests selects it
by default. `--host mtp` still works, and any other major, or a 4.x suite missing that file, falls
back to MTP. A 4.x release that breaks the driver's bind fails the run with a message naming
`--host mtp`; it doesn't fall back by itself.

Where a choice can move a verdict the driver follows xUnit's MTP adapter, not the 3.x host: theories
pre-enumerate unless the suite says otherwise, a cleanup failure is a failure, `failSkips` and
`failWarn` count, the suite's own framework and pipeline startup are honoured, the entry assembly is
the test assembly, and selected cases run in discovery order.

**Results.** Default flags, 3 runs each, wall excluding build. Flips compare every pair of identical
runs over all mutants. W4 and W5 timed runs alternated on the shared lock throughout, and other
sessions' builds and tests ran outside it (load average up to 30), so treat small differences as ties.
Cake's 121 s MTP run, with 88 hard-kills, stands out from its other two. Shouldly's MTP side ran on the
build before the driver; Cake's and Polly's ran `--host mtp` on the driver's build.

| Target | Host | Wall | CPU | Hard-kills | Score | Flips between identical runs |
| --- | --- | ---: | ---: | ---: | ---: | --- |
| Shouldly | MTP | 106–115 s | 1,461–1,513 s | 30–39 | 83.3–84.1% | 66–77 of 2,523 (2.6–3.1%) |
| Shouldly | driver | 36–41 s | 431–515 s | 5–6 | 86.3–86.6% | 96–105 of 2,523 (3.8–4.2%) |
| Cake.Core | MTP | 78–121 s | 887–1,032 s | 50–88 | 84.1–84.4% | 12–18 of 3,057 (0.4–0.6%) |
| Cake.Core | driver | 18–19 s | 210–219 s | 15–18 | 83.9% | 0 of 3,057 |
| Polly.Core | MTP | 57 s | 221–281 s | 54–60 | 88.2% | 0 of 466 |
| Polly.Core | driver | 27–28 s | 99–109 s | 47–51 | 88.0–88.2% | 1–2 of 466 |

Cold runs now bail at the first failure and have a stall guard, which is part of Polly's gain: it had
a floor of about 52 s on MTP, and its cold tail no longer outlasts the warm sweep.

**Shouldly's score gap is lane collisions, not the host or the xUnit version.** `ShouldMatchApproved`
writes a `.received.txt` at a fixed path per test, reads it back and deletes it. Two lanes running the
same test under different mutants collide: one deletes the file the other is about to read, or reads
the other's content. The driver reproduces the pin's gap on the suite's own xUnit 4.0.0, so the version
doesn't explain it, and being faster packs more overlap into the sweep.

| Evidence | Result |
| --- | --- |
| Kills on `Could not find file` at 8 lanes | MTP 31–42, driver 122–127 |
| Same, driver at `-w 1` | 1–5 |
| Flips, driver at `-w 1` (2 runs) | 2 of 2,523 (0.08%) |
| Real suite on 24 seeded mutants killed at 8 lanes and surviving at `-w 1`, of 146 | 17 survive (false kills), 6 die, 1 doesn't compile |

The real suite's 6 kills are mostly first-touch code, which `-w 1` scored wrongly. So before the fix below, the driver was
**faster and less accurate than MTP on Shouldly at default flags**, and MTP had the same fault to a
lesser degree. The 146 and that sample suggest around 100 false kills, or about 5 points, but that is
a rough scale from a small sample. No run measured Shouldly's true score.

**The fix: kills that name a `.received.` file are provisional** (`SnapshotFiles`). The worker flags a
failure whose full message names such a file, which covers Verify, Shouldly and ApprovalTests without
knowing any of them. After the warm and cold phases, each flagged test runs by itself under its mutant,
with tests that share a file running one after another. A failure settles the kill. A timeout is no
answer, since a fresh worker's first test has all its JIT to do.

- **Warm kills** run in the existing lanes. If the test passes, all the covering tests run on one lane.
- **Cold kills** run in fresh workers, with the mutant active from process start, so what the suite's
  startup and discovery build is built under it. A cold worker now keeps going past a
  flagged failure, up to 3 of them, so if it finished the suite and those tests pass alone, the mutant
  survived with no second suite. Otherwise the suite runs 4 at a time, where green means Survived, and
  anything still failing runs alone, up to a limit of the time the run has taken so far (at least 60 s).
- **A bare MTP cold run** names no test, so its flagged kills all run alone.

A run also deletes the `.received.` files it left under the test project. `MUTATO_NO_QUIRKS=1` turns all
of this off. Renaming the file for each lane wasn't an option: Shouldly's own tests assert its name.

Same conditions as the table above:

| Target | Host | Wall | Hard-kills | Score | Flips between identical runs | Kills re-decided, overturned |
| --- | --- | ---: | ---: | ---: | --- | --- |
| Shouldly | MTP | 236–239 s | 31–34 | 81.6–81.7% | 13–19 of 2,523 (0.5–0.75%) | 893–907, 42–54 |
| Shouldly | driver | 84–90 s | 5–8 | 81.3–81.4% | 5–9 of 2,523 (0.20–0.36%) | 948–961, 92–107 |
| Cake.Core | driver | 26–28 s | 19–21 | 83.9–84.4% | 0–12 of 3,057 (0–0.39%) | 163–166, 0 |
| Polly.Core | driver | 26–28 s | 46–52 | 88.0–88.2% | 0–1 of 466 | none flagged |

Cake's 12 flips are all in one run, killed by `NuGetToolResolverTests` with "Cannot combine a directory path
with an absolute file path". That names no `.received.` file, so the re-deciding doesn't touch it, and no
earlier driver run on Cake flipped like this. It looks like state left in one lane, but the cause isn't
established.

Accuracy still costs speed on Shouldly: re-deciding takes 35–44 s on the driver, and cold runs last longer
because they no longer stop at a flagged failure. Wall is 84–90 s against 106–115 s for unfixed MTP and 236–239 s for MTP with the fix. On MTP,
15–20 cold kills hit the limit and keep their first reading. No mutant is consistently on opposite sides
between the two hosts.

Those measurements predate four fixes from review: the mutant active from process start, no workers
started ahead, pipeline startup and discovery counted as coverage, and cleanup failures left standing. A
later set on the fixed build:

| Target | Host | Runs | Wall | Hard-kills | Score | Flips between identical runs |
| --- | --- | ---: | ---: | ---: | ---: | --- |
| Shouldly | driver | 3 | 77–79 s | 5–6 | 81.3–81.4% | 4–6 of 1,996 scored (0.2–0.3%) |
| Shouldly | MTP | 1 | 255 s | 48 | 82.0% | not measured |
| Cake.Core | driver | 1 | 28 s | 21 | 84.0% | not measured |
| Polly.Core | driver | 1 | 27 s | 44 | 88.0% | not measured |

Re-deciding on the Shouldly driver took 30–32 s of that. MTP's single run had more hard-kills than the
earlier three, which is unexplained.

Against the 47 Shouldly mutants already run on the real suite, over 3 driver runs each (141 readings),
wrong verdicts fell from 45 to 3 and false kills from 44 to 0. MTP with the fix has 4 wrong readings of 141.
The driver's 3 are one mutant in `StringDifferenceHighlighter` (line 260) that the suite kills and the
driver scores Survived. That sample was chosen from disputed mutants, so it shows direction, not the true
score.

Not fixed: files other than `.received.` ones aren't recognised. A collision that makes a test pass falsely
(another lane's good content read back under a mutant) is now caught. Each survivor covered by a test that
failed on a `.received.` file in the run runs that test again alone after the kills are settled. A cold
survivor runs every such test in a fresh worker. The `SnapshotCollision` fixture's CI test had failed
seven times on these false survivors, twice on `main`. A mutant that changes Shouldly's file names can still leave a stray file: its
`ShouldMatchApprovedScenarios.*..txt`.

**Does the host itself move verdicts?** Serial MTP against serial driver removes most of the collisions.
They differ on 36 mutants, all killed by MTP and surviving on the driver. 32 are first-touch mutants
that `-w 1`'s wall budget leaves warm, and default flags send them cold, so this is the serial setup.
Of the 29 checked against the real suite, the 4 outside `ReflectionShapeProvider` survive, so the driver was right. In
`ReflectionShapeProvider` 22 die and 3 survive, so serial warm verdicts there are unreliable on either host,
as the run's own warning says.

**Cake and Polly match MTP.** No mutant is consistently on opposite sides.

- **Cake:** 23 mutants flip, all under MTP; the driver gives each the same verdict three times. The real
  suite agrees with the driver on 22. The other, `EnvironmentHelper.cs:113`, reads a static cache and
  is a false survivor on the driver and in one of MTP's three runs.
- **Polly:** 2 mutants flip, on the driver, each surviving once in three runs. Both are in
  `ExecuteScheduledTaskAsync`, concurrent code Polly marks "no means to test this", and the real suite
  killed both.

**Done when:** a 4.x suite gets the in-process host by default, Cake and Shouldly match their MTP
verdicts apart from explained flips, and MTP stays as the fallback. Met: with the fix above, no Shouldly,
Cake or Polly result shows a host difference beyond explained flips, though Shouldly gives up most of its
speed gain to get there. Cake's and Polly's MTP side wasn't rerun with the fix.

**Still open.**

- **Re-deciding on Shouldly is still slow,** 30–32 s on the driver and about 140 s on MTP. They are the
  thing to cut next.
- **FusionCache not measured**, and the driver hasn't run on Windows or macOS.
- **The pipeline startup is started once per worker and not stopped**, since the worker exits instead.

## W4: cheaper hangs and cold runs

Before this work, on Kevlar at 8 lanes, hard-kills take 54% of warm lane time, and 213 cold full-suite
runs added a 258 s tail before W1's wider cold slots (158–243 s after, depending on memory). On Polly, hard-kills take 34–43% of warm lane time.

In the order to try them:

1. **[#387](https://github.com/StuDevLabs/mutato/issues/387):** 137 of Kevlar's 213 cold runs are
   mutants hit outside any test. Where such a mutant also has named covering tests, try those warm
   first, and only a survivor needs the full-suite run. All 137 have named tests today. **Shipped,
   with a change:** a warm kill has to repeat in a fresh worker before it stands.
2. **[#397](https://github.com/StuDevLabs/mutato/issues/397):** the cold hard-kill cap is about 5x
   the observed service time. **Shipped:** less fixed slack, same headroom over the suite wall.
3. **[#484](https://github.com/StuDevLabs/mutato/issues/484), `--host tunit-direct` on Kevlar and Dekaf:** the run prints the tip, and nobody had measured it.
   Dekaf's July notes say this host can hang async-heavy suites. **Shipped as TUnit's default**, with the false kills and missing scan it had fixed.
4. **[#386](https://github.com/StuDevLabs/mutato/issues/386):** a second reading for hard-kills.
   Correctness first; it costs time. **Measured and not built:** it costs about as much as #387 saves.
5. **[#494](https://github.com/StuDevLabs/mutato/issues/494), the count instead of the confirming re-run:** a green
   fail-fast bare exec (TUnit) was always run again without fail-fast, in case a torn-down session hid a failure.
   **Built:** it's re-run only when TUnit's summary is missing, counts a failure, or passed a different number of
   tests from the baseline. #494's hang half isn't done.

**Results, #387.** Default flags, 16 GB cap, wall excluding build, 2 Kevlar and 3 Polly controls against 3
runs each. W3 and W5 shared the box outside the timing lock, and the 494 s Kevlar run saw the most load.

| Target | Wall | Cold runs | Hard-kills | Score |
| --- | ---: | ---: | ---: | ---: |
| Kevlar, before | 532–549 s | 214–227 | 484–488 | 71.1–71.7% |
| Kevlar, after | 447–494 s | 105–106 | 549–572 | 71.6% |
| Polly.Core, before | 57.4 s | 13–22 | 43–46 | 88.2% |
| Polly.Core, after | 55 s | 6–8 | 44–49 | 88.2% |

Hard-kills rise because hangs that sat in the cold phase now count as warm ones. Kevlar's cold tail after
warm is gone, so warm lanes (414–462 s) are now its limit. Polly still has one hung cold mutant with no
named test, so its 43 s budget still sets the end of the run.

- **A warm kill alone isn't sound on Kevlar.** Without the second reading the wall was about 400 s (−25%),
  but warm-first kills rose from 108–110 to 112–113. Of the 8 warm-first mutants whose verdict didn't
  reproduce, 7 survived the real suite, and `KevlarContext.cs:437` hard-killed in both runs. With the
  second reading the group is back to 109–111.
- **Other mutants flip somewhat more:** 23–31 Killed/Survived flips between identical runs, against 18–23.
  The moves go both ways and the score doesn't drift. The cause isn't known, and three runs is few.
- **Warm kills that don't reproduce are often false everywhere, which bears on #386.** Of 11 other mutants
  killed in one run and surviving in four controls, 9 survived the real suite. That sample was drawn from
  disagreements, so it says nothing about hard-kills in general.

**Results, #397.** Against the #387 build. The budget is now 4 × suite wall + 5 s, floored at 20 s, with the
hard kill 5 s later. It was + 15 s, floored at 30 s, with the hard kill 10 s later.

| Target | Hard kill, before → after | Slowest cold run that finished | Wall excluding build, before → after |
| --- | ---: | ---: | ---: |
| Polly.Core | 43 → 29 s | 5.4 s | 55 → 40 s |
| Kevlar | 89 → 74 s | 21.1 s | 447–494 → 464 s |
| Shouldly | 41 → 26 s | 13.4 s | 108 → 106–107 s |
| fennecs | 119 → 104 s | 24 s | 127 → 128 s |
| Cake.Core | 40 → 25 s | 2.1 s | 80 → 79 s |
| lunr, Html2Markdown, FlatSharp, Giraffe | 40 → 25 s | 2.3 s | no real change |

No cold run reached the new budget except Polly's one hung mutant, which also hangs on the real suite, so it
added no kills. A rule based on green cold runs, as the issue proposed, can't help Polly: its cold phase
has at most one green run. Polly's four clean runs took 39.7–39.9 s, and the run now ends about when warm does.
Kevlar has almost no hung cold runs left after #387, so its wall doesn't move.

**Results, #566.** The floor is now 10 s, so the hard kill on a suite whose wall is under ~1.25 s comes at 15 s.
On Stateless (VSTest, no stall guard), one cold mutant hangs every async test. It held the run for
22.3–26.8 s on main and 12.0–17.4 s with the change, over 9 interleaved pairs. Wall excluding build went
from 26.5–37.6 s to 18.5–27.7 s, with identical verdicts in all 17 finished runs. The box was at load 18–145
throughout, so the walls are loaded. Across 6,120 green cold runs in the box's traces on suites small enough
to sit on the new floor, the slowest took 4.1 s.

The cap moved too: it is now the larger of 110 s and 3 × the cold estimate. The multiple comes from the
traces: across 3,626 green cold runs on suites estimated at 20 s or more, the slowest took 2.27 × its
estimate (dotnet-outdated, whose tests spawn dotnet). The cap only ever rises, and only for suites whose
wall passes ~35 s; below that the deadline is unchanged.

On full NodaTime at load ~268 the coverage pass measured 163 s and the fixed cap hard-killed 38 of the
first 40 cold mutants, scoring would-be survivors as timeouts. A 20-minute run of the change at load 15–27
measured an 86 s coverage pass, so a 262 s deadline instead of 110 s. Its 9 green cold runs took 84–97 s,
inside the old cap but by only 1.14×. 2 of its 76 cold kills took 265 s: real assertion failures
(`GJYearMonthDayCalculator`) on mutants that slow the suite, which the old cap would have hard-killed at
115 s with the same verdict. That is the price of the higher cap until VSTest cold runs stop at their first
failure (#597). An `Era.cs`-scoped run at load 4–9 (coverage 18.5 s, deadline under the cap on both builds)
gave 9 killed / 6 survived on both.

**Results, #484, before the fixes below.** The #397 build, wall excluding build, flips between identical runs across the whole report.

| Target | Host | Wall | Hard-kills | Score | Flips |
| --- | --- | ---: | ---: | ---: | ---: |
| Kevlar | MTP (×2) | 464 s | 544–562 | 71.5–71.7% | 38 |
| Kevlar | `tunit-direct` (×3) | 256–279 s | 160–167 | 72.6–72.9% | 39–40 |
| Dekaf Protocol | MTP (×3) | 3.1–5.7 s | 0 | 80.1% | 0 |
| Dekaf Protocol | `tunit-direct` (×3) | 0.9–1.1 s | 0 | 80.1% | 0 |

- **The score gain on Kevlar is partly false.** 13 verdicts differed consistently between the hosts across the
  first two direct runs. On the real suite, 9 of the 12 that direct killed survive (mostly `MetricsTests`
  failures), 2 are real kills and 1 didn't compile. The one direct kept alive does survive, so direct was
  right there. Why `MetricsTests` fails on this host isn't known.
- **No first-touch scan.** This host has no second unmutated pass, so those mutants aren't rerouted. Kevlar's
  no-coverage count is 196 against 181.
- **Hangs.** None on Dekaf, but only its Protocol test project was run, so the July note isn't disproved.
- **Baseline flake.** One direct run of Kevlar failed its baseline (`Concurrent_Callers_Admit_Only_Burst_And_Queue_Capacity`).
  The other 9 direct baselines were green, as were 6 of 6 MTP baseline-only passes, so that isn't a pattern.

The false kills above and the missing scan are fixed below, so this host is now the default.

**Results, the direct host as TUnit's default.** Every run below is the same build, wall excluding build.
`--host mtp` still selects MTP.

| Target | Host | Wall | Hard-kills | Score | Flips |
| --- | --- | ---: | ---: | ---: | ---: |
| Kevlar | MTP (×2) | 463–466 s | 541–552 | 71.3–71.5% | 27 |
| Kevlar | direct (×4) | 290–322 s | 155–166 | 72.0–72.2% | 28–35 |
| Dekaf Protocol | direct (×3) | 1 s | 0 | 80.1% | 0 |
| Dekaf Resilience, Release | MTP (×1) | 10 s | 0 | 78.3% | 0 of 137 |
| Dekaf Resilience, Release | direct (×2) | 20 s | 1 | 78.3% | 0 of 137 |

- **A suite that gains from parallel test runs can get slower.** This host runs tests serially, so Dekaf Resilience's
  coverage pass takes 13.5 s against 2.6 s, and its small warm phase can't make that back. The suite wall also sizes the
  cold budget, so that grows too: 95 s against 74 s of hard kill on Kevlar.
- **The false kills were leftovers.** This host allocates so little that a worker goes many runs without a GC, and
  objects from earlier runs stay alive. `MetricsTests` counts live series by a fixed shield name, so its
  expected value climbed (3, 4, 5, 6, 7) until a late GC broke it. A collection before each run removed all 8
  mutants that passed alone and on the real suite.
- **Only 1 verdict now differs from MTP in all four runs, and it is a real kill MTP misses:** `KevlarMetricEnrichment.cs:174`
  fails alone and on the real suite. `FallbackStrategy.cs:231` and `CircuitBreakerStrategy.cs:151` are also real
  kills direct finds more often. `KevlarMetrics.cs:130` was killed in some runs and survives both, so false
  kills aren't gone. A raw score above MTP's is partly real and partly this noise.
- **The second unmutated pass now runs here,** so the first-touch scan works. 14 Kevlar mutants read Survived on
  MTP's cold route and no-coverage here; MTP also flips them between the two across runs, and neither counts as a kill.
- **Kevlar's time-window test flakes more here.** `Concurrent_Callers_Admit_Only_Burst_And_Queue_Capacity` went red on
  2 of 17 direct first passes and 0 of 21 on MTP, and on 2 of 6 second passes against 2 of 21. A red baseline
  on the auto-selected direct host now retries on MTP, for the whole run, instead of aborting. A red second
  pass only skips that run's first-touch scan, with a warning.
- **July's Dekaf hangs didn't reproduce.** The whole unit suite finished on this host at about the MTP wall (87 tests
  red on MTP, 90 here, mostly a Sqlite native load; the 3 extra aren't identified). A hang in the first pass would still
  end the run after the 300 s silence limit rather than falling back.
- **#386 looks different on this host.** With hard-kills down by two-thirds, a second reading would cost much less
  on Kevlar. Not measured.

**Results, hits off the test's flow on the direct host.** Every one of Kevlar's 146 mutants hit "outside any test"
was really hit inside one of two tests that use `ExecutionContext.SuppressFlow`, on pool threads the test's `AsyncLocal`
doesn't reach. The direct host runs one test at a time, so it now names the running test for the whole process, and
such a hit is attributed to it. Those mutants are decided warm with no cold run, and a kill is still read a second
time in a fresh worker, as #387's are. A hit with no test running stays `*` and keeps the cold run. Other hosts,
and a run that falls back to MTP, are unchanged. `07427ec` against the change, default flags (8 lanes), 16 GB cap,
wall excluding build, Kevlar runs interleaved.

| Target | Runs | Wall | CPU | Cold runs | Hard-kills | Score | Flips between identical runs |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Kevlar, before | 3 | 284–296 s (median 294) | 2,221–2,281 s | 109–111 | 158–164 | 71.9–72.0% | 25–31 |
| Kevlar, after | 3 | 233–240 s (median 238), −19% | 1,300–1,339 s, −41% | 76 | 155–164 | 71.9–72.2% | 24–26 |
| Dekaf Protocol, before | 3 | 0.6 s | 77 s | 0 | 0 | 80.1% | 0 |
| Dekaf Protocol, after | 3 | 0.6 s | 77–84 s | 0 | 0 | 80.1% | 0 |

- **No verdict differs consistently.** 0 of 2,861 mutants were killed in every run on one side and in none on the
  other; flips across the two sides were 20–33 pairs, inside the controls' own range.
- **145 mutants moved off the cold route, and none kept `*`.** The cold tail after warm is gone (36–55 s before), and
  what's left of cold is the 76 static-initializer runs, which finish inside warm.
- **The second reading still earns its keep.** It overturned 2–7 off-flow kills a run. `KevlarContext.cs:449`, the
  report's known loss, reads Survived in all six runs.
- **One more run with the change fell back to MTP** after one test went red on the direct host's first pass, which is Kevlar's known
  flake ([#492](https://github.com/StuDevLabs/mutato/issues/492)), and isn't in the table. On MTP the same mutants
  went warm first with a cold run as before (137 of them, 504 s), which is the unchanged route. No run hung.
- **Box load.** Another session's jobs ran during all but the last Kevlar run, outside the timing lock: the 1-minute load
  was 9–14 at their starts, against 3.5 for the last (233–240 s either way). Dekaf Protocol hits none of this, so it only shows no regression.

**Results, #386.** A scratch build read every warm hard-kill a second time in a fresh worker. Against the #397
build, wall excluding build. Not built.

| Target | Wall | Flips | Score | Second reading: hung again / test failed / passed |
| --- | ---: | ---: | ---: | --- |
| Kevlar (×2) | 464 → 574–578 s (+24%) | 38 → 14 | 71.5–71.7 → 71.5% | 434–461 / 143–158 / 5–8 |
| Polly.Core (×2) | 40 → 47–50 s (+18–25%) | 0 consistent | 88.2 → 88.0–88.2% | 34–40 / 16–17 / 0 |
| Shouldly (×2) | 106–107 → 110–111 s (+4%) | 79 → 57 | 84.1–84.4 → 83.4–83.6% | 8 / 19–22 / 1–4 |
| Cake.Core (×1) | 79 → 85 s (+7%) | not repeated | 84.2 → 84.0% | 10 / 41 / 5 |

- **Hard-kills are mostly right.** Of 30 drawn at random from Kevlar's 497 with a fixed seed, the real suite killed
  17 and hung on 12, and 1 didn't compile: 0 false of 29, so under about 10% at 95% confidence.
- **The second reading does catch false ones, but few.** 11 of the 13 kills it overturned on Kevlar survive the
  real suite. That is about 5–8 per run, for over 100 s.
- **Its real benefit is repeatability:** Kevlar's flips fall by almost two-thirds. Worth revisiting if flips become
  the goal, or with a cheaper trigger than every hard-kill. Shouldly's score drop isn't ground-truthed.

**Results, #494, the count check.** Kevlar at 8 lanes, `main` at `07427ec` against this change, 3 runs each, 16 GB
cap, wall excluding build. Another thread's Engine.Tests ran outside the lock during all six runs (load 9–22), so
these walls are slower than the deep dive's 290 s control.

| Kevlar | Wall | CPU s | Cold tail | Cold runs | Cold kills | Re-runs | Flips within |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Before (×3) | 292–319 s, median 301 | 2,155–2,283, median 2,183 | 41–78 s | 109–110 | 73–75 | 36–37 | 19–23 |
| After (×3) | 239–262 s, median 258 (−14%) | 1,708–1,749, median 1,728 (−21%) | 0–22 s | 108–110 | 72 | 0 | 15–25 |

- **Every green first attempt passed the check:** 36, 38 and 38 runs, 112 of 112, each 1,402 of 1,402. None was re-run,
  so the reasons the re-run still exists for (no summary, a short or different count, a failure) never came up.
  No run hung or fell back.
- **No cold verdict changed consistently.** Cold kills fell from 73–75 to 72, as expected from re-runs that only
  added flaky kills. 1 mutant differs in all 6 runs, `HedgingStrategy.cs:905`, a warm-lane kill by
  `OnCompleted_Uses_Later_Original_Action_When_Results_Are_Equal`. The deep dive found that test's warm kills
  false. Warm kills rose by 6–10 a run, all on tests the deep dive flagged as load- or state-sensitive
  (`MetricsTests`, rate-limit hard-kills). This change doesn't touch the warm path. The deep dive's controls averaged
  1,922 kills and these after-runs 1,919, so this session's controls (1,914) look like the low ones.
- **TUnit's counts line up with the baseline's.** The direct host leaves out `[Skip]` and `[Explicit]` tests. TUnit's
  runner reports a skip under `skipped` and leaves an explicit test out, so `succeeded` is compared with the baseline's
  passed count, and `total` has to equal `succeeded` plus `skipped`. A `--test-class` run prints the same summary for
  its class. `ColdCountTests` pins both, with data rows.
- **No other pinned TUnit target has a cold green.** Dekaf Protocol, the only other one, ran no cold runs at all, even
  with `--recheck` (80.1% before and after, 1 run each).
- **The warm loop's re-run already uses the count.** `FailFastMayDropFailure` re-runs only when no failure was seen
  and fewer tests passed than were asked for, so there was nothing to change there.

## W5: cheaper recheck

The recheck adds one full serial suite run. On fennecs, `--no-recheck` takes wall from 137 s to
106 s, but routes 3 fewer mutants cold (19 → 16), so it isn't a free switch. Recheck already stands
down when the coverage pass takes over 60 s.

**Rejected: stop re-running a test once its mutants have been seen again.** It finds the same
first-touch mutants, but most tests no longer run twice, and that loses a finding.

| Target | Second pass, full → shortcut | Cases re-run | First-touch mutants | Idempotence finding |
| --- | ---: | ---: | --- | --- |
| fennecs | 20.2 → 0.7 s | 319 of 4,295 | same 18 in both runs | none today; the 4,294 of 4,295 in `REALWORLD-FENNECS.md` didn't reproduce in 3 scoped runs |
| Kevlar | 15.3 → 0.5 s | 295 of 1,402 | one mutant differs, within the wobble between controls | **mostly lost** |
| Cake, quirks off | replay only: 53–56% of test time left | about 456 of 2,006 | not compared | kept: 21 of the 103 failures still run, and never 0 in 200 shuffled orders |

Kevlar's finding is the only one a default run on a pinned target raises today:
`Concurrent_Callers_Admit_Only_Burst_And_Queue_Capacity` failed the second pass in 3 of 17 recorded
runs. The test covers 198 mutants that other tests also reach, so the shortcut kept it in 2 of 8
recorded orders and 23–36% of shuffled ones. It may be a load-sensitive flake rather than carried
state; that isn't ground-truthed. Either way, the shortcut would hide the warning most of the time,
and a test that fails only on its second run could then go unnoticed in the warm lanes. The shortcut
would also need a new idempotence rule and a test-selection path per host, since no host can skip a
test once a run has started. The rows come from replaying recorded coverage files and from a probe
that ran the selected tests for real, with no shortcut built.

A run scoped by `--since`, `--files` or `--filter` does leave tests out of the pass: those that reach none of its
mutants (`SecondPassScope`). That isn't this shortcut. Every test a warm lane can run still runs twice, so a leak that
could move a verdict still shows. Over 22 real commits, each run twice (NodaTime 8, Autofac 5, Kevlar 9), a prototype
took `--since` runs from 1,297 and 1,313 s to 1,109 and 1,150 s in total, with no steady change of verdict.

**Shipped:** the second pass still runs every test, but records only which mutants ran
(`MutantContext.SeenOnly`), because `FirstTouchScan` reads nothing else. Control is `6c9e628`, from
before W3 and W4 shipped. These rows weren't re-measured after that, and Polly and Kevlar now default
to different hosts.

| Target | Second pass, old → new | Runs, old / new | First-touch mutants | Warm verdict flips, old vs new |
| --- | ---: | ---: | --- | --- |
| fennecs | 20.5–21.7 → 9.6–9.9 s | 3 / 3 | identical in all 3 pairs (3 routed) | 4–8 of 1,097; control against control 8 |
| Kevlar, `--baseline-only` | 15.3–15.4 → 14.8–14.9 s | 5 / 4 | same 76 in every run; the rest move on both sides | not run |
| Polly.Core | 4.2 → 4.2 s | 3 / 3 | moves on both sides, see below | 0 of ~451; control against control 0 |

- **Whole-run saving, fennecs only.** The coverage phase went from 45–46 s to 34–35 s. Wall excluding
  build averaged 131 s (124–136) against 125 s (113–133), but warm alone varied by 24 s, so trust the
  phase rather than that average. One `--no-recheck` run took 116 s and routed 16 cold.
- **Kevlar and Polly barely record.** Their second pass is time spent in the tests, so recording less
  doesn't help them.
- **Routing differences are the existing wobble.** Kevlar's other 14 mutants (ids 513–530) appeared
  only on the new side here, but recorded control runs route the same cluster (14–15 in several logs).
  Five single mutants appeared only in some control runs. On Polly, id 463 was routed in 2 of 3
  control runs and 0 of 3 new runs; it's Killed warm or cold, and another control run left it warm.
- **Noise.** W3 and W4 ran builds and tests outside the lock during most of these runs, with load up
  to about 40.
- **Hangs, not counted for either side.** Kevlar stopped at `baseline 1249 tests` on the control
  (`k-ctl-b2`, first pass) and on the new build (`k3-new-b2`, second pass): 1 of 6 and 1 of 5 runs.
  The cause isn't known, and the new build's hang has no stacks.

**Still open.**

- **The first pass pays the same recording cost.** Widening `Hit`'s memo from 256 to 16,384 slots took
  about 4 s off fennecs' first pass in one of two noisy pairs. Budgets are sized from this pass, so
  that change needs its own verdict comparison.
- **Kevlar's second-pass failure** still needs ground truth: flake or carried state.
- **Replaying needs an older build.** The new recheck file has no per-test data. Coverage temp files
  are also never deleted, which is the only reason these replays were possible.

## W6: state carried between mutants

One ChebyshevSharp run in three at normal PGO scored 82.7% in 12 minutes. The other two scored 76.9%
in about 33, in line with the trial write-up's 76.1% and 34 minutes. The outlier has 94 extra kills,
all in `TensorTrainKernel.cs`, from two numeric-error tests (`Test_FD_Gamma` 82,
`Test_*D_Sin_Cross_Vs_SVD` 12).

It looks like a wrong *value* cached in a warm worker, which `CarriedExceptions` can't see because no
exception is carried. **That's a hypothesis: none of the 94 are ground-truthed.** The outlier also
ran on a prototype build with its switches off, while the other two ran unmodified.

**Next step:** ground-truth a sample of the 94 (the verdict lists are per-mutant in the runs'
JSON), then decide whether a failure-burst or audit-style check can catch it. File an issue with the
result.

## W7: per-mutant timing: the run trace

`MUTATO_VERDICT_LOG` recorded budget and elapsed for warm mutants, with no lane, no timestamp and no cold
rows, so cold cost had to be inferred from progress lines
([#398](https://github.com/StuDevLabs/mutato/issues/398)). The `cold` row in the summary also shows only
the wall left after warm ended, which hides the phase's real cost.

The [run trace](TRACING.md) answers both. It has the lane, worker and sequence of every warm reading, every
cold attempt and why it waited, and each phase's real start and end. The verdict log keeps its columns and
is now derived from the trace, so #398's proposed extra columns aren't needed.

## Tried and rejected

| Change | Result | Why not |
| --- | --- | --- |
| Tiered PGO off for test processes | Cake warm −21%, fennecs −13%, Shouldly −3 to −5% | ChebyshevSharp about +40% wall, slowest test 44 s → 63 s. It trades long-test speed for less JIT churn; W3 removes the churn instead |
| Warm up each new worker on one unmutated test | Shouldly hard-kills 343 → 311, Cake 101 → 86, no wall gain | First-run JIT in the framework isn't the main cause of false hangs |
| Stop re-running a test once its mutants have been seen again (W5) | fennecs second pass 20 → 0.7 s, Kevlar 15 → 0.5 s, same first-touch mutants | Kevlar's only idempotence finding kept in 2 of 8 recorded orders |
| Fixed cap on cold runs, widened when warm ends | Shouldly and Cake faster; Polly 53 → 77 s, fennecs 135 → 147 s | Throttles cold when the box is idle |
| 16 cold slots with no memory check | Kevlar 365 s, then its repeat ran out of memory at a 16 GB cap | A parked run costs no CPU, so a CPU reading alone doesn't bound memory |
| `DOTNET_gcConcurrent=0`, larger gen0 | Cake within noise | No gain |
| `DOTNET_TieredCompilation=0` | Cake warm 86 → 71 s, one run | Untested elsewhere; expect the same risk as PGO off |

## Measuring

`scripts/realworld/perf-run.sh` clones a target at its pinned commit from
`scripts/realworld/perf-targets.tsv`, runs one timed pass and writes the log, [run trace](TRACING.md), JSON
and HTML reports, and a CPU sample to `~/.cache/perf-trials/runs/`. Run it under `job`, and one at a time:

```bash
M=$(scripts/realworld/install-mutato.sh)
job status                                        # is the box busy?
job run perf-shouldly --mem 16G -- env M=$M scripts/realworld/perf-run.sh shouldly shouldly-a
job wait perf-shouldly                            # separately, under run_in_background

scripts/realworld/perf-run.sh shouldly shouldly-w4 -- -w 4      # extra flags after --
python3 -I scripts/realworld/perf-table.py                      # one row per run
python3 -I scripts/realworld/perf-table.py --flips shouldly-a shouldly-b    # verdict flips
python3 -I scripts/realworld/perf-table.py --trace ~/.cache/perf-trials/runs/shouldly-a.trace.jsonl  # phases
```

`--flips` reads each run's JSON report, so it covers cold verdicts and any run, traced or not. Runs from
before the trace are still read from their logs. `PERF_TRACE=off` measures without the trace.

Rules that cost a rerun when they were broken:

- **`job wait` under a pipe hides the verdict.** `job wait x | tail` exits 0 for an OOM-killed job.
  Read the first line of its output.
- **Compare wall excluding build** when the two runs used different mutato installs. A new install
  changes the engine hash, so the first run rebuilds (up to 26 s on Shouldly).
- **Fresh FlatSharp clones need CI's pre-build:** `dotnet build -c Debug` in `src/Tests/Stryker/Tests`.
  The script does this.
- **Polly's recorded `9ec88fd` can't be fetched**, so the table pins `289f298`. Giraffe runs on
  `net8.0`, because this box has no .NET 9 runtime. A reused Giraffe tree failed once with "no mutant
  catalog" after a new install; a fresh clone built fine. The cause isn't known.
- **A timing is a claim about the box too.** Check `job status` and `uptime` before and after, and
  note any other session's load.
