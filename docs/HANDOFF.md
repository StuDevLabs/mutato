# Handoff — .NET mutation testing tool

Status as of 2026-07-01. This is the "what exists, what's left" map for anyone picking the
project up. Deep detail lives in the sibling spike docs (linked inline) and in the auto-memory.

---

## TL;DR

The **hard parts are done**. The engine weaves valid mutants (valid-by-construction on the
source path, with an IL fallback); the runner does coverage-filtered, parallel, warm-pool
execution with adaptive timeouts, crash-respawn, hazard hardening, and cooperative time guards;
it emits Stryker-schema JSON + HTML. It is proven end-to-end on real **Polly.Core** (1008
mutants, ~3 min, ~73% covered score).

**What's left is mostly productization and breadth**, not core engine work. Three things block
a stranger from running it on their own repo (see [Critical path](#critical-path)); the rest is
quality-of-life. ~~The one item with genuine design risk is the framework-agnostic test host~~
**Update (E28): the framework-agnostic MTP host is built and validated** (xUnit v3 + TUnit
through one worker, full-Polly parity). What remains is determined work.

---

## What works today (validated)

| Capability | State | Where |
|---|---|---|
| Mutation operators (arithmetic, relational, equality, logical, unary, boolean/string literal, LINQ swaps, compound-assign, ++/--, statement removal) | Done, both front-ends | `src/Mutator/MutationOperators.cs`, `experiments/E26_CscWrapper/Wrapper/Support.cs` |
| **IL front-end** (Mono.Cecil static rewrite → schemata assembly) | Productized | `src/Mutator/` |
| **Source front-end** (csc-wrapper: intercept real csc, Roslyn type-aware source schemata → valid IL by construction, Release-safe) | **Validated spike** | `experiments/E26_CscWrapper/` · [CSC-WRAPPER-SPIKE.md](CSC-WRAPPER-SPIKE.md) |
| Compile-error backstop (source) / ILVerify backstop (IL) — drop uncompilable mutants, never break the build | Done | `Backstop.cs`; `CecilInstrumenter` verify loop |
| Warm in-process test host + discover-once | Done (xUnit v3) | `src/Mutator.Cli/XunitV3Worker.cs` |
| **Framework-agnostic MTP warm host** (xUnit v3 + TUnit through one worker; auto-selected, `--host` to override) | **Done (E28)** | `src/Mutator.Cli/MtpWorker.cs` · [MTP-HOST-DESIGN.md](MTP-HOST-DESIGN.md) "E28 findings" |
| Coverage filtering (run only covering tests/mutant) | Done | `Program.cs` COVER pass + `covMap` |
| Parallel sharding across N workers, crash-respawn | Done | `Program.cs` `Drive()` |
| Adaptive per-mutant timeout (k× covering-test baseline) | Done | `Program.cs` `AdaptiveMs` |
| Hazard hardening: loop guard, recursion guard, throwing Debug.Assert listener, `.cctor` cold-subprocess routing | Done | `src/Mutator.Runtime/MutantContext.cs`, `Program.cs` |
| **Cooperative time guards** (deadline checkpoint + generic budget guard + TimeProvider adapter + auto-wrap injection) | **Validated spike** | `src/Mutator.Runtime`, `src/Mutator.Testing`, `experiments/E27_TimeGuard/` · [see below](#cooperative-time-guards) |
| Stryker-schema JSON + HTML reports, source-mapped survivor diffs | Done | report layer in `src/Mutator` |
| Proven on real Polly.Core (xUnit v3, async-heavy) | Done | `mutate --target Polly.Core.dll --tests Polly.Core.Tests.dll` |

Legend: **Productized** = in `src/`, driven by the CLI. **Validated spike** = proven end-to-end
but still lives in `experiments/` or needs orchestration wiring.

---

## Architecture in one breath

```
target project ──▶ [instrumentation front-end] ──▶ schemata assembly (flip MutantContext.ActiveId per mutant)
                    ├─ IL:     Mono.Cecil static rewrite      (src/Mutator)          ← productized fallback
                    └─ source: csc-wrapper Roslyn rewrite     (experiments/E26)      ← better, valid-by-construction

mutate CLI (src/Mutator.Cli) ──▶ COVER pass (coverage + baseline durations + budget baselines)
                              └─▶ warm workers (N processes): coverage-filtered RUN per mutant,
                                  adaptive timeout, deadline guard, budget guard, crash-respawn
                                  └─ cold subprocess for .cctor mutants
                              └─▶ Stryker JSON + HTML

runtime the instrumented code calls into:
  src/Mutator.Runtime (netstandard2.0, dependency-free): ActiveId, Hit/Sel (coverage),
     LoopStep + GuardStack (loop/recursion guard), ArmDeadline/Checkpoint (deadline),
     Report/BudgetCeiling (generic cooperative-budget seam — knows nothing of TimeProvider)
  src/Mutator.Testing (net8): GuardedTimeProvider — the ONLY TimeProvider-aware component;
     translates a delay into a magnitude and calls MutantContext.Report
```

Both front-ends emit the **same** schemata assembly, so the entire runner (warm pool, coverage,
sharding, hazards, reporting) is shared. Only the instrumentation step differs.

### Cooperative time guards

Three decoupled layers (see [mutation-testing-time-guard memory] and `experiments/E27_TimeGuard`):
1. **Runtime seam** (`MutantContext.Report`/`BudgetCeiling`/`BudgetBaseline`) — domain-free,
   knows nothing of TimeProvider. Learns a per-test baseline while recording; throws
   `MutationBudgetException` when a report exceeds the armed per-mutant ceiling.
2. **Adapter** (`Mutator.Testing.GuardedTimeProvider`) — the only TimeProvider-aware piece;
   reports each delay request as a magnitude.
3. **Auto-wrap injection** (`CSC_MUT_WRAP_TIMEPROVIDER=1` in the csc-wrapper) — rewrites values
   that upcast into a `TimeProvider` slot to `MutationTimeGuard.Wrap(...)`, so an unmodified
   suite like Polly is instrumented without editing its tests. Wraps only the upcast site, never
   the `var fake = new FakeTimeProvider()` handle (so `fake.Advance(...)` still compiles).

Plus the **deadline checkpoint** (`ArmDeadline`/`Checkpoint`, folded into `LoopStep`/`GuardStack`):
catches slow-but-progressing mutants at the checkpoints already woven into loops/method entries.

---

## Critical path (blocks real-world use)

### 1. Test-framework + TFM breadth — biggest gap ~~, only item with real design risk~~
**The framework half is DONE (E28, 2026-07-01):** the in-process MTP builder host is built
(`src/Mutator.Cli/MtpWorker.cs`), auto-selected for non-xUnit targets, and validated at scale —
full Polly.Core through it scores 72.3% vs the xunit host's 72.4% (one lost cooperative-cancel
kill, the known no-CancellationToken tradeoff) in *less* wall time (136.6s vs 151.2s), and the
SAME worker runs TUnit (SampleLib.Tests, 30/30 killed). The design risk is retired — see
[MTP-HOST-DESIGN.md](MTP-HOST-DESIGN.md) "E28 findings" for the deltas from the original design
(xUnit v3 needs a `TestPlatformTestFramework.RunAsync` reflection shim + `Assembly.SetEntryAssembly`,
not the builder-hook convention; ship newest MTP assemblies so adapter refs roll forward).
MSTest (MTP-capable) should be one more small `FrameworkShim`; NUnit still needs MTP upstream.

Remaining sub-problem — **TFM:** the CLI (now `net10.0`, for `Assembly.SetEntryAssembly`)
warm-hosts net8/net9 test assemblies on the net10 runtime via roll-forward, which is usually
fine but is not *running the tests on their own runtime*. Make workers separate per-TFM
processes so the CLI's TFM stops constraining what it can test (and net48/net472 stays out of
scope).

### 2. Point-at-a-project usability + packaging
Today you pass raw built DLLs (`--target x.dll --tests y.dll --filter …`) and `CSC_*` env vars.
A real tool should:
- Take a `.csproj`/`.sln`, auto-discover target + test projects + TFM, and build them.
- Read a config file (`mutation-config.json`: operators, excludes, thresholds).
- Ship as a **`dotnet tool`** (no `PackAsTool` today).
- Wire the csc-wrapper front-end automatically via `Directory.Build.props` (`CscToolPath`/
  `CscToolExe`, scoped to the target project) instead of manual env vars.

### 3. Promote the front-end out of `experiments/`
The whole source-rewrite front-end (csc-wrapper, schemata/guard/TimeProvider rewriters, backstop)
and the time-guard live in `experiments/E26`/`E27`. For a shipping tool these become first-class
`src/` components, and the CLI's `--source-project` + test-project auto-wrap must be orchestrated
end-to-end (the wrap build is currently driven by hand).

---

## Secondary (needed for a good tool, not a demo)

- **CI ergonomics:** score thresholds → non-zero exit codes; baseline/diff score comparison.
- **Incremental mode:** mutate only files changed vs a git ref (PR-scoped runs) — standard Stryker workflow.
- **Mutant control:** per-operator enable/disable, file/line excludes, inline `// mutate disable`
  comments, an equivalent-mutant story.
- **Default front-end decision:** source-rewrite is the better engine (valid-by-construction,
  Release-safe). Decide whether Cecil stays as a fallback or a "mutate a prebuilt binary" mode,
  and have the CLI choose sensibly.

## Polish

- Report quality (survivor diffs, dashboard), a real README / user docs.
- **Full Polly.Core measurement of the time-guard respawn-tail reduction** (126 timeout/crash → ?)
  — the last open validation; needs the test-project auto-wrap wired into the CLI first.

---

## Recommended sequence

1. ~~**MTP host**~~ **DONE (E28)** — framework-agnostic host built + validated; **per-TFM
   out-of-process workers** remain (now a determined-work item, not a design risk).
2. **Promote `experiments/` → `src/`** and wire the source front-end + auto-wrap through the CLI.
3. **Project/solution discovery + config file + `dotnet tool` packaging.**
4. **CI thresholds + incremental/diff mode.**
5. **Polish + docs + the full-Polly time-guard measurement.**

---

## Key files & entry points

- `src/Mutator.Cli/Program.cs` — orchestrator (instrument → COVER → warm/parallel/coverage-filtered RUN → cold `.cctor` → report). Arg surface: `--target --tests [--source-project --tf --wrapper] [--filter --test-class] [--workers --timeout --numeric-literals --json --html --baseline-only --no-verify]`.
- `src/Mutator.Cli/XunitV3Worker.cs` — the xUnit v3 in-process adapter; COVER/RUN stdin protocol.
- `src/Mutator.Cli/MtpWorker.cs` — the framework-agnostic MTP host behind the same protocol (E28); per-framework `FrameworkShim`s (xUnit v3, TUnit) are the only framework-specific code. A new MTP framework (MSTest) = one more ~20-line shim.
- `src/Mutator.Runtime/MutantContext.cs` — the single static surface instrumented code calls into (netstandard2.0, dependency-free).
- `src/Mutator.Testing/GuardedTimeProvider.cs` — TimeProvider adapter for the budget guard.
- `src/Mutator/` — Cecil IL front-end (scanner, operators, `SchemataWriter`, `CecilInstrumenter`).
- `experiments/E26_CscWrapper/Wrapper/` — csc-wrapper source front-end (`Program.cs` hook + rsp rebuild, `Support.cs` rewriters, `Injected.cs` runtime, `Backstop.cs`). **To be promoted to `src/`.**
- `experiments/E27_TimeGuard/` — time-guard proofs (`validate_real.cs`, `timeguard.cs`).
- `experiments/E16_CecilWarmPool/` — the warm-host template / core regression check (`dotnet run --project experiments/E16_CecilWarmPool -c Debug -- 4`; expect baseline GREEN, 55 mutants, 30 killed/0 survived/100% covered).

## Deeper reading

- [CECIL-REWRITE-SPIKE.md](CECIL-REWRITE-SPIKE.md) — IL front-end + the whole warm-pool/coverage/parallel/hazard journey, incl. the full-Polly run.
- [CSC-WRAPPER-SPIKE.md](CSC-WRAPPER-SPIKE.md) — source front-end, operator port, backstop, loop/recursion guard port.
- [MTP-HOST-DESIGN.md](MTP-HOST-DESIGN.md) — the framework-agnostic in-process host design (critical-path step 1).
- [DNLIB-VS-CECIL.md](DNLIB-VS-CECIL.md) — why we stayed on Cecil for the IL path.
- Auto-memory (`MEMORY.md` index) — the running decision log across all spikes.
