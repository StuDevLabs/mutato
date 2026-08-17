# Real-world run: serilog-aspnetcore (xUnit v2 / VSTest, ASP.NET Core TestServer) — **streak run 3/4 re-pick, CLEAN**

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — its test closure is C#-only, so the failing `FSharp.Core`
> bind the bug required cannot occur. It is a default-settings run, so it can still mis-score
> first-touch mutants in either direction. Both caveats, the exposure rule and the per-document
> verdict: [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are
> unaffected either way.**

Date: 2026-07-17. Target: **[serilog/serilog-aspnetcore](https://github.com/serilog/serilog-aspnetcore)**
@ `6000c08` — "Serilog support for ASP.NET Core logging", 1.4k★, active, CI green. Shallow clone
at `~/conductor/workspaces/serilog-aspnetcore-mutation-test`. Wayfinder
[#46 streak](https://github.com/StuDevLabs/mutato/issues/46) **run 3/4**, dimension **ASP.NET Core
integration suite** — the fifth attempt at this dimension after `alba`
([#87](https://github.com/StuDevLabs/mutato/issues/87), worker base-dir + cold-hang #89),
`FastEndpoints` ([#90](https://github.com/StuDevLabs/mutato/issues/90), target-owned Debug SOE +
banner digest), the `Ocelot` macOS screen disqualification, `Carter`
([#92](https://github.com/StuDevLabs/mutato/issues/92), worker deps-context → PR #122) and
`Swashbuckle.AspNetCore` ([#123](https://github.com/StuDevLabs/mutato/issues/123),
`*`-sentinel coverage scheduled as a test uid → PR #124).

**Outcome: CLEAN first try → consecutive streak advances to 1/4.** Zero engine changes, zero
steering (pure-default invocation, auto-TF + auto host-select both correct). This is the first
fresh-repo proof the accumulated worker/scheduling fidelity fixes from this dimension
(base-dir #87, cold-drain #89, deps-context #92, sentinel-reroute #124) all hold on a clean repo
*at once* — none of them had to fire, and none misfired.

## The pick — the #123 scout's backup

Serilog.AspNetCore was scouted as the backup for the #123 slot: **xunit 2.9.3 +
xunit.runner.visualstudio 2.8.2 + Microsoft.NET.Test.Sdk 18.0.1 + Microsoft.AspNetCore.Mvc.Testing
10.0.0** on net10.0 — the exact Carter/VSTest-host stack, so it re-exercises the in-process VSTest
adapter path (#92 deps-context, #124 sentinel scheduling) rather than the MTP host.

- Library `Serilog.AspNetCore` multi-targets `net462;netstandard2.0;netstandard2.1;net8.0;net9.0;net10.0`,
  is **strong-named** (`assets/Serilog.snk`) with an `InternalsVisibleTo` grant to the test project,
  and pulls the ASP.NET shared framework via `FrameworkReference Microsoft.AspNetCore.App`.
- `TreatWarningsAsErrors=True` at the `Directory.Build.props` level.
- Genuinely small: **3 source files, 303 LOC** — `SerilogApplicationBuilderExtensions.cs`,
  `AspNetCore/RequestLoggingMiddleware.cs`, `AspNetCore/RequestLoggingOptions.cs`. (The test file
  is named `SerilogWebHostBuilderExtensionsTests.cs` for legacy reasons; the class it references no
  longer exists — the 8 tests all drive the request-logging middleware through an in-memory
  `TestServer`.)

## Pre-flight screen (standing rule from the five prior attempts)

Full plain Debug run, on macOS, via `dotnet test` (not `dotnet run` with launchSettings):

```
dotnet test test/Serilog.AspNetCore.Tests/Serilog.AspNetCore.Tests.csproj -c Debug
  -> Passed! Failed: 0, Passed: 8, Skipped: 0, Total: 8, Duration: 89 ms
```

Green, deterministic, self-contained (`WebApplicationFactory`/`TestServer` in-memory, no Kestrel
ports, no HTTPS pfx, no infra). Screen passes → cleared to run mutato. (SDK: repo `global.json`
pins `10.0.100` `latestFeature`/no-prerelease → rolled forward to the machine's `10.0.301`.)

## The run — pure default

```
dotnet run --project src/Mutato.Cli -c Debug -- \
  --project      <target>/src/Serilog.AspNetCore/Serilog.AspNetCore.csproj \
  --tests-project <target>/test/Serilog.AspNetCore.Tests/Serilog.AspNetCore.Tests.csproj \
  --json report.json
```

No `--tf`, no `--filter`, no `--host`, no `--test-class`.

- **host: vstest** auto-selected (xunit v2 VSTest adapter), serial execution.
- csc-mutato built the test project + instrumented `Serilog.AspNetCore.dll` (net10.0) in one pass,
  **4.7s** — strong name + the `InternalsVisibleTo` grant preserved (no IVT/signing brick, as
  FastEndpoints proved), `TreatWarningsAsErrors` demoted at the MSBuild layer (the #23/Dekaf
  passthrough fix), no analyzer friction.
- auto-TF picked **net10.0** correctly (lib max = net10.0 = the test TFM; the multi-target span did
  not trip the Nerdbank obj-path edge because auto-detect clamps to a real target TFM).
- **baseline green (8 tests)** — matches the plain screen exactly. No #87 base-dir failure, no #92
  deps-context failure (the application deps.json repoint held).

```
mutants   : 20   killed 12 (timeout: 0 coop + 0 hard-kill)   survived 7   no-coverage 1
score     : 63.2% (covered)
workers   : 11 (0 respawn),  warm 19 covered @ ~95 ms/mutant,  cold 0
phases    : build 6.1s · coverage 0.3s · warm 0.5s · total 6.9s
wall time : 6.9s
```

**0 respawns, 0 hard-kills, 0 timeouts, 0 cold.** The #89 host-lifecycle tail (alba's 118/271
respawns, cold `.cctor` hang) was **absent** — `TestServer` tears down cooperatively, like Carter's
`TestHost` and unlike `WebApplicationFactory`-over-Kestrel. No `*`-sentinel reroute note fired
(this suite has no fixture/app-startup-only coverage — every mutant resolved to a real test uid),
and no #110 passed-count gate-guess / drift note appeared. All 20 mutants across all 3 source files
were mapped and run.

## Survivors — all genuine test gaps

7 survived + 1 no-coverage, every one a real hole in an 8-test suite that only asserts *enrichment
properties*, never timing or level-selection:

| file:line | mutator | what it proves untested |
|---|---|---|
| `RequestLoggingMiddleware.cs:74` | BlockRemoval (remove `collector.Dispose()`) | disposal in the `finally` is never asserted |
| `RequestLoggingMiddleware.cs:83` | Boolean (`false→true`, **no-coverage**) | the `!logger.IsEnabled(level) return false` early-out — no test disables the level |
| `RequestLoggingMiddleware.cs:113` ×3 | Arithmetic (`-→+`, `*→/`, `/→*`) | `GetElapsedMilliseconds` — the elapsed-ms value is logged but never asserted |
| `RequestLoggingOptions.cs:31` | Equality (`ex != null → ex == null`) | `DefaultGetLevel` exception branch untested |
| `RequestLoggingOptions.cs:33` ×2 | Comparison (`>499 → >=499`, `>499 → <=499`) | the 500-status Error-level boundary untested |

These are exactly the mutants a Serilog maintainer would recognise as "we assert *what* we log, not
*the level or the timing*". Nothing here is an engine artifact.

## Rough edges that are NOT mutato's

None. The target needed zero yak-shaving beyond the clone: default invocation, green baseline,
complete instrumentation, honest verdicts, 6.9s wall. The small mutant count (20) is the library's
true size (303 LOC), not a coverage miss — all three source files were mutated.

## Streak verdict

**CLEAN first try, no mutato-introduced friction → consecutive streak 0/4 → 1/4.** The ASP.NET Core
integration dimension — which surfaced four worker/scheduling fidelity defects across its five
attempts (base-dir #87, cold-hang #89, deps-context #92, sentinel-coverage #123) — is finally
cleared on a fresh repo with every one of those fixes silently holding. Run 4/4 (mocking-heavy,
`cake-build/cake`, NSubstitute) graduates from the fog as the next frontier.
