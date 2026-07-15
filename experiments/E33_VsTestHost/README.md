# E33 — VSTest warm host spike

> **SHIPPED 2026-07-13** as `src/Mutato.Cli/VsTestWorker.cs` (auto-selected last via
> `HostSelect.Auto`, explicit `--host vstest`), with a cold one-shot mode (`--cold-run`) and
> engine fixtures `VsTestOnly` (xUnit v2) + `NUnitVsTest`. This directory stays as the
> measurement record.

**Question:** mutato fails fast on VSTest-only suites (xUnit v2, NUnit, classic MSTest — wayfinder #50).
Is a VSTest execution host inherently slow (→ "won't do"), or can it match the warm-host architecture?

**Verdict: viable, and fast.** Skip `vstest.console`/`testhost` entirely — load the VSTest adapter
(`*.testadapter.dll` beside the tests) **in-process** and drive its `ITestExecutor` directly with stub
`IRunContext`/`IFrameworkHandle` implementations. Tests run in the host process (the hard requirement
for `MutantContext` activation/coverage), and scoped re-runs are **0.5–2ms** — on par with the xUnit v3
native host (~0.5ms) and far under the MTP host floor (~27ms).

## Measured (net10.0, Release, M-series Mac)

| framework | adapter | discover (once) | scoped re-run p50 (1 test) | mutant flip |
|---|---|---|---|---|
| xUnit v2 2.9.3 | xunit.runner.visualstudio 2.8.2 | 76ms / 23 tests | **0.6ms** | ✅ fail→pass |
| NUnit 4.6.1 | NUnit3TestAdapter 5.0.0 | 76ms / 23 tests | **1.8ms** | ✅ fail→pass |
| MSTest 3.6.3 (VSTest mode) | MSTest.TestAdapter 3.6.3 | 54ms / 13 tests | **0.5ms** | ✅ fail→pass |

- **Re-runs don't re-discover.** `RunTests(IEnumerable<TestCase>)` with cached discovery-time
  `TestCase` objects (adapters serialize their own state into TestCase properties). Fresh executor
  instances per run cost nothing extra.
- **Serial execution is real, not a reporting artifact.** With
  `<DisableParallelization>true</DisableParallelization>` + `<NUnit><NumberOfTestWorkers>0</…>`,
  two 150ms tests in different classes/collections never overlapped (max observed concurrency 1,
  probed via `Interlocked` counters inside the test assembly, all three adapters).
- **In-proc state flows.** Host flips a static in the test assembly via reflection → scoped run fails;
  flips back → passes. That is exactly the `MutantContext.ActiveId` activation shape. (And mutato's
  corlib state cells make this ALC-proof even if an adapter loads tests into a custom ALC.)
- **`RecordStart`/`RecordEnd` bracket cleanly** under serial execution → a VSTest
  `CurrentTestResolver` is "static uid set in RecordStart, cleared in RecordEnd". NUnit could later
  upgrade to its AsyncLocal `TestExecutionContext` for parallel COVER; xUnit v2 has no ambient
  context, so serial + bracketing is the generic story.
- Hang handling: `ITestExecutor.Cancel()` exists; combine with the existing per-test watchdog +
  worker-respawn design.

## Shape of a real implementation

A `VsTestWorker` mirroring `MtpWorker` behind the same READY/COVER/RUN protocol:

1. Resolve deps from the test dir (same trick as `WorkerEntry`), find `*.testadapter.dll`, reflection-load
   its `ITestDiscoverer`/`ITestExecutor` (stable `Microsoft.VisualStudio.TestPlatform.ObjectModel` ABI —
   one new small package ref for Mutato.Cli).
2. Discover once per worker (~60–80ms), keep `TestCase` list; uid = `TestCase.Id`.
3. COVER: serial full run (runsettings above), coverage attribution via RecordStart bracketing,
   per-case durations from `TestResult.Duration`.
4. RUN m: set `ActiveId`, `RunTests(coveringCases)`, first `Failed` outcome = killed. No framework
   fail-fast option in this API — bail by calling `Cancel()` after the first recorded failure.
5. Orchestrator: the #50 fail-fast gate routes to this host instead of erroring
   (auto-detect: no MTP/xunit-v3 marker + a `*.testadapter.dll` present).

## Caveats / not covered by the spike

- One adapter version each. The ObjectModel adapter interfaces are ancient and stable, but old
  adapters (xunit.runner.visualstudio 2.4.x, NUnit3TestAdapter 3.x, MSTest 1.x/2.x) need a sweep;
  ObjectModel forward-binding (host 17.14 vs adapter's older ref) worked here, assumed generally.
- net48-only test projects remain out of scope (mutato's host is modern-.NET; most VSTest-only
  suites that matter for us multi-target or run on Core).
- Expensive per-run framework fixtures (collection/assembly fixtures) re-execute per RUN — same
  tradeoff the MTP host already accepts (it rebuilds the whole MTP app per run).
- Real-suite validation pending: point the future `--host vstest` at a real xUnit v2 OSS repo
  (huge population: anything not yet on v3).

## Files

- `Host/` — the spike host: adapter load, discovery, benchmarks, serial probe, mutant-flip check.
- `XunitV2Tests/`, `NUnitTests/`, `MSTestTests/` — trivial suites incl. `Probe` (concurrency) and
  `Calc.Mode` (activation stand-in).

Repro: `dotnet build <each> -c Release`, then
`dotnet Host/bin/Release/net10.0/Host.dll XunitV2Tests/bin/Release/net10.0/XunitV2Tests.dll`.
