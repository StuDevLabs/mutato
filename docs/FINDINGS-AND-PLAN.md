# Harmony-based .NET Mutation Testing — Findings & Plan

A prototype exploring whether **runtime IL patching via [Harmony](https://github.com/pardeike/Harmony)**
can deliver mutation testing with performance/accuracy comparable to **Stryker.NET**, built
**Microsoft Testing Platform (MTP) first** with **TUnit** sample projects.

**Verdict: the approach is viable and competitive.** Every load-bearing assumption was
proven with a runnable experiment, and a head-to-head against Stryker.NET agrees on the
real signal. There are clear, known tradeoffs (below) and a concrete path to a real tool.

---

## TL;DR

| | Harmony prototype (IL-level) | Stryker.NET 4.15 (source-level) |
|---|---|---|
| Mutants on `SampleLib` | 68 | 32 |
| Killed | 52 | 24 |
| Survived (covered) | 1 — a real *equivalent mutant* | 0 |
| No-coverage | 15 (all `Discount`) | 4 + 4 ignored (all `Discount`) |
| **Real test gap found** | ✅ `Discount` untested | ✅ `Discount` untested |
| Wall time | ~3.3 s (no rebuild; in-process) | ~12 s (incl. build/analysis) |
| Per-mutant switch cost | ~0 µs (static field flip) | n/a (schemata in source) |

Both tools independently flag the same real weakness (`Maths.Discount` has no test). The
Harmony tool additionally surfaces an *equivalent* mutant (a known cost of mutating at the
IL level) and produces more raw mutants that need filtering to match Stryker's precision.

---

## The core idea

Stryker compiles **all** mutations into the assembly once (a "schemata"), guarded by an
`ActiveMutation` switch, then runs the test suite once per mutant by flipping the switch
(via env var + its own test-host integration).

This prototype does the **same schemata trick but at the IL level, at runtime**:

1. **Scan** the target assembly's IL and enumerate mutation points (e.g. `add`, `cgt`, `blt`).
2. **Patch each method once** with a Harmony *transpiler* that, at every mutation point, emits:
   ```
   ldc.i4 <id>; call MutantContext.Hit          // coverage
   ldsfld MutantContext.ActiveId
   ldc.i4 <id>; beq MUTATED_k                    // dispatch (one per mutant here)
   <original op>; br DONE
   MUTATED_k: <mutated op(s)>; br DONE
   DONE:
   ```
3. **Flip mutants** by writing `MutantContext.ActiveId` — no re-patch, no re-JIT, no recompile.
4. **Run the TUnit suite in-process**, repeatedly, collecting pass/fail in memory.

The whole run is **one process** that loads the target + tests once and stays warm.

---

## What was proven (experiments)

Each experiment is a runnable project under `experiments/`.

### E1 — Harmony schemata core (`experiments/E1_HarmonyCore`)
- A transpiler can replace a single IL op (`add`→`sub`) in an already-loaded method. ✓
- The schemata switch works: one patch carries many mutants; flipping a static field changes
  behaviour with **no re-patch / no re-JIT**. ✓
- **Flipping a mutant is ~83,000× cheaper than re-patching per mutant** (≈0 µs vs 2.1 ms).
  This is the performance thesis: per-mutant overhead collapses to nearly nothing.

### E3 — In-process MTP re-run (`experiments/E3_InProcessHost`)
- **MTP/TUnit can be hosted and re-run in one process** by building a *fresh*
  `TestApplication` builder each iteration. (Earlier research warned this was unsupported;
  it works for TUnit 1.57 / MTP 2.2.3.) ✓
- Warm runs are ~6× faster than cold: **200 ms → 30 ms** as JIT/assemblies stay warm.
- Structured results come back **in-memory** via an MTP `IDataConsumer` — no TRX parsing.
- Gotcha: MTP hijacks `Console.Out` during `RunAsync`; route tool logging to stderr/a file.

### E4 — End-to-end kill detection (`experiments/E4_KillDetection`)
- Patch `SampleLib` + run the real TUnit tests in-process; baseline (ActiveId=0) is green,
  each mutant flips behaviour and is correctly Killed/Survived. ✓
- Surfaced and fixed a real design need: **multiple mutants per IL location** require a
  dispatch *chain* (switch), not a single branch.

### E5 — Full auto-discovered run (`experiments/E5_AutoRun` + `src/Mutator`)
- The **IL scanner auto-discovers 68 mutants** on `SampleLib` (no hand-coding). ✓
- **Per-test coverage** attribution works even with TUnit's parallelism, via an `AsyncLocal`
  set in a `[BeforeEvery(HookType.Test)]` hook (must call `context.AddAsyncLocalValues()`).
- **Infinite-loop mutants handled in-process** by a transpiler-injected **loop guard** (see below).
- Result: 52 killed / 1 survived (equivalent) / 15 no-coverage; 98.1% covered, 76.5% total.

---

## Key engineering findings

### 1. Infinite-loop mutants are the #1 in-process risk — solved with a loop guard
A mutation like `i++` → `i--` turns a `for` loop infinite. In a single shared process you
**cannot** `Thread.Abort` it (gone in modern .NET), and killing the process throws away the
warm host that makes this approach fast. During E5 this actually hung the run.

**Solution:** the transpiler injects, at every loop **back-edge** (a branch whose target
index ≤ its own), a per-call counter that calls `MutantContext.LoopStep(counter)`, which
**throws past a budget**. An infinite-loop mutant trips the budget → throws → the test fails
→ the mutant is recorded as Killed (timeout). Net stack effect is zero so the branch operands
are untouched. Fully in-process, no thread abort, no process kill. This is a genuine advantage
over the "set a wall-clock timeout and kill the test host" model.

### 2. For fast tests, the bottleneck is per-run MTP overhead, not test execution
Coverage filtering (run only covering tests per mutant) gave **no speedup** on `SampleLib`
because each in-process run pays ~50 ms of fixed MTP builder + **test discovery** cost, which
dwarfs the execution of a handful of trivial tests. Filtering only wins when individual tests
are expensive. **The lever for fast suites is "discover once, run many"** — i.e. avoid
re-discovering tests every run. MTP **server mode** (`--server`, JSON-RPC, the
`experimental_multiRequestSupport` capability that Stryker's own MTP runner relies on) is the
supported way to do exactly that and is the main scaling optimization still on the table.

### 3. IL-level mutation sees compiler-lowering artifacts (the accuracy tax)
The C# compiler lowers `>=`/`<=`/`&&`/`!` into multi-opcode patterns (e.g. `x>=0` becomes
`clt; ldc.i4.0; ceq`). At the IL level we see those synthetic constants and ops, which can
produce **equivalent or nonsensical mutants** (the prototype filters the most common
`ldc.i4.0; ceq` case). Stryker mutates the **source** (Roslyn) so it never sees them. This is
why our raw count (68) is higher than Stryker's (32) and why we surfaced an equivalent mutant
Stryker didn't generate.

### 4. Mapping mutants back to source needs PDBs
We currently report IL offsets (`Maths.SumTo (IL_0003)`). A real tool must read the portable
PDB sequence points to map each IL offset to `file:line:col` for actionable reports. This is
straightforward (`System.Reflection.Metadata` `MethodDebugInformation`) and assemblies already
build with `DebugType=portable`.

---

## Architecture decision

The original plan considered three integrations; the experiments picked a clear winner:

| Option | Verdict |
|---|---|
| Subprocess per mutant + parse TRX | Robust but pays ~240 ms process startup per mutant. Fallback only. |
| MTP **server mode** + JSON-RPC keep-alive | The scaling path. Needed to amortize discovery; how Stryker does it. |
| **In-process host: patch once, loop mutants** | ✅ **Chosen for the prototype.** Simplest, fastest at small scale, full control: Harmony patches applied directly, mutant switch is a static field, results in-memory. No IPC, no startup hook. |

The in-process host is the test assembly itself with a custom entrypoint
(`<GenerateTestingPlatformEntryPoint>false</GenerateTestingPlatformEntryPoint>` + a one-line
`Main` that calls the runner). For zero-friction adoption a NuGet package would ship MSBuild
targets that generate this entrypoint only under a "mutation build" flag.

---

## How the Harmony approach compares to Stryker

**Advantages**
- **No recompilation per mutant** and **no process restart** — one warm process for the whole run.
- **~0 µs to switch mutants** (static field) vs Stryker's per-mutant test-host coordination.
- **Infinite loops handled in-process** via the loop guard (no host kill, no lost warm state).
- Operates on **shipped assemblies** — no source required, language-agnostic (F#, etc.).
- Naturally supports **incremental** runs (only re-scan changed assemblies).

**Disadvantages / open work**
- **IL-level noise**: more equivalent/nonsensical mutants; needs better filtering and labeling to
  reach Stryker's source-level *selection* precision. This was investigated in depth — see
  [`docs/PRECISION-IL-VS-SOURCE.md`](PRECISION-IL-VS-SOURCE.md): IL *verdicts* are accurate; the
  selection/labeling gap is **largely recoverable from the PDB + source text at near-zero cost**,
  with only a narrow residue wanting a Roslyn pass (that still applies via IL).
- **Operator set** is now close to Stryker for the common cases — arithmetic, comparison/branch,
  equality, logical, **string**, **statement (void-call) removal**, **boolean flip** — see
  [`docs/POLLY-RESULTS.md`](POLLY-RESULTS.md) "closing the operator gap" (SampleLib went 68→33
  mutants vs Stryker's 32, and Polly survivors now align with Stryker's). Still missing some
  Stryker operators (linq-method, null-coalescing, richer block removal). Numeric-literal mutation
  is opt-in (off) since it over-generates equivalents.
- **Per-run discovery overhead** dominates for fast tests until server-mode/discover-once lands.
- **Source mapping** (PDB) not yet wired.
- Parallel tests share the process-global `ActiveId`; coverage uses `AsyncLocal`, but a mutant
  run sets one `ActiveId` for the whole run (correct), so no isolation issue there.

---

## Proposed plan to a real tool

**Phase 1 — Harden the engine (done in prototype, productionize):**
- Promote `src/Mutator` to the core library. Add PDB→source mapping. Expand the operator set
  (block/statement removal, string, boolean/negate, conditional-expression) and improve
  peephole filtering of compiler-lowering artifacts.
- Mutant identity stable across runs (hash of method token + IL offset + operator) for incremental.

**Phase 2 — Performance at scale:**
- Implement **discover-once**: either reuse MTP discovery in-process, or drive the test exe in
  **server mode** over JSON-RPC (`--server --client-port`), sending `runTests` with only the
  covering `TestNode`s per mutant. This is the single biggest scaling win and matches Stryker's
  MTP runner design.
- Parallelize across mutants by sharding methods into N worker processes (each warm).

**Phase 3 — Productization:**
- `dotnet mutate` CLI; HTML/JSON reports (reuse the Stryker report schema for tooling compat);
  config file; thresholds/CI gating; baseline/diff mode (only mutate changed code).
- NuGet package with MSBuild targets to inject the entrypoint under a mutation-build flag.

**Phase 4 — Validate the thesis at scale:**
- Run on a real-world library with a slow-ish suite and compare wall-clock + score against
  Stryker. The hypothesis: the no-recompile, warm-process, ~0-cost-switch model widens the
  performance gap as mutant count and per-test cost grow.

---

## Repo layout

```
src/Mutator/                 core engine (scanner, operators, schemata transpiler,
                             loop guard, in-process runner) — framework-agnostic
sample/SampleLib/            code under test (varied mutation points + 1 untested method)
sample/SampleLib.Tests/      TUnit (MTP) tests, with deliberate gaps
experiments/E1_HarmonyCore/  schemata core + per-mutant switch cost
experiments/E3_InProcessHost/in-process MTP re-run proof
experiments/E4_KillDetection/end-to-end kill detection (hand-coded mutants)
experiments/E5_AutoRun/      full auto-discovered run via src/Mutator  <-- the prototype
docs/FINDINGS-AND-PLAN.md    this document
```

Run the prototype: `cd experiments/E5_AutoRun && dotnet run -c Release` (report → `/tmp/e5_report.txt`).
Run Stryker for comparison: `cd sample/SampleLib.Tests && dotnet stryker --test-runner mtp`.
