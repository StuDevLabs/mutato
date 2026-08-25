# Real-world run: FusionCache (xunit.v3 4.0.0 / MTP, options-and-builder-shaped C#) — **corpus adoption, two engine trips**

> ℹ️ **Reading the kill percentage below:** this run **cannot** carry the rerun drift — it postdates
> the fix ([PR #311](https://github.com/StuDevLabs/mutato/pull/311), [PR #318](https://github.com/StuDevLabs/mutato/pull/318))
> and its test closure is C#-only. Two caveats of its own replace it, and both matter more:
> **(1)** the suite scoped here is **one test class of 1566 tests**, so *the percentage is not a
> verdict on FusionCache's test suite* — it is a verdict on what `DependencyInjectionTests` alone
> pins; **(2)** the score is **not deterministic** across runs of identical code — three runs read
> 27.5 / 27.4 / 28.2. See [Reproducibility](#reproducibility-the-noise-floor-for-a-diff) — a later
> diff smaller than ~1 point is inside this target's own noise. Both caveats and the exposure rule:
> [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are unaffected by
> either** — those are stable at 2525 across all three runs.

Date: 2026-08-25. Target: **[ZiggyCreatures/FusionCache](https://github.com/ZiggyCreatures/FusionCache)**
@ `cfe6339` — "an easy to use, fast and robust hybrid cache with advanced resiliency features",
2.1k★, active, CI green. Clone at `~/repos/fusioncache`. Wayfinder
[Adopt FusionCache as a corpus target](https://github.com/StuDevLabs/mutato/issues/355) on map
[the emission blind spot](https://github.com/StuDevLabs/mutato/issues/353).

**Outcome: adopted, at a scoped invocation, and it tripped the engine twice on the way.** The
pure-default invocation produced a **fabricated 100%** off a suite that never ran
([#363](https://github.com/StuDevLabs/mutato/issues/363) — the in-process xUnit v3 host finds
nothing on xunit.v3 4.x; [#362](https://github.com/StuDevLabs/mutato/issues/362) — a zero-test
baseline is treated as green). Neither is FusionCache's fault, and both were invisible until a
4.x suite entered the corpus.

## Why this target

Not a streak pick — a **provenance** pick. [#343](https://github.com/StuDevLabs/mutato/issues/343)
found the emission blind spot on this repo's `FusionCacheOptions.cs`, and map
[#353](https://github.com/StuDevLabs/mutato/issues/353) needs a scored baseline its prototype
tickets can diff a new operator against. The corpus's ~25 existing targets are library and
algorithm code (Polly, Shouldly, ZLinq, SuperLinq, lunr-core, PolyType) — self-selected away from
options/config/DTO/clone shapes. FusionCache is the first target with a lot of that shape in it,
and it is the first on **xunit.v3 4.x**, which is how both engine trips surfaced.

- **Library** `src/ZiggyCreatures.FusionCache/ZiggyCreatures.FusionCache.csproj` — multi-TF
  `netstandard2.0;net8.0;net9.0`, **99 files / 19,646 lines**, `Microsoft.Extensions.Caching.Memory`,
  `InternalsVisibleTo` grant to the test project, `TreatWarningsAsErrors=true` at the
  `Directory.Build.props` level, `EnforceCodeStyleInBuild` + `AnalysisLevel latest`. csc-mutato
  passed all of it through cleanly (auto-TF picked **net9.0**, matching the test assembly).
- **Tests** `tests/ZiggyCreatures.FusionCache.Tests` — **xunit.v3 4.0.0** +
  `xunit.runner.visualstudio` 4.0.0 + `Microsoft.NET.Test.Sdk` 18.9.0 on net9.0, `OutputType=Exe`
  (MTP). 1566 tests. Redis-dependent paths degrade to in-memory, so its own CI runs the whole suite
  on `ubuntu-latest` with no service containers.

## Platform: this run is **Linux**, not macOS

Every prior corpus run in this repo was screened and scored on macOS. This one was done on an
Ubuntu 26.04 devbox (16 CPUs, 27 GB), because that is where the ticket was worked. Recorded rather
than smoothed over — it makes the wall-clock figures and the `-w 15` lane count non-comparable with
the macOS rows in isolation. It is a *small* deviation for this particular target: FusionCache's own
CI is `ubuntu-latest`, so Linux is the platform this suite is actually green on.

Environment the box needed first, none of it FusionCache's doing: SDK **10.0.400** side-by-side in
`~/.dotnet` (the repo's `global.json` pins `10.0.400`/`latestFeature` and the box had only
10.0.111, so mutato itself would not build), plus the **.NET 9 runtimes** (the test project is
net9.0). Also worth knowing for any Linux run: `dotnet test` is refused outright by the .NET 10 SDK
for an MTP-based suite —

```
error : Testing with VSTest target is no longer supported by Microsoft.Testing.Platform on
.NET 10 SDK and later. If you use dotnet test, you should opt-in to the new dotnet test experience.
```

— so the screen was run through the built test exe directly, as the
[Swashbuckle run](REALWORLD-SWASHBUCKLE.md) did.

## Pre-flight screen — the full suite does **not** hold still

Standing rule: a full plain Debug run of the target's own suite, green, before mutato is run at all.
Two runs, back to back, through the test exe:

| run | result | wall |
|---|---|---|
| 1 | **1565 / 1566** — `L1L2Tests.CanHandleEagerRefresh(serializerType: ServiceStackJson)` failed | 852.7s |
| 2 | **1565 / 1566** — `L1Tests.CanHandleEagerRefreshWithTags` failed | 852.4s |

**One failure per run, and a different test each time.** Both are the same idiom — eager refresh
raced against a fixed sleep (`L1L2Tests_Sync.cs:586` is `Assert.True(v4 > v3)` after
`Thread.Sleep(500)` waiting on a background refresh factory). Run the family in isolation and it is
green: `-class` on the failing class returns **6/6 in 19s**. So the failures are load-dependent
flakes in a timing-sensitive family, target-owned, and not deterministic enough to exclude by name.

This disqualifies the **full-suite** scope, and for a sharper reason than slowness: mutato's
baseline gate would rightly refuse the red baseline, and a suite that flakes once per 14-minute pass
would flake inside the scored phase too, where it fabricates verdicts rather than announcing itself.
Unlike [Ocelot](REALWORLD-CARTER.md#why-ocelot-the-scouted-dim-3-backup-was-disqualified-first) —
whose 359-test acceptance suite had no credible `--test-class` carve-out and which was therefore
dropped entirely — FusionCache's suite is cleanly class-structured, so a scope exists.

## The scope that worked

**Whole library × `FusionCacheTests.DependencyInjectionTests`.** 47 tests, and it is the class that
exercises the options/builder surface this map is about — the same scope
[#343](https://github.com/StuDevLabs/mutato/issues/343) measured, so the two are directly
comparable. Screened three times:

```
./ZiggyCreatures.FusionCache.Tests -class "FusionCacheTests.DependencyInjectionTests"
  -> Total: 47, Errors: 0, Failed: 0, Skipped: 0, Not Run: 0, Time: 0.232s / 0.224s / 0.226s
```

Green, deterministic, 0.23s. Note what is *not* scoped: the mutants are emitted across the **whole
library** (2525 of them), and the 47 tests cover 531 of those. The other 1994 are honestly reported
`no-coverage` and excluded from the score, which is the point — the scope narrows the *suite*, not
the emission, so the emission figures below characterise the whole library.

## What tripped, twice

**Trip 1 — [#363](https://github.com/StuDevLabs/mutato/issues/363): the in-process xUnit v3 host
discovers nothing on xunit.v3 4.x.** mutato pins xunit.v3 **3.2.2**; this suite deploys **4.0.0**.
`TestHosts.Resolve` routes on the presence of `xunit.v3.core.dll`, which 4.x also deploys, so the
default path is the broken one. Not the class filter — with no filter at all it still finds nothing:

| invocation | baseline |
|---|---|
| `--host xunit --test-class …` | `baseline green (0 tests)` |
| `--host xunit` (no filter) | `baseline green (0 tests)` |
| `--host mtp --test-class …` | `baseline green (47 tests)` ✅ |

**Trip 2 — [#362](https://github.com/StuDevLabs/mutato/issues/362): a zero-test baseline is green,
and the run scores it.** The pure-default invocation did not fail. It printed:

```
  baseline green (0 tests)
  score     100.0% covered · nice and tight
  mutants   ✓ killed 51 · ✗ survived 0 · ○ no-cover 2474
```

and exited **0**. The 51 "kills" are cold `.cctor` one-shots scored off a process that exited
non-zero because the host rejected its own arguments. The gate at `Orchestrator.cs:148` tests only
`baseline.Failed != 0`, so `Passed == 0 && Failed == 0` sails through. Trip 1 is one version skew
and will be fixed; **trip 2 is what let it reach a published number**, and it is the one worth
fixing first.

Consequence for this document and for the map: **`--host mtp` is not steering here, it is
mandatory** until #363 lands.

## The run

```
mutato --project       <fusioncache>/src/ZiggyCreatures.FusionCache/ZiggyCreatures.FusionCache.csproj \
       --tests-project <fusioncache>/tests/ZiggyCreatures.FusionCache.Tests/ZiggyCreatures.FusionCache.Tests.csproj \
       --test-class    FusionCacheTests.DependencyInjectionTests \
       --host          mtp
```

```
mutato    : 2525 mutants (2525 source-mapped) in all types — 2474 warm, 51 cold(.cctor), 15 workers
baseline  : green (47 tests)
budget    : + 7.74 ms/test of dispatch (coverage pass: 560 ms wall over 47 measured cases)

score     : 27.5% covered
mutants   : killed 146 (1 by timeout) · survived 385 · no-coverage 1994
phases    : build 3.3s · coverage 0.6s · warm 9.1s · cold 0.0s (overlapped)
wall      : 13.0s
workers   : 15 warm lanes · 1 respawn · 480 warm mutants @ ~269 ms · 51 cold
hangs     : 1 hard-killed (no budget baseline from covering tests)
```

First build (instrument + build the test project single-pass) was **24.1s**; 3.3s incremental
thereafter. No IVT/signing brick, no analyzer friction, `TreatWarningsAsErrors` demoted at the
MSBuild layer as usual. All 2525 catalogued mutants were source-mapped.

The **1 hard-kill** recurs in every run: one mutant whose covering tests reported no budget baseline,
so it had no budget to be judged against and hit the ceiling. Not investigated here; flagged because
it is stable, not incidental.

## Reproducibility: the noise floor for a diff

Three consecutive runs of byte-identical code, same scope, same host:

| run | score | killed | survived | no-coverage | covered | wall |
|---|---:|---:|---:|---:|---:|---:|
| 1 | 27.5% | 146 | 385 | 1994 | 531 | 13.0s |
| 2 | 27.4% | 146 | 387 | 1992 | 533 | 12.9s |
| 3 | 28.2% | 150 | 381 | 1994 | 531 | 12.5s |

**Mutant count is rock stable (2525); the covered set and the score are not.** The spread is 0.8
points, and which mutants land in the covered set moves between runs — coverage attribution on a
15-lane warm pass is timing-dependent. This is the number a later ticket needs: **a diff under ~1
point on this target proves nothing.** For the prototype tickets on map #353, that means judging a
new operator by the *survivors it adds and their shape*, not by the score delta.

## What the emission looks like — the map's own question, measured

The scope narrows the suite, not the emission, so these figures describe the whole 19,646-line
library.

| | |
|---|---:|
| files | 99 |
| lines | 19,646 |
| **mutants** | **2525** |
| density | **1 per 7.8 lines** |
| files emitting ≥1 mutant | 53 |
| files emitting **zero** | **46** (2,421 lines, 12% of the library) |

Density overall is healthy — 1 per 7.8 lines is the C# band (Shouldly runs 1 per 6.7). The zero-mutant
files are mostly legitimate: `IFusionCache.cs` (421 lines) and `IFusionCacheBuilder.cs` (328) are
interface declarations with no bodies, `FusionCacheInternalStrings.cs` (236) is a const table.

The gap is not in the aggregate — it is in **which** files run thin:

| file | lines | mutants | 1 per |
|---|---:|---:|---:|
| `FusionCache_Sync.cs` | 1423 | 398 | 3.6 |
| `Internals/AutoRecovery/AutoRecoveryService.cs` | 671 | 195 | 3.4 |
| `Internals/FusionCacheInternalUtils.cs` | 631 | 170 | 3.7 |
| `FusionCache.cs` | 1360 | 267 | 5.1 |
| **`Internals/Builder/FusionCacheBuilder.cs`** | 476 | 29 | **16.4** |
| **`FusionCacheBuilderExtMethods.cs`** | 1863 | 87 | **21.4** |
| **`FusionCacheEntryOptions.cs`** | 1300 | 53 | **24.5** |
| **`FusionCacheOptions.cs`** | 716 | 21 | **34.1** |
| **`NullObjects/NullFusionCache.cs`** | 325 | 5 | **65.0** |

Engine-shaped code runs 1 mutant per 3–5 lines. Options-, builder- and null-object-shaped code in
the *same library, same run, same operator set* runs 1 per 16–65 — **4× to 18× thinner**. That is the
shape of the blind spot, in one target.

**`FusionCacheOptions.cs` reproduces [#343](https://github.com/StuDevLabs/mutato/issues/343)
exactly** — independently, on a different OS, at whole-library scope rather than #343's narrow one:
**21 mutants, every one between lines 72 and 108**, operators `Boolean` 18 + `Arithmetic` 3, of
which **20 survive and 1 is killed**. Same count, same window, same histogram. The provenance
measurement holds.

Operator histogram for the whole emission:

| operator | emitted | killed | survived | no-coverage |
|---|---:|---:|---:|---:|
| Boolean | 1080 | 80 | 151 | 849 |
| BlockRemoval | 665 | 15 | 80 | 570 |
| Equality | 253 | 14 | 45 | 194 |
| Logical | 201 | 24 | 49 | 128 |
| String | 132 | 1 | 39 | 92 |
| Comparison | 128 | 10 | 16 | 102 |
| Arithmetic | 33 | 1 | 3 | 29 |
| Unary | 10 | 0 | 0 | 10 |
| Assignment | 9 | 0 | 0 | 9 |
| Update | 8 | 0 | 1 | 7 |
| Linq | 6 | 1 | 1 | 4 |

## Survivors — read them against the scope, not against FusionCache

385 survivors, and they are overwhelmingly a statement about *what 47 DI tests assert*, not about
FusionCache's 1566-test suite. Where the DI suite does reach, it kills well:
`Internals/Builder/FusionCacheBuilder.cs` reads 21 killed / 7 survived and
`FusionCacheBuilderExtMethods.cs` 31 / 23 — the builder wiring is genuinely pinned. Where it reads
0 killed against 35 survivors (`Internals/Diagnostics/Metrics.cs`) or 0 against 22
(`Internals/RunUtils.cs`), that is the scope, not a test gap.

The one row worth reading as a real signal is `FusionCacheOptions.cs`: **1 killed, 20 survived**,
and the DI suite is precisely the suite that *should* pin option defaults. Nineteen of those are
boolean-literal flips in the constructor's defaults. That is a genuine gap — and, per #343, it is
also the **narrow** part of the file: the other ~66 sites in it (44 initializer members in
`Duplicate()`, 4 guard clauses, 18 enum-constant assignments) emit nothing at all, so they cannot
even survive.

## Rough edges that are NOT mutato's

- The **eager-refresh timing family** flakes once per full-suite run under parallel load, a different
  test each time. Target-owned, and the reason the full-suite scope was rejected.
- `dotnet test` is unusable for this suite on the .NET 10 SDK (MTP/VSTest). SDK-owned; run the exe.

## Re-running this baseline

For a later ticket diffing a new operator against this run, the exact invocation is the one under
[The run](#the-run) — with **`--host mtp` mandatory** while
[#363](https://github.com/StuDevLabs/mutato/issues/363) is open. Add `--json` to get the report the
tables above were computed from. Compare **mutant counts and survivor shapes**, which are stable;
treat any score move under ~1 point as noise.
