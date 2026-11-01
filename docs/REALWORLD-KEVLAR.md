# Real-world run: Kevlar (TUnit 1.66 / MTP, resilience library) — **first run: three onboarding trips, and a score that does not hold still**

> ℹ️ **Reading the kill percentage below:** this run **cannot** carry the rerun drift. It
> postdates the fix ([PR #311](https://github.com/StuDevLabs/mutato/pull/311),
> [PR #318](https://github.com/StuDevLabs/mutato/pull/318)), it never touches the `vstest` host,
> and its test closure is C#-only. Two caveats of its own apply instead:
> **(1)** the build was **not** the one mutato normally produces. The target's suite is only green
> with optimisation on, so every scored run here was driven with `Optimize=true` in the environment
> (see [Trip 3](#trip-3-the-baseline-is-red-in-debug-and-mutato-only-builds-debug)).
> **(2)** the score **is not deterministic**. Three runs of byte-identical code read
> **72.0 / 70.5 / 69.1%**, and **117 of 2,213 mutants** changed verdict at least once. Two runs on
> the *same host* disagree more than two runs on different hosts. See
> [Reproducibility](#reproducibility-the-host-is-not-the-variable). **Mutant counts are unaffected
> by either caveat**: 2,213 in every run. The exposure rule is in
> [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md).

Date: 2026-09-11. Target: **[thomhurst/Kevlar](https://github.com/thomhurst/Kevlar)** @ `11e24c5`,
"fast, allocation-conscious resilience for .NET": retries, circuit breakers, timeouts, rate
limiting, hedging and fallbacks behind one fluent `Shield` API. mutato at `aad4209`, packed from
source and installed to a private tool path. macOS, 12 cores (8P + 4E).

**Outcome: scored, but only after three trips that a first-time user would hit in order.** Once
past them, the whole library ran in **~9 minutes** at **~70% covered ±1.5**. Kevlar's own weekly
Stryker job covers a third of that library, has completed 4 times in its last 60 runs, and its
last two scheduled runs were cancelled at the 75-minute job timeout without producing a report.

## Why this target

- **It already pays for mutation testing and doesn't get it.** `.github/workflows/mutation.yml`
  runs `dotnet stryker` weekly over `Strategies/**/*.cs` only (Release, `test-runner: mtp`,
  concurrency 2, thresholds high/low 74 / break 72). See [Versus Stryker](#versus-stryker).
- **TUnit 1.66.27**, past the corpus pin of 1.63.25, so it already carries TUnit #6568/#6569
  (per-test cooperative cancel). That makes it a live data point for
  [#270](https://github.com/StuDevLabs/mutato/issues/270).
- **Resilience code is timing code.** Retry backoff, hedging races and breaker windows are
  exactly the shapes where warm-lane budgets and contention matter.

The target:

- **Library** `src/Kevlar/Kevlar.csproj`: multi-TF `netstandard2.0;net8.0;net10.0`,
  **101 files / 18,855 lines**, `TreatWarningsAsErrors`, `UseArtifactsOutput` with a repo-root
  `ArtifactsPath`, `Polyfill` source generation (60 generated files, skipped by default) and
  pooled contexts via `Reservoir`. csc-mutato passed all of it through cleanly, and auto-TF picked
  **net10.0**.
- **Tests** `tests/Kevlar.Tests`: TUnit 1.66.27, `net8.0;net10.0`, **1,402 tests**, references 8
  projects (the library, its analyzer and six extension packages).

Output isolation held under `ArtifactsPath`. The real `artifacts/bin/Kevlar/debug_net10.0/Kevlar.dll`
contains no mutato strings, and the private `obj/mutato` / `bin/mutato` trees landed beside each
project, where Kevlar's existing `bin`/`obj` ignores already cover them. `git status` after all
runs: only `.mutato/` untracked.

## Pre-flight screen: green in Release, **not** in Debug

Standing rule: a full plain Debug run of the target's own suite, green, before mutato is run at all.

| build | `DynamicRegistryTests.Derived_Shields_Keep_Retired_Strategies_Alive` | suite |
|---|---|---|
| Debug, full suite | failed | **1401 / 1402** in 15.4s |
| Debug, test in isolation ×3 | **failed 3/3** | — |
| Release, test in isolation ×3 | **passed 3/3** | — |

It's a `WeakReference` / GC-lifetime test (`DynamicRegistryTests.cs:1347`): it nulls a local,
forces a collection and asserts the shield was released. Debug codegen extends local lifetimes to
the end of the method, so under Debug the object is still reachable. Not flaky: deterministic, and
target-correct, because **Kevlar's CI only ever tests Release** (`ci.yml`, every `dotnet run
--project tests/… -c Release`). The screen rule is Debug-shaped because mutato is.

## The onboarding, in the order a new user meets it

| step | wall | what happened |
|---|---:|---|
| `mutato init` | 0.1s | wrote a config pairing Kevlar with **`benchmarks/Kevlar.StressTests`**, with no shortlist |
| `mutato` | 10s | `unsupported: this test suite deploys no test runner mutato can bind … Fix: run the suite on MTP` |
| `mutato --project … --tests-project tests/Kevlar.Tests/…` | 27s | 2,213 mutants catalogued; baseline **1401 / 1402** → abort |
| same, `--baseline-only` | 18s | same failure, now captioned "instrumentation is not behaviour-preserving here" |
| `Optimize=true mutato … --baseline-only` | 18s | **no effect**: "build up-to-date in 1.1s — reused instrumented Kevlar.dll" |
| `rm -rf */obj/mutato */bin/mutato`, then the same | 33s | **baseline green (1402 tests)** |
| full run | 540s | **72.0% covered**, exit **2** |

### Trip 1: `init` pairs the library with a console app

`benchmarks/Kevlar.StressTests` is an `Exe` stress harness with **no test framework**. It
references Polly for comparison and nothing else test-shaped. Two rules in `ProjectDiscovery.cs`
combine to choose it without asking:

- **`IsTestProject` falls back to the name even when the XML parsed** (`:234`). It found no
  `IsTestProject` and no test package, then accepted the project anyway because the name ends in
  `Tests`. The name fallback exists for test packages injected from `Directory.Build.props`, but it
  also fires for any project that simply has the suffix.
- **One single-reference "test" project is taken as unambiguous** (`:116`). Kevlar has 12
  test-ish projects. `Kevlar.Tests`, the exact name match, references 8 non-test projects, so it
  never enters the "sole reference" set. StressTests references exactly one, so `pairs.Count == 1`
  and `Analyze` returns it as `Auto`. The ranked picker (and its `name match` signal) is never
  reached.

### Trip 2: the error advises the wrong fix

The bare `mutato` that follows `init`'s "done — run `mutato`" builds StressTests single-pass, then
says the suite "deploys no test runner" and prescribes moving it to MTP. That's accurate about a
console app and wrong about the user's actual problem. Nothing in the message points back at the
pairing.

### Trip 3: the baseline is red in Debug, and mutato only builds Debug

mutato hard-codes the configuration (`BuildTooling.cs:369`, `:422`, `:560`: `-c Debug` /
`-p:Configuration=Debug`), and there is no flag to change it. On the correct pair:

```
  ! baseline NOT green: 1401 passed, 1 failed
baseline NOT green: 1401 passed, 1 failed — aborting, mutation verdicts against a failing suite are meaningless.
first failures:
  [Test Failure] InvalidOperationException: The derived shield did not preserve the retired strategy lifetime.
fix or exclude the failing tests (e.g. --test-class <FQN>), then rerun; --baseline-only re-checks without mutating.
```

Three things in that output make the trip longer than it needs to be:

- **No test name.** The `.fail` sidecar is `RunSink.Failures`, which records `failDetail`, the
  exception message only (`RunSink.cs:52`). Finding the test meant grepping the message.
- **The escape hatch can't express "all but one".** `--test-class` is a single include; on TUnit it
  becomes `--treenode-filter "/*/*/<Class>/*"` (`MtpTestDriver.cs:234`). There is no exclusion form,
  so one bad test in a 1,402-test suite means giving up the rest.
- **`--baseline-only` blames mutato.** Its failure caption is the constant string "instrumentation
  is not behaviour-preserving here" (`Orchestrator.cs:191`), whatever the cause. Here the cause was
  the target's own Debug behaviour, reproducible without mutato.

It also has a second consequence that no error surfaces: **11 scored mutants sit inside `#if DEBUG`
blocks** (`KevlarContext.cs`, `KevlarProperties.cs`: pool-return tracking) that do not exist in the
assembly Kevlar ships. 7 killed, 4 survived.

### Trip 4: the workaround is silently ignored the first time

`Optimize=true` in the environment turns the JIT's lifetime tracking back on under Debug, since the
SDK sets `Optimize` only when it is empty. The first attempt reported `build up-to-date in 1.1s —
reused instrumented Kevlar.dll + mutant catalog` and nothing changed. The instrument cache and
MSBuild's incremental check both key on inputs, not on an environment-driven property, so the fix
only landed after deleting mutato's private trees. It's the same shape as the known csc-mutato
rebuild gotcha (an up-to-date check skipping a recompile it should have done), met from the user's
side.

**This workaround is not a recommendation.** It is how this document got a score, and it is why
caveat (1) above exists.

## The run

```
Optimize=true mutato --project       src/Kevlar/Kevlar.csproj \
                     --tests-project tests/Kevlar.Tests/Kevlar.Tests.csproj \
                     --json          .mutato/reports/kevlar.json
```

```
mutato: 2213 mutants (2213 source-mapped) in all types — 2142 warm, 71 cold(.cctor), 11 workers
  baseline green (1402 tests)
  94 mutant(s) covered outside any test context (fixture/app-startup) → cold full-suite runs
  budget    : + 0.00 ms/test of dispatch in the prediction (coverage pass: 15938 ms wall over 1402 measured cases) — clamped: the measured cases already sum past the wall (a suite running them in parallel)
  165 cold full-suite run(s), 11 at a time: ~17.4s each · 78s deadline, 88s hard kill

  score     72.0% covered · room to grow
  mutants   ✓ killed     1477 (261 by timeout)
            ✗ survived    573
            ○ no-cover    163
  phases    build 2.3s · coverage 16.1s · warm 151.7s · cold 369.6s (overlapped) · wall 539.7s
  hangs     260 hard-killed (no budget baseline from covering tests)
  workers   11 warm lanes · 260 respawns · 1885 mutants @ ~563 ms · 165 cold
  note      : drift watch recycled 4 warm worker(s) mid-sweep (4 on sustained rerun drift, 0 on a burst …)
  tip: this TUnit suite is eligible for the fast direct host — rerun with --host tunit-direct …
```

Auto-detect chose **`mtp`** (`TestHosts.cs:61-66`: `TUnit.Engine.dll` → `mtp`; `tunit-direct` is
opt-in). The chosen host is never printed. First instrumented single-pass build: **15.7s**.

**`Strategies/**` only** (Stryker's scope): 730 mutants, **76.2%** covered.

## What the emission looks like

| | |
|---|---:|
| files | 101 |
| lines | 18,855 |
| **mutants** | **2,213** |
| density | **1 per 8.5 lines** |
| files emitting ≥1 mutant | 55 |
| files emitting zero | 46 (1,965 lines, 10% of the library) |

| operator | emitted | killed | survived | no-coverage |
|---|---:|---:|---:|---:|
| BlockRemoval | 900 | 567 | 274 | 59 |
| String | 290 | 172 | 85 | 33 |
| Boolean | 238 | 143 | 63 | 32 |
| Comparison | 198 | 157 | 39 | 2 |
| Logical | 158 | 101 | 45 | 12 |
| Equality | 140 | 111 | 16 | 13 |
| Unary | 128 | 96 | 24 | 8 |
| Arithmetic | 116 | 96 | 18 | 2 |
| Update | 29 | 23 | 4 | 2 |
| Assignment | 13 | 10 | 3 | 0 |
| Linq | 3 | 1 | 2 | 0 |

Where the survivors are (run 5):

| file | mutants | killed | survived | no-cov | covered |
|---|---:|---:|---:|---:|---:|
| `Strategies/CircuitBreaker/CircuitBreakerCore.cs` | 305 | 176 | 75 | 54 | 70% |
| `ShieldExtensions.cs` | 101 | 42 | 59 | 0 | 42% |
| `Internal/PartitionCache.cs` | 188 | 125 | 54 | 9 | 70% |
| `ShieldOfT.cs` | 127 | 74 | 53 | 0 | 58% |
| `Internal/ShieldEngine.cs` | 91 | 47 | 38 | 6 | 55% |
| `Shield.cs` | 142 | 106 | 34 | 2 | 76% |
| `Internal/KevlarMetrics.cs` | 255 | 196 | 31 | 28 | 86% |

## Reproducibility: the host is not the variable

The end-of-run tip suggests `--host tunit-direct`, so run 6 followed it. Run 7 then repeated run 5
exactly, to tell a host effect from noise. All three used `Optimize=true`, 11 workers, the same
cached catalog.

| run | host | wall | warm | cold | hard-kills | drift recycles | score | `Strategies/**` |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| 5 | `mtp` (auto) | 540s | 151.7s | 369.6s | 260 | 4 | **72.0%** | 76.2% |
| 6 | `tunit-direct` | 606s | 82.4s | 500.7s | 119 | 18 | **70.5%** | 71.2% |
| 7 | `mtp` (repeat) | 533s | 152.8s | 362.0s | 307 | 4 | **69.1%** | — |

Per-mutant verdict flips, over 2,213 shared ids:

| pair | flips | K→S | S→K |
|---|---:|---:|---:|
| run 5 ↔ run 7 (**same host**) | **87** | 74 | 13 |
| run 5 ↔ run 6 | 99 | 65 | 33 |
| run 6 ↔ run 7 | 48 | 38 | 9 |

- **Same-host disagreement is as large as cross-host disagreement.** Run 5 is the outlier, not the
  host. Contrast [ParsecSharp](REALWORLD-PARSECSHARP.md): `mtp` vs `tunit-direct`, 0 / 220.
- **Run 5's extra kills were not real.** The 65 mutants run 5 killed and run 6 didn't are
  **Survived in run 7 too**, 64 of them by running to completion and passing.
- **Run 6's extra kills were mostly not real either.** Of the 27 mutants run 6 killed by an ordinary
  failing test (`res` in its verdict log) that run 5 let survive, run 7 lets 23 survive.
- **Hard-kills are consistent.** 305 of run 7's 307 hard-killed mutants were also `Killed` on
  `tunit-direct`. The single-reading hard-kill is not what makes this score move.
- **The noise is concentrated in timing code.** 43 of the 87 same-host flips are in
  `Strategies/Hedging/HedgingStrategy.cs` (43 of its 167 mutants disagree across the three runs;
  26 of those are `BlockRemoval`), 13 in `CircuitBreakerCore.cs`. Hedging races attempts against
  timers; its tests assert on who wins.

**Read any score move under ~2 points on this target as noise, and any `Strategies/**` move under
~5.** That band straddles Kevlar's own Stryker break threshold of 72.

## Where the wall goes

Two thirds of every run is the cold phase, overlapped but still the long pole.

- **165 cold full-suite runs:** 71 `.cctor` mutants plus **94 mutants "covered outside any test
  context"**. Every one of the 94 was *also* covered by named tests (0 of them are `*`-only). One
  stray context-less hit is enough to reroute a mutant (`Orchestrator.cs:215`). That rule is
  deliberate ([#124](https://github.com/StuDevLabs/mutato/issues/124), Swashbuckle's evidence), but
  on mixed mutants a warm run first would be sound for kills: a failing named test is evidence.
  Only survivors need the full-suite confirmation. On `tunit-direct` the set grows to 100: +6
  pool-return sites (`KevlarContext.cs:442-449`, `KevlarProperties.cs:191/419`) that run after the
  test body, where that host has already cleared `CurrentTest`.
- **Many cold mutants ride to the 88s hard kill:** pool bookkeeping (`KevlarContext.Rent`,
  `MarkRented`, `Reset` of owned attempt state) and `Shield.cs` composition loops. They corrupt
  shared pooled state or never terminate, so the whole in-process suite hangs until the kill. Honest
  kills, each costing a lane for 88s.
- **Cold runs 11 at a time on top of 11 warm lanes** (`Orchestrator.cs:286-289`, both at
  `plan.Workers`): 22 test processes on 12 cores, **load average 45** at peak. This is the shape
  [#320](https://github.com/StuDevLabs/mutato/issues/320) recorded on Giraffe and closed with the
  gate out of scope. Kevlar is a timing-heavy suite running inside it.

## Where the time goes — measured

Added 2026-09-13, after a performance pass over the same three runs. **The `cold` figure in the
summary is not the cold phase's duration**: it is computed as `Total − Warm − Audit`
(`Orchestrator.cs:1321`), i.e. the wall left after the warm sweep ended. The cold phase actually ran
from sweep start to the end of the run (~520s in run 5), overlapping warm throughout. The figures
below come from integrating the `N running` counter in the progress lines, plus the overlap window
before cold progress starts printing.

### The bill, run 5 (`mtp`, 11 lanes, 539.7s wall)

| | process-seconds | share of all compute |
|---|---:|---:|
| **cold phase** (165 full-suite runs) | **~5,130** | **75%** |
| — ~35 runs riding the 88s hard-kill cap | ~3,080 | **45%** |
| — ~130 normal runs, ~16s each (bail helps) | ~2,050 | 30% |
| **warm phase** (1,885 mutants) | **~1,670** | 25% |
| — 260 hard-kills (~2.5s burned + ~2.3s respawn) | ~1,250 | 18% |
| — productive mutant work | ~410 | **6%** |

Two-class check on the cold model: `35 × 88 + 130 × 16 = 5,160` against ~5,130 measured.

**About 64% of the run's compute is spent on mutants that hang.** Roughly 6% is spent running tests
against mutants that answer.

### What the engine is already saving

Pricing every mutant's covering tests from the coverage map and the per-test timing sidecar:

| | |
|---|---:|
| (mutant, test) pairs | 145,894 |
| covering tests per mutant | mean **71.2**, median 19, p90 146, p99 890, **max 1,081** of 1,402 |
| widest 10% of mutants | **62%** of all pairs, **65%** of predicted cost |
| predicted serial rerun cost, all covered mutants | **4,142s** of test time |
| warm phase actually spent | **~1,061** process-seconds |

So coverage filtering + bail-on-first-failure buys ~4× over a naive replay of each mutant's covering
tests, on top of the 11-way parallelism. Against the truly naive bound — a fresh full-suite run per
mutant — it is 9.5 CPU-hours versus ~1.9.

### Why the hangs are so expensive here

The suite's own time is concentrated in a few tests: median test **1.3ms**, but **19 tests ≥ 1s**,
and the **top 1% hold 61%** of all test time. The slowest is 5,005ms — the shape of
`WaitAsync(TimeSpan.FromSeconds(5))` timing out. A mutant that stalls one of those waits cannot be
interrupted (see below), so it rides to the cap: 88s in a cold run, its full adaptive budget in a
warm lane, plus ~2s to respawn the worker it took down.

### Derived, not instrumented

The per-hard-kill cost (~2.5s burned + ~2s respawn) is derived by differencing run 5 and run 6
(`+141 hard-kills, +354 process-seconds of in-mutant time`), and the hang count from the two-class
model above. The engine has these numbers at the call site and does not record them — the verdict log
carries the verdict *kind* but no duration. Filed as an issue alongside this document.

## What would make this target fast — predicted, then measured

The prediction from the cost model above was that flowing Mutato's deadline token into the suite's
~190 timeout-only waits would collapse the hang cost and take the run to **~220s (2.4×)**. That was
**tested on 2026-09-13, and it is wrong** — instructively so.

### The experiment

A two-method helper in the test project and a mechanical rewrite of every
`WaitAsync(TimeSpan.FromSeconds(n))` call site (27 files, +180/-178 lines):

```csharp
internal static class MutationDeadline
{
    public static Task WaitWithDeadlineAsync(this Task task, TimeSpan timeout) =>
        task.WaitAsync(timeout, MutationTesting.CancellationToken);   // None outside a run
    // + Task<T> and (TimeSpan, CancellationToken) overloads that link both tokens
}
```

The plain suite is unaffected: **1402/1402 in 15.4s**, identical to before.

### Run 8 (hooks wired) against run 7 (same host, same flags, unmodified)

| | run 7 | run 8 | |
|---|---:|---:|---|
| hard-kills | 307 | **178** | **−42%** |
| verdict kinds: ordinary failing test (`res`) | 1,578 | **1,707** | **+129** |
| verdict kinds: cooperative timeout | 0 | **1** | — |
| warm phase | 152.8s | **127.0s** | **−17%** |
| cold tail occupancy | 3,535 lane-s | 3,940 lane-s | no gain |
| wall | 533.0s | 559.5s | +5% (of which +15s is a forced rebuild) |
| score | 69.1% | 69.3% | inside the noise band |
| verdict flips vs the other run | 87 (run 5 ↔ run 7) | **36** (run 7 ↔ run 8) | **noise halved** |

The `−129` hard-kills and `+129` `res` rows are the same 129 mutants: the token fires, the wait
throws, the test fails, and the mutant is killed by an ordinary failing test rather than by a
watchdog — about a second instead of a full budget plus a ~2s worker respawn.

### Why the wall didn't move

**The run is cold-bound, and cold hangs are not stalled waits.** The cold population is 71 `.cctor`
mutants plus 94 `*`-covered ones, and the sites that ride the 88s cap are loop headers in `Shield.cs`
composition (`i++` → `i--`: an infinite loop), pooled-context bookkeeping in `KevlarContext` /
`KevlarProperties` (corrupted shared state), and `Backoff` validation. **No cancellation token reaches
any of those** — they are #270's categories (b) and (c), not (a). Token wiring can only help the warm
phase, and the warm phase is 25% of the compute.

### The corrected ranking

| lever | side | measured / estimated |
|---|---|---|
| Tighten the cold hard-kill cap (88s ≈ 5.5× the ~16s observed median) | mutato ([#397](https://github.com/StuDevLabs/mutato/issues/397)) | est. ~1,400 process-s (~20%) |
| Warm-first for mixed `*`+named mutants (removes ~76 of 165 cold runs) | mutato ([#387](https://github.com/StuDevLabs/mutato/issues/387)) | est. ~1,200 process-s |
| Flow the deadline token into the suite's waits | Kevlar | **measured: −42% hard-kills, −17% warm, wall unchanged, flips 87 → 36** |
| Pre-spawned standby worker (respawn measured at 1.9-2.6s) | mutato | est. ~400-600 process-s |

**The lesson for the engine: on a cold-bound target, target-side cooperation buys verdict stability,
not wall.** Kevlar's speed problem belongs to mutato's cold phase, and #397 and #387 are the fixes
that would actually move it.

## The fix: cold runs now stop at the first failure (2026-09-13)

The analysis above said the run was cold-bound. The cause turned out to be one line of missing
plumbing rather than a budget: on `mtp`, a cold one-shot is a bare `dotnet exec tests.dll`
(`TestHostInfo.ColdViaWorker: false`), and a bare exec **cannot stop at the first failing test** — so
every cold mutant paid for all 1,402 tests even when the first one killed it. The orchestrator's own
comment said as much ("a bare exec keeps mutato out of the loop: it cannot stop at the first
failure"), treating it as inherent. It isn't: mutato can't stop the suite mid-flight, but the
*runner* can stop itself.

`TestHostRegistry.ColdExecBailArgs(testDir)` now passes the runner's own fail-fast option to the cold
exec — `--fail-fast` for TUnit, the same option the warm TUnit shim already uses; nothing for runners
whose spelling isn't verified, mirroring `ColdExecFilterArgs`, because an unrecognised option exits
non-zero and would score every cold mutant `Killed`. It applies only where the bare exec is what
actually runs: a `ColdViaWorker` host launches our own cold worker and never sees these args.

**It is not safe on the exit code alone**, which is what the first version of this change assumed.
This repo has already observed the failure mode ([`ROADMAP.md`](ROADMAP.md), the fail-fast entry):
a TUnit fail-fast abort can tear the session down *before the failing result reaches the consumer
**and before the exit code reflects it***, which a bare exec reads as a clean green — a spurious
`Survived`. The warm loop catches it with `Passed < requested` and re-runs plain
(`WarmHostLoop`, `MtpHost.FailFastMayDropFailure`); a bare exec has no per-test counts to notice
with. So the cold path now carries the same invariant, spelled for a process: **an apparent survivor
from a bailing run is re-run once without fail-fast, and that run is definitive.** A kill is never
ambiguous — a bail cannot invent a failure — so the saving is kept on exactly the mutants that
produced it, and only apparent survivors pay for the confirmation. The run reports how many were
re-checked.

### Measured: run 10 against run 8 (same tree, same flags — only the engine differs)

| | run 8 | run 9 (bail only) | run 10 (bail + confirmation) | |
|---|---:|---:|---:|---|
| **wall** | 559.5s | 289.4s | **313.5s** | **1.78× faster** |
| cold phase (as reported) | 399.2s | 142.6s | **156.8s** | |
| cold occupancy (measured process-seconds) | 3,940 | 1,015 | **1,180** | **−70%** |
| warm phase | 127.0s | 121.1s | 130.4s | |
| score | 69.3% | 69.6% | 69.3% | inside the noise band |
| verdict flips vs the previous run | 36 | 35 | 37 | unchanged noise |
| cold mutants moving Killed→Survived | — | 0 | 0 | none in the unsafe direction |

Run 9 is the unguarded version; **run 10 is what shipped**, with the confirmation re-run for apparent
survivors. The guard cost **24s (~8%)**, which is 23 re-runs — the run says so:

```
note      : 23 cold run(s) came back green under fail-fast and were re-run without it before being
            called survivors — a torn-down session can report green, and only the exhaustive re-run
            is definitive. Kills were not re-run; a bail cannot invent a failure.
```

Being straight about what the guard demonstrated here: **nothing**. The cold-routed verdict counts
are identical with and without it (18 survived / 76 killed), and the two mutants that moved between
runs 9 and 10 moved one in each direction, which is this target's ordinary noise. The race it guards
is documented and rare; one run neither reproduces it nor refutes it, and the guard is insurance
bought at 8% rather than a bug fixed.

### The second finding: most of the "hangs" were contention, not hangs

Counting cold runs that reached the 88s cap, before and after:

| | run 8 | run 10 |
|---|---:|---:|
| cold runs riding the cap | **~37** | **~5** |

Bailing does nothing for a genuine hang — an infinite loop still runs until it is killed. So the ~31
that stopped hanging were never hung: they were full-suite runs made slow by the 22-process squeeze
the engine creates by running 11 cold lanes on top of 11 warm ones. Shorter cold runs mean less
overlap, less contention, and fewer mutants falsely reading as hung. That is
[#385](https://github.com/StuDevLabs/mutato/issues/385)'s thesis, confirmed by accident: **the engine
was manufacturing a large share of its own hang tail.**

It also revises the cost model earlier in this document. "45% of all compute is 35 hung mutants" was
true of what the engine *did*, but most of that was self-inflicted rather than owed to Kevlar's code.
The honest residue is ~6 genuine hangs.

### What this leaves

At 313s the run is no longer cold-bound: cold ~1,180 process-seconds against warm ~1,430. The
remaining levers, re-ranked:

| lever | est. saving | note |
|---|---|---|
| [#387](https://github.com/StuDevLabs/mutato/issues/387) warm-first for mixed `*`+named mutants | ~76 of 165 cold runs | now the largest cold item |
| [#385](https://github.com/StuDevLabs/mutato/issues/385) shared concurrency budget | contention tail | evidence above promotes it |
| [#397](https://github.com/StuDevLabs/mutato/issues/397) tighter cold cap | ~5 runs × 88s | much smaller than when filed; see the note there on why a *median*-based cap would now be actively wrong |
| pre-spawned standby worker | ~340 process-s | 169 respawns × ~2s |

## Hard-kills, and a data point for #270

On `mtp` every Kevlar hang escalates to `Environment.Exit(87)`: **0 cooperative timeouts** in all
three runs. The tests cannot be reached cooperatively: **190 of 197 `WaitAsync` calls in
`Kevlar.Tests` are timeout-only** (`WaitAsync(TimeSpan.FromSeconds(5))`), and none link TUnit's
`TestContext` token or `MutationTesting.CancellationToken`.

Against #270's own terms:

- **Frequency:** 260 / 1,885 warm mutants (**13.8%**) on run 5, 307 (16.3%) on run 7.
- **Wall-clock criterion:** 260 × ~0.13s ≈ 34s, **~6% of the wall**, against a kill criterion of
  "under 1% on every TUnit corpus target". The real respawn cost of a 1,402-test TUnit host is
  likely higher than 0.13s.
- **Fidelity:** hard-kills bypass requeue-once. Only `r.Cancelled` requeues (`Orchestrator.cs:1041`),
  and the hard-kill branch records `Killed` immediately (`:990-1006`). So #320's remedy never
  reaches a Kevlar hang on `mtp`. Empirically that did no harm here (305 / 307 agree across hosts),
  but it is a single reading by construction.
- TUnit **1.66.27** is past the 1.63.25 pin that #270's "do this regardless" section flags.

`tunit-direct` passes the budget token into the test body, and it hard-killed 119 rather than 260
while finishing the warm phase **1.8× faster**. It still lost on wall: its coverage pass ran 20.5s
against 16.1s, which sized the cold budget at 22s / 106s against 17.4s / 88s, and the cold phase
is the long pole. It also recycled **18** workers for drift against `mtp`'s 4. Recorded as data for
[#294](https://github.com/StuDevLabs/mutato/issues/294) (which found no warm-host drift outside
Giraffe/`vstest`), not as a finding: it was measured once, under load average 35–45.

## Versus Stryker

Kevlar's `mutation.yml`, last 60 runs as of 2026-09-11 (`gh run list --workflow mutation.yml`):

| outcome | runs | notes |
|---|---:|---|
| success | 4 | **66.0, 68.2, 68.2, 88.2 min** end to end |
| cancelled | 48 | includes PR runs superseded by `cancel-in-progress`; the last two **scheduled** runs (2026-08-31, 2026-09-07) ran 75.3 / 75.4 min into the `timeout-minutes: 75` limit |
| failure | 8 | |

The 2026-09-07 run's "Test strategy mutants" step was cancelled and its "Upload mutation report"
step failed: no report. That is Stryker at concurrency 2 on a hosted runner over 730 mutants, set
against mutato over the full 2,213 in ~9 minutes on a 12-core laptop. **This is not a
like-for-like head-to-head** (different machine, different scope, Release vs Debug-with-`Optimize`).
It is the practical difference between getting a report and not.

## Other rough edges

- **Exit code 2 on any survivor** (`Orchestrator.cs:1465`: `Survived > 0 ? 2 : 0`). Undocumented
  anywhere a user would look (README, docs site, `--help`), and independent of `[thresholds]`, which
  the docs call "displayed today; exit-code gating is on the roadmap". A reader of that line
  expects exit 0 until gating ships. Any CI adoption fails on its first run.
- **First-run noise.** Every run with no private tree yet opens with `! target obj assembly not found
  (…/obj/mutato/debug_net10.0/Kevlar.dll) — an up-to-date target may skip instrumentation`. It's
  harmless and always present on a fresh checkout.
- **The recycle note prints once per run** (`Orchestrator.cs:1107-1109`), so run 6's log shows one
  "worker recycled" line for 18 recycles. Only the end-of-run note carries the total.
- **`--help` names the program `Mutato.Cli`**, not `mutato`.
- **Getting-started drift** (`web/src/content/docs/docs/getting-started.md`): clones
  `slang25/mutation-testing-play` (the README says `StuDevLabs/mutato`); tells the reader to
  `dotnet tool install -g dotnet-mutato`, which 404s because nothing is on nuget.org yet; says `init`
  adds the hooks package (it needs `--hooks` now); refers to `--tests` where it means
  `--tests-project`. `init` likewise suggests pinning `dotnet-mutato` in the target's tool manifest,
  which can't restore until it is published.

## Rough edges that are NOT mutato's

- The **Debug-sensitive GC test** is target-correct for a Release-only CI. It's the reason Trip 3
  exists, not a Kevlar bug.
- **Timeout-only waits** throughout the suite mean no cooperative kill is possible on any host.
  Wiring `MutationTesting.CancellationToken` (or TUnit's `TestContext` token) into the ~190
  `WaitAsync(5s)` helpers would turn hard-kills into coop-timeouts. The hooks doc's
  `MutationTimeGuard.Wrap(fakeTime)` fits the suite's 150 `FakeTimeProvider` sites.
- **Hedging and breaker tests assert on timing races**, which is where the score noise lives.

## Issues this run produced

Filed 2026-09-13 against `StuDevLabs/mutato`, each carrying the Kevlar evidence inline:

| # | what | tier |
|---|---|---|
| [#385](https://github.com/StuDevLabs/mutato/issues/385) | cold phase doubles the engine's own concurrency (11 + 11 on 12 cores) | trust |
| [#386](https://github.com/StuDevLabs/mutato/issues/386) | a hard-kill never gets a second reading, so requeue-once can't reach this suite | trust |
| [#387](https://github.com/StuDevLabs/mutato/issues/387) | mixed `*`+named mutants pay for a cold run they usually don't need | trust / speed |
| [#388](https://github.com/StuDevLabs/mutato/issues/388) | no noise floor reported on a score that moves ±1.5 points | trust |
| [#389](https://github.com/StuDevLabs/mutato/issues/389) | no `--configuration`; Release-only-green suites can't run, `#if DEBUG` gets scored | onboarding |
| [#390](https://github.com/StuDevLabs/mutato/issues/390) | `init` paired the library with a console benchmark app | onboarding |
| [#391](https://github.com/StuDevLabs/mutato/issues/391) | red baseline: no test name, no exclusion, wrong blame | onboarding |
| [#392](https://github.com/StuDevLabs/mutato/issues/392) | tell a suite whose hangs are all force-killed that the hooks would pay | onboarding |
| [#393](https://github.com/StuDevLabs/mutato/issues/393) | changed build property silently ignored by the cache; no `--rebuild` | onboarding |
| [#394](https://github.com/StuDevLabs/mutato/issues/394) | exit code 2 on any survivor, undocumented | CI |
| [#395](https://github.com/StuDevLabs/mutato/issues/395) | first-run output papercuts | polish |
| [#396](https://github.com/StuDevLabs/mutato/issues/396) | `getting-started` drift | docs |
| [#397](https://github.com/StuDevLabs/mutato/issues/397) | cold hard-kill cap is ~5.5× the observed service time | **speed** |
| [#398](https://github.com/StuDevLabs/mutato/issues/398) | verdict log records the kind but not the duration | tooling |

Evidence was also added to two existing issues: [#270](https://github.com/StuDevLabs/mutato/issues/270)
(frequency numbers, and the negative result that TUnit's per-test cancel would *not* have saved
these hard-exits because the tests observe no token) and
[#341](https://github.com/StuDevLabs/mutato/issues/341) (the `*` set is host-dependent but stable
within a host).

## Re-running this baseline

```
cd <kevlar>
find src tests -type d \( -path '*/obj/mutato' -o -path '*/bin/mutato*' \) -prune -exec rm -rf {} +
Optimize=true mutato --project src/Kevlar/Kevlar.csproj \
                     --tests-project tests/Kevlar.Tests/Kevlar.Tests.csproj \
                     --json .mutato/reports/kevlar.json
```

Compare **mutant counts (2,213) and survivor shapes**, which are stable. Treat any score move under
~2 points overall, or ~5 on `Strategies/**`, as noise, and run the comparison at least twice on the
same host before believing a delta. Add `MUTATO_VERDICT_LOG=<file>` to keep per-mutant verdict
kinds (`res` / `hard-kill` / `coop-timeout`). The JSON report does not carry them.
