# Real-world run: StackExchange RESPite (plain xUnit v3, 6-TFM) — **streak run 6, CLEAN → destination reached**

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — its test closure is C#-only, so the failing `FSharp.Core`
> bind the bug required cannot occur. It is a default-settings run, so it can still mis-score
> first-touch mutants in either direction. Both caveats, the exposure rule and the per-document
> verdict: [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are
> unaffected either way.**

Date: 2026-07-17. Target: **[StackExchange/StackExchange.Redis](https://github.com/StackExchange/StackExchange.Redis)**
@ `0b03ed1` — the **`src/RESPite`** library (a low-level RESP protocol reader/writer), paired with
`tests/RESPite.Tests`. Full clone at `~/conductor/workspaces/respite-mutation-test`. Wayfinder
[#46 streak](https://github.com/StuDevLabs/mutato/issues/46) **run 6 (final leg)**, scout backup A
(multi-targeting-heavy).

**Outcome: CLEAN first try → consecutive streak 3/4 → 4/4. THE FOUR-CONSECUTIVE DESTINATION IS
REACHED** (serilog-aspnetcore · cake · openmcdf · RESPite). Zero engine changes, zero target
modifications; one documented target yak-shave (unshallow the clone for Nerdbank.GitVersioning). Two
firsts of note: the **real 6-TFM multi-targeting stress** the backup dimension was chosen for, and
the **first fresh-repo firing of the #124 sentinel-coverage → cold reroute** outside Swashbuckle.

## The pick — `RESPite` × `RESPite.Tests`

- Library `RESPite` multi-targets the full **6 TFMs** `net461;netstandard2.0;net472;net6.0;net8.0;net10.0`
  — the only real 4+-TFM hit in the scout pool. Test project targets `net481;net8.0;net10.0`; common
  max = **net10.0** (`--tf net10.0`).
- Test stack: **plain `xunit.v3`** + `xunit.v3.runner.console` + `xunit.runner.visualstudio` +
  `Microsoft.NET.Test.Sdk`, `OutputType=Exe` — MTP-capable by xunit-v3 nativeness (mutato's `xunit`
  host), no MTP-runner config needed.
- Both lib and test are **strong-named** (`SignAssembly=true`); the lib carries **PublicAPI
  analyzers** (`PublicAPI/net8.0/PublicAPI.*.txt`) under repo-wide `TreatWarningsAsErrors=true`.
  csc-mutato preserved the strong name and (via the Shouldly `RuntimeVisibilityRewriter→internal`
  fix) kept the injected runtime off the public surface, so no RS0016 fired; the #23 MSBuild-layer
  warnaserror demote absorbed the rest. Clean build, no CS/analyzer errors.
- SDK: `global.json` pins no version (only `allowPrerelease:false`) → machine's `10.0.301`.

## Setup yak-shave — unshallow for Nerdbank.GitVersioning (streak-neutral)

The initial `git clone --depth 1` made the **screen build fail** with a fully legible
`Nerdbank.GitVersioning ... ThrowShallowClone` error ("commit object … could not be found") — NB.GJ
walks git history to compute the version and can't under a shallow clone. Per the durable principle
([[mutation-no-target-specific-build-accommodations]], wayfinder #52), **mutato has zero knowledge of
NB.GitVersioning and makes no accommodation** — it builds, and if the build fails it surfaces the
error verbatim (which it did). Fixing it is ordinary target setup: `git fetch --unshallow`. No target
file touched; streak-neutral, exactly like installing a pinned SDK.

## Pre-flight screen — green on macOS

```
git fetch --unshallow
dotnet test tests/RESPite.Tests/RESPite.Tests.csproj -c Debug -f net10.0
  -> Passed! Failed: 0, Passed: 1717, Skipped: 0, Total: 1717, Duration: 85 ms
```

1717 fast, in-memory, deterministic parser unit tests. Green.

## The run

```
dotnet run --project src/Mutato.Cli -c Debug -- \
  --project      <redis>/src/RESPite/RESPite.csproj \
  --tests-project <redis>/tests/RESPite.Tests/RESPite.Tests.csproj \
  --tf net10.0 --json report.json
```

- host `xunit` (native v3); csc-mutato built + instrumented in 7.6s, **baseline green (1717 tests)**.

```
mutato: 579 mutants (579 source-mapped) in all types — 576 warm, 3 cold(.cctor), 11 workers
64 mutant(s) covered outside any test context (fixture/app-startup) → cold full-suite runs
baseline green (1717 tests)

mutants   : 579   killed 102 (timeout: 0 coop + 0 hard-kill)   survived 34   no-coverage 443
score     : 75.0% (covered)
workers   : 11 (0 respawn),  warm 69 covered @ ~128 ms/mutant,  cold 67
phases    : build 9.2s · coverage 0.3s · warm 2.1s · cold +28.9s (overlapped) · total 40.5s
wall time : 40.5s
```

**0 hard-kills, 0 respawns, 0 cooperative timeouts.** 40.5s, clean cold overlap (67 cold = 3 `.cctor`
+ 64 rerouted), no drift / gate-guess / baseline-red.

### The #124 sentinel-reroute fired — first fresh-repo validation

**64 mutants were covered only under the `*` sentinel** (code that runs while
`TestContext.Current?.TestCase` is null — static/type-init and collection-fixture setup in the RESP
reader) and were **rerouted to the cold full-suite phase**, exactly the PR #124 mechanism shipped for
Swashbuckle. This is the first time it has fired on a *fresh, non-ASP.NET* repo — it engaged
correctly (surfaced the count, ran those mutants cold with observed verdicts, no gate-guess), so #124
generalises. Not friction; the fix working as designed.

### The 443 no-coverage is genuine test-suite scope, not a mutato defect

76% of mutants are no-coverage, but the distribution proves it's the target suite's scope, not a
mis-attribution: the **RESP reader/parser core is well covered** (`RespReader.Utils.cs` 66/116
covered, `RespReader.Span.cs` 11/11, `RespReader.AggregateEnumerator.cs` 32/52, `RespConstants.cs`
1/1), while **entire auxiliary modules have zero tests** — `AsciiHash.cs` (107 mutants, 0 covered),
`BlockBuffer.cs`/`*Serializer.cs` (109, 0), `RespFrameScanner.cs` (49/51 nocov), `Raw.cs` (25, 0),
`RespReader.Debug.cs`/`DebugCounters.cs`. RESPite.Tests is a focused parser unit suite that never
touches the hashing/buffer/scanner layers. mutato correctly attributed coverage and reports the score
over covered mutants (75.0%) — the honest metric (same family as the LocalSqsSns high-no-coverage
finding).

## Survivors — genuine test gaps (34 covered survivors)

Dominated by **Comparison 17** — off-by-one boundary conditions in the parser the tests don't pin
(`< 0` → `<= 0`, `>=` → `>`, `end > MaxRawBytesInt32` → `>=` in `RespReader.Utils`) — plus
BlockRemoval 6 (`Debug.Assert` removals), Arithmetic/Boolean/Logical. Concentrated in
`RespReader.Utils.cs` (15), `DebugCounters.cs` (5), `RespReader.AggregateEnumerator.cs` (5). Real
holes in boundary/assert coverage, not engine artifacts.

## Rough edges that are NOT mutato's

None in the engine. One documented setup step (`git fetch --unshallow` for NB.GitVersioning). The
strong-naming + PublicAPI-analyzer + warnaserror combination — historically the riskiest build
profile — passed clean, validating the Shouldly/#23 fixes on a fresh 6-TFM strong-named target.

## Streak verdict — DESTINATION REACHED

**CLEAN first try, no mutato-introduced friction → consecutive streak 3/4 → 4/4.** With
serilog-aspnetcore (#125), cake (#128), openmcdf (#129) and RESPite (#130) all run clean, first try,
on fresh targets across four distinct dimensions, the [#46](https://github.com/StuDevLabs/mutato/issues/46)
map's destination — **four consecutive fresh OSS targets run mutato clean, first try** — is reached.
The final leg additionally gave the first fresh-repo proof that the #124 sentinel reroute generalises
and that the strong-name/PublicAPI/warnaserror build path holds on a 6-TFM target. Map #46 closes.
