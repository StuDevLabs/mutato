# Real-world run: SpackleNet (NUnit 4 / MTP) — **streak run 2/4 re-pick, CLEAN first try**

> **Re-measured 2026-10-30 — see [the section at the end](#re-measured-2026-10-30).** The ~59%
> below was low: the 15 `BigIntegerExtensions` survivors were false, from NUnit coverage being
> credited to the wrong test. Current main scores **69.5–70.2%** on the same commit.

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

## Re-measured 2026-10-30

The numbers above were taken with NUnit coverage credited to the wrong test. NUnit reports
test start and end through an asynchronous event pump, so the VSTest host's "current test" lagged
the code that was running. [#443](https://github.com/StuDevLabs/mutato/pull/443) fixed it by
setting `RunConfiguration/CollectDataForEachTestSeparately`. That switch makes NUnit3TestAdapter
deliver events synchronously. This section re-runs the same commit (`e128ab3`) on current main and
keeps the July figures above as they were.

**Setup.** Release build of mutato at `0f839a6` (main). `-w 4` rather than the 11 workers the July
run got: the box was shared, so wall times are not comparable to the July `~10s` directly. The
July engine (`cc9acf8`, the commit that wrote this document) was rebuilt and run on the same box
at the same `-w 4`, and that run is the like-for-like baseline. A third build is main with only
#443's runsettings line removed. It shows what #443 alone changes.

| engine (`-w 4`, same tree) | mutants | killed | survived | no-cov | score | cold runs | wall |
|---|--:|--:|--:|--:|--:|--:|--:|
| July, as recorded above (11 workers) | 293 | 167–170 | 115–118 | 8 | 58.6–59.6% | 1 | ~10s |
| July engine `cc9acf8`, re-run here | 293 | 181 | 104 | 8 | 63.5% | 1 | 16.7s |
| main without #443 | 309 | 209 | 93 | 7 | 69.2% | 104 | **79.3s** |
| **main, run 1** | **309** | **210** | **92** | **7** | **69.5%** | **1** | **19.4s** |
| **main, run 2** | **309** | **212** | **90** | **7** | **70.2%** | **1** | **15.2s** |

Reports: [main run 1](https://stu-devbox.mongoose-escalator.ts.net/2026-10-30-1356-spacklenet-remeasure-main.html) ·
[July engine](https://stu-devbox.mongoose-escalator.ts.net/2026-10-30-1356-spacklenet-remeasure-jul15-engine.html)
(tailnet only).

**Noise.** The two main runs differ on 2 mutants, both in `RandomNumberGeneratorExtensions.cs`.
That is the unseeded-RNG wobble described above, and it is still the only noise.

**Mutant count, 293 → 309.** This comes from operator changes since July: 27 sites are new and 11
are gone. It moves no verdict on a shared site.

### What changed, and why

On shared sites, every flip except the RNG wobble is Survived → Killed, and they sit in two files:
10 in `BigIntegerExtensions.cs` and 1 in `Range.cs` (`Contains` line 69, `&& → ||`). The rest of the
file-level change is new operator sites. Most of those are in `Range.cs` and `StringExtensions.cs`,
and they are mostly killed.

| file | July engine (k / s) | main (k / s) |
|---|--:|--:|
| `BigIntegerExtensions.cs` | 9 / 15 | **23 / 0** |
| `Range.cs` | 25 / 5 | 30 / 4 |

**The `BigIntegerExtensions` survivors were false.** Ten of July's 15 are the same site now
Killed. The other five sit on sites the operator set has since reshaped, and every mutant in the
file is now Killed. Take `ToString` line 34, `leftDigitCount < 0 → <= 0`.
The suite has 13 `[TestCase]` rows of `BigInteger.Parse(value).ToString(l, r)` asserting the exact
string, plus three `Throws.TypeOf<…>` tests. Any boundary flip breaks one of them. Under the July
engine the mutant's coverage was:

- three of the 13 rows, none of them a row that kills it (only `leftDigitCount = 0` does);
- `*`, meaning "hit outside any test", which is what a hit landing between a late END and the next
  START looks like.

The warm lane reran those three, and the mutant survived. On main the same mutant is covered by
all 13 rows and is Killed. Every one of the 23 is genuinely killable: exception
messages are not mutated here, and the three String mutants are the `""` arms of the ternaries,
which the exact-match rows pin.

**Two fixes did this, not one.**

1. [#124](https://github.com/StuDevLabs/mutato/pull/124) (2026-07-17, two days after this document)
   reroutes `*`-covered mutants to cold full-suite runs. That turned most of the false survivors
   into kills, but at a price. With #443 removed, 103 mutants are "covered outside any test
   context" and the run takes **79s instead of 15–19s**. That is the "about 10× slower" the #443
   PR measured.
2. #443 removes the cause. No mutant is covered outside a test, so nothing goes cold, and the wall
   drops back to the July engine's. It also kills two mutants that #124 could not reach, because
   their coverage was credited to a wrong *test* rather than to `*`:
   - `BigIntegerExtensions.cs:44` `rightDigitCount == 0 → != 0`: 2 covering tests → 3.
   - `:60` `"" → "Mutato mutato mutato!"`: 1 covering test → 2.

**No regressions.** Between the July engine and main, no shared mutant goes Killed → Survived
except the RNG wobble.

**#442 and #450 do nothing to the verdicts here.** SpackleNet has no Verify, so #442's quirk does
not apply. #450's default-on recheck runs and reports *"suite is idempotent in-process, no
first-touch-only mutants"*. The one #450 effect you can see is the exit code: a completed run
with survivors now exits 0, where the July engine exits 2.

**Revised reading of the verdict above.** The CLEAN first-try verdict and the #83 deadlock
finding stand. *"Survivors are all genuine test gaps"* did not hold for `BigIntegerExtensions`.
The 37.5% there was an engine artefact, and the file is fully killed. The `ActionExtensions` /
`FuncExtensions` timing-wrapper survivors are unchanged and still genuine. Note that the July
engine re-run gives `FuncExtensions` 17 / 17, not the 10 / 24 recorded above. Misattribution was
a race, so the old engine did not even give the same wrong answer twice.
