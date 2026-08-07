# Arch 1 — Collapse the four warm hosts behind one adapter interface

**Status:** implemented 2026-08-07 (see `WarmHostLoop.cs`, `TestHosts.cs`, `RunSink.cs`) · **Strength:** strong · **Category:** ports & adapters
**Evidence verified:** 2026-08-07 against `slang25/edmonton` @ `38abd41`

## Problem

There is no shared interface across the four warm hosts. They are four `static` classes that
match by convention only, and the convention is enforced nowhere in the type system — the entry
points don't even agree on a return type:

| Host | Declaration | Warm entry | Cold entry |
|---|---|---|---|
| `VsTestWorker` | `internal static class` | `void Run(string, string?)` :53 | `int RunCold` :322 |
| `XunitV3Worker` | `internal static class` | `Task Run(string, string?)` :19 | `Task<int> RunCold` :312 |
| `MtpWorker` | `internal static class` | `Task Run(string, string?, bool isolated = false)` :22 | — |
| `TUnitDirectWorker` | `internal static class` | `Task Run(string, string?)` :34 | — |

2,126 lines total. Roughly 200–250 lines of each are near-verbatim copies of a sibling:

- **warm preamble** — 4 of 4, ~10 lines (`MutantContext.HostActive`, stdout swap, `ThrowingTraceListener`)
- **COVER body + sidecar writes** — 4 of 4, ~40 lines each
- **RECHECK block** — 3 of 4, byte-identical 9-line comment included
- **RUN header parse** — 4 of 4, ~22–27 lines each
- **overstay watchdog** — 3 of 4 verbatim, plus a 4th hand-rolled variant
- **results sink** — 3 parallel implementations of one shape, ~50–60 lines each
  (`CountingSink`, `RunSink`, `RunHandle`); `TUnitDirectWorker` has none and inlines the counters
- **PRG heartbeat** — 7 copies of ~8 lines, *despite* `WorkerProtocol.Heartbeat` existing for
  exactly this. It's called from RECHECK in two hosts and hand-inlined at six other sites.

The RUN wire format lives only in a repeated comment. Four parsers, one producer
(`Orchestrator.cs:1052`), no shared formatter. `head[3]` (`inactivityMs`) is parsed by nobody.

### The seam leaks in two directions

`TUnitDirectWorker.cs:52` statically calls `MtpWorker.Run(testDll, testClass, isolated: true)`
mid-process, *after* the test assembly is already loaded into the default context.
`MtpWorker.cs:60` calls back into `TUnitDirectWorker.ProbeEligibilityAsync` to answer the
parent's `PROBE-DIRECT` command. The parent only learns a fallback happened via stderr text.

### Host selection is re-derived on both sides of the process seam

`HostSelect.Auto` is called twice — `Orchestrator.cs:671` (parent) and `WorkerEntry.cs:77`
(child) — and the resulting string is branched on in seven places:

- parent: `GateHost` :672 :690 · `ColdViaWorker` :1146 · `ColdWorkerBails` :1153 · `ColdFilterArgs` :1273
- child: cold `switch` `WorkerEntry.cs:65` · warm `if/else` `WorkerEntry.cs:78`

`Orchestrator.cs:1144` states the coupling out loud: *"Must stay in step with the switch in
`WorkerEntry.RunAsync`."* The cold switch throws on an unknown host (deliberately — the comment
at `WorkerEntry.cs:61` calls it a wiring assertion), but **the warm chain ends in a silent
catch-all to xUnit** (`WorkerEntry.cs:102`): an unrecognised `--host` runs the xUnit host rather
than failing.

## Testability today

Zero direct tests. Grepped all of `tests/` for every worker type name, `WorkerPool`, `Worker`,
`SpawnAsync`, `HostSelect`, `RunResult`, `CoverageResult`, `RecheckResult`, `WorkerProtocol`,
`WorkerEntry`, `IMutatoDriver`, `IMutatoRunSink` — nothing. The only in-process coverage that
touches this family at all is `Worker.StderrDigest` (a pure string function) and
`HostContractTests` (reflection over the built dll's reference list).

Everything else goes through `tests/Engine.Tests`, which shells out to a real `dotnet`, builds a
fixture with MSBuild and runs a real suite. Not covered even indirectly in isolation:
the three `Parse` methods in `WorkerProtocol` (including the load-bearing `UnderRan`),
`HostSelect.Auto`'s precedence ladder, `WorkerEntry`'s dispatch and its silent catch-all,
the `tunit-direct → mtp` fallback decision, `WorkerPool.BuildWorkerRuntimeConfig`'s JSON synthesis.

`Worker` is `sealed` over a concrete `System.Diagnostics.Process` with an `internal` constructor
(`WorkerPool.cs:143`), and `WorkerPool` starts the process itself (`:40`). There is no injection
point, so no fake worker can be substituted even from `Cli.Tests`, which has `InternalsVisibleTo`.

## Proposed shape

Two modules where there are currently four copies of one.

```csharp
/// What a test framework must answer. Everything else moves above this line.
internal interface ITestHost
{
    int Discover(string? testClass);                       // → case count for READY
    Task RunAllAsync(IRunSink sink, CancellationToken ct);  // COVER / RECHECK
    Task RunFilteredAsync(IReadOnlyList<string> uids, IRunSink sink, CancellationToken ct);
}

/// The protocol, once. Adapters never see COVER/RUN/RECHECK/PRG.
internal static class WarmHostLoop
{
    public static Task<int> ServeAsync(ITestHost host, TextWriter ipc, ...);
}
```

`IRunSink` replaces `CountingSink` / `RunSink` / `RunHandle` — same members they already share
(`Passed`, `Failed`, `Failures` capped at 25, `CaseMillis`, `OnFirstFailure`, `OnCaseStarting`,
`OnCaseFinished`), implemented once. Each adapter's job shrinks to translating its framework's
message type into `IRunSink` calls.

Pair the four RUN-header parsers with a single formatter next to them, so the producer at
`Orchestrator.cs:1052` and the consumers can't drift.

Selection becomes one module — `TestHostRegistry.Select(testDir, explicitHost) → ITestHost` —
that both parent and child call, replacing `HostSelect.Auto` plus the seven branch sites. The
parent needs *capability* answers (can this host run cold? what filter args?), so expose those as
properties on the host descriptor rather than re-branching on a string.

## Work plan

1. Extract `IRunSink` and one shared implementation; convert all three sinks to it.
   Independently shippable, no behaviour change. *(smallest first step — do this one alone if
   the rest stalls)*
2. Route the seven remaining PRG sites through `WorkerProtocol.Heartbeat`.
3. Add a `WorkerProtocol` formatter for the RUN line; make `Orchestrator.cs:1052` use it and
   collapse the four parsers to one.
4. Introduce `ITestHost`; implement it in each of the four hosts, leaving their bodies alone.
5. Lift the COVER / RECHECK / RUN loop, watchdog and teardown into `WarmHostLoop`; delete the
   four copies.
6. Replace `HostSelect.Auto` + the seven branch sites with the registry. Decide explicitly what
   an unrecognised `--host` does (see open questions).

## Tests this unlocks

- `WorkerProtocol` round-trip: format → parse for RUN, RES, COVERED, RECHECKED, PRG.
  Pins `UnderRan` and the unused `head[3]`.
- `HostSelect` / registry precedence ladder against a temp dir of touched `.dll` names —
  every branch, no process.
- `WarmHostLoop` driven against a fake `ITestHost`: budget encoding, first-failure bail,
  watchdog arming, teardown ordering.
- The `tunit-direct → mtp` fallback *decision* in isolation, separate from the fallback's effect.

## Risks / open questions

- **The fallback's timing is load-bearing.** `TUnitDirectWorker` falls back *after* the assembly
  is in the default context (`:52` acknowledges this). Moving selection earlier may change which
  context the assembly lands in. Needs an A/B before and after — `ParsecSharp` gave 0/220 verdict
  disagreements between `mtp` and `tunit-direct` previously; that's the check to re-run.
  *Resolved (2026-08-07): selection was NOT moved earlier. `TUnitDirectHost.TryCreateAsync` still
  loads the assembly into the default context and feature-detects at exactly the old point; the
  registry then builds `MtpHost` (isolated ALC) on fallback — byte-for-byte the old ordering.*
- **The silent xUnit catch-all may be deliberate.** Confirm before turning it into a throw —
  a user passing a stale `--host` string would start failing where they previously got a run.
  No ADR exists to say either way.
  *Resolved (2026-08-07): an unknown `--host` now fails fast in the PARENT (`GateHost` via
  `TestHostRegistry.IsKnown`) with a message listing the valid values — chosen over the child-side
  throw because the child dies pre-READY as an opaque "worker failed to start". The child's
  registry switch still throws as a wiring assertion.*
- `VsTestWorker.Run` is `void` (synchronous, adapter-ABI driven). `ITestHost` being async
  everywhere means wrapping it; check that doesn't perturb the VSTest adapter's threading.
- Step 5 is the big one. Steps 1–3 are each worth doing on their own merits and de-risk it.

## Done when

- One `ITestHost` with four implementations; no host references another host.
- The COVER/RUN/RECHECK loop, watchdog and heartbeat exist once.
- The host string is branched on in one module, not seven.
- `Cli.Tests` covers protocol round-trip, selection precedence and the sweep loop without
  spawning a process.
- `tests/Engine.Tests` host fixtures still pass unchanged — they're the regression net for this.
