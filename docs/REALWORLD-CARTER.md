# Real-world run: Carter (xUnit v2 / VSTest, ASP.NET Core TestHost) — **streak run 3/4 re-pick, TRIPPED**

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — its test closure is C#-only, so the failing `FSharp.Core`
> bind the bug required cannot occur. It is a default-settings run, so it can still mis-score
> first-touch mutants in either direction. Both caveats, the exposure rule and the per-document
> verdict: [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are
> unaffected either way.**

Date: 2026-07-17. Target: **[CarterCommunity/Carter](https://github.com/CarterCommunity/Carter)**
@ `42055e5` — "thin layer of extension methods and functionality over ASP.NET Core", 2.4k★, active,
CI green. Full clone at `~/conductor/workspaces/carter-mutation-test`. Wayfinder
[#46 streak](https://github.com/slang25/mutato/issues/46) **run 3/4**, dimension **ASP.NET Core
integration suite** — the second re-pick after `JasperFx/alba`
([#87](https://github.com/slang25/mutato/issues/87), host-lifecycle) and `FastEndpoints`
([#90](https://github.com/slang25/mutato/issues/90), target-owned Debug SOE + diagnostic gap).

**Outcome: TRIPPED → consecutive streak stays 0/4.** Carter's suite is genuinely green
(147/147 plain, Debug, 8s) but under mutato the baseline came up **140/147** — the in-process
warm worker presented **mutato's own deps.json as the application dependency context**, so
Carter's assembly-scanned module/validator/negotiator discovery found nothing. Same family as
the alba base-dir defect (worker environment fidelity), one env knob over. **Fixed inline**
(`WorkerEntry`: prepend the test's `.deps.json` to `APP_CONTEXT_DEPS_FILES`), new
`DepsContextScan` fixture, revert-verified, **harness 41/41**. Post-fix re-run validates the fix
but does **not** count; the dimension keeps its slot and re-picks a fresh repo.

## Why Ocelot (the scouted Dim-3 backup) was disqualified first

Screened `ThreeMammals/Ocelot` @ `9fb9d9b7` per the [#92](https://github.com/slang25/mutato/issues/92)
checklist before running mutato at all:

- Debug build clean, **no** FastEndpoints-class stack overflow; suite completes.
- But the plain Debug run is deterministically **357/359** on macOS across two runs:
  - `WebSockets.ClientWebSocketTests.Http20ClientWhenDirectConnectionThenShouldConnect` —
    HTTP/2-over-TLS ALPN with the repo's self-signed pfx never negotiates on macOS
    (Kestrel: "HTTP/2 over TLS was not negotiated on an HTTP/2-only endpoint").
  - `Core.LoadTests.ShouldLoadRegexCachingHeavily_NoMemoryLeaks` — GC memory-delta assertion,
    Debug/environment-sensitive.

Both target/environment-owned (their Linux CI is green). mutato's baseline gate would rightly
refuse the red baseline, and `--test-class` (exact-FQN restrict) can't carve a credible scope
from a 359-test acceptance suite — so the pre-authorized fresh scout kicked in. **mutato was
never run against Ocelot; nothing here counts against it.** This is the scout table's port/cert
watch-out materializing as-is.

## The fresh pick: Carter

- **Library** `src/Carter/Carter.csproj` — single-TF **net10.0**, 22 files / 1,650 LOC,
  `FrameworkReference Microsoft.AspNetCore.App`, FluentValidation + DependencyModel deps, MinVer
  (skipped in Debug), and a repo-local Roslyn analyzer wired as
  `ProjectReference OutputItemType="Analyzer"` — csc-mutato passed it through cleanly.
- **Tests** `test/Carter.Tests/Carter.Tests.csproj` — **xunit 2.9.3 + xunit.runner.visualstudio
  3.1.5 + Microsoft.NET.Test.Sdk 18.0.1** on net10.0 with `Microsoft.AspNetCore.TestHost`: a
  fully in-memory integration suite (147 tests, no real ports, no certs, no DB). First streak
  target to route the ASP.NET-integration dimension through the **in-process VSTest host**.
- Screen: plain Debug run **147/147 green in 8s**.

## What tripped: the application deps.json is mutato's, not the test project's

Invocation was the pure default — no `--tf`, no `--filter`, no `--host`:

```
mutato --project src/Carter/Carter.csproj --tests-project test/Carter.Tests/Carter.Tests.csproj
```

Build + instrument were clean (single-pass, 6.1s, **143 mutants**, host auto-selected `vstest`),
then: `baseline NOT green: 140 passed, 7 failed`. All 7 failures are Carter's assembly-scanning
registration tests (`CarterExtensionTests.Should_register_assembly_scanned_*` /
`Should_register_internal_*`, plus a nested-class module route returning 404).

Root cause chain:

1. Carter's `DependencyContextAssemblyCatalog` defaults to
   `DependencyContext.Load(Assembly.GetEntryAssembly())` and scans the resulting
   `RuntimeLibraries` for libraries referencing Carter/FluentValidation — i.e. it expects the
   **application's** dependency graph to contain the test assembly.
2. `Microsoft.Extensions.DependencyModel` resolves the entry assembly's context from
   **`APP_CONTEXT_DEPS_FILES`** (set by the dotnet host at launch). A real VSTest run launches
   testhost as `dotnet exec --depsfile <tests>.deps.json --runtimeconfig ... testhost.dll`, so
   the application deps ARE the test project's graph and the scan finds `Carter.Tests`.
3. mutato's warm/coverage worker is `dotnet exec Mutato.Cli.dll --worker`, so
   `APP_CONTEXT_DEPS_FILES` pointed at **mutato's own deps.json**. The catalog scanned mutato's
   graph, found no library referencing Carter, and registered no modules — 7 failures with **no
   mutant active**. (The MTP host's `SetEntryAssembly` doesn't help: `Load(entry)` still reads
   the app-context deps list — the hole was host-agnostic.)

`WorkerBaseDirectoryTests`/#87 fixed the same fidelity class for `AppContext.BaseDirectory` +
cwd; this is the third worker-environment knob (base dir, cwd, now deps files).

## The fix (engine, host-agnostic)

`src/Mutato.Cli/WorkerEntry.cs`, immediately after the base-dir/cwd repoint: if
`<TestAsm>.deps.json` exists beside the test assembly, **prepend it to
`APP_CONTEXT_DEPS_FILES`** (the first entry is the "application" slot; host-provided extras stay
behind as non-application deps). `DependencyContextPaths.Current` is a static lazily initialized
inside the test-dir copy of DependencyModel, which can't load before `WorkerEntry` runs — and
mutato itself never references DependencyModel — so the SetData always lands first. Applies to
every host (xunit, mtp, tunit-direct, vstest) and to the vstest cold one-shot, which enters
through the same path.

- New fixture **`DepsContextScan`**: a lib whose `Scanner` does the Carter-shaped scan (does the
  app's `DependencyContext` contain the library that references me?), tests on Carter's exact
  stack (xunit v2 + VSTest adapter → vstest host). Guard test red without the fix, green with it.
- New harness entry `WorkerDepsContextTests`, **revert-verified** (fails on stashed fix),
  harness **41/41**.

## Post-fix re-run (validates the fix; does not count toward the streak)

Same default invocation, fixed engine — **baseline green (147 tests)** and the run completes
end-to-end:

```
mutants   : 143   killed 80 (timeout: 0 coop + 0 hard-kill)   survived 41   no-coverage 22
score     : 66.1% (covered)
workers   : 11 (0 respawn),  warm 121 covered @ ~118 ms/mutant,  cold 0
phases    : build 12.5s · coverage 6.6s · warm 1.9s · total 21.0s
```

- **0 respawns / 0 hard-kills / 0 timeouts** — the ASP.NET warm-respawn tail that alba showed
  (145 hard-kills from in-memory-host teardown ignoring cooperative cancel) does **not** appear:
  Carter's `TestHost`-based suite tears down cooperatively, so the vstest host's serial reruns
  stay clean at ~118 ms/mutant.
- Survivors are genuine test gaps (range-header `First()/Last()` LINQ swaps, negotiator
  matching details, exception-message strings); no-coverage is the untested
  `CarterModule`-obsolete surface and friends. Report: Stryker-schema JSON emitted.

## Streak state

- Consecutive streak: **0/4** (a mutato engine fix was required on a fresh repo).
- Dimension 3 keeps its slot; next re-pick leads (screen Debug-green + macOS-friendly first):
  **domaindrivendev/Swashbuckle.AspNetCore** (active, 5.5k★, xunit.v3 3.2.2 `mtp-off` → native
  VSTest runner; `IntegrationTests` = WebApplicationFactory over `WebSites/*` — also stresses the
  #87 base-dir fix), backup **serilog/serilog-aspnetcore** (xunit v2 + `Mvc.Testing`, small but
  clean). `NetEscapades.AspNetCore.SecurityHeaders` disqualified (TUnit 0.25 < the 1.0 MTP
  boundary); `khellang/Middleware` stale (mid-2025).
