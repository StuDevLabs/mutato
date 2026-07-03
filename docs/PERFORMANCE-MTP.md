# Performance: warm worker pool + coverage filtering + parallelism (MTP)

The question this answers: **can the three optimizations make us beat Polly's 7-minute CI
mutation run while still producing meaningful mutations?** Short version: the architecture now
delivers a **flat ~58 ms/mutant** that doesn't grow with suite size, parallelises ~4.5× on 8
workers, and **projects to roughly 1 minute for full Polly.Core** — a plausible ~5–7× win — with
honest caveats below.

## The architecture (`experiments/E11_WarmPool`, `E12_Scale`)

- **Worker** = a long-lived MTP/TUnit host. On startup it scans + Harmony-patches the target
  once, then loops on stdin: `COVER` (record per-test coverage) and `RUN <id> <uids>` (set
  `ActiveId`, run *only* the covering tests). The process stays warm across many mutants, so JIT,
  assembly load, and process start are paid once per worker, not once per mutant.
- **Orchestrator** = one coverage pass → `mutant → covering-test-uids` map; shard covered mutants
  across N workers; drive them in parallel; respawn + requeue on crash (the process-isolation
  safety net still applies — a crash-mutant kills its worker, is recorded killed, and the worker
  respawns).
- IPC over a direct stdout fd (MTP hijacks `Console.Out`), uids tab-delimited (TUnit uids contain
  commas and spaces — a bug that cost real debugging time).

## Measured results

All correctness preserved (every covered mutant killed where expected).

| Scenario | Tests | Mutants | Per-mutant (warm, filtered) | Parallel speedup |
|---|---|---|---|---|
| SampleLib | 21 | 33 | 57 ms | — |
| Synthetic | 1000 | 25 | **57 ms** | — |
| Synthetic | 1040 | 146 | **58 ms** | 1w→8.8s · 4w→2.9s (3.1×) · 8w→1.9s (4.5×) |

**The key finding:** per-mutant cost is **~58 ms whether the suite has 21 or 1040 tests.**
Coverage filtering means a `RUN` executes only the covering test(s); the rest of the suite is
never run, so per-mutant time is independent of suite size. The remaining ~58 ms is fixed
MTP-pipeline + filtered-discovery overhead, not test execution.

Compared to the previous process-per-mutant model on real Polly (`E10`: 706 ms/mutant, whole test
class, no filtering), the warm pool + filtering is **~12× faster per mutant**, before parallelism.

Coverage phase = one full-suite run (~0.75 s for 1040 tests here). It's a fixed floor we can't
filter — it scales with the real suite's runtime.

## Projection to Polly.Core (~400 mutants)

Full `Polly.Core` scanned to ~300–400 meaningful mutants (E9, literals-off + the richer operators).

| Approach | Estimate |
|---|---|
| Naive process-per-mutant, no filter, sequential (our `E10` style) | 400 × 706 ms ≈ **4.7 min** |
| **Warm pool + coverage filter + 8-way parallel** | coverage (one suite run, ~30–60 s) + 400 × 58 ms / 8 ≈ ~3 s mutants → **~1 minute** |
| Stryker.NET on GHA today | **7 minutes** |

So the architecture **projects to ~5–7× faster than the 7-minute baseline**, and even our *naive*
earlier model was already roughly Stryker-class — the optimizations are what create the gap.

## MEASURED on real Polly.Core (`experiments/E13_PollyTUnit`)

The projection above is now backed by a real run. `RetryHelper` (the internal backoff/jitter math)
was tested under the warm pool via a **TUnit/MTP** project named `Polly.Core.Benchmarks` and signed
with Polly's key, so it reaches the internal type through Polly.Core's existing `InternalsVisibleTo`
— no Polly rebuild, no reflection. Tests ported from Polly's real `RetryHelperTests` (minus the
FsCheck property tests).

| | Real Polly.Core RetryHelper |
|---|---|
| Baseline | green (25 ported tests pass against real Polly.Core) |
| Mutants | 36 |
| **Per-mutant (warm, filtered, uncontended)** | **38 ms** |
| Per-mutant (6 workers, under CPU contention) | 72 ms |
| Total (36 mutants) | ~2 s (coverage 0.7 s + mutants) |
| vs `E10` process-per-mutant on the same code | 706 ms/mutant → **~10–18× faster per mutant** |

So the flat-per-mutant result holds on **real production code**: ~38 ms/mutant, in the same
ballpark as the synthetic 58 ms. (The 56% score here reflects the *ported test subset* — fewer
tests than Polly's full suite, so more survivors — not a tool regression. Timing is the valid
measurement.)

**Updated projection (now anchored to a measured 38–72 ms):** full Polly.Core (~400 mutants) →
mutant phase ≈ 400 × ~50 ms / 8 ≈ **2–4 s**, so the run collapses to ≈ **one full-suite coverage
pass + a few seconds**. Whatever Polly's full suite takes once (tens of seconds) dominates; total
lands well under a minute vs the 7-minute baseline. The deep insight: warm pool + coverage
filtering reduces mutation testing to roughly **the cost of a single test-suite run**, because the
per-mutant work becomes negligible and parallel.

## MEASURED on the FULL real suites (xunit.v3/MTP — PR App-vNext/Polly#3131)

The xunit.v3 branch makes Polly's real test projects MTP-native, so the warm pool ran against
the **complete** suites (no ported subset). Harness: a custom MTP entry point added to
`Polly.Core.Tests` / `Polly.Specs` (`XunitAutoGeneratedEntryPoint=false`), hosting in-process via
`Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework.RunAsync`, coverage attributed through
xUnit.v3 `TestContext.Current`. (`experiments/E14_PollyV3/MutationHost.cs`.)

| Target | Tests | Mutants | Covered | Killed | Survived | Score | Coverage phase | **TOTAL** | Parallel |
|---|---|---|---|---|---|---|---|---|---|
| **Polly.Core** | 777 | 398 | 287 | 213 | 72 | **74.7%** | 9 s | **142 s** | 1.8× |
| **Legacy `Polly.csproj`** (Polly.Specs) | 2115 | 1041 | 930 | 818 | 112 | **88.0%** | 27 s | **92 s** | 4.3× |

Both baselines green; the whole pipeline (scan → coverage → parallel per-mutant) is real and
end-to-end on the full suites. **Core ≈ 2.4 min vs the 7-min CI baseline (~3×); Legacy ≈ 1.5 min
for 1041 mutants.** Meaningful feedback: 72 + 112 surviving mutants flagged as real test gaps,
rendered as code (`/tmp/polly-full-report.html`).

### Why it's ~3×, not the ~40× the synthetic projected — and the levers

The synthetic over-projected because real Polly differs on two axes the toy didn't capture:

1. **~45 covering tests/mutant** (hot core methods are hit by dozens of tests), vs 1 in the
   synthetic. Per-mutant is therefore real test execution, not a 58 ms floor.
2. **Per-RUN re-discovery.** xUnit.v3 under MTP re-discovers all 777/2115 tests every `RUN`
   (filtering trims execution, not discovery). That fixed cost dominates each mutant.
3. **Crash rate drives parallelism.** Mutations in async/timer code leak foreground threads →
   MTP force-exits the worker (`"Foreground threads were left running"`). Core's 12.6% crash rate
   (36/285) forces many cold worker restarts → only **1.8×** on 8 workers; Legacy's 2.7% (25/930)
   parallelised at **4.3×**. (Worker *startup* is cheap — 0.5 s — but the first `RUN` after a
   restart re-pays cold discovery.)

**The decisive lever is discover-once: MTP server mode** (`--server`, which xUnit.v3 explicitly
supports, with `experimental_multiRequestSupport`) lets a worker discover once and issue many
`runTests` requests by uid — eliminating per-RUN re-discovery and making restarts cheap. That
would attack both the per-mutant cost and the parallelism ceiling, and is the clear next step to
push these times down further. Reducing the crash impact (batching crash-prone mutants, or a
keep-alive that survives thread leaks) is the complementary lever, most impactful on Core.

## Honest caveats

1. **Real Polly.Core code is now measured (38 ms/mutant), but via a TUnit harness over a *subset*
   of the suite, not Polly's full xUnit suite.** The per-mutant *timing* is real; the full-Polly
   *total* still extrapolates the coverage-phase cost from a partial suite. A full measured number
   needs Polly's whole suite under MTP (the migration below). Discover-once / MTP server mode is
   the next lever (would push ~38 ms toward single-digit ms).
2. **Hot methods cost more.** A mutant covered by many tests costs ≈ those tests' execution, not
   58 ms. Polly has hot paths; per-mutant will be a distribution, not a constant.
3. **Coverage-phase floor.** One full-suite run. If Polly's suite is slow (FsCheck property tests,
   time-based tests), this dominates and can't be filtered away.
4. **Parallel speedup is sub-linear** (4.5× on 8) due to per-worker cold-start and the coverage
   floor; more mutants amortise it better.

## The Polly → MTP migration: blocked on Polly's side

The user asked to migrate Polly to MTP. Findings:
- `xunit.runner.visualstudio` 3.1.5 (Polly's runner) is **VSTest-only** — no MTP entry point in
  the package at all.
- The MTP-native path is **xunit.v3** (3.2.2), but Polly.Core.Tests depends on **`FsCheck.Xunit`,
  which binds to xUnit v2** and has no v3 build. Migrating to xunit.v3 breaks the property tests.

Realistic options (all Polly-side work, none blocking our engine):
- Move Polly.Core.Tests to **xunit.v3** and port the `FsCheck.Xunit` tests to raw `FsCheck`
  (`Prop`/`Check.One`) so they don't need the xunit-v2 binding; or
- Keep FsCheck tests in a separate v2 project and run the **bulk** under a new MTP project; or
- Use **TUnit** for a dedicated mutation-testing test project against Polly.Core.

Our engine is framework-agnostic (only the `RunTests` adapter changes), so any of these unblocks a
real measured Polly-on-MTP run. That run is the one experiment that would convert this projection
into a hard number.

## Verdict on the speed thesis

Before this work I rated the speed claim "unproven, probably marginal." The flat-per-mutant +
parallel results **upgrade that**: the optimizations are real and substantial, and the projection
clears the 7-minute bar comfortably. The remaining honesty gap is that it's projected from TUnit;
closing it needs the Polly MTP migration (Polly-side) or a TUnit mutation-test project against
Polly.Core.
