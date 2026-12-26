---
title: Test frameworks and hosts
description: Supported .NET test frameworks, host auto-selection, per-host behaviour, Verify snapshot handling, and diagnosing discovery with mutato probe.
---

Mutato supports **C#** (full) and **F#** (MVP via `fsc-mutato`). It does not
shell out to `dotnet test`, `vstest.console`, or `testhost`; instead, it drives
your test framework directly inside your test project's own process.

## How Mutato hosts your suite

Every worker starts your test assembly (`dotnet exec tests.dll`) on the runtime
and with the configuration settings named in its `runtimeconfig.json`. Mutato's
small worker is injected via a .NET startup hook (`DOTNET_STARTUP_HOOKS`) that
takes over before the test app's `Main`.

- **No dependency clashes:** None of Mutato's own dependencies ever enter the
  test process, so your suite can ship any version of Roslyn, `FSharp.Core`, or
  its test framework.
- **Older target frameworks:** Tests targeting a runtime older than .NET 8 run
  on the newest installed .NET runtime instead.
- **One framework per test project:** Mutato binds one host per test project. A
  project that mixes frameworks may not run all of its tests (except where the
  VSTest host loads multiple adapters).
- **In-process execution required:** Adapters that launch tests in a separate
  child process — such as `Fixie.TestAdapter` — are refused up front. Mutato's
  coverage tracking and active-mutant switch live in the host process and would
  never see out-of-process tests execute, scoring every mutant `NoCoverage`
  behind a green baseline.

## Supported frameworks and auto-selection

Mutato automatically chooses the cheapest host that can run your suite, in this
priority order:

| Priority | `--host` value | Suite / versions | Cancellation | Notes |
| --- | --- | --- | --- | --- |
| 1 | `mstest` | Native MSTest executable on MTP 2.3.1–2.x | `TestContext.CancellationToken` | Preserves `testconfig.json` and `RunSettingsFilePath`. Falls back to `vstest` on MTP 2.0–2.3.0 when a VSTest adapter is deployed. |
| 2 | `tunit` | TUnit (`TUnit.Engine.dll`) | Injected `CancellationToken` parameter | Drives TUnit's engine directly (~85 ms/run saved vs MTP). Alias: `tunit-runner`. |
| 3 | `xunit` | xUnit v3 3.x and 4.x (`xunit.v3.core.dll` + `xunit.v3.runner.common.dll`) | `TestContext.Current.CancellationToken` | Discovered once per worker; under 1 ms per rerun. |
| 4 | `mtp` | xUnit v3 on `xunit.v3.core.mtp-v2` (other majors or `--host mtp`), or bare MTP 2.x | Framework's MTP token | Isolated load context binds the suite's own MTP 2.x. |
| 5 | `nunit` | NUnit 3.14+ (`nunit.framework.dll`) with no other framework's VSTest adapter | `MutationTesting.CancellationToken` (for running tests) | Drives NUnit directly without `NUnit3TestAdapter` (~50–70 ms/run saved). |
| 6 | `xunit2` | xUnit v2 (`xunit.execution.dotnet.dll` + `xunit.abstractions.dll`) with no other framework's VSTest adapter or custom `[TestFramework]` | `MutationTesting.CancellationToken` (for running tests) | Drives `xunit.execution.dotnet.dll` directly with priority-ordered staging and `xunit.runner.json` support; `xunit.runner.visualstudio` is optional. |
| 7 | `vstest` | Custom xUnit v2 frameworks, NUnit < 3.14, classic MSTest, or multi-adapter projects (`*TestAdapter.dll`) | Limited (xUnit v2 has none) | In-process VSTest adapter; no `vstest.console` or `testhost`. |

Pass `--host <xunit|xunit2|mtp|tunit|nunit|mstest|vstest>` (or `"host"` in
`.mutato/config.json`) to override auto-selection. Removed older spellings
(`tunit-direct`, `mtp-inproc`) fail fast with their replacements (`tunit`,
`mtp`).

## Per-host details

### xUnit v3 (`--host xunit`) and xUnit v2 (`--host xunit2`)

- **xUnit v3 (3.x and 4.x):** Auto-selected on `--host xunit` whenever
  `xunit.v3.core.dll` and `xunit.v3.runner.common.dll` are beside the tests.
  Mutato ships a driver per supported major and binds your suite's own xUnit
  copy. Discovery runs once per worker, each rerun takes under a millisecond,
  and Mutato owns `TestContext.Current.CancellationToken` so stalled tests
  cancel promptly in-process.
- **Other xUnit v3 majors:** Because an xUnit driver built for another major
  discovers zero tests, auto-selection routes unsupported majors (or suites
  without `xunit.v3.runner.common.dll`) to `--host mtp` if
  `xunit.v3.core.mtp-v2` is deployed. An explicit `--host xunit` across a major
  mismatch is refused up front.
- **xUnit v2 (`--host xunit2`):** Auto-selected whenever
  `xunit.execution.dotnet.dll` and `xunit.abstractions.dll` are beside the
  tests, driving xUnit v2 directly in-process without instantiating
  `xunit.runner.visualstudio` per run. Discovers once per worker, executes
  filtered fail-fast runs in priority-ordered stages, and honours
  `xunit.runner.json` (`preEnumerateTheories`, `methodDisplay`,
  `methodDisplayOptions`, `failSkips`, `culture`). `xunit.runner.visualstudio`
  is optional. Suites that declare a custom
  `[assembly: Xunit.TestFramework(...)]` or also deploy another framework's
  VSTest adapter fall back to `--host vstest` (which also remains selectable
  explicitly). Because xUnit v2 has no built-in test cancellation token,
  migrating to xUnit v3 is still recommended for cooperative cancellation (or
  linking `MutationTesting.CancellationToken` from `Mutato.Testing` — see
  [Cooperative hooks](/docs/hooks/)).

### TUnit (`--host tunit`)

TUnit suites default to `--host tunit` (`tunit-runner` is still accepted as an
older alias). Mutato drives TUnit's own engine in-process:

- Discovers tests once per worker and runs each mutant's covering tests as one
  TUnit session, skipping the per-run Microsoft.Testing.Platform pipeline (saving
  roughly 85 ms per run).
- Preserves TUnit hooks, constructor and property injection, data sources,
  conditional skips, and parallel constraints, so verdicts match TUnit's own
  runner.
- Supplies Mutato's mutant deadline through the `CancellationToken` parameter
  TUnit injects into test methods.
- Falls back to `--host mtp` if it cannot bind the suite's TUnit directly.

### NUnit (`--host nunit`)

NUnit **3.14 and later** (4.x preferred) defaults to `--host nunit`, driving the
suite's own `nunit.framework.dll` directly in-process with no VSTest adapter or
NUnit engine in between:

- Loads the suite once per worker and runs each mutant's covering tests in a few
  milliseconds instead of the VSTest adapter's ~50–70 ms, stopping at the first
  failing test.
- `NUnit3TestAdapter` is optional — only `nunit.framework.dll` is required.
- Matches `dotnet test` conventions: test output directory as working directory,
  adapter-compatible test names, serial execution, and `[Explicit]` tests
  skipped.
- **Two differences from the VSTest adapter:**
  1. `[Random]` arguments use one fixed seed so every worker draws the same
     values.
  2. Run history keeps `nunit`-host verdicts separate from `vstest`-host ones,
     so the first run after switching reuses nothing from the old host.
- **Fallback and override:** NUnit versions older than 3.14, or projects that
  also deploy another framework's VSTest adapter beside NUnit, fall back to
  `--host vstest`. On any NUnit suite that deploys `NUnit3TestAdapter`, you can
  pass `--host vstest` explicitly to run through the adapter instead.

### MSTest (`--host mstest` and `--host vstest`)

Executable MSTest projects (`<EnableMSTestRunner>true</EnableMSTestRunner>`) on
**Microsoft.Testing.Platform 2.3.1 or later in the 2.x series** default to
`--host mstest` (also selected when you pass `--host mtp`). It uses inline test
boundary notifications for reliable per-test coverage.

**Configuration and runner settings:**

- Reads the built `<test-assembly>.testconfig.json` (copied from
  `testconfig.json` by MTP) and the project's MSBuild `RunSettingsFilePath`
  (resolved relative to the test project, as well as MTP's runsettings
  environment variables).
- Applies MSTest settings, test run parameters, and environment variables to all
  workers. (Settings cannot override `MUTATO_*`, `MUTANT_*`, or
  `DOTNET_STARTUP_HOOKS`, and MSTest itself rejects defining MSTest settings in
  both JSON and `.runsettings` at once.)
- Intersects any configured MSTest filter with Mutato's `--test-class` /
  `--exclude-test-class` selection.
- Forces serial execution **within** each worker for accurate coverage
  attribution; `--workers` still runs different mutants concurrently.
- Ignores `maximum-failed-tests` because MSTest's native failure limit sets
  process-wide adapter state that would stop subsequent warm runs in the same
  worker.
- Checks `minimum-expected-tests` on the baseline only, and only when no
  `--test-class` selection narrows the suite.
- Registers MSTest alone, without optional MTP extensions for retry, coverage,
  or reporting: unsupported `commandLineOptions` (such as `report-trx`) are
  dropped and listed at setup.
- **Custom `AddMSTest` refused:** An app with a custom `Main` that calls
  `AddMSTest` itself is refused because its assembly list is known only to the
  app's own code. Use the generated MSTest entry point (`EnableMSTestRunner`
  with no custom `Main`), or pass `--host vstest` if all tests live in that
  assembly.

**CPU trade-off vs `--host vstest`:**

Each native MSTest run builds a fresh MTP test application and rediscovers the
suite, then stops at the first failing test. That fixed cost grows with suite
size (a few milliseconds on a few hundred tests; roughly 50 ms on 3,500 tests
with data rows). In measurements, `--host mstest` used 10–40% more CPU than
`--host vstest` at similar wall time. If your project has no `testconfig.json`
or `.runsettings` options that affect test execution, `--host vstest` trims that
CPU.

Classic MSTest projects and MTP **2.0–2.3.0** apps automatically fall back to
`--host vstest` (when `MSTest.TestAdapter` is deployed) without applying native
MTP runner settings; `--host mstest` refuses MTP versions below 2.3.1.

### Microsoft.Testing.Platform (`--host mtp`)

The framework-agnostic MTP host requires **MTP 2.x**. Mutato loads it in an
isolated load context so your suite's own MTP 2.x assembly wins. Suites built on
MTP 1.x are refused up front because the 1.x → 2.x break relocated platform
types (`IDataConsumer`), which would throw `TypeLoadException` at registration.

Because MTP test IDs can depend on the assembly path, `--host mtp` runs every
process in the build output directory rather than per-process sibling copies
(see [Per-process output folder isolation](/docs/performance-and-history/#per-process-output-folder-isolation))
and warns if the coverage pass observes tests writing there.

### VSTest compatibility host (`--host vstest`)

Loads every `*TestAdapter.dll` beside the test assembly directly in-process
(ordered by name) with serial execution and no `vstest.console` or `testhost`.
It serves as the compatibility path for xUnit v2, NUnit before 3.14, classic
MSTest, and mixed-adapter projects.

## Snapshot testing with Verify

Snapshot libraries such as [Verify](https://github.com/VerifyTests/Verify)
normally refuse to run the same test twice in one process or write `.received.`
files beside your sources when a snapshot mismatches. Mutato handles Verify
automatically inside its hosts:

- **Automatic rerun support:** Calls
  `VerifierSettings.DisableRequireUniquePrefix()` before the first verification
  (logged on a `quirks` line), without modifying your project.
- **Verify 33.9.0 and later (recommended):** Every test process starts with
  `Verify_AssertOnly=true` and `Verify_FailFast=true`. A failing snapshot test
  writes no `.received.` file to disk, `AutoVerify` cannot overwrite an approved
  snapshot with a mutant's output, and a mismatch fails immediately without
  building a diff — making kills both final and cheaper.
- **Verify 19 to 33.8:** Older versions ignore those environment variables and
  write `.received.` files that parallel workers can share. Mutato detects
  kills naming a `.received.` file, rechecks them safely, and deletes leftover
  `.received.` files after the run.
- **Verify 11 to 18:** Lacks `DisableRequireUniquePrefix()`, so reruns fail
  in-process. Mutato forces the idempotence check even under `--no-recheck` and
  reports whether warm verdicts can be trusted.

Commit all `.verified.` snapshots before mutating: a missing snapshot fails the
baseline.

:::note
Upgrading from Verify 32 or earlier? Verify 33 adopted the
[Open Source Maintenance Fee](https://github.com/VerifyTests/Verify/blob/main/docs/maintenance-fee.md),
and the build stops with error `SC021` until the project declares a license
property.
:::

Set `MUTATO_NO_QUIRKS=1` to disable all Verify quirk handling, including
`Verify_AssertOnly`, `Verify_FailFast`, `DisableRequireUniquePrefix()`, and the
`.received.` snapshot recheck.

## Diagnosing test discovery with `mutato probe`

If Mutato refuses your suite (such as on an MTP 1.x version mismatch) or aborts
with `"baseline ran NO tests"`, ask the test assembly's own runner what it sees:

```bash
mutato probe test/YourProject.Tests/bin/Debug/net10.0/YourProject.Tests.dll
```

```text
probing YourProject.Tests.dll over Microsoft.Testing.Platform server mode (discovery only — no tests are run)
  platform:      test-anywhere 2.4.0
  protocol:      1.0.0
  multi-request: not advertised
  tests:         412 discovered in 0.6s
```

`mutato probe` launches the test assembly in Microsoft.Testing.Platform **server
mode** over a loopback socket — discovery only, with no tests executed and
nothing mutated. Because it speaks JSON over a socket instead of loading MTP
types into Mutato, it runs against your suite's *own* platform version:

- **Healthy count discovered:** Your test assembly and its runner are fine; the
  problem is how Mutato hosts the suite (include the `mutato probe` output in a
  bug report).
- **Zero tests or startup error:** The suite itself is failing to discover tests
  even under its own runner; check `dotnet test`, runner packages, or target
  framework settings first.

Mutato also runs this probe automatically whenever it hits an MTP 1.x refusal or
a zero-test baseline abort.
