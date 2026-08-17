# Real-world run: alba (ASP.NET Core integration / xunit.v3) — **streak run 3/4, TRIPPED**

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — its test closure is C#-only, so the failing `FSharp.Core`
> bind the bug required cannot occur. It is a default-settings run, so it can still mis-score
> first-touch mutants in either direction. Both caveats, the exposure rule and the per-document
> verdict: [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are
> unaffected either way.**

Date: 2026-07-15. Target: **[JasperFx/alba](https://github.com/JasperFx/alba)** @ `2b2ca36` —
"Supercharged integration testing for ASP.NET Core HTTP endpoints" by the JasperFx team. Full clone
at `~/conductor/workspaces/alba`. Wayfinder [#46 streak](https://github.com/slang25/mutato/issues/46)
**run 3/4**, dimension **ASP.NET Core integration suite** — the first target whose tests bootstrap
in-memory ASP.NET hosts (`WebApplicationFactory` / `TestServer`) per test.

**Outcome: TRIPPED → streak reset to 0.** mutato introduced a baseline failure that a plain test run
does not have: its in-process warm worker ran the tests with `AppContext.BaseDirectory` pointed at
mutato's own bin dir, so every ASP.NET MvcTesting test failed to resolve a referenced app's
`<App>.deps.json`. **Root-caused and fixed inline** (WorkerEntry base-directory repoint; new
`BaseDirectory` fixture, revert-verified, harness **29/29**). A **second, separate rough edge** —
the cold `.cctor` phase hangs on heavy ASP.NET suites with no watchdog — was **graduated to its own
ticket** rather than fixed inline.

## Target profile

- **Library** `src/Alba/Alba.csproj` → `AssemblyName = Alba`, single-target **`net10.0`**,
  `FrameworkReference Microsoft.AspNetCore.App` (the ASP.NET shared framework — the worker
  runtimeconfig merge from LocalSqsSns handles it). Core types: `AlbaHost`, `Scenario`,
  `ScenarioAssertionException`, SSE streaming, JWT/auth stubs.
- **Tests** `src/Alba.Testing/Alba.Testing.csproj` — plain **xunit.v3 3.2.2** + `OutputType=Exe`
  (MTP-native; mutato binds the `xunit` native host via `xunit.v3.core.dll`), `Microsoft.NET.Test.Sdk`
  + `xunit.runner.visualstudio`, **Verify.XunitV3 / Verify.AspNetCore** snapshots. References **six
  sample web-app projects** (`WebApiNet6`, `MinimalApiWithOakton`, `WebAppSecuredWithJwt`, …) whose
  `.deps.json` are copied into the test output dir and consumed by `WebApplicationFactory`.
- `global.json` pins SDK `10.0.100` `rollForward: latestFeature` (resolves within the installed
  10.0.x band). Repo builds clean under the local 11.0.100-preview SDK.
- **Baseline caveat (target-owned, env):** a plain `dotnet run` on the suite fails **30 / 663** on
  macOS — JWT/OIDC (dev-cert), HTTPS-redirect `307`, and one Verify snapshot. These are a
  `launchSettings.json` artifact: the "Alba.Testing" profile forces
  `applicationUrl=https://localhost:5001` + `ASPNETCORE_ENVIRONMENT=Development`, which `dotnet run`
  applies but a headless `dotnet exec` (mutato, and CI) does **not**. So mutato's baseline is
  genuinely green (663/663), not a false green — verified by isolating a previously-"failing" class.

## What happened — the trip

Under mutato the baseline was **124 failed** (worse than plain), every extra failure sharing one
mutato-specific cause:

```
System.InvalidOperationException: Can't find '.../src/Mutato.Cli/bin/Debug/net10.0/WebApiNet6.deps.json'.
This file is required for functional tests to run properly. ... run from the build output folder or the
X.deps.json file ... copied to the folder where the tests are running on.
```

The path is **mutato's own bin dir**. The warm worker is `dotnet exec Mutato.Cli.dll --worker
--tests <test.dll>`, so `AppContext.BaseDirectory` and the cwd both resolve to mutato's bin, not the
test output dir. ASP.NET MvcTesting (`WebApplicationFactory`) loads a referenced app's
`<App>.deps.json` from `AppContext.BaseDirectory`; it isn't there → hard fail. This converted ~94
otherwise-passing tests (Sse, `http_query_method`, `time_provider_override_usage`, …) into failures.
Plain-run's own tests output dir *does* contain those `.deps.json` — so this is purely mutato running
from the wrong base dir. **Clear mutato-introduced friction → the streak trips.**

### Fix (inline)

`src/Mutato.Cli/WorkerEntry.cs` — before any host runs, point both at the test dir:

```csharp
AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", wDir + Path.DirectorySeparatorChar);
try { Directory.SetCurrentDirectory(wDir); } catch { }
```

Host-agnostic (runs ahead of host dispatch) and generally more correct: an in-process test should see
its own output dir as `BaseDirectory`, exactly like `dotnet test`. With it, mutato's baseline is
**green (663)**. Regression guard: new **`tests/fixtures/BaseDirectory`** (a marker file copied only
into the test output dir; a test asserts it is findable at `AppContext.BaseDirectory`) +
`WorkerBaseDirectoryTests` — revert the fix and the fixture's baseline goes red. Revert-verified,
engine harness **29/29**.

## Second rough edge — graduated, not fixed inline

With the base-dir fix the run **completes the warm phase** (271 warm mutants) but **stalls in the cold
`.cctor` phase**: the cold one-shot runs the whole suite via `dotnet exec Alba.Testing.dll`, and two
mutants left ASP.NET in-memory hosts that never exit the process — with **no effective cold-phase
watchdog**, mutato hung indefinitely until the orphaned one-shots were killed by hand. The warm phase
also **respawned on nearly every kill** (118 respawn / 271) — the in-memory host doesn't let the
xunit runner return promptly when a covering test fails (same lifecycle class as the NUnit #83 hang,
here via ASP.NET host teardown). Verdicts stay correct (hard-kills = Killed); this is a
robustness/perf tail, not a scoring defect — but it reads as a hang on a fresh target, so per the map
it is in scope. **Graduated to its own ticket** (too big for an inline fix: needs a cold-phase
watchdog + warm host-teardown handling for integration suites).

## Results (post-fix, tainted by the manual cold-phase kill)

```
host: xunit (native xunit.v3, in-process)
mutato: 345 mutants — 299 warm, 46 cold(.cctor), 11 workers
baseline green (663 tests)
mutants   : 345   killed 288   survived 29   no-coverage 28
score     : ~90.9% (covered)   [note: warm 118 respawns; cold phase required manual intervention]
```

Score is indicative only — the cold phase did not self-complete. High coverage is unsurprising: alba's
suite exercises its own core hard.

## Verdict

**TRIPPED — streak reset to 0.** The ASP.NET Core integration dimension exposed a genuine
mutato-introduced correctness bug (in-process worker base directory), fixed inline with a
revert-verified fixture (harness 29/29), plus a second robustness rough edge (cold-phase host hang /
warm respawn tail on heavy integration suites) graduated to a follow-up ticket. Per the map's trip
mechanics, alba's post-fix state validates the base-dir fix but does **not** count; the ASP.NET
dimension keeps its slot with a fresh re-pick, gated on the host-lifecycle fix.

## Update (2026-07-15) — cold-phase hang fixed (#89)

The second rough edge is **fixed**. Root cause (reproduced minimally in `tests/fixtures/ColdHang`):
the cold `.cctor` one-shot exits, but a child it spawned (an ASP.NET in-memory host a mutant kept
from disposing) **outlives it holding the stdout pipe open**, so the orchestrator's unbounded
`await Task.WhenAll(so, se)` drain blocked forever with no watchdog. Fix (`Orchestrator` cold phase):
tree-kill the one-shot + **bound the post-exit drain** (`Task.WhenAny(drain, Task.Delay(5000))`) —
the verdict is the exit code, already captured. New `ColdPhaseHangTests` (leaks a pipe-holding child
gated on `MUTANT_ACTIVE_ID`, asserts the run doesn't time out), revert-verified (without the fix the
run hangs), engine harness **30/30**.

alba now runs **clean end-to-end, no manual intervention**: baseline green (663), **345 mutants, 302
killed / 15 survived / 28 no-cov → 95.3% covered**, cold phase **+363.8s completes** (was an infinite
hang). Total 550s — the warm respawn tail (145 hard-kills; ASP.NET host teardown doesn't honor
cooperative cancellation, so the *designed* hard-kill+respawn fallback fires and verdicts stay
correct) and the cold `.cctor` wall-time are **bounded perf**, deferred to the M5 milestone — not a
hang. The base-dir + cold-hang fixes clear both of alba's mutato-introduced defects; the fresh ASP.NET
re-pick (#90) is now unblocked.
