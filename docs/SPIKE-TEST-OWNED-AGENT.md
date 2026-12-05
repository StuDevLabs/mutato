# Spike: the test-owned worker (agent)

**Status:** spike, Dec 5 2026, branch `multi-process-runtime-isolation`. Behind `MUTATO_AGENT=1`; off by default.
**Question:** mutato's workers are separate processes already, but each one is *mutato's* process
(`dotnet exec Mutato.Cli.dll --worker`) with the suite loaded into it. Can the process be the *suite's* own, with
mutato as a guest, and does that retire the class of bugs where mutato's runtime, `deps.json` or assemblies leak into
the suite?

## The problem

The classic worker's process identity is mutato's, so everything process-wide is mutato's until something rewrites it:

| Process-wide fact | Classic worker | Compensation (and the bug that forced it) |
|---|---|---|
| Runtime version | mutato's net10 (newer suites: theirs, #807) | `WorkerRuntimeConfig` synthesis. A net8/net9 suite still runs on net10 |
| Startup switches (InvariantGlobalization, GC) | mutato's | merged into the synthesized runtimeconfig (#803) |
| Trusted platform assemblies | mutato's 58 files: Roslyn 5.6, FSharp.Core, MTP, ObjectModel, xUnit 3.2.2, Protobuf | `SuiteTrustedAssemblies` rewrites the AppContext value (#766), but the binder keeps mutato's |
| Default-context binds | mutato's copy wins | `LastChanceResolver` + fallback context (#298, still breaks FsToolkit #340), `ShadowedInternals` gate (#565), per-host isolated contexts (#64, #77) |
| `deps.json` / DependencyContext | mutato's | `APP_CONTEXT_DEPS_FILES` rewrite (Carter, #92) |
| Native search path | mutato's | `SuiteNativeLibraries` (#503) |
| Base directory, cwd | mutato's bin | `APP_CONTEXT_BASE_DIRECTORY` rewrite (MvcTesting) |
| Entry assembly | Mutato.Cli | `Assembly.SetEntryAssembly` (a .NET 10 API, which is why the drivers built for net10) |

The cold path for MTP/TUnit is a bare `dotnet exec tests.dll` (the suite's own runtime), so for a net8 suite the warm
verdict and its cold second opinion ran on **different runtimes**.

## What the spike built

`src/Mutato.Agent` (`mutato-agent.dll`, net8.0): a [startup hook](https://github.com/dotnet/runtime/blob/main/docs/design/features/host-startup-hook.md).
The orchestrator starts the suite's own app, `dotnet exec tests.dll`, with `DOTNET_STARTUP_HOOKS=<agent>` and the
worker arguments in `MUTATO_AGENT_ARGS`. The runtime calls `StartupHook.Initialize` before the suite's `Main`. The
agent takes the process over: it serves the same stdio protocol (`WarmHostLoop`) and exits, so neither a VSTest app's
empty `Main` nor an MTP app's own one ever runs.

- **Every process-wide fact is the suite's by construction**: its runtimeconfig picks the runtime, its `deps.json`
  fills the trusted assemblies and the native path, its folder is the base directory, its assembly is the entry
  assembly. `AgentEntry` is `WorkerEntry` minus every compensation in the table above.
- **The agent carries no third-party code.** Beside it ship only `Mutato.Runtime`, `Mutato.HostContract` and the
  framework drivers (`Mutato.MtpDriver`, `Mutato.XunitDriver`), resolved by a default-context `Resolving` handler that
  answers only for `Mutato.*` names. Nothing of mutato's can shadow a suite assembly, because nothing of mutato's is in
  the trusted list.
- **Drivers load in `SuiteBoundLoadContext`**, which holds the driver alone and answers each of its references with the
  default context's copy *by simple name*. Pidgin ships MTP 2.1.0 against the driver's 2.3.1 floor: the default context
  refuses an older copy, and this context binds it as the classic worker's test-rooted context does, but with one
  identity per assembly (no second copy of the suite).
- **The worker's own source is shared**, not forked: the agent project links the CLI's worker files
  (`WarmHostLoop`, `WorkerProtocol`, the MTP/TUnit/NUnit/xUnit-4 hosts, `TestSelection`, ...). It took
  `#if MUTATO_AGENT` in two places (the host registry, the driver context) plus three small portability edits
  (`Convert.ToHexStringLower`, `TestNames.Escape` → `WorkerProtocol.EscapeName`, `SetEntryAssembly` by reflection in
  `TestEntry`).
- **Hosts served:** mtp, tunit, nunit, xunit with the 4.x driver, and xUnit 3.x suites that deploy the MTP adapter
  (through mtp). **Not served:** the VSTest host and the xUnit 3.x in-process host, which compile against mutato's
  own `Microsoft.TestPlatform.ObjectModel` / `xunit.v3.runner.utility`. Those pools fall back to the classic worker.
- The run history keys agent runs apart (`RuntimeSetup` gets an `agent;` prefix): the runtime differs for older suites.

Drivers and `Mutato.HostContract` now target net8.0 so they load on any supported runtime. The classic worker gets
the same behaviour as before (`TestEntry` repoints the entry assembly by reflection on .NET 10).

## Results

All runs `--no-history`, Release build of the spike, same checkout per pair, timed pairs under
`~/.cache/perf-timing.lock`. Data and scripts: `~/.cache/agent-spike/` (`runs/`, `scripts/ab2.sh`, `cmp.py`, `phases.py`).

### Correctness: what the classic worker gets wrong

| Case | Classic worker | Agent |
|---|---|---|
| Synthetic net8 TUnit suite asserting `Environment.Version.Major == 8` | **red baseline**: ran on net10 | green, 34 K / 9 S (= net10 fixture) |
| Synthetic net11 suite asserting `== 11` | green (#807) | green |
| Pidgin, `--host xunit` (#565, DocTest's Roslyn 4.12 vs mutato's 5.6) | **red baseline**: `MissingMethodException` in `Microsoft.CodeAnalysis` | n/a (agent routes 3.x+MTP-adapter suites to mtp); agent mtp: green, 149 tests |

### Parity: same verdicts where the classic worker works

| Suite | Host | Mutants | classic vs agent | Noise floor (same mode twice) |
|---|---|---|---|---|
| KnownVerdicts fixture | tunit | 43 | 0 differ | – |
| TestRuntimeConfig, BaseDirectory, NativeAssets ×2, MtpRollForward, NUnitNative, XunitV3Four fixtures | mtp / tunit / nunit / xunit-4 | 2–7 each | 0 differ | – |
| NCalc | tunit | 647 | 0 differ (both orders) | – |
| DynamicExpresso (net9: classic on net10, agent on net9) | nunit | 1,548 | 0 differ | – |
| Pidgin | mtp | 1,169 | 3 / 1 differ (runs 1 / 2) | 1 (classic), 1 (agent) |
| Scriban | nunit | 8,109 | 17 / 1 differ (runs 1 / 2) | 16 (classic) / 2 (agent) |

The fixtures are the ones written for the classic worker's compensations. The agent passes them with none of the
compensations present. Pidgin's flips involve the same leaked console line (`Waiting 10 seconds for foreground threads
to exit.`) in both modes; Scriban's are first-touch/unverified churn that classic shows against itself.

### Cost

Per phase, build excluded (build is cached by whichever run goes second):

| Suite | coverage classic / agent | warm classic / agent |
|---|---|---|
| NCalc (agent first) | 5.9 / 5.9 s | 14.0 / 14.2 s |
| DynamicExpresso | 5.8 / 5.0 s | 32.2 / 29.6 s |
| Pidgin r1 | 3.0 / 2.8 s | 45.5 / 45.8 s |
| Scriban r2 | 5.3 / 5.3 s | 101.0 / 99.2 s |

Wall and CPU are flat: the process count, the protocol and the hosts are unchanged; only who owns the process changed.
Peak RSS is within noise (Scriban 2.4 / 2.3 GB, Pidgin 3.0 / 3.1 GB).

## Findings

1. **It works, and it is cheap.** A startup hook gives full suite fidelity with no change to the protocol, the hosts'
   logic or the cost. The agent is ~190 lines of its own (hook, entry, `TestEntry`, the driver context) plus the linked worker sources.
2. **The default context is strict about versions; a driver needs a simple-name context.** Loading a driver straight
   into the default context failed on the first real suite (Pidgin's MTP 2.1.0 < 2.3.1). `SuiteBoundLoadContext`
   fixes it without reintroducing a second copy of anything. Version floors stay real (a missing API still fails at the
   call), exactly as today.
3. **Startup hooks run before `Main`, so a VSTest app's empty `Main` doesn't matter.** The agent never returns.
4. **The hook and its arguments must not leak to children.** `Initialize` removes itself from `DOTNET_STARTUP_HOOKS`
   (keeping a user's own hooks, which run first) and clears `MUTATO_AGENT_ARGS`, so a `dotnet` the tests launch isn't
   taken over.
5. **AutoMocker's generator tests (#766) could not be tried**: they are MSTest, and mutato runs MSTest only through
   the VSTest host, which the spike does not serve. The `TpaCompile` fixture (#766's) is xUnit v2/VSTest for the same
   reason.

## What it would retire

Once VSTest and xUnit 3.x have drivers and the agent is the only worker: `LastChanceResolver` (253 lines, and #340
with it), `SuiteTrustedAssemblies` (165), `SuiteNativeLibraries` (59), the runtimeconfig synthesis in `WorkerPool`
(~150), `ShadowedInternals` and its gate (~140), `TestScopedLoadContext` (~70), `WorkerEntry`'s fix-ups, the xUnit 3.x
host (359, replaced by a driver as #729 proposes), and their tests (`ShadowedInternalsTests`,
`SuiteTrustedAssembliesTests`, `WorkerRuntimeConfigTests`). Mutato.Cli would drop its xUnit 3.2.2, ObjectModel and
MTP package references. The warm/cold runtime split for older suites disappears.

## Per-runner splits

With the suite owning the process, mutato no longer needs one build that serves every framework version. The process
is the suite's; what varies per suite is which **driver** the agent loads, and each driver is compiled against its own
family's floor:

- `Mutato.MtpDriver` (MTP 2.x, TUnit), `Mutato.XunitDriver` for xUnit 4.x (already), a new xUnit 3.x driver built
  against the oldest 3.x (#729), a VSTest driver against the oldest supported ObjectModel, the NUnit host (already
  reflection-only).
- A family that changes incompatibly gets another driver build (xUnit 3 and 4 already are). Only one family's driver
  ever loads into a given process, so they never meet and none caps another.
- The *entry point* doesn't need splitting: the suite's own app is the entry point, and the agent is one small,
  framework-free hook. Splitting at the driver keeps one protocol loop and one set of hosts' semantics.

## Open items before default-on

- **VSTest and xUnit 3.x drivers**, so every host runs in the agent (and AutoMocker/#766, FsToolkit/#340 can be tried).
- **Startup hooks can be disabled** (`System.StartupHookProvider.IsSupported: false` in a trimmed or AOT-minded test
  app's runtimeconfig). The parent should read that and fall back, or launch the testhost way
  (`dotnet exec --runtimeconfig tests.runtimeconfig.json --depsfile tests.deps.json mutato-agent.dll`), which keeps the
  runtime and deps but not the base directory or entry assembly.
- **A suite that ships `Mutato.Runtime` / `Mutato.Testing`** at another version: the trusted copy wins over the agent's.
  Fine while all copies alias corlib cells, but it needs a test.
- **Packaging**: `agent/` is copied into the CLI's build and publish output; the tool package and the RID packages
  aren't checked.
- **The gate's `host: mtp — ... binds mutato's own Microsoft.CodeAnalysis` line** still prints in agent mode, where it
  is no longer true.
- **TFM picking (#809)** is orchestrator-side and unchanged. With the agent there is no runtime reason left to cap it
  at mutato's own.
- An Engine.Tests fixture pair (net8 suite asserting its runtime; a suite on an older MTP than the driver floor) would
  pin both findings.
