# Cecil static-rewrite spike (Option A) — findings

**Question:** can we drop Harmony and instead weave the schemata statically with
Mono.Cecil (already a dependency), keeping the patch-once / flip-a-static-field
runtime model? **Answer: yes — proven end-to-end.**

Experiment: `experiments/E15_CecilRewrite` (+ target lib `experiments/E15_Target`).
Run: `dotnet run --project experiments/E15_CecilRewrite -c Debug`.

## What the spike does

1. **`CecilScanner`** walks `MethodDefinition.Body.Instructions` and applies the
   operator catalog — a near-mechanical port of `src/Mutator/MutationOperators.cs`
   (Cecil's `OpCodes` share names + ECMA byte values with reflection-emit's).
   A mutant holds a **direct `Instruction` reference**, so — unlike the Harmony
   path — it needs no opcode+occurrence index to re-find its point.
2. **`SchemataWriter`** splices the *same* weave the Harmony transpiler emits:
   per point, coverage `Hit(id)` calls + an `if (ActiveId == id) goto mutated`
   dispatch chain; per loop back-edge, the loop guard. Output is a normal
   assembly written to disk.
3. The instrumented assembly is loaded in an isolated `AssemblyLoadContext` that
   **defers `Mutator` to the default context**, so the IL's `MutantContext.ActiveId`
   is the very field this host writes — flipping a mutant is one field write, no
   live patching.

## Results

**Mutants flip correctly via the static rewrite** (no detour): `Compute(3,4)` 14 →
`-2` (`+`→`-`) / `3` (`*`→`/`); `Classify(75)` "pass" → "fail" / "" as expected.

**Exception-region preservation — the #1 risk — holds.** `SafeDivide(10,0)`:
original returns `-1` (the `catch (DivideByZeroException)` still fires), and the
`/`→`*` mutant returns `0` (10*0, no throw) with the `finally` still running. The
try/catch/finally boundaries survived IL insertion, and mutation *inside* the
protected region works.

**Loop guard — the #2 risk — holds.** `SumTo(5)` = 15; the `i++` (`+`→`-`) mutant
that would loop forever instead reports **"KILLED by loop guard"** — the injected
back-edge guard threw `MutationLoopException` in-process, no hang.

**Operator parity vs the live Harmony scanner:**

| Assembly | Cecil | Harmony | Agreeing | Cecil-only | Harmony-only |
|---|---|---|---|---|---|
| E15_Target | 16 | 16 | 16 | 0 | **0 (exact)** |
| SampleLib | 47 | 58 | 47 | 0 | 11 |

The 11 SampleLib differences are **exactly** the operators not ported in this
spike (LINQ method swaps + boolean-literal flips) — not a discrepancy in the
ported ones. Arithmetic / comparison / branch / equality / string / block-removal
match Harmony exactly.

## The bookkeeping Harmony hid (now done by hand, and it's bounded)

- `SimplifyMacros()` before weaving + `OptimizeMacros()` after — so inserted IL
  can't overflow a short branch; Cecil re-sizes branches on write.
- A `Redirect(body, from, to)` helper repoints incoming branch operands **and**
  exception-handler boundaries (`TryStart/TryEnd/HandlerStart/HandlerEnd/FilterStart`)
  onto the first inserted instruction when we splice in front of a target. This
  is the whole of the "fiddly" risk, and it's ~15 lines.

## Why this is the right call

- **Drops the native, version-sensitive MonoMod detour** Harmony rides on — which
  we only ever used in a patch-once way (re-patching was measured-and-discarded
  back in E1).
- **Assembly-identity hazards from the Polly run largely vanish:** we emit a DLL
  with the same identity and load *that*, the way Stryker does — no "pin the
  instance the tests bound to", no JIT-inlining-hides-the-patch.
- Mono.Cecil is **already a dependency** (`SourceMapper` uses it for PDB mapping).

## E16 — wired into the real warm MTP/TUnit pool

`experiments/E16_CecilWarmPool` is E11's warm worker pool with the **only**
change being where mutants come from: instead of each worker Harmony-patching the
loaded assembly, the orchestrator **instruments `SampleLib.dll` on disk once**
(Stryker-style), and workers load the instrumented copy by normal binding — no
Harmony, no patching in the worker. Coverage filtering, sharding, parallel
workers and the flip-a-static-field model are byte-for-byte E11.

Run: `dotnet run --project experiments/E16_CecilWarmPool -c Debug -- 4`

```
instrumented SampleLib.dll, 43 mutants, 4 workers
Coverage: 29 covered mutants, baseline 21p/0f
  baseline GREEN — instrumentation is behaviour-preserving with no active mutant.
mutants: 43  killed: 29  survived: 0  no-coverage: 14
mutation score (covered): 100.0%
no-coverage methods surfaced: Discount(3), Ordered(1), Any(1), All(1), ...
```

What this proves beyond the E15 micro-spike:
- **The real TUnit suite executes against the Cecil-instrumented assembly inside
  the warm MTP host**, and the **baseline is green (21/0)** — the rewrite is
  behaviour-preserving with no active mutant (the load-bearing correctness check).
- Coverage attribution, `--filter-uid` per-mutant runs, sharding across 4 warm
  worker processes, and crash-respawn all work unchanged against the static rewrite.
- **It reproduces the known finding**: `Discount` is the top no-coverage method —
  the same real test gap Stryker and the Harmony path flag.
- 100% covered score (vs E5/Harmony's 98.1%) is *correct*: the lone Harmony
  survivor was the `SumTo i=1→i=0` numeric-literal equivalent mutant, and numeric
  literals are off in the ported operator set — so the noise simply isn't generated.
- ~74 ms/mutant warm + coverage-filtered, in line with E11's ~58 ms (the gap is
  process-start variance + an un-tuned first pass).

The orchestrator keeps a pristine `SampleLib.orig.dll` and always instruments
from it, so re-runs without a rebuild don't double-weave (idempotent).

## Promoted into the engine (src/Mutator is now Cecil; Harmony retired)

The spike is no longer a spike — it's the engine. `src/Mutator` was migrated off
Harmony to the Cecil static rewrite, validated end-to-end:

- **Runtime split**: `MutantContext` moved to a new dependency-free
  `src/Mutator.Runtime` (netstandard2.0). The instrumented assembly now references
  **only `Mutator.Runtime`** (verified: `SampleLib.dll` → `Mutator.Runtime` +
  framework only, no Mutator/Cecil/Harmony) — ~6 KB, drags nothing.
- **Engine core** (`MutationScanner`, `MutationOperators`, `SchemataWriter`,
  `CecilInstrumenter`) is Cecil-native; `Lib.Harmony` is gone from every csproj.
  The operator port is complete — arithmetic / comparison / branch / equality /
  logical / string / block-removal / **LINQ swaps** / **boolean flips** / literal
  (opt-in). `MutationScanner.Scan` takes a `ModuleDefinition`; a mutant holds its
  `Instruction` directly, so source mapping is a direct sequence-point lookup
  (`SourceMapper.Resolve`) done during instrumentation — no token/opcode/occurrence join.
- **Reports unchanged**: `MutantPresenter` / `ReportSchema` / `LiveDashboard` /
  `DashboardClient` compiled against the new POCO `Mutant` with **zero changes** —
  they only ever needed Id/Operator/Symbol/Status/Source.
- **`E16_CecilWarmPool` now runs on the real engine** (no linked spike files):
  `dotnet run --project experiments/E16_CecilWarmPool -c Debug -- 4` →
  55 mutants, **baseline green 21/0**, 30/30 covered killed = 100%, `Discount(3)`
  top no-coverage, **55/55 source-mapped**, valid Stryker-schema JSON with real
  before/after diffs (`Compute => (a - b) * 2`, `IsPositive => x < 0`). **Maths.cs =
  33 mutants** — the tuned Stryker/Harmony parity number.
- The solution (`MutationPrototype.slnx`) builds clean: `Mutator`,
  `Mutator.Runtime`, `SampleLib`, `SampleLib.Tests`, `E16_CecilWarmPool`.

## Validated on real Polly.Core + real xUnit v3 (E17)

`experiments/E17_PollyCecil` runs the new engine against **real `Polly.Core` and
its real xUnit test suite**, scoped to `Polly.Retry.RetryHelper` — the E10 Harmony
scenario, redone on the static rewrite.

Two real-world wrinkles the run surfaced and solved:
- **Polly moved to xUnit v3**, which *self-hosts* (the test assembly is its own
  process) — we can't set `ActiveId` inside it before it runs. Fix: `MutantContext`
  now seeds `ActiveId` from the `MUTANT_ACTIVE_ID` env var on first touch, so
  launching the test exe with that var selects the mutant. This also gives process
  isolation for free (one test process per mutant; crash/timeout/non-zero exit = killed).
- **Framework-dependent hosts resolve assemblies via `deps.json`**, so dropping
  `Mutator.Runtime.dll` in the output dir isn't enough — E17 patches the test's
  `deps.json` to declare it (the same trick real instrumentation tools use).
  (A cleaner future option: inject `MutantContext` directly into the target module
  so the instrumented assembly is fully self-contained.)

Result — `dotnet run --project experiments/E17_PollyCecil -c Debug`:
```
36 mutants (36/36 source-mapped), self-hosted xUnit v3, process-isolated
Baseline (id=0): passed  → baseline GREEN
killed: 25  survived: 11  → mutation score = 69.4%
```
This **exactly reproduces the tuned Harmony result** (36 mutants, 69.4%) — same
score, and the **same 11 survivors** = the same real test gaps, rendered as source:
`Debug.Assert(ticks >= 0, …)` (comparison/string/block-removal), the
`ArgumentOutOfRangeException` message strings at L127/141, and the `if→if-not`
flips on the lowered `DelayBackoffType` switch dispatch. Baseline green proves the
Cecil weave is correct on production async-heavy code. (E17 isn't in the solution —
it needs the gitignored Polly clone under `.external/`.)

## Injection profiling (E18)

`experiments/E18_Profile` times the one-time instrumentation pipeline (read →
scan → source-resolve → weave → write), min of 25 iterations after warmup:

| target | mutants | total | dominant phase |
|---|---|---|---|
| SampleLib | 59 | **2.5 ms** | scan 49%, weave 25%, write 20% |
| Polly.Core → RetryHelper | 36 | **18 ms** | write 87% |
| Polly.Core → RetryHelper (no symbols) | 36 | **14 ms** | write 90% |
| Polly.Core, ALL types | 1048 | **38 ms** | scan 66%, write 18% |
| Polly.Core, ALL types (no symbols) | 1048 | **28 ms** | scan 66% |

Findings:
- **Injection is negligible.** Instrumenting the real 229 KB Polly.Core is ~38 ms
  for *all* 1048 mutants. Against execution — E17's process-per-mutant Polly run is
  ~550 ms/mutant — injection is **~0.2%** of a scoped run and **~0.006%** of a full
  one. It's a *one-time* cost: we instrument once, then flip a static field per
  mutant, so the marginal injection cost per mutant is **zero**. This is already
  optimal for the architecture; there's nothing to chase here.
- **The ~38 ms is inherent "rewrite the whole PE" cost**, split between scan and
  write depending on scope (Cecil reads method bodies lazily: a scoped scan defers
  the other bodies' materialization to `Write`, so scoped write looks huge — but
  the *total* is the same either way). Confirmed with the no-symbols runs: the
  scoped write stays ~13 ms without a PDB, so it's body re-emit, not PDB serialize.
- **Symbols add ~4–10 ms** (debug-info read during scan + 2.7 ms source-resolve for
  1048 mutants). Worth keeping — that's what renders survivors as source.
- The real time sink is **test execution**, exactly as expected. The lever there is
  the E16 warm-pool model (coverage-filter + discover-once); bringing it to the
  xUnit v3 / Polly path (which E17 runs process-per-mutant) is the optimization
  that would actually move the needle.

## Warm xUnit v3 worker for Polly (E19) — ~5× over process-per-mutant

`experiments/E19_PollyWarm` replaces E17's fresh-process-per-mutant model with a
single **warm** process that hosts xUnit v3 in-process and reuses discovery.

How: xUnit v3 test assemblies self-host, but `Xunit.v3.InProcessFrontController`
(ctor takes the loaded test `Assembly`) runs discovery + execution in the current
process. So the worker: loads the instrumented `Polly.Core` + `Polly.Core.Tests`,
`TestContext.SetForInitialization(...)` to bootstrap the ambient context, `Find`
the `RetryHelperTests` cases **once**, then `Run` the cached cases per mutant,
flipping `MutantContext.ActiveId` in-process between runs. The xUnit DLLs are
referenced with `Private=false` and resolved from Polly's output at runtime, so
the `AssemblyResolve` hook is installed before any xUnit-referencing method JITs.

Result:
```
Discovered 17 test cases once in 32 ms (warm from here on)
Baseline (id=0): passed=47 failed=0 → GREEN
per-mutant: avg ~109 ms warm  (vs ~550 ms/mutant cold, E17)  → ~5× faster
total: ~4.0 s for 36 mutants, single-threaded  (vs E17's ~19.9 s)
```

Two hazards surfaced and handled:
- **Crash mutants.** A mutant flips `Debug.Assert(ticks >= 0, …)` in
  `DecorrelatedJitterBackoffV2`; a failed assert calls `Environment.FailFast` and
  aborts the whole warm process. Fix: a `TraceListener` whose `Fail` **throws**, so
  the assert becomes a normal test failure (mutant killed) and the host survives.
  (Hard crashes — StackOverflow, AccessViolation — still need process isolation;
  none in this scope.)
- **Static-initializer blind spot (inherent).** One mutant (`#36`, the `- 1_000`
  in `static readonly … MaxTimeSpanTicks = …`) lives in the type's `.cctor`, which
  runs **once** at first type load (ActiveId=0) and is cached — so flipping ActiveId
  later can never exercise it; it always "survives" warm. Cold per-process (E17)
  re-runs the `.cctor` fresh and kills it. E19 **detects** these (`MethodName ==
  ".cctor"`) and excludes them from the warm score; the 11 warm-eligible survivors
  then match E17's non-`.cctor` survivors exactly, and routing the one `.cctor`
  mutant to a cold worker gives 25/36 = 69.4% — identical to E17.

So the warm model is correct and ~5× faster, with a known, detectable class
(`.cctor` mutants, plus hard-crash mutants) that a production **hybrid** routes to
cold/isolated workers — exactly the "warm bulk + isolated workers" split. The next
multiplier is **parallel sharding across N warm workers** (E16's model), on top of
the ~5× per-worker gain.

## Warm-model hazard analysis + fix options (E20)

`experiments/E20_HazardScan` statically classifies every mutant on real Polly.Core
(no execution) to size the two hazards:

| class | Polly.Core (1048) | RetryHelper (36) | handling |
|---|---|---|---|
| static-init (`.cctor`) | 3 (0.3%) | 1 (2.8%) | cold worker (can't flip warm) |
| `Debug.Assert`/`Trace.Fail` | 52 (5.0%) | 12 (33%) | **in-proc** (throwing listener) |
| `Environment.FailFast`/`Exit` | **0** | 0 | cold worker (none present!) |
| directly-recursive (SO risk) | 16 (1.5%) | 0 | recursion guard or cold |
| **truly need cold/isolated** | **19 (1.8%)** | 1 (2.8%) | — |
| **warm-eligible** | **1029 (98.2%)** | 35 (97.2%) | — |

Headline: **the scary "uncatchable abort" class is ~empty in real managed code** —
Polly has zero `Environment.FailFast/Exit`; every crash was `Debug.Assert`, already
handled in-process. So **~98% of mutants run warm**; the cold tail is ~2%.

### Hazard 1 — crash mutants (decomposed)

- **`Debug.Assert`/`Trace.Fail` → FailFast** (the only crash seen on Polly). Fixed
  in-process by a `TraceListener` whose `Fail` throws → catchable test failure =
  killed, host survives. Covers 5% of Polly with zero isolation.
- **`Environment.FailFast`/`Exit`** — genuinely uncatchable, but 0% in Polly.Core.
  When present, only process isolation helps; statically detectable → pre-route.
- **StackOverflow (unbounded recursion)** — 1.5%. Two fixes: (a) a *recursion-depth
  guard* (extend the loop-guard idea to method entry: bump a per-thread counter,
  throw past a budget → in-proc kill), or (b) process isolation. (a) shrinks the
  cold tail to ~0.3%.
- **Hangs/deadlocks** (blocking I/O, `Task.Wait`, mutated `Thread.Sleep`) — not
  statically visible; the loop guard only covers managed loops. Needs a per-run
  **watchdog timeout**; recovery from a true hang needs process-kill.
- **AccessViolation/heap corruption** — unsafe/interop only; ~never in managed
  libs. Process isolation.

Fix strategy (layered, cheapest first):
1. **In-process hardening** — throwing listener (done) + watchdog timeout +
   optional recursion-depth guard. Handles the vast majority with no process cost.
2. **Static pre-routing** — the E20 scan flags the risky ~2% up front and sends
   them straight to the cold worker (avoids a warm crash+respawn cycle).
3. **Dynamic respawn backstop** — the orchestrator knows the active mutant when a
   worker dies; on unexpected death → mark that mutant *killed* + respawn +
   continue (E10/E16 already do this). Catches anything unforeseen.

### Hazard 2 — static-initializer blind spot

A `.cctor` (static ctor / `static readonly` initializer) runs **once per type per
AssemblyLoadContext**, at first touch (during baseline, ActiveId=0), and is cached —
so a warm process can never flip it. Fundamental, not a bug. Options:
- **A. Route `.cctor` mutants to the cold worker** (detect `MethodName == ".cctor"`).
  Simple, correct, cheap (0.3%). Reuses the same cold path as crash mutants.
  **Recommended.**
- **B. Fresh `AssemblyLoadContext` per `.cctor` mutant** — re-runs the `.cctor`, but
  you must reload the test stack into the ALC and unload cleanly (leak-prone). Same
  cost as a fresh process, more fragile. Not worth it.
- **C. Reflectively reset the static field** — brittle, per-field, must recompute
  the mutated value. No.
- **D. Weave initializers into re-evaluable form** — breaks `readonly`/semantics.
  No.
- Note the general case is "state cached at first touch" (also `Lazy<T>`,
  singletons built during baseline). The robust *correctness* net is **differential
  verification**: periodically re-run a sample of warm survivors in a cold process;
  any that die cold were false survivors → flag. Catches unknown state-leak classes,
  not just `.cctor`.

### Unifying design

One cold/isolated worker path serves both hazards: **pre-route the ~2% static-risky
set + `.cctor` to cold; run the ~98% warm** (hardened in-proc); **respawn on
unexpected death**; optionally **differential-verify** a sample for correctness. The
cold tail is itself embarrassingly parallel. Net: ~98% at the ~5× warm rate, ~2%
cold — with a recursion-depth guard, the cold tail drops toward just the 0.3%
`.cctor` mutants.

## Hazard fixes — built + validated

The layered mitigations from the analysis above are now implemented:

**1. Recursion guard (engine).** `MutantContext.GuardStack()` calls
`RuntimeHelpers.EnsureSufficientExecutionStack()`; `SchemataWriter` injects a call
to it at **every woven method's entry**. Unbounded recursion (a mutant that breaks
a base case) throws a *catchable* `InsufficientExecutionStackException` just before
the real StackOverflow → mutant killed, host survives. Stateless (measures live
stack), so nothing leaks on exception unwind — no depth counter, no try/finally.
Verified in `experiments/E23_RecursionGuard`: `Factorial(5)` with the `n-1 → n+1`
mutant is caught in-process instead of crashing. This moves recursion from the
cold tail into the warm path — E20 now reports Polly.Core's cold tail at **0.3%**
(just the 3 `.cctor` mutants) vs 1.8% before.

**2. CecilInstrumenter tolerates bad PDBs.** Reading symbols now falls back to
no-symbols on a missing/mismatched/unreadable PDB instead of throwing
`SymbolsNotMatchingException` — instrumentation never fails on bad debug info.

**3. Hybrid warm/cold/respawn runner (`experiments/E19_PollyWarm`).** Now an
orchestrator + warm worker:
- **warm bulk** — one long-lived in-proc xUnit v3 host (discover once, flip
  ActiveId per mutant), ~106 ms/mutant; hardened with the throwing `Debug.Assert`
  listener + the engine recursion guard.
- **cold tail** — `.cctor` mutants run each in a fresh subprocess (`MUTANT_ACTIVE_ID`
  env) so the static ctor re-runs mutated.
- **respawn backstop** — on unexpected warm-worker death the orchestrator marks the
  active mutant killed, respawns, and continues.

Validated on Polly RetryHelper (36 mutants → 35 warm, 1 cold):
```
listener ON : killed 25 / survived 11 = 69.4%  · 0 respawns · ~106 ms/mutant warm + 0.5s cold
listener OFF: killed 25 / survived 11 = 69.4%  · 3 crashes → 3 respawns, all recovered
```
Both converge on **69.4%, identical to E17** (cold-per-mutant) and to the tuned
Harmony baseline — same 11 survivors — while running ~4–5× faster. The `.cctor`
mutant that warm-only missed is now caught by the cold path; the forced-crash run
proves the respawn backstop recovers hard crashes without losing correctness.

## Parallel sharding across N warm workers

`E19` now shards the warm mutants across **N independent worker processes** (a
`ConcurrentQueue` the workers pull from — dynamic load balancing), each with its
own discover-once host and its own crash-respawn. Parallelism needs separate
processes because `ActiveId` is process-global. The cold `.cctor` phase is also
parallelised (semaphore of N). Worker count is the first CLI arg
(`dotnet run --project experiments/E19_PollyWarm -c Debug -- 4`).

Scaling on Polly RetryHelper (35 warm mutants), **score identical (69.4%) at every N**:

| workers | warm wall | effective parallelism | total wall |
|---|---|---|---|
| 1 | 4.02 s | 1.0× | 4.51 s |
| 2 | 3.50 s | 1.9× | 3.97 s |
| 4 | 1.46 s | 3.5× | 1.92 s |

On this small set, per-worker startup (~1 s) + variance cap the absolute wall gains;
effective parallelism still reaches 3.5× at 4 workers, and on a large run (1000+
mutants) startup amortises to nothing → near-linear N×. Score is deterministic
across worker counts — parallelism doesn't perturb verdicts.

**End-to-end, the full optimisation stack** — Cecil static rewrite + warm in-proc
reuse + parallel sharding + hazard hardening — takes Polly RetryHelper from E17's
**19.9 s (cold, sequential) to 1.92 s (warm, 4 workers) ≈ 10×**, at the identical
69.4% score. Projecting to full Polly.Core with 8 workers puts a run in the tens
of seconds vs the ~7-min Stryker CI baseline (coverage filtering — run only
covering tests per mutant — is the next lever on top of this).

## Coverage filtering (warm xUnit v3 path)

`E19` now runs a **coverage pass** first (one worker, `COVER` command): baseline +
which tests hit each mutant. Attribution uses `MutantContext.CurrentTestResolver`
set to `Xunit.TestContext.Current?.TestCase?.UniqueID` — xUnit v3's ambient,
per-test context, correct even under parallel test execution. The woven `Hit(id)`
calls record `mutantId → covering-case UniqueIDs`; the map goes to a temp file the
orchestrator reads. Then each mutant's `RUN` carries its covering UniqueIDs and the
worker executes **only those cases** (all if none given). Warm mutants with no
covering test are marked `NoCoverage`.

Result on Polly RetryHelper (4 workers), **score identical (69.4%), same 11 survivors**:
```
Coverage: 35/35 covered, avg 5 covering tests/mutant (of 47 total) → ~9x fewer tests/mutant
per-mutant: ~146 ms → 57 ms  (~2.5x; fixed per-Run overhead caps it below 9x)
warm phase: 0.69 s wall · cold 0.47 s · TOTAL 1.16 s (excludes the one-time coverage pass)
```
Filtering to covering tests never changes a verdict (a non-covering test cannot
execute the mutated point). The 2.5× (vs the 9× fewer tests) is because each
`InProcessFrontController.Run` has fixed setup cost independent of case count — on
a *large* suite (a mutant covered by ~5 of Polly.Core's 777 tests) the win is far
bigger, approaching the E11/E16 result that per-mutant cost becomes ~flat and
independent of suite size.

**Full optimisation stack, Polly RetryHelper:** E17 cold-sequential **19.9 s** →
E19 warm + 4-way parallel + coverage-filtered **~1.2 s ≈ 16×**, identical 69.4%.

## Productized: the `mutate` CLI

`src/Mutator.Cli` (assembly `mutate`) generalizes E19 — target, tests, type filter and
test filter are all arguments, no Polly hardcoding:

```
mutate --target <dll> --tests <testdll> [--filter <Ns.Or.Type>] [--test-class <FQN>]
       [--workers N] [--numeric-literals] [--json <f>] [--html <f>]
```

It does the framework-agnostic work — instrument (write-once pristine snapshot),
coverage pass, parallel coverage-filtered warm workers + cold `.cctor` subprocess +
crash-respawn, and emits a text report, survivors-as-code, and (optionally) the
Stryker-schema JSON + self-contained HTML. The xUnit v3 warm host lives behind the
COVER/RUN stdin protocol (`XunitV3Worker`) — a clear seam where a TUnit/MTP or xUnit v2
adapter would slot in. Referencing `xunit.v3.core` with `ExcludeAssets="build"` keeps
xUnit's test-SDK targets (which would inject an auto entry point) out of the tool.

Validated by pointing it at Polly purely through args:
```
mutate --target Polly.Core.dll --tests Polly.Core.Tests.dll
       --filter Polly.Retry.RetryHelper --test-class ...RetryHelperTests -w 4 --json --html
→ 36 mutants, baseline green, killed 25 / survived 11 = 69.4%, ~57 ms/mutant, 1.6 s wall
```
— identical to E19, with Polly now just input. Added to the solution; builds clean.

## Full Polly.Core run (the whole library)

Two bugs surfaced when scaling from a scoped target to the whole assembly, both fixed:

1. **Invalid IL on real methods.** The Comparison operator mutated *unsigned/unordered*
   comparisons (`cgt.un`/`clt.un` — what C# emits for `x != null` reference checks and
   float NaN) into *signed* `clt`/`cgt`, which is invalid IL on object references →
   `InvalidProgramException` on ~10 core methods → 331 baseline failures. Fix: only
   mutate the signed `Cgt`/`Clt`; and skip mutation points preceded by a prefix opcode
   (`constrained.` must immediately precede its `callvirt`). `ilverify` confirms:
   38 → 2 errors (the 2 are ilverify-stricter-than-JIT on a `.cctor`; tests pass).
2. **Hanging mutants.** Polly is a timeout/retry/delay library, so ~15% of mutants make
   a delay/wait *hang* (not spin — the loop guard doesn't catch a timed wait). A 120 s
   per-run timeout made each stall 2 minutes. Fix: a short `--timeout` (default 10 s — a
   hung mutant is a *timeout kill*) + live progress logging + a `--baseline-only` check.

Result (`mutate --target Polly.Core.dll --tests Polly.Core.Tests.dll --workers 8 --timeout 10`):
```
1008 mutants (799 covered, 206 no-coverage, 3 cold .cctor) · baseline green (777 tests)
killed 580 (126 timeout/crash) · survived 222 · score 72.3% (covered)
wall time: 221.8 s ≈ 3 min 42 s · ~478 ms/mutant · 8 workers
```
Comparable to the E14-era Harmony run (74.7%) and ~2× faster than the ~7-min Stryker CI
baseline, with a valid Stryker-schema JSON (93 files, 753 mapped mutants). ~70 % of the
wall time is the 126 hanging mutants × 10 s ÷ 8 workers — a shorter timeout (5 s → ~2.5 min)
is the biggest remaining lever, traded against false-timeout risk on genuinely slow tests.

## Robustness improvements: adaptive timeout + IL-verify backstop

**Adaptive per-mutant timeout (+ cooperative cancel).** The coverage pass now records
each test case's baseline runtime; a mutant's budget = `clamp(4 × its covering tests'
baseline ms, 1.5 s, --timeout)`. The worker cancels cooperatively at that budget; the
orchestrator hard-kills + respawns only if it doesn't respond. Full Polly.Core:
**221.8 s → 180.1 s (~19 %)**, score 73.6 % (within variance). Honest finding: Polly's
hangs are *uncancellable native timed waits* (≈2 of ~125 timeouts cancelled cooperatively),
so each still needs a kill + respawn — the **respawn/re-discovery cost, not the timeout
duration, is what now caps the full-run wall time**. (First constants — k=10, 30 s ceiling —
made it *slower* by ballooning timeouts; tight is correct.)

**IL-verify backstop.** `InstrumentOptions.Verify` is a pluggable delegate; the instrumenter
does verify → drop-offending-methods'-mutants → re-weave until clean (a method with no
mutants isn't woven, so it reverts to valid IL). The CLI supplies it by shelling to
`ilverify` (ignoring the `InitOnly`-on-`.cctor` false positive the JIT accepts). **Proven**:
re-introducing the `cgt.un` bug leaves the baseline *green* — the backstop drops just the
~10 unverifiable methods' mutants (and keeps the valid unsigned/float `.un` mutants the
manual operator fix had blanket-removed, so it's strictly more surgical). On by default
(`--no-verify` to skip), ~2 s.

## Remaining follow-ups

- **In-process MTP warm host** (framework-agnostic runner, replaces the
  xUnit-v3-specific `InProcessFrontController`) — designed but not built:
  see **[`docs/MTP-HOST-DESIGN.md`](MTP-HOST-DESIGN.md)**.
- **Avoid the per-hang respawn** — the data shows the full-run wall time is now
  bounded by kill+respawn (re-discovery) on Polly's uncancellable hangs, not the
  timeout duration. Best checked while building the MTP host (does MTP cancel
  hangs more cleanly?).
- Optionally inject `MutantContext` into the target module (self-contained
  instrumented assembly, no `deps.json` patch / runtime dll to ship).
- Retire/port the historical Harmony experiments (E1–E14 no longer build against
  the current API).

## What the original spike deferred (now mostly done — see above)

1. **Finish the operator port**: LINQ sibling-method swaps + numeric-literal +
   boolean-context flips, resolving operands as Cecil `MethodReference`s.
2. **Split `MutantContext` into a tiny dependency-free runtime assembly** so the
   instrumented target references *that*, not `Mutator` (which drags Cecil/Harmony).
3. **Wire the instrumented assembly into the real test hosts** (E11/E14 warm-pool,
   MTP/TUnit + xUnit) — emit instrumented `Target.dll`, have the test host bind to
   it, run baseline-green check, then per-mutant flip. This is the next
   load-bearing validation.
4. **Coverage `Hit` recording** already works through the static rewrite (the IL
   calls the shared `MutantContext.Hit`); confirm under the test-host ALC layout.
5. **PDB / sequence points**: read symbols on input and write a usable PDB (or map
   via the existing `SourceMapper`) so survivors still render as source.
