# Real-world run: dotnet-debounce (MSTest.Sdk / MTP) — **streak run 1/4, CLEAN first try**

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — its test closure is C#-only, so the failing `FSharp.Core`
> bind the bug required cannot occur. It is a default-settings run, so it can still mis-score
> first-touch mutants in either direction. Both caveats, the exposure rule and the per-document
> verdict: [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are
> unaffected either way.**

Date: 2026-07-15. Target: **[dorssel/dotnet-debounce](https://github.com/dorssel/dotnet-debounce)**
@ `aaa768a` — "Coalesces, debounces, serializes, and throttles incoming concurrent events" by Frans
van Dorsselaer. Full clone at `~/conductor/workspaces/dotnet-debounce`. Wayfinder **#46 streak run
1/4**, dimension **MSTest-native on MTP** — the re-pick after `dotnet-aes-extra` (#70) tripped and was
fixed via [#77](https://github.com/slang25/mutato/issues/77).

**Outcome: CLEAN — no engine changes, no target modifications.** mutato built, instrumented, and ran
the suite end-to-end on the first try, auto-selecting the in-process **VSTest host** for MSTest and
routing it through the private `AdapterLoadContext` shipped in #77. **Streak advances to 1/4.**

## Target profile

- **Library** `Debounce/Debounce.csproj` → `AssemblyName = Dorssel.Utilities.Debounce`, multi-targets
  **`netstandard2.0;net8.0`** (`RootNamespace = Dorssel.Utilities`, strong-named). netstandard2.0 leg
  pulls `Microsoft.Bcl.TimeProvider`. Core types: `Debouncer`, `DebouncerBase` (timer/`TimeProvider`
  reschedule + throttle logic, internal `_Benchmark` counters, `Debug.Assert` invariants).
- **Tests** `UnitTests/UnitTests.csproj` — `Sdk="MSTest.Sdk"` **4.3.2**, targets **`net10.0`**
  (`$(MainTargetFramework)`). Uses `Microsoft.Extensions.TimeProvider.Testing` (`FakeTimeProvider`),
  so timing/throttle tests run on virtual time — the scout pool's "minor flake risk under load"
  watch-out did **not** materialise. The `ProjectReference` to Debounce is **unpinned**, so it
  consumes the library's default (max) TFM `net8.0`.
- `global.json` pins SDK **`10.0.301`** (`allowPrerelease:false`, `rollForward:disable`),
  `msbuild-sdks` MSTest.Sdk **4.3.2** + Microsoft.Build.NoTargets, `"test": { "runner":
  "Microsoft.Testing.Platform" }`. Very strict repo (same house style as aes-extra):
  `TreatWarningsAsErrors`, `WarningLevel=9999`, `AnalysisLevel=latest-all`, `EnforceCodeStyleInBuild`,
  `CheckForOverflowUnderflow` (Debug), CPM + transitive pinning + lock files, `GitVersion.MsBuild`.
- Baseline is healthy: `dotnet run` on `UnitTests` → **276 tests, all green, ~105 ms** (net10 MTP).

## What happened

1. **Full clone** (not `--depth 1`) because `GitVersion.MsBuild` is wired in — target-side yak-shaving,
   allowed and streak-neutral. `Directory.Build.props` sets `GitVersion_AllowShallowEnabled` anyway.
2. **Auto-TF picked `net8.0`** (the library's max TFM) and this time it was **correct**: `UnitTests`
   references Debounce with no `AdditionalProperties="TargetFramework=…"` pin, so the test consumes the
   `net8.0` build directly. No `--tf` steering needed — the aes-extra secondary rough edge (auto-TF vs
   a TFM-pinned `ProjectReference`, split to [#78](https://github.com/slang25/mutato/issues/78)) does
   **not** recur here because nothing pins the reference. Clean single-pass build:
   `UnitTests.csproj (net10.0)` + instrumented `Dorssel.Utilities.Debounce.dll (net8.0)` via csc-mutato.
3. **Host auto-selected `vstest`** — correct: MSTest is neither xUnit v3 native nor a bindable MTP
   shim. The in-process VSTest adapter (`MSTest.TestAdapter.dll`, `MSTestAdapter.PlatformServices.dll`,
   serial execution) discovered and ran cleanly. `MSTest.Sdk 4.3.2` ships **MTP 2.3.2**, ≠ mutato's
   pinned **2.3.1** — the exact shadow that crashed on aes-extra — and it **did not crash**: the #77
   `AdapterLoadContext` binds the target's Platform at its own version in a private context, leaving
   mutato's 2.3.1 untouched in Default. This is the first fresh-repo confirmation the fix generalises.
4. **Baseline green (276 tests)**, then the mutation pass ran to completion.

## Results

```
host: vstest — in-process VSTest adapter (serial execution)
mutato: 95 mutants (95 source-mapped) — 95 warm, 0 cold(.cctor), 11 workers
baseline green (276 tests)
mutants   : 95   killed 76 (timeout: 0 coop + 1 hard-kill)   survived 19   no-coverage 0
score     : 80.0% (covered)
phases    : build 6.2s · coverage 0.2s · warm 2.1s · total 8.6s   (~43 ms/mutant)
```

No reverts, no false-kills, no baseline errors — the engine's build/instrument path handled a strict
CPM/analyzer/lock-file MSTest repo with zero accommodation. The single hard-kill is a real hang→kill
(a mutated timer/reschedule path looping under virtual time; caught by the outer timeout+respawn, the
normal mechanism — not friction).

### Survivors (19) — all genuine test gaps, engine-correct

| Category | Examples | Why they survive |
|---|---|---|
| `Debug.Assert` block-removals | `DebouncerBase.cs:69/70/135` (`Debug.Assert(left >= 0)` etc.) | asserts are no-ops in Release-shaped observation; not exercised as behaviour |
| internal `_Benchmark.*` counters | `:81 ++TimerEvents→--`, `:119 TriggersReported +=→-=`, `:120/139/230` | diagnostic counters, never asserted by the suite |
| exception-message strings | `Debouncer.cs:94` `InvalidOperationException("…")→("")` | tests assert the throw/type, not the message text |
| boundary guards | `Debouncer.cs:75 >=→>`, `DebouncerBase.cs:176 >=0→>0 / <0` | off-by-one edges around count/limit not pinned by a test |
| dispose-path removals | `:403 Timer.Dispose()`, `:419 Dispose(true)→(false)`, `:420 GC.SuppressFinalize`, `:258 ThrowIfDisposed`, `:284/289 LockedReset/LockedReschedule` | dispose/finalize semantics not observed by assertions |

These are the same crypto/utility-typical survivor shapes seen across prior runs — defensive
asserts, internal instrumentation, and dispose bookkeeping — i.e. test-gap signal, not noise.

## Streak bookkeeping

- **Streak: 1/4.** Fresh repo, MSTest-native/MTP dimension, clean first try — zero mutato-introduced
  friction. Only documented/auto behaviour was used (auto-TF, auto host-select); no `--tf`/`--filter`
  steering was even required.
- **Same author as the tripped run (dorssel).** Different repo, different domain (debounce/throttle
  vs AES crypto), fresh to mutato, and the scout pool's sanctioned MSTest re-pick — it counts. If a
  more mainstream MSTest datapoint is wanted later, `microsoft/PowerApps-Tooling` (`--tf net10.0`)
  remains in the pool.
- **Next: streak run 2/4** graduates now — dimension **NUnit-on-MTP** (lead `NSubstitute`), one repo
  per the map's one-at-a-time rule.
