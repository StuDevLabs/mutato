# Real-world run: SpackleNet (NUnit 4 / MTP) — **streak run 2/4 re-pick, CLEAN first try**

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — its test closure is C#-only, so the failing `FSharp.Core`
> bind the bug required cannot occur. It is a default-settings run, so it can still mis-score
> first-touch mutants in either direction. Both caveats, the exposure rule and the per-document
> verdict: [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are
> unaffected either way.**

Date: 2026-07-15. Target: **[JasonBock/SpackleNet](https://github.com/JasonBock/SpackleNet)**
@ `e128ab3` — "utilities and extension methods to augment .NET development" by Jason Bock. Full clone
at `~/conductor/workspaces/SpackleNet`. Wayfinder [#46 streak](https://github.com/slang25/mutato/issues/46)
**run 2/4**, dimension **NUnit-on-MTP** — the re-pick after `NSubstitute` ([#82](https://github.com/slang25/mutato/issues/82))
tripped on the in-process VSTest host's NUnit failure-path hang, now fixed via
[#83](https://github.com/slang25/mutato/issues/83).

**Outcome: CLEAN — no engine changes, no target modifications, no CLI steering.** mutato built,
instrumented, and ran the suite end-to-end on the first try, auto-selecting the in-process **VSTest
host** for NUnit and routing it through the `AdapterLoadContext` (#77) + the `CancelDeadlocks`
NUnit-bail skip (#83). **The consecutive streak (reset to 0 by the NSubstitute trip) advances to 1/4.**

## Why this run matters: the #83 fix generalises

`NSubstitute` (#82) proved that *any* NUnit target deadlocked the in-process VSTest host: bail-on-first-
failure calls `ITestExecutor.Cancel()` when a covering test fails, and NUnit3TestAdapter **6.x** maps
that to `MasterTestRunner.StopRun` → `WaitForCompletion`, which deadlocks under our serial
`NumberOfTestWorkers=0` config, so every kill degraded to a **watchdog timeout + respawn** (557
respawns / 180s on NSubstitute). #83 fixed it by skipping `exec.Cancel()` for the `NUnit.*` executor
namespace and letting the run finish naturally.

SpackleNet is the **counting first-try validation on a fresh repo**: NUnit3TestAdapter **6.0.1**
(NSubstitute's own fix-validation was on 6.1.0 + the `NUnitMtp` fixture). Result: **0 respawns, 0
hard-kills, 0 timeouts** across 293 mutants — the deadlock is gone on a repo the fix never saw.

## Target profile

- **Library** `src/Spackle/Spackle.csproj` → `AssemblyName = Spackle`, single-target **`net10.0`**,
  `RootNamespace = Spackle`. A grab-bag of extension/utility types: `RandomNumberGeneratorExtensions`
  (statistical/RNG helpers), `Range<T>`, `ActionExtensions`/`FuncExtensions` (Stopwatch-timing wrappers),
  `BigIntegerExtensions`, `IListExtensions`, `ExceptionExtensions`, `DynamicBindingExtensions`.
  `GeneratePackageOnBuild` + `EnablePackageValidation` + `GenerateDocumentationFile` — did not interfere.
- **Tests** `src/Spackle.Tests/Spackle.Tests.csproj` — `EnableNUnitRunner=true` + `OutputType=Exe`
  (MTP-native NUnit), **NUnit 4.4.0** + **NUnit3TestAdapter 6.0.1** (= MTP 2.0) +
  `Microsoft.Testing.Extensions.VSTestBridge`/`.Platform.MSBuild` 2.0.2, targets `net10.0`.
- Repo is **strict**: `Directory.Build.props` sets `AnalysisMode=all`, `TreatWarningsAsErrors=True`,
  `Nullable=enable`, plus `NuGetAudit`/`NuGetAuditMode=all`. CPM via `src/Directory.Packages.props`.
  **`UseArtifactsOutput=true`** → non-standard output layout (`src/artifacts/bin/…` rather than
  per-project `bin/obj`) — a flagged watch-out that **did not brick** mutato's build/path resolution.
- **No CI workflow** (scout note) — health unconfirmed, so baseline was verified by hand first:
  `dotnet run` on `Spackle.Tests` → **296 tests, all green, ~941 ms** (net10 MTP, NUnit adapter 6.0.0).
- SDK: `11.0.100-preview.5` installed (no `global.json` pin); net10.0 target builds clean under it.

## What happened

1. **Full clone**, plain `dotnet run` baseline → 296/296 green.
2. **Auto-TF picked `net10.0`** (lib single-targets net10.0; test references it unpinned) — correct,
   no `--tf` needed. `UseArtifactsOutput`'s relocated output path did not confuse obj-path resolution.
3. **Single-pass build**: `Spackle.Tests.csproj (net10.0)` + instrumented `Spackle.dll (net10.0)` via
   csc-mutato, ~4.2s. Strict analyzers + `TreatWarningsAsErrors` demoted at the MSBuild layer as usual
   (`AnalyzerStrict` machinery from Dekaf); build clean, no reverts, no baseline errors.
4. **Host auto-selected `vstest`** — correct (NUnit is neither xUnit v3 native nor a bindable MTP
   shim). In-process `NUnit3.TestAdapter.dll`, serial execution, through the #77 `AdapterLoadContext`.
5. **Baseline green (296 tests)**, then the mutation pass ran to completion with **zero respawns**.

## Results

```
host: vstest — in-process VSTest adapter (NUnit3.TestAdapter.dll), serial execution
mutato: 293 mutants (293 source-mapped) — 292 warm, 1 cold(.cctor), 11 workers
baseline green (296 tests)
mutants   : 293   killed ~167-170 (timeout: 0 coop + 0 hard-kill)   survived ~115-118   no-coverage 8
score     : ~59% (covered)
workers   : 11 (0 respawn),  warm @ ~100 ms/mutant,  cold 1
phases    : build ~5.5s · coverage ~1.3s · warm ~3.1s · cold +0.0s (overlapped) · total ~10s
```

No reverts, no false-kills, no baseline errors, no `BUILD FAILED`. **~10s wall, ~34 ms/mutant.**

### Score wobble is target-owned, not mutato friction

Two back-to-back runs scored **58.6%** (167 killed) and **59.6%** (170 killed) — a ~1% / ~3-mutant
swing, entirely within `RandomNumberGeneratorExtensions`. Those tests exercise **real, unseeded
RNG**, so a boundary/arithmetic mutant is killed only when the random draw happens to cross the
mutated boundary — genuinely nondeterministic *test* outcomes under mutation. The **baseline is green
both times** (296/296); this is the target's own suite design, not engine flakiness, and mutato
reports each mutant's status cleanly. Per the map's streak rules ("flaky … owned by the target's own
suite … provided mutato reports them comprehensibly"), this is **streak-neutral**.

### Per-file breakdown (one representative run, 293 mutants)

| file | mutants | killed | survived | no-cov | covered% |
|---|--:|--:|--:|--:|--:|
| RandomNumberGeneratorExtensions.cs | 64 | 44 | 17 | 3 | 72.1 |
| ActionExtensions.cs | 51 | 15 | 36 | 0 | 29.4 |
| FuncExtensions.cs | 34 | 10 | 24 | 0 | 29.4 |
| IListExtensions.cs | 32 | 25 | 7 | 0 | 78.1 |
| Range.cs | 30 | 25 | 5 | 0 | 83.3 |
| BigIntegerExtensions.cs | 24 | 9 | 15 | 0 | 37.5 |
| ExceptionExtensions.cs | 24 | 19 | 5 | 0 | 79.2 |
| DynamicBindingExtensions.cs | 14 | 7 | 4 | 3 | 63.6 |
| StringExtensions.cs | 9 | 8 | 1 | 0 | 88.9 |
| others (6 files) | 11 | 5 | 4 | 2 | — |

Survivors are all **genuine test gaps**, not engine noise:
- **`ActionExtensions`/`FuncExtensions` (29% each)** — these wrap a `Stopwatch`; tests call the wrapped
  delegate but never assert on elapsed timing, so `watch.Stop()` removals and timing arithmetic survive.
- **`BigIntegerExtensions` (37%)** — arithmetic/boundary mutants under-tested.
- **`RandomNumberGeneratorExtensions`** — the wobbling boundary/arithmetic mutants above (`< → <=`,
  `+ → -`, empty exception messages), plus 3 no-coverage.

## Verdict

**CLEAN first-try run — streak 1/4.** Zero mutato-introduced friction: no engine changes, no target
modifications, no `--tf`/`--filter`/`--host` steering (all auto-detection correct). The run's value is
twofold: (1) it **confirms the #83 NUnit `Cancel()`-bail deadlock fix generalises** to a fresh repo on
NUnit3TestAdapter 6.0.1 — 0 respawns where NSubstitute had 557; (2) it clears the **NUnit-on-MTP**
dimension. The ~59% score reflects SpackleNet's own suite (timing/RNG helpers left partly unasserted),
not the engine. Next: streak run 3/4 — the ASP.NET Core integration dimension (`alba`).
