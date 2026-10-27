# Arch 4 — The private record pins the phase inside

**Status:** implemented 2026-08-07 for work-plan steps 1–5 (`HostGate`, `CoverageMap`, `SweepBudget`, `TrustNotes` — each with in-process tests in `Cli.Tests`; `ColdFilterArgs` had already moved to `TestHostRegistry` with arch #1). Step 6 (`ResolvePlan` → `RunPlanner`) deliberately deferred — it is the impure one, and per the risks below extracting it usefully means separating resolution from construction first. · **Strength:** worth exploring · **Category:** in-process
**Evidence verified:** 2026-08-07 against `slang25/edmonton` @ `38abd41`

> **Sequencing:** do [Arch 3](03-verdict-ledger.md) first. Promoting phases while `Mutant.Status`
> is still the accumulator just relocates the 14-parameter `Report` somewhere else.

## Problem

`Orchestrator` is 1,535 lines behind **one public method** (`RunAsync(MutateOptions)`, `:20`),
called from one place (`CliApp.cs:135`). Everything else is 23 private methods, 6 private records
and 2 private nested classes.

Exactly one member has been widened for a test — `internal static bool UpToDateSkipPlausible(string objDll)`
at `:592`, used by `tests/Cli.Tests/UpToDateSkipWarningTests.cs`.

The blocker is structural, and the codebase already named it — `src/Mutato.Cli/FirstTouchScan.cs:208`
explains why that module was extracted:

> …not have to live inside `Orchestrator` just to see its private record.

**A phase returns a private record, so the phase can't be made visible without also promoting its
record.** That's what keeps the following pure functions unreachable:

| Function | Line | Shape |
|---|---|---|
| `ResolvePlan` | 346 | options + config + fs probes → `RunPlan` |
| `GateHost` | 654 | file-existence probes → host string / diagnosis |
| `DescribeRunnerless` | 1505 | framework-naming table for the error message |
| `LoadCoverage` | 839 | 3 TSV files → `CoverageData` |
| `MarkCoverage` | 877 | list partition + status assignment |
| `ColdFilterArgs` | 1273 | dir probe → `string[]` of runner CLI flags |
| `TrustNotes` | 1295 | two objects → `List<string>` |
| `WarmSweep` budget fns (`AdaptiveMs`, `InactivityMs`, `EnvelopeCeiling`) | 1000–1024 | arithmetic over dictionaries |

Every one of these is pure or near-pure. Every one is reachable today only by building a fixture
with MSBuild and running a whole mutation sweep: `tests/Engine.Tests` is ~80 s locally with a
420 s per-run timeout (`Harness.cs:125`), and `Engine.Tests.csproj:19` sets
`ReferenceOutputAssembly="false"` — it never links the assembly, it shells out and asserts on the
Stryker JSON.

`RunAsync` itself is 241 lines and does more than sequence: `--since` line filtering inline at
`:62–72`, the `*`-sentinel reroute at `:183–190`, two inline reads of the `.fail` sidecar at
`:142–149` and `:157–164`, cold-tail cost narration at `:221–232`, and six separate abort checks
scattered through it.

## This is a path already worn

Five modules have already been pulled out of `Orchestrator`, and **each picked up unit tests on
the way out**: `ColdBudget`, `GitScope`, `LineDiff`, `FirstTouchScan`, `IsolationAudit`. The
proposal is to continue the same move deliberately rather than one incident at a time.

## Proposed shape

`RunAsync` keeps sequencing and exit-code mapping. Each phase becomes an internal module with its
own public result type:

```
RunPlanner.Resolve(opts, config)     → RunPlan          // :346, :407-415
HostGate.Evaluate(testDir, host)     → HostDecision     // :654, :1505
CoverageMap.Load(paths)              → CoverageData     // :839
CoverageMap.Partition(catalog, cov)  → (warm, cold)     // :877
SweepBudget.For(timings)             → budgets          // :1000-1024
ColdRunnerArgs.For(testDir, class)   → string[]         // :1273
```

The mechanical part is small: the records already exist, they just need to stop being `private`.
The judgement part is deciding where each phase's boundary actually is — several currently do two
jobs (`BuildSinglePass` owns TFM resolution, obj-dll deletion, env assembly, cache commit *and*
catalog load).

## Work plan

Take these one at a time, smallest first. Each is independently shippable and each should arrive
with tests — that's the point of the exercise.

1. `ColdFilterArgs` + `DescribeRunnerless` — pure, tiny, no dependencies. Warm-up.
2. `GateHost` → `HostGate`. Overlaps [Arch 1](01-warm-host-adapter.md); if Arch 1 is in flight,
   let it own this instead of doing it twice.
3. `LoadCoverage` + `MarkCoverage` → `CoverageMap`.
4. `WarmSweep`'s three budget functions → `SweepBudget`.
5. `TrustNotes`.
6. `ResolvePlan` → `RunPlanner`. Largest, and it depends on `RunPlan` becoming non-private —
   which is also what [Arch 2](02-instrumentation-request-type.md) wants. Coordinate.

Also worth folding in as they're touched: the inline work in `RunAsync` (`--since` line filter,
`*`-sentinel reroute, `.fail` reads) belongs in the phase modules, not the spine.

## Tests this unlocks

- `HostGate`: every branch of the probe ladder plus the MTP 1.x-vs-2.x version gate, against a
  temp dir of touched `.dll` names. Seconds, not 420.
- `CoverageMap`: TSV parsing including malformed rows; the partition rule and `NoCoverage`
  assignment.
- `SweepBudget`: the adaptive/inactivity/envelope arithmetic — currently only observable as a
  timing flake. (See the coop-timeout CI flake: budget-floor behaviour is exactly the kind of
  thing that should be a unit test, not a runner-speed-dependent E2E.)
- `RunPlanner`: flag-over-config precedence for every setting. Today this is only checked at the
  config-parse layer by `MutationConfigTests`.

## Risks / open questions

- **Don't turn this into a rewrite.** The value is per-module: each extraction that lands with
  tests is a win, and stopping after three is a fine outcome. Resist "restructure the whole spine."
- Several phases aren't as pure as they look — `ResolvePlan` runs `ProjectDiscovery`, constructs
  `BuildTooling` (whose constructor shells out to `dotnet --version`) and prints a warning at
  `:407–415`. Extracting it usefully means separating the resolution from the construction; that
  may want [Arch 5](05-build-policy-modules.md) done first.
- `RunAsync`'s six abort checks are scattered but each is placed deliberately. Moving code past
  one changes abort granularity. Check `tests/Engine.Tests` Ctrl-C coverage after each step.
- Widening visibility widens the surface `Cli.Tests` can couple to. Prefer `internal` +
  `InternalsVisibleTo` (the existing mechanism) over `public`.

## Done when

- `RunAsync` reads as a list of phases plus exit-code mapping.
- At least the pure phases above live in their own modules with their own result types.
- Each extracted module has in-process tests in `Cli.Tests`.
- `tests/Engine.Tests` shrinks toward covering plumbing — MSBuild, workers, real frameworks —
  rather than arithmetic and parsing.
