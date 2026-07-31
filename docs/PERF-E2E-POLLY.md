# End-to-end performance: mutating Polly.Core (xUnit v3 host)

Measured 2026-07-04 on the full Polly.Core run (353 mutants, 777 tests, 8 workers,
`--host xunit`, `--tf net8.0`, Debug CLI via `dotnet run`). Timestamped log:
`.context/xunit-e2e-timed.log`. Total **116.1s** wall.

> **UPDATE (same day): Tier 1 shipped — 116s → ~47s e2e, identical survivor set.**
> See "Tier 1 results" at the bottom. The warm phase went ~39s → ~16s; hang cost
> (was 83.5% of warm worker-time) dropped 235.7s → ~65-75s via a per-test overstay
> watchdog in the workers. Remaining big rocks, in order: cold phase ~14s (Tier 2),
> instrumented build 8.5s (Tier 3), test build ~4-5s.

## Where the time goes

| phase | wall | notes |
|---|---:|---|
| CLI startup (`dotnet run` compile) | 2.5s | dev-invocation artifact; packed tool ≈ 0.1s |
| test project build (`dotnet build`, incremental) | 10.4s | repeat measure 5.2s; a no-op build is still ~4.3s. Also compiles Polly.Core *uninstrumented* as a ProjectReference |
| instrumented target build (csc-mutato, `--no-incremental`) | 8.4s | paid in full every run, never cached *(since fixed — Tier 3 item 9 shipped: unchanged re-runs reuse the instrumented obj + catalog)* |
| coverage/baseline pass (1 worker, 777 tests) | 4.4s | includes worker spawn (~0.13s) |
| **warm phase (350 mutants)** | **~75s** | see decomposition below |
| cold phase (3 `.cctor` mutants) | 15.4s | strictly *after* warm; each runs the **full unfiltered** 777-test suite in a fresh process |
| report (console + Stryker JSON) | ~0.1s | |

### Warm-phase decomposition (~75s wall ≈ ~407s worker-time / 8 workers, ~68% packing)

- **Hang tail: 28 hard-kills × (budget + 1.5s grace) ≈ 322s worker-time ≈ 40s wall.**
  All 28 were **unguarded** — this Polly port has no `Mutato.Testing` hooks wired, so
  zero tests reported a budget baseline and every hang rode the adaptive budget to the
  ceiling (mostly the 10s `--timeout` default). This is *the* dominant cost.
- **Body: 322 non-hang mutants @ ~263 ms avg ≈ 85s worker-time ≈ 11s wall.**
  Note: an earlier identical run measured ~143 ms/mutant — ~2× run-to-run variance we
  can't currently explain (no per-mutant timing dump exists).
- **Respawn: negligible.** Measured spawn→READY = ~0.13s × 27 respawns ≈ 3.5s worker-time.
- **Queue-drain idle**: hangs land late (FIFO catalog order), so the last ~50 mutants
  trickle for ~30s while most workers sit idle (progress: 293→350 took the final 35s).

Run-to-run verdict drift: killed 274 vs 277, hard-kills 22 vs 28, score 77.6% vs 78.5%
across two identical runs — timeout kills are flaky as well as slow.

## Task list (ranked by expected wall-time win)

### Tier 1 — kill the hang tail (~40s, plus verdict stability)

1. **Wire cooperative time guards into the Polly port** (`GuardedFakeTimeProvider`
   subclass / `MutationTimeGuard.Wrap` in `test/Polly.Core.Tests`): hangs then die
   in-process at the report site in ms instead of 10s + respawn. This validates the
   designed mechanism end-to-end on the flagship target and should also stabilize the
   score. *(Expected: ~40s → a few seconds; the single biggest lever.)*
2. **Bail-aware adaptive budget**: `AdaptiveMs` is `4× Σ(covering-test baselines)` clamped
   [1.5s, 10s]. With bail-on-first-failure the *sum* over-provisions mutants covered by
   many tests (they're exactly the ones that ceiling at 10s). Try `4×max + Σ/4`-style
   bases, or budget per test-completion progress. Measure false-timeout rate before/after.
3. **LPT scheduling**: sort the warm queue by descending `AdaptiveMs` so long-budget
   (hang-prone) mutants start first and overlap the fast body instead of trailing;
   fixes the end-of-run idle drain.
4. **Order each mutant's covering tests fastest-first** (by baseline `caseMs`): with bail,
   the first failing test ends the run — most kills should come from the cheapest test.
5. **Investigate the 28 hang sites** (which operators/statements — likely real-time
   `Task.Delay`/semaphore waits in Retry/Hedging/Timeout paths): can the woven deadline
   checkpoints or a cancellation-aware wait shim catch any of them engine-side, without
   test-author opt-in?

### Tier 2 — structural overlap (~20s)

6. **Overlap the cold phase with the warm phase** — cold `.cctor` subprocesses are
   independent; start them right after coverage instead of after `Task.WhenAll(Drive)`.
   *(~15s here.)*
7. **Coverage-filter cold runs**: cold mutants currently run the entire 777-test suite;
   pass the covering tests (or at least `--filter-class`) to the cold process.
8. **Single-pass build spike**: the test build compiles Polly.Core uninstrumented, then
   csc-mutato recompiles it (`--no-incremental`) and swaps the dll. csc-mutato already scopes by
   output-dll name — try building the *test project* through the wrapper so one build
   produces the instrumented target and the tests together (no double compile, no swap).
   *(~19s of build → ~10s; also removes swap fragility.)*

### Tier 3 — incremental/repeat runs

9. **Cache the instrumented build** — SHIPPED 2026-07-31 (`InstrumentCache`): MSBuild's
   own incremental check covers sources/references/options; `obj/mutato/instrument.stamp`
   covers the inputs MSBuild can't see (engine content hash, csc path, filter/flags).
   While the stamp matches, nothing is force-recompiled and the catalog persisted at
   `obj/mutato/mutants.json` is reused; a stamp mismatch deletes stamp+catalog and
   forces the target's compile. (Also required `mutato.build.props` to become
   write-if-changed — it is in `$(MSBuildAllProjects)`, so rewriting it per run marked
   the whole graph stale.) Still pairs with M2 `--since` diff mode and mutant-verdict
   caching for seconds-fast incremental runs.
10. **Shave the no-op test build** (~4–5s even when up-to-date): try `MSBUILDUSESERVER=1`,
    `-m`, or an up-to-date fast-path check before invoking MSBuild.

### Tier 4 — per-mutant floor + observability

11. **Per-mutant timing in the report** (elapsed, budget, verdict, covering-test count,
    hard-kill flag) + a `--profile` phase-timing summary. Everything above becomes
    measurable; also needed to explain the 143↔263 ms/mutant run-to-run variance.
12. **Profile the xUnit in-process per-RUN floor** (~100ms+ per `Run()` even for one
    covering test): message-sink/pipeline overhead. An "xunit-direct" analog of the
    TUnit direct host (drive discovered cases without the full runner pipeline) would
    matter more on suites *without* hang tails, where the body is the dominant term.

### Expected end-state

Tier 1+2 alone: ~116s → **~35–40s** (build 10 + coverage 4.4 + warm ~15 + cold hidden).
With Tier 3 caching on unchanged inputs: **~20s**; with verdict caching/diff mode,
incremental runs in seconds.

---

## Tier 1 results (shipped 2026-07-04)

Four runs, same target/flags; artifacts in `.context/run{A..D}{-timing.tsv,.log,.json}`.

| run | changes | e2e wall | warm | hard-kills | hard-kill worker-time | survivor set |
|---|---|---:|---:|---:|---:|---|
| baseline | — | 116.1s | ~54s | 28 | ~322s | reference |
| A | diagnostics only | 70.9s* | ~39s | 24 | 235.7s | = |
| B | + PRG/inactivity + LPT + fastest-first | 72.3s | ~37s | 22 | 234.5s | = (±1 flaky) |
| C | + per-test watchdog | **48.0s** | **~16s** | 23 | **74.1s** | = |
| D | confirmation | **46.6s** | ~16s | 26 | 62.3s | = (±1 flaky) |

\* the 116.1s run had a cold-cache test build (10.4s) and a slow-body anomaly; A is the
honest diagnostics-only baseline.

What worked, what didn't:

1. **Per-test watchdog (the win).** Each covering test travels in the RUN line with its own
   budget (`4×baseline+500ms`, clamped [1s, total]); the worker tracks in-flight cases
   (`ITestCaseStarting/Finished`) and a 100ms poller fires when the *current* test overstays:
   cooperative cancel + poisoned woven deadline, 1s grace, then `Environment.Exit` — the
   orchestrator sees EOF instantly and respawns (spawn→READY is only 0.13s). Hangs die at
   ~2.0s instead of 11.5s, *independent of sibling covering tests' speed*. This is why the
   sum/max-based per-mutant windows failed: Polly's hang mutants are co-covered by
   legitimately slow tests that clamp any per-mutant window to the ceiling.
2. **Inactivity/PRG protocol alone did NOT fix Polly** (run B) — kept as the outer net and
   as the transport the watchdog's EOF detection rides on.
3. **LPT + fastest-first ordering**: warm packing is now ~90% (worker-time/8 ≈ 14.6s vs ~16s
   observed); no verdict impact.
4. **Port-side cooperative hooks: deprioritized.** 20/23 remaining hangs are blocked awaits
   in hedging internals — no test-side loop to `Checkpoint()`, and E27 already measured that
   `Report`-style time guards don't see this class. The watchdog subsumed the hook value for
   Polly (~2-3s wall left on the table).
5. **Protocol gotcha:** TUnit/MTP test uids contain spaces — the uid/budget separator must be
   `U+001F` (a space split silently emptied MTP's `--filter-uid` and scored everything
   SURVIVED; the sample suite caught it, verdicts 100% after the fix). The MTP host parses
   the budgets but does not enforce a watchdog yet (rides `--timeout` + the inactivity net).

Residue known and accepted: ~3 hangs/run whose *hanging test's own* baseline is slow
(per-test budget clamps to the total) still ride ~11s; hard-kill counts wobble 22–26
run-to-run and one racy ObjectPool mutant flips verdict occasionally (pre-existing
flakiness class, now cheaper).

New diagnostics: the report lists each hard-killed mutant (site, budget, covering count),
and `MUTATE_TIMING=<file>` dumps a per-mutant TSV (budget, elapsed, status, hard-kill flag).

Next by measured size: overlap + coverage-filter the cold phase (~14s), single-pass build
spike (~13s of build), instrumented-build cache (8.5s on re-runs).

---

## Tier 2 results (shipped 2026-07-04)

**36.8s e2e steady-state** (run F, `.context/runF.*`), survivor set still identical to the
Tier-0 baseline. 116.1s → 36.8s overall ≈ **3.2×**.

| phase | Tier 1 (run D) | Tier 2 (run F) |
|---|---:|---:|
| CLI startup (`dotnet run`, dev artifact) | 2s | 2.4s |
| build(s) | 3.8s tests + 8.6s instrument | **8.6s single pass** |
| coverage/baseline | 4.4s | 4.4s |
| warm | ~16s | ~20s (absorbs the cold CPU) |
| cold (3 × full suite) | ~14s serial | **hidden** (report lands 1.6s after warm) |
| **total** | 46.6s | **36.8s** |

1. **Single-pass build.** `--tests-project` now builds the TEST project through csc-mutato:
   MSBuild flows `CscToolPath` to project references, `CSC_MUT_ONLY` mutates exactly the
   target's compilation and passes everything else through to the real csc. The target's
   compile is forced by deleting its obj-level assembly (`IntermediateOutputPath` needs
   `\`→`/` normalization on macOS — it comes back as `obj\Debug/net10.0/`); the rest of
   the graph stays incremental, and because the rewrite is deterministic the target's ref
   assembly is byte-identical run-to-run, so the tests skip recompiling in steady state.
   One-time cost: the first single-pass run recompiles the tests against the instrumented
   ref assembly (~17.8s on Polly). Kills the double compile of the target AND the dll swap.
   Legacy two-step flow remains for prebuilt `--tests` dlls / `--target` overrides.
2. **Cold overlap.** The `.cctor` subprocesses launch right after coverage and are awaited
   after the warm pool drains. Gotcha that cost a run: the async cold lambda executed
   synchronously up to a blocking `WaitForExit`, stalling the MAIN thread ~13s before warm
   even started — `WaitForExitAsync` fixed it. Warm absorbs the cold processes' CPU
   (~16→20s) but the ~14s serial tail is gone entirely.
3. `GetProps` batches msbuild `-getProperty` evaluations (~1s each, JSON output).

Remaining, by size: coverage/baseline 4.4s, the 8.6s single-pass build (Tier-3: dedicated
mutato output tree → MSBuild-incremental instrument + catalog-beside-output → near-zero
on unchanged sources), warm ~20s (per-RUN xUnit floor ~100ms × 322 + residual watchdog
tail), CLI startup (packed tool ~0.1s).

---

## Tier 4 results (2026-07-04): the "xUnit floor" was a myth — closed with data

Micro-benchmark (`experiments/E30_RunFloorBench/`): drive one warm worker over the
COVER/RUN protocol, replay the same 1-fast-test RUN 100×.

| host | per-RUN floor (p50) | 10-test RUN p50 |
|---|---:|---:|
| xunit (in-proc) | **0.5ms** | 0.5ms |
| mtp | **26.8ms** | 54.8ms (~3ms/test marginal) |

- The E29-era "~85–114ms pipeline floor" belongs to the **MTP** host, not the in-proc
  xUnit host. **An xunit-direct host is not worth building** — there is no floor to shave.
- Run F body decomposition confirms it: 45.7s body worker-time, p50 **3ms**/mutant; the
  top 32 mutants (covered by genuinely slow tests — real delays, ObjectPool concurrency,
  ExecutionTracking sleeps) hold **78%** of it. That is real test execution, not engine
  overhead; only test-suite changes or verdict caching can reduce it.
- The MTP ~27ms floor is the lever for non-xUnit/non-TUnit frameworks (session reuse);
  TUnit already has tunit-direct (38ms/mutant on the sample vs 579ms through MTP).

Shipped from the findings instead: watchdog grace 1000→500ms (verdict-neutral — both
paths score Killed; a premature exit only costs a 0.13s respawn), and a permanent
`phases : build · coverage · warm · cold · total` summary line in the report.

---

## MTP host per-test watchdog (2026-07-04): closes the host gap on Polly

Re-ran the full xUnit-vs-MTP comparison after Tier-1/2/4, then ported the xUnit host's
per-test overstay watchdog into `MtpWorker` (it had parsed the per-test budgets off the
RUN line but dropped them, so MTP hangs rode the platform `--timeout` to the ceiling).

| host | body ms/mutant | hard-kill ms/hang | hangs | wall | score |
|---|---:|---:|---:|---:|---:|
| xunit | 160 | 2050 | 25 | 29.7s | 77.3% |
| mtp (before) | 227 | 6214 | 27 | 46.8s | 77.9% |
| mtp (after watchdog) | 217 | **1994** | 31 | **32.4s** | 78.5% |

- MTP went from **1.58× → 1.09× slower** than the in-proc xUnit host. Per-hang cost
  6.2s → 2.0s, matching xUnit's 2.05s.
- Mechanism: the `MtpCollector` (an `IDataConsumer`) now feeds `OnCaseStarting` on
  `InProgressTestNodeStateProperty` and `OnCaseFinished` on any terminal state into a
  `ConcurrentDictionary` inflight map; a 100ms-poll watchdog `ArmDeadline(1)` + 500ms
  grace + `Environment.Exit(87)` (same protocol the orchestrator already handles for the
  xUnit worker → ~0.13s respawn). **Confirmed the xunit-mtp-v2 adapter emits in-progress
  TestNode updates.** A framework whose adapter emits none leaves the inflight map empty
  → no-op fallback, no regression.
- Remaining gap (217 vs 160 ms body) is the fresh-app-per-RUN MTP pipeline tax (~27ms
  floor, Tier 4), inherent to the host model — not the hang tail. The CLI still auto-picks
  `xunit` for xUnit v3 targets; the watchdog matters for the non-xUnit/non-TUnit frameworks
  that only the MTP host serves.
