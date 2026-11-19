# Spike: a fresh collectible ALC instead of a fresh worker process

**Status: no-go (2026-11-19).** Only this write-up is kept. The throwaway harness and its scripts
were removed before merge; they are in commit `7596006` on PR #533 (see [Reproduce](#reproduce)).

**The question.** Can mutato replace "spawn a fresh worker process" with "load a fresh collectible
`AssemblyLoadContext` inside one long-lived host"? This would cover respawns, drift recycles, and
the cold one-shots that exist only to get fresh static state (`.cctor` and first-touch mutants).

## Answer

| use | verdict | why, in one line |
|---|---|---|
| respawn after a hard kill (190 of Kevlar's 303 respawns) | **no** | the hung thread can't be stopped in-process; the process has to die anyway |
| other respawns (fresh-worker rechecks, 113 on Kevlar) | **no** | saves 0.06–0.2 CPU-s each (Kevlar: ~0.1, under 1% of the run); TUnit contexts never unload, so memory grows instead |
| drift recycle | **no** | a recycle exists to shed accumulated state and heap; that needs an unload, and TUnit contexts don't unload |
| `.cctor` cold one-shot | **no** | verdicts agree, but a full-suite run costs the same in a fresh context as in a fresh process (Kevlar: +8% CPU, slower) |
| first-touch cold one-shot | **no** | correct (CSLA 200/200 verdicts agree), but saves only ~0.1–0.2 s per run on small suites |

A fresh ALC is **correct enough**: cold verdicts agreed on every target where it ran (numbers
below). But it is **not cheaper**. What a fresh worker pays for is JIT, and a fresh context pays
almost all of it again. Everything above the BCL lives in the context and is compiled again: the
test framework, the suite, the target, and generic instantiations over their types. The process
spawn itself is ~50 ms and ~40 ms of CPU. On top of that, collectible contexts don't use ReadyToRun
code, so this idea and the R2R lever (memory `r2r-test-host-probe`, −40% fresh-worker CPU) exclude
each other. No production design follows; see the [last section](#what-would-change-the-answer).

## 1. Cost: fresh ALC vs process spawn

Method: one harness, two arms, every invocation under the shared timing lock
(`flock -o ~/.cache/perf-timing.lock`), `DOTNET_TieredPGO=0` as production sets it. Inputs are
mutato's own instrumented build of each target.

- **proc arm:** N fresh `dotnet exec Mutato.Cli.dll --worker` processes, each loading the driver
  in one context, discovering, and running the first run. The cost runs from process start to the
  first run's result. Process exit is excluded, because a recycled worker is killed, not exited;
  exit took 0.15 s on small suites and 4–18 s after a full Polly or Kevlar suite.
- **ALC arm:** one process, N+1 fresh collectible contexts in a row, the first one discarded.
  Each costs create plus discover plus the first run.
- **steady:** the same tests run again in the same context: what a warm lane pays.
- The first run is 1 test, 25 tests (stride over the suite; a typical covering set), or the whole
  suite (a cold one-shot).

Medians, wall ms / CPU ms:

| target · first run | fresh process | fresh ALC | saving (wall / CPU) | steady rerun | JIT'd methods, ALC / process |
|---|---|---|---|---|---|
| Kevlar (TUnit) · 1 | 547 / 982 | 445 / 899 | 19% / 8% | 3 / 4 | 1,518 / 1,567 |
| Kevlar · 25 | 1,247 / 1,730 | 1,071 / 1,597 | 14% / 8% | 21 / 37 | 3,242 / 3,318 |
| Kevlar · all 1,402 | 26,506 / 12,398 | 27,633 / 13,348 | **−4% / −8%** | 18,490 / 3,127 | 24,928 / 27,875 |
| Polly (xUnit v3 4.x) · 1 | 504 / 525 | 413 / 457 | 18% / 13% | 1 / 3 | 1,429 / 1,468 |
| Polly · 25 | 617 / 1,018 | 521 / 957 | 16% / 6% | 3 / 17 | 3,140 / 3,187 |
| Polly · all 719 | 4,827 / 2,960 | 4,666 / 2,662 | 3% / 10% | 4,090 / 491 | ~9,700 / 10,242 |
| lunr-core (xUnit v3 4.x) · 1 | 596 / 620 | 351 / 411 | 41% / 34% | 1 / 2 | 1,174 / 1,190 |
| lunr-core · 25 | 478 / 719 | 373 / 623 | 22% / 13% | 5 / 15 | 1,814 / 1,951 |
| lunr-core · all 248 | 543 / 990 | 436 / 844 | 20% / 15% | 44 / 107 | ~2,450 / 2,396 |

n = 6 per arm for 1 and 25 tests, 4 for Polly/lunr whole suite, 3 for Kevlar whole suite
(`~/.cache/t3/alc-fresh-worker-spike/cost/`).

**Where the time goes.** Split by phase, a fresh context costs what the same phase costs in a new
process:

- Kevlar, 1 test: create + discover is 238 ms / 658 CPU in the ALC vs 277 / 702 in the process;
  the first run is 207 / 254 vs 220 / 232.
- The process adds only ~50 ms wall and ~42 ms CPU before `Main` (the runtime and mutato's host
  code, which the ALC keeps warm).
- The JIT tally per context names the work: TUnit (230 methods), `System<>` generic instantiations
  over the suite's types (97), Kevlar (88). With xUnit, `Xunit`/`Xunit<>` is ~530 of ~1,400
  methods.
- The steady rerun is 100–300× cheaper than either. The fresh-worker penalty in
  `docs/WARM-HOST-RERUN-COST.md` (3.26×) is a fresh-*code* penalty, not a fresh-*process* one.

**Against Kevlar's budget.** The baseline run (this branch, `-w 8`) used 1,488 CPU-s with 303
respawns, 190 of them after hard kills. Swapping the other 113 for fresh contexts saves
113 × ~0.1 CPU-s ≈ 11 CPU-s, under 1%. The 76 cold one-shots save nothing; whole-suite runs come
out slightly *worse* in a context, because the contexts that never unloaded keep the heap big
(RSS 1.5 → 4.6 GB over four contexts).

**ReadyToRun doesn't apply.** Kevlar's R2R-compiled test output (from the earlier R2R probe)
loaded into a collectible context JIT'd the same ~2,000 methods for a 1-test run as the IL build,
at the same CPU (create 635–681 ms CPU both). A collectible context ignores precompiled code, so
crossgen'ing the test output, the one measured way to cut fresh-worker CPU by ~40%, would stop
working under this design.

## 2. Verdict agreement: fresh ALC with the mutant active from the start

Each cold-routed mutant was activated in the shared `MutantContext` cells before its context was
created, with the deadline armed. Static initializers therefore ran under the mutant, as in a cold
one-shot. The whole suite then ran in a fresh context, failing fast, and that verdict was compared
with what mutato's own run on the same build decided for the mutant.

| target | mutants (route) | agree with mutato's verdict | hangs | median fresh-context cost (wall / CPU) | contexts unloaded |
|---|---|---|---|---|---|
| CSLA repro | 200 first-touch cold (100 K / 100 S) | **200 / 200** (a process-per-mutant arm also 200 / 200) | 0 | 0.85 s / 0.97 s | 200 / 200 |
| lunr-core | 80 `.cctor` cold (21 K / 59 S) | **80 / 80** | 0 | 0.45 s / 0.81 s | 80 / 80 |
| Polly | 6 cold + 8 fresh-worker (14 K) | **14 / 14** (3 as timeouts) | **3**: host process had to exit and restart | 0.56 s / 1.06 s | 0 / 11 |
| Kevlar | 76 cold + 29 of 113 fresh-worker (98 K / 6 S / 1 timeout) | **105 / 105** | 1 | 27.0 s / 13.3 s | 0 / 104; RSS up to 4.8 GB recycling every 6 |

**399 of 399 verdicts agree.** Kills and timeouts count as the same verdict, as mutato scores them.
The fresh context also names the killing test, which mutato's bare-exec TUnit cold run can't: 59
of Kevlar's `KevlarMetrics.cs` mutants die on `Meter_And_Instrument_Schema_Is_Stable`. Two caveats:

- The Kevlar arm ran its tests sequentially. Mutato's own Kevlar cold runs are parallel bare
  execs.
- Every hung mutant (4 of them) left a thread the host couldn't stop. The host process had to exit,
  so a fresh context does not remove the process spawn for hangs.

Correctness is not what decides this: static initializers do re-run under the mutant in a fresh
context. Cost and unload are.

## 3. Unload behaviour

A context unloads only when nothing outside it references it. Each context was checked with up to
10 forced GCs after `Unload()`, then `gcroot` was run on dumps (`dotnet-dump`) to name the pins.

| target | unloads? | what pinned it |
|---|---|---|
| lunr-core | **only with a cache flush**; then 100%, 3 GCs, ~10 ms | `System.Text.Json`'s `ReflectionEmitCachingMemberAccessor` cache (shared framework) holds the suite's types |
| CSLA repro | yes, 100% (with the flush) | — |
| Polly | 1-test runs 6/6; 25-test and whole-suite runs **0/10** | not chased |
| Kevlar (TUnit) | **never**, even after removing every root found | see below |

The flush is the hot-reload hook. The harness calls every `[MetadataUpdateHandler]`'s `ClearCache`
in the default context's assemblies, which drops the framework's reflection caches. Without it, no
lunr context ever unloaded.

Kevlar's roots, in the order they were found and removed:

1. A handler on `AppContext.UnhandledException` registered by each context (TUnit), and a
   `TraceListener` added to `Trace.Listeners` by each context.
2. Kevlar's static `Meter("Kevlar")`, which registers in `Meter`'s process-wide list. Without a
   scrub there were 2, then 3, then 4 `Kevlar` meters in the process.
3. **Timers.** `IHttpClientFactory`'s handler-lifetime timer (2 minutes by default) and a pooled
   `CancellationTokenSource` timer in `Reservoir`, both rooted in corlib's `TimerQueue`. Closing them
   through reflection removes the root, but any suite with a live timer pins its context until the
   timer fires.
4. **Mutato's own driver.** `TUnitSessionDriver` builds its console client with `DispatchProxy`,
   whose per-context proxy assembly (a `ConditionalWeakTable` keyed by the context) points back at
   the context: a cycle the runtime's strong handle on an unloading context never releases.
   Dropping the entry removes it.
5. After all of that, SOS shows **no strong root and no thread with a frame in the context**: only
   ~29k weak interior-pointer handles. The three loader allocators are still alive after 10 GCs and
   a further 5 s of GC-and-sleep. The cause is not identified; candidates are a native cross-loader
   reference or a handle SOS doesn't report.

Memory, so what not unloading costs: Kevlar grows **20–30 MB per context** after a 1–25-test run
and **~1 GB per context** after a whole-suite run (RSS 0.9 → 2.5 → 3.1 GB). A long-lived TUnit
host would have to recycle its process every few contexts, which gives back what the context saved.

## 4. Process-global state that crosses contexts

Two contexts in one process share everything that isn't an assembly's own statics. Probed after
every context:

| kind | seen | consequence |
|---|---|---|
| `Meter` / `MeterListener` | a duplicate `Kevlar` meter per un-unloaded context | a listener in a later context sees the earlier contexts' instruments as well (`InstrumentPublished` covers every meter in the process). Kevlar's metric tests still passed 3 contexts in a row without the scrub (they filter on their own meter instance); a suite that counts instruments by name would fail falsely |
| `EventSource` | +1 per context (12 → 13 → 14 on Kevlar; DI's `Microsoft-Extensions-DependencyInjection`) | a second source with the same name and GUID doesn't register with ETW/EventPipe; `EventListener`-based tests may get events from a stale source or none |
| `AppContext` events, `Trace.Listeners` | 1 handler + 1 listener per TUnit context | old contexts' handlers keep firing for the new context's exceptions and trace output |
| timers / thread-pool work | live after unload (`IHttpClientFactory`, pooled CTS) | **old code keeps running under the new mutant**, because the mutant id lives in shared cells (see §5); an exception there is an unhandled exception in the host |
| `AppContext` switches / data | none set by these suites | any `SetSwitch` leaks into every later context, and the framework caches many switches on first read, so the first context wins |
| environment variables | none changed by these suites | process-wide: a test's `SetEnvironmentVariable` leaks forward |
| native libraries | loaded once per process | can't be unloaded; native static state (SQLite config, native singletons) is never fresh |
| `ThreadPool` / `TaskScheduler.Default` | shared; +1–2 threads per TUnit context | `SetMinThreads` and similar persist; dedicated threads started by a context outlive it |
| `Console.Out` / `Error` | restored by these frameworks | the host has to put them back anyway, or a context's writer pins it |
| entry assembly | set per context by the drivers (`Assembly.SetEntryAssembly`) | the host must clear it, or it pins the last context |
| `MUTATO`'s own last-chance `AssemblyResolve` | prefers an already-loaded copy from `AppDomain.GetAssemblies()` | can bind a new context to an **old context's** assembly, and its memo then pins it |

**Suites this makes unsafe:**
- any suite using `IHttpClientFactory`, hosted services, or other timers (Kevlar's HTTP extension
  tests);
- suites that publish metrics or events and assert on them by name;
- suites that set `AppContext` switches, environment variables, or thread-pool limits;
- suites with native dependencies holding global state.

In the cold one-shot, the very case the ALC was meant to replace, static state is exactly what
must be fresh. This list is all static state that a context does *not* make fresh.

## 5. `MutantContext`: one copy of the cells, or one per context?

`MutantContext` keeps its state in `AppDomain` data, so every copy in every context aliases one
set of cells. For one context at a time this is what you want: the host sets `ActiveId` before
creating the context, and the copy injected into the target assembly in that context sees the
mutant from its first static initializer on. That is how the verdict runs above worked, with no
change to the runtime.

The problem is the contexts that *don't* go away (§3): their timers and threads run instrumented
code that reads the *current* `ActiveId` and writes coverage into the *current* map. Per-context
cells aren't the fix, since the host needs one address for the active mutant. A **generation
stamp** is: the host bumps a `Generation` cell per context, each injected copy captures it in its
static constructor, and `Sel`/`Hit` treat a copy with a stale generation as inert. That costs one
compare on the hot path. It is only worth building if the rest of this were a go.

## What would change the answer

- **A context that keeps the framework warm.** The work a fresh context redoes is the framework's,
  not the suite's: about 530 of 1,400 methods for xUnit and about 250 of 1,500 for TUnit on a
  1-test run. A shared, non-collectible context for the framework, with only the suite and target
  per context, would keep that JIT. But TUnit's source-generated registrations and xUnit's
  serialization caches are static in the framework and would hold every old suite (the
  `Xunit.Sdk.SerializationHelper` cache already showed up as a root), so this needs
  framework-specific reset hooks. It is a bigger project than this spike, for at most 30–50% of a
  0.5 s respawn.
- **TUnit contexts unloading.** Without that, any TUnit design leaks ~20 MB to 1 GB per context.
- Neither would help the cold one-shots. Their cost is the whole suite, JIT-cold, and a fresh
  context compiles it again as a fresh process does. The levers that do help there are the
  existing ones: running the known killer first, and the TUnit cold probe (memory
  `kevlar-warm-cpu-split`).

## Reproduce

The harness is not on `main`. Check out commit `7596006` (PR #533's history), which has:

- `src/Mutato.Cli/AlcSpike.cs`: the harness, entered from the worker when `MUTATO_ALC_SPIKE` is
  set, plus a `collectible` flag on `TestScopedLoadContext` and a hook in `WorkerEntry`.
- `experiments/E53_AlcFreshWorker/`:
  - the run scripts (`baseline.sh`, then `matrix.sh` for cost under the timing lock and verdicts
    after it);
  - the table scripts (`cost_table.py`, `agree.py`);
  - the raw cost table.

Targets were private clones of Kevlar, Polly, lunr-core and the CSLA repro. lunr-core and the CSLA
repro were bumped from xUnit v3 3.2.2 to 4.0.2, so they run on the in-context xUnit driver.

Harness knobs:

- `MUTATO_ALC_SPIKE=list|cost|cold`, with `MUTATO_SPIKE_ITERS`, `MUTATO_SPIKE_SUBSET`,
  `MUTATO_SPIKE_MUTANTS` and `MUTATO_SPIKE_DEADLINE_MS`.
- `MUTATO_SPIKE_CLEAR=1` flushes the framework caches.
- `MUTATO_SPIKE_SCRUB=1` removes handlers, listeners, meters, timers and the `DispatchProxy` entry.
- `MUTATO_SPIKE_DUMP` writes a dump of what is still pinned.
