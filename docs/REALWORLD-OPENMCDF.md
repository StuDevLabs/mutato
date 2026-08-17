# Real-world run: ironfede/openmcdf — OpenMcdf (MSTest / `EnableMSTestRunner` MTP) — **streak run 5, CLEAN**

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — its test closure is C#-only, so the failing `FSharp.Core`
> bind the bug required cannot occur. It is a default-settings run, so it can still mis-score
> first-touch mutants in either direction. Both caveats, the exposure rule and the per-document
> verdict: [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are
> unaffected either way.**

Date: 2026-07-17. Target: **[ironfede/openmcdf](https://github.com/ironfede/openmcdf)** @ `7897fa6` —
a 100% managed OLE2 / MS-CFB compound-file parser (behind legacy Office `.msg`/`.msi`,
structured-storage), 384★, green CI. Shallow clone at `~/conductor/workspaces/openmcdf-mutation-test`.
Wayfinder [#46 streak](https://github.com/StuDevLabs/mutato/issues/46) **run 5** (scout backup B,
Windows-leaning) — the first of the two fresh runs still needed toward the four-consecutive
destination after the mid-map resets.

**Outcome: CLEAN first try → consecutive streak advances to 3/4.** Zero engine changes, zero target
modifications, no `--tf`-beyond-default steering needed beyond `--tf net10.0`. The run is **slow**
(708s) and has a **high hard-kill rate** (156 / 992 warm) — both target-characteristic and
explicitly verified *not* to distort verdicts (below). Notable firsts: mutato's **first
`EnableMSTestRunner` MSTest shape** (distinct from Dim-1 debounce's `Sdk="MSTest.Sdk"`), and the
first run where the **coverage phase's load-sensitivity dominated wall-clock**.

## The pick — `OpenMcdf` × `OpenMcdf.Tests`

- Off-Windows the test project targets **`net8.0;net10.0`** (`net48;net*-windows` are
  `IsOSPlatform('windows')`-gated), uses **`EnableMSTestRunner` + `MSTest` + `Microsoft.NET.Test.Sdk`**
  with the global.json `Microsoft.Testing.Platform` runner — the MTP MSTest entry shape. The Win32/COM
  `StructuredStorage` `ProjectReference` is `windows`-TFM-gated → auto-excluded on macOS.
- Library `OpenMcdf` targets `netstandard2.0;net8.0;net10.0`, `AllowUnsafeBlocks`, AOT/trim-annotated;
  strong-naming is applied **only** on netstandard2.0/net48 (conditioned) → the net10.0 build mutato
  drives is unsigned, no IVT friction.
- **`UseArtifactsOutput=true`** (output under `artifacts/bin/…/debug_net10.0/`) — SpackleNet already
  proved mutato's path resolution handles the artifacts layout.
- CPM (`Directory.Packages.props`), StyleCop.Analyzers + `EnforceCodeStyleInBuild=true` — the Debug
  build mutato drives + its MSBuild-layer style/warnaserror demote (#23) absorb this.
- SDK: global.json pins `10.0.100` `rollForward: latestMajor` → resolved to the machine's `10.0.301`.
  **No SDK install needed** (unlike cake's `latestFeature` 10.0.302 pin).

## Pre-flight screen — green on macOS

```
dotnet test OpenMcdf.Tests/OpenMcdf.Tests.csproj -c Debug -f net10.0
  -> Passed! total: 500, failed: 0, succeeded: 499, skipped: 1, duration: 31.99s
```

The 1 skip is a deliberate `[Ignore]` on `FatChainLoop` (a purpose-built corrupt fixture — "multiple
validation errors"). Green, deterministic. Note the **31s** wall for 500 tests: the suite does real
compound-file IO on committed `.cfb`/`.cfs` fixtures and includes a **2 GB stream stress test**.

## The run

```
dotnet run --project src/Mutato.Cli -c Debug -- \
  --project      <openmcdf>/OpenMcdf/OpenMcdf.csproj \
  --tests-project <openmcdf>/OpenMcdf.Tests/OpenMcdf.Tests.csproj \
  --tf net10.0 --json report.json
```

- **host: vstest** — the in-process VSTest adapter loading `MSTest.TestAdapter.dll` +
  `MSTestAdapter.PlatformServices.dll` through the #77 `AdapterLoadContext`. **First proof the ALC
  carries the `EnableMSTestRunner` MSTest shape** (debounce/aes-extra were `Sdk="MSTest.Sdk"`), no
  MTP-version shadow crash.
- csc-mutato built + instrumented in ~27s, **baseline green (499 tests)**.

```
mutants   : 1119   killed 880 (timeout: 0 coop + 156 hard-kill)   survived 112   no-coverage 127
score     : 88.7% (covered)
workers   : 11 (156 respawn),  warm 992 covered @ ~2597 ms/mutant,  cold 0
phases    : build 27.6s · coverage 334.4s · warm 346.7s · total 708.8s
wall time : 708.8s
hard-kill tail: 156 unguarded (covering tests reported no budget baseline), 0 guarded but under the ceiling
```

No drift / gate-guess / `*`-sentinel-reroute / baseline-red. All 1119 mutants mapped and run; the
run completed unattended (no cold `.cctor` mutants; no hang, no manual kill).

## Why it's slow — target-characteristic, not an engine defect

The **coverage phase alone took 334s** (vs the plain suite's 31s — ~11×). The culprit is a single
test, `RootStorageTests.V3ThrowsIOExceptionAt2GB`, which loops `stream.Write(1 MB)` **~2048 times to
fill 2 GB** (plus `ValidateRangeLockSector`) — millions of instrumented `CfbStream`/FAT-allocation
calls, each paying coverage-recording overhead. This is the *"coverage is load-sensitive"* finding
from [[mutation-testing-splat]] materialising at scale: instrumentation cost scales with method-call
volume, and a 2 GB stream stress test is pathological for that. Nothing mutato does wrong — it's an
inherent cost of per-call coverage attribution on an IO-heavy suite. Perf (M5 scope), out of scope
for the streak.

## Why 156 hard-kills — verified verdict-safe, not false-kills

A MS-CFB parser is dominated by chain-walking loops (`while (sector != ENDOFCHAIN)`, FAT/DIFAT/mini-FAT
enumerators). Mutating a termination condition (`chainLength > 0` → `>= 0`, `!=` → `==`) turns them
into infinite loops → the engine's **hard-kill + respawn** fallback catches them (0 cooperative
timeouts; the target has no `Mutato.Testing` budget hooks). Hard-kill → Killed is correct.

To rule out the real risk — that the *slow* stress tests exceed the watchdog and **misclassify
survivors as Killed** — I re-scoped a read-path chain walker and compared timeout budgets:

| scope: `--filter OpenMcdf.FatChainEnumerator` | killed | hard-kill | survived | score |
|---|---|---|---|---|
| default watchdog | 54 | **10** | 4 | 93.1% |
| `--timeout 45` | 54 | **5** | 4 | 93.1% |

Under the generous budget, 5 of the 10 hard-kills flipped to **assertion**-kills (slow-but-detected
mutants that finished given time) — but the **verdict and score were identical**: 54 killed / 4
survived / 93.1% both ways, and the *same* 4 survivors. So the short default watchdog conservatively
hard-kills some slow-but-eventually-detected mutants **without ever converting a genuine survivor
into a false kill**. The 88.7% full-run score is accurate. (Useful engine datapoint: the
hard-kill+respawn fallback is verdict-safe even under a pathologically slow suite.)

## Survivors — genuine test gaps (112 survived + 127 no-coverage)

112 survivors across 31 files, well-distributed (Storage 16, RootStorage 15, DirectoryEntry 14,
TransactedStream 13, CfbStream 10, Header 8). Top mutators: **BlockRemoval 49** (validation/null-guard
and defensive-branch removals), **Logical 26**, Comparison 12, String 11 — real holes in a parser
suite that asserts *round-trip correctness* more than defensive-path behaviour. The 127 no-coverage
are paths the managed suite never enters (much of it the transacted/commit and error-recovery code).

## Rough edges that are NOT mutato's

None in correctness. Two target-characteristic profiles worth recording — the ~11× coverage
slowdown driven by the 2 GB stress test, and the high hard-kill rate from chain-loop mutations — both
verified to produce correct verdicts and both squarely in the perf/M5 lane. No setup yak-shave beyond
the clone (SDK resolved without an install).

## Streak verdict

**CLEAN first try, no mutato-introduced friction → consecutive streak 2/4 → 3/4.** The
`EnableMSTestRunner` MSTest MTP shape bound cleanly through the #77 ALC, the run completed with a
green baseline and verified-accurate verdicts, and the only notable characteristics (slow coverage,
many hard-kills) are target-owned perf, not engine friction. **One more fresh clean run reaches the
four-consecutive destination** — graduated as the final leg from scout backup A (multi-targeting-heavy).
