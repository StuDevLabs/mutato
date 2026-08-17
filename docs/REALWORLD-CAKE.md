# Real-world run: cake-build/cake — Cake.Core (xUnit v3 / MTP, NSubstitute) — **streak run 4/4, CLEAN**

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — its test closure is C#-only, so the failing `FSharp.Core`
> bind the bug required cannot occur. It is a default-settings run, so it can still mis-score
> first-touch mutants in either direction. Both caveats, the exposure rule and the per-document
> verdict: [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are
> unaffected either way.**

Date: 2026-07-17. Target: **[cake-build/cake](https://github.com/cake-build/cake)** @ `59eb19d` —
the C#-scripting build automation system, one of the oldest large .NET OSS build tools. Shallow
clone at `~/conductor/workspaces/cake-mutation-test`. Wayfinder
[#46 streak](https://github.com/StuDevLabs/mutato/issues/46) **run 4/4**, dimension
**mocking-heavy** (NSubstitute) — the last of the four charted dimensions, in fog since the map was
drawn.

**Outcome: CLEAN first try → consecutive streak advances to 2/4.** Zero engine changes, zero target
modifications. The only setup was installing the SDK version the target pins (documented
yak-shave). All four charted dimensions have now each been cleared at least once; because two
mid-map resets (the NUnit deadlock #83 and the ASP.NET fixes #77/#89/#92/#124) broke the run, the
strict *four-consecutive* destination still needs two more fresh clean runs after this one.

## The pick — `Cake.Core` × `Cake.Core.Tests`

Cake is a monorepo of ~8 test projects. Picked **`Cake.Core`** (the engine: IO, globbing, tooling
resolution, scripting host, task graph) paired with **`Cake.Core.Tests`** as the mocking-heavy,
self-contained unit-test project:

- **25 NSubstitute-using test files, a 1038-test suite** (1705 cases incl. Theories), 21 kLOC of
  library. Pure in-process unit tests — the process-shelling tool wrappers that could hit the
  filesystem/network live in `Cake.Common` (78 kLOC, deliberately avoided as too large + shell-risky
  for a first-try screen).
- Test stack: **`xunit.v3.mtp-v2` + `xunit.runner.visualstudio` + `Microsoft.NET.Test.Sdk` +
  `NSubstitute` + `Castle.Core`**, plus Verify snapshot approvals (`Spectre.Verify.Extensions`,
  `Verify.XunitV3`). The xunit-v3/MTP stack mutato already handles (SuperLinq/PolyType class).
- Library + tests multi-target `net8.0;net9.0;net10.0` (via `src/Shared.msbuild`);
  `TreatWarningsAsErrors` is **Release-only**, so the Debug build mutato drives is unaffected.

## Setup yak-shave — the pinned SDK (streak-neutral)

cake's `global.json` pins **SDK `10.0.302`** with `rollForward: latestFeature`. This machine's
highest 3xx-band SDK was `10.0.301`, and `latestFeature` will not roll *down* to a lower patch, so
`dotnet test` bailed with the "SDK not found" listing before building anything. Installed `10.0.302`
to `~/.dotnet` via the official `dotnet-install.sh` and put it first on `PATH` +
`DOTNET_ROOT` — the same documented "install the SDK the repo asks for" step Swashbuckle needed. No
target file was touched (honors [[mutation-no-target-specific-build-accommodations]] — mutato has no
knowledge of the pin; the maintainer's chosen SDK is the maintainer's business, satisfying it is
ordinary setup).

## Pre-flight screen — green on macOS

```
dotnet test src/Cake.Core.Tests/Cake.Core.Tests.csproj -c Debug -f net10.0
  -> Passed! total: 1705, failed: 0, succeeded: 1630, skipped: 75, duration: 1.15s
```

The 75 skips are `[WindowsFact]`/`[WindowsTheory]`-gated tests (UNC globbing, Windows path parsing)
that skip themselves off-Windows — environment-appropriate, not failures. Deterministic, fast,
self-contained. Screen passes.

## The run

```
dotnet run --project src/Mutato.Cli -c Debug -- \
  --project      <cake>/src/Cake.Core/Cake.Core.csproj \
  --tests-project <cake>/src/Cake.Core.Tests/Cake.Core.Tests.csproj \
  --tf net10.0 --json report.json
```

`--tf net10.0` scopes to the lib's max TFM (= the test TFM); no `--filter`, `--host`, or
`--test-class`. csc-mutato built the test project + instrumented `Cake.Core.dll` in one 8.5s pass,
**skipped 1 generated file** (the #49 generated-code exclusion — `SolutionInfo.cs`), preserved
nothing exotic (Cake.Core is not strong-named). **baseline green (1630 tests)** — exactly the
screen's passing count.

```
mutato: 2198 mutants (2198 source-mapped) in all types — 2165 warm, 33 cold(.cctor), 11 workers
baseline green (1630 tests)

mutants   : 2198   killed 1404 (timeout: 0 coop + 8 hard-kill)   survived 366   no-coverage 428
score     : 79.3% (covered)
workers   : 11 (8 respawn),  warm 1737 covered @ ~49 ms/mutant,  cold 33
phases    : build 10.1s · coverage 0.6s · warm 10.3s · cold +0.0s (overlapped) · total 21.0s
wall time : 21.0s
hard-kill tail: 8 unguarded (covering tests reported no budget baseline), 0 guarded but under the ceiling
```

**21.0s for 2198 mutants across 154 source files.** All mutants mapped and run; the 33 cold `.cctor`
mutants completed overlapped (no hang, no manual kill — the #89 cold-drain bound held); no
drift/gate-guess note, no `*`-sentinel reroute, no baseline-red.

### The 8 hard-kills are the designed fallback, not friction

Eight mutants (out of 2198) hung under their covering tests and were caught by the engine's
**hard-kill + respawn** fallback — mutants that inflate a loop/wait with no cooperative time-guard
budget baseline (Cake.Core doesn't reference the optional `Mutato.Testing` hooks). Hard-kill →
Killed is the correct conservative verdict; the run completed unattended in 21s. This is the same
designed behaviour the map scoped out for alba (#89) — and the debounce clean run (#81) itself had
1 hard-kill. 8/2198 with a clean cold phase is well inside "clean".

## Survivors — genuine test gaps (366 survived + 428 no-coverage)

Top survivor mutators: **BlockRemoval 137** (mostly `ArgumentNullException.ThrowIfNull(...)`
null-guards and `_log.Debug(...)` diagnostic removals — never asserted), **String 110** (log/error
*message text* the suite doesn't assert, e.g. `_log.Error("An error occurred…")` → `""`),
Comparison 34, **Linq 23** (`First/LastOrDefault`, `Any/All` swaps in `ToolResolutionStrategy` — the
suite asserts *that* a tool resolves, not resolution ordering), Logical/Equality/Boolean/Unary. The
428 no-coverage are Cake.Core paths the unit suite never enters (parts of the scripting/analysis
pipeline). Every survivor sampled is a real hole in an assertion, not an engine artifact — exactly
what a mocking-heavy suite that verifies *behaviour, not log strings or collection order* leaves
open.

## Rough edges that are NOT mutato's

None in the engine. The one setup step (install the pinned `10.0.302` SDK) is documented target
setup. mutato ran the xunit-v3/MTP + NSubstitute stack with a green baseline, complete
instrumentation, honest verdicts, and a 21s wall on a 2198-mutant library.

## Streak verdict

**CLEAN first try, no mutato-introduced friction → consecutive streak 1/4 → 2/4.** The mocking-heavy
dimension is cleared; all four charted dimensions (MSTest, NUnit, ASP.NET, mocking) have each now
been run clean at least once. Because the ASP.NET dimension forced four fixes mid-map (resetting the
consecutive count each time), the strict four-in-a-row destination needs **two more fresh clean
runs** — graduated as the next frontier from the scout backups (multi-targeting-heavy /
Windows-leaning) or a fresh #47-pool pick.
