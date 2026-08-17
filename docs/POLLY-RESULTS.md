# Running the prototype against real Polly.Core

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — it predates the `vstest` host the bug required (2026-07-14).
> It is a default-settings run, so it can still mis-score first-touch mutants in either
> direction. Both caveats, the exposure rule and the per-document verdict:
> [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are unaffected
> either way.**

Stress-testing the Harmony mutation engine against [App-vNext/Polly](https://github.com/App-vNext/Polly)
`Polly.Core` and its **real xUnit test project** — a substantial, async-heavy, production library.

**Headline:** it works on real code. The engine — unchanged — scanned, patched, and ran Polly's
actual `RetryHelperTests` in-process against a Harmony-mutated `Polly.Core`, scoring 68% on
`RetryHelper`. Two real-world hazards surfaced and were solved. Polly uses **xUnit/VSTest, not
TUnit/MTP**, which validated the engine's framework-agnostic design: only a new `RunTests`
adapter was needed.

## Setup

- Polly cloned to `.external/Polly` (gitignored). `Polly.Core` targets `net8.0` max.
- Built **Debug** (Optimize=false) — see hazard #2 below.
- Test framework: **xUnit 2.9.3 + VSTest**. New adapter: `Xunit.Runners.AssemblyRunner` (in
  `experiments/E10_PollyXunit`). The engine (`src/Mutato`) was reused as-is.

## Scale characterization (E9 — Cecil scan of the whole `Polly.Core.dll`)

| Metric | Value |
|---|---|
| Types | 317 |
| Methods with bodies | 1265 |
| **Compiler-generated (skipped)** | **768 (61%)** — async state machines, lambdas |
| Mutation points (our operator set) | 323 |
| Int literals dropped as synthetic (Level-1 PDB filter) | **62%** (115 of 184) |
| Operator-method calls we'd miss (`op_Multiply`, `Concat`) | 11 |

Two findings here: async-heavy code is **majority compiler-generated** (mutating it is wrong —
the scanner now skips it), and the **PDB source-text filter removes most synthetic-literal noise**
on real code.

## End-to-end result (E10 — scoped to `Polly.Retry.RetryHelper`)

`RetryHelper` is the backoff/jitter math — dense arithmetic, dedicated `RetryHelperTests`.

```
50 mutants, baseline GREEN (47 passed / 0 failed)
34 killed / 16 survived  =  68.0% mutation score
3 of the kills came via process-crash isolation (overflow mutants)
35.3s wall, ~706 ms/mutant (process-start dominated)
```

The baseline being green is the key proof: Polly's **real xUnit tests executed in-process against
our Harmony-patched `Polly.Core`**, and the schemata switch preserved behaviour at `ActiveId=0`.

## Two real-world hazards (and the fixes)

### Hazard 1 — mutants that crash the process uncatchably
A mutant in `DecorrelatedJitterBackoffV2` drove the exponential math to overflow → negative
`TimeSpan` ticks → a **`FailFast`-class process termination** ("Process terminated. Assertion
failed."). Unlike a thrown exception, this can't be caught, and unlike an infinite loop it isn't
caught by the loop-guard. It killed the entire in-process host mid-run.

**Fix: process isolation.** The orchestrator scans + classifies; each mutant is tested in a
short-lived **worker child process** (the Harmony engine still runs in-process *inside* the
worker). A worker that crashes or times out ⇒ the mutant is **KILLED** (the bad behaviour was
detected) and the run continues. 3 of the 34 kills came this way.

### Hazard 2 — JIT inlining defeats Harmony on Release builds
`RetryHelper`'s methods are tiny `internal static` — the Release JIT **inlines** them, so a Harmony
patch on the method body never runs at the inlined call sites. Mutations silently had no effect.
**Fix: mutate a Debug (Optimize=false) build** — which is how mutation tools normally operate
anyway (Stryker builds its own instrumented assembly).

Plus: **pin a single instance** of the target assembly (an `AssemblyResolve` handler) so the patch
hits the `Polly.Core` the tests actually call, not a second copy.

## Head-to-head with Stryker.NET (same file, `RetryHelper.cs`)

| | Harmony prototype | Stryker.NET 4.15 (vstest) |
|---|---|---|
| Mutants generated | 50 | 340 (292 ignored, 15 compile-error, 33 effective) |
| Killed (incl. timeout) | 34 | 27 |
| Survived | 16 | 6 |
| **Mutation score** | **68.0%** | **81.8%** |
| Compile-error mutants | **0** (IL is always valid) | 15 |
| Timeouts | handled via loop-guard + isolation | 2 |
| Wall time | 35.3s (no build; 50 isolated workers) | 43.7s (incl. build + initial run) |
| Operator set | arithmetic, comparison, branch, literal (int) | + block/statement removal, string, boolean, linq, null-coalescing, negate |

**The scores aren't directly comparable** — they measure the *same test suite* with *different
mutant populations*. What the comparison actually shows:

- **Stryker has a far richer operator set.** Its dominant operators here are block-removal (142)
  and statement-removal (106) plus string/boolean/linq/null-coalescing — semantic mutations our
  opcode-level engine doesn't generate yet. That breadth finds different gaps.
- **Our extra survivors** are mostly aggressive int-literal mutations (`1→2`, `1→0` on enum/loop
  constants) and `if→if-not` branch flips, several of which are equivalent mutants. We need
  Stryker-style selection/filtering (the Level-1/Level-2 work in `PRECISION-IL-VS-SOURCE.md`) to
  prune these.
- **IL-level has one clean win: zero compile-error mutants.** Stryker produced 15 mutations that
  don't compile (a known source-rewriting cost); our IL patches are always valid because the
  baseline is verified green before any mutant runs.
- **Performance is comparable at this scale**, but our 706 ms/mutant is *process-start dominated*
  (a fresh worker per mutant). A **warm-worker / batched-isolation** model would cut that sharply
  while keeping crash-safety — that's the main optimization left.

## What this run proved

1. The engine works on **real, complex, async-heavy production code** with no changes — only a new
   test-runner adapter (xUnit `AssemblyRunner`), confirming the framework-agnostic split.
2. The **compiler-generated skip** and **PDB synthetic-literal filter** are essential and effective
   on real code (61% of methods skipped, 62% of literals de-noised).
3. The in-process speed model is **fragile to crash-mutants**; the robust architecture is a
   **hybrid**: warm in-process bulk + process-isolated workers for crash/timeout-prone mutants
   (restart-on-crash). This is the single most important production requirement the run surfaced.
4. To match Stryker's *findings* we need a **broader operator set** (block/statement removal,
   string, boolean) and **better mutant selection** to prune equivalents — not a different
   application mechanism.

Reproduce: `experiments/E10_PollyXunit` → `dotnet run -c Release` (after building Polly.Core.Tests
Debug/net8.0). Stryker baseline: `cd .external/Polly/test/Polly.Core.Tests && dotnet stryker
--test-runner vstest --target-framework net8.0 --project Polly.Core.csproj --mutate "**/Retry/RetryHelper.cs"`.

---

## Update — closing the operator gap toward Stryker

The first run made the gap concrete: Stryker's edge was its **operator set**, not its mechanism.
Four targeted changes to `src/Mutato/MutationOperators.cs`:

1. **+ String mutation** — `ldstr "x"` → `""` (clean, IL-trivial).
2. **+ Statement removal** — drop a **void call** by popping its args (covers Stryker's
   block/statement-removal for side-effecting calls, e.g. `Debug.Assert(...)`).
3. **+ Boolean-context flip** — `0/1` returned from a `bool` method flips `true`↔`false` only,
   instead of nonsensical `true -> 2` equivalents.
4. **Numeric-literal mutation made opt-in (off)** — Stryker doesn't mutate numeric literals by
   default; they were our biggest noise source (equivalent enum-constant survivors).
   *(A fifth attempt — "conditional force true/false" — was reverted: at IL every lowered `&&`/
   null-check is a branch, so it over-generated 22 mostly-equivalent mutants and hurt parity.)*

### Effect

| | Before | After | Stryker |
|---|---|---|---|
| **SampleLib** mutants | 68 | **33** | 32 |
| SampleLib covered survivors | 1 (equivalent) | 0 | 0 |
| **Polly RetryHelper** mutants | 50 | 36 | 33 effective |
| Polly score | 68.0% | 69.4% | 81.8% |

On **SampleLib** the mutant population now essentially matches Stryker (33 vs 32), with the same
verdict (everything covered is killed; only `Discount` is flagged as untested).

More importantly, on **Polly the *survivors now align with Stryker's*** — the new operators find
the *same real gaps*:

| Source location | Stryker survivor | Our survivor |
|---|---|---|
| `Debug.Assert(ticks >= 0, "...")` (L107) | Statement + Equality + String | **BlockRemoval (remove Assert) + Comparison + String** |
| `throw new ArgumentOutOfRangeException(nameof(type), "The retry backoff...")` (L127/141) | String | **String (msg + nameof)** |

i.e. our new `BlockRemoval` found the same untested `Debug.Assert` that Stryker's
statement-removal flags, and `String` found the same untested exception messages.

### Remaining gap (69% vs 82%)

Two explainable causes, not a mechanism limitation:
- **Stryker `Ignored` 292 of its 340 mutants** (counting only 33 effective); our 36 are all counted.
- Our ~4 extra survivors are `if→if-not` flips on the **switch-on-`DelayBackoffType` dispatch** —
  IL-lowering equivalents (the same compound-expression / lowering tax documented in
  `PRECISION-IL-VS-SOURCE.md`). Pruning these wants the Roslyn-assisted selection pass, not more
  operators. Numeric-literal mutation remains available (`MutationOperators.NumericLiterals = true`)
  when deeper test-suite probing is wanted over Stryker-parity.
