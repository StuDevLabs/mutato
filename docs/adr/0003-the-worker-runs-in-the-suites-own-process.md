# The worker runs in the suite's own process

**Status:** accepted, Dec 5 2026. Spike and measurements: [SPIKE-TEST-OWNED-AGENT.md](../SPIKE-TEST-OWNED-AGENT.md).
Retires the compensations behind #298, #340, #503, #565, #766, #803, #807 and #809; closes #729.

## Context

Mutato's warm workers and cold one-shots were separate processes from the start, but each was *mutato's* process:
`dotnet exec Mutato.Cli.dll --worker`, with the suite loaded into it. Everything process-wide was mutato's until
something rewrote it: the runtime (net10, so a net8 suite ran on net10 warm and on net8 in a bare cold exec), the
startup switches, the trusted platform assemblies (Roslyn, FSharp.Core, MTP, VSTest's ObjectModel, xUnit 3.2.2), the
deps.json, the native search path, the base directory and the entry assembly. Each of those had a compensation, and
most compensations came from a bug a real suite hit:

| Process-wide fact | Compensation | Bug |
|---|---|---|
| Runtime and startup switches | runtimeconfig synthesized from both configs | #803, #807 |
| Trusted platform assemblies | AppContext rewrite (the binder still kept mutato's) | #766 |
| Default-context binds | last-chance resolver + fallback context, shadowed-internals gate, per-host load contexts | #298, #340, #565, renovate #64 |
| deps.json | `APP_CONTEXT_DEPS_FILES` rewrite | Carter (#92) |
| Native search path | `SuiteNativeLibraries` | #503 |
| Base directory, cwd | `APP_CONTEXT_BASE_DIRECTORY` rewrite | alba |
| Entry assembly | `Assembly.SetEntryAssembly` (.NET 10 only) | – |

Each compensation fixed the case it was written for and left the bug class open: the trusted list was rewritten but
not rebound, the fallback context fixed #298 and broke FsToolkit (#340), and a test framework mutato also compiled
against (xUnit 3.2.2, ObjectModel) capped what suites it could read.

## Decision

The worker is the suite's own test app. The orchestrator starts `dotnet exec tests.dll` from the test folder with
`DOTNET_STARTUP_HOOKS` naming mutato's **agent** (`mutato-agent.dll`, src/Mutato.Agent, net8.0) and the worker
arguments in `MUTATO_AGENT_ARGS`. The runtime calls the agent before the suite's `Main`; the agent serves the worker
protocol over stdio and exits, so the suite's own `Main` (empty for a VSTest app) never runs. The cold one-shot is
the same recipe with `--cold-run`.

- **Everything process-wide is the suite's by construction**, as under `dotnet test` (one switch aside, below). None of the compensations
  above exists any more.
- **The agent carries no third-party code.** Beside it ship only `Mutato.Runtime`, `Mutato.HostContract` and the
  framework **drivers**, in `agent/` apart from mutato's own assemblies. A default-context `Resolving` handler answers
  only `Mutato.*` names from there, so nothing of mutato's can shadow a suite assembly.
- **Framework code lives in drivers, one per framework family, each compiled against the family's oldest supported
  version**: MTP and TUnit (`Mutato.MtpDriver`), xUnit v3 3.x (`Mutato.Xunit3Driver`) and 4.x
  (`Mutato.XunitDriver`, the same source), VSTest adapters (`Mutato.VsTestDriver`, ObjectModel 17.0). NUnit needs
  none (reflection over `FrameworkController`). A driver loads in `SuiteBoundLoadContext`, which answers each of its
  references with the default context's copy *by simple name*: the default context refuses an older copy than the
  driver was built against (Pidgin's MTP 2.1.0 against the driver's 2.3.1), and the version is a floor, not a pin.
  Only one family's driver loads into a given process, so a family that breaks its API gets another driver build, not
  a lowest common denominator.
- **The hosts that stand in for testhost (`vstest`, `xunit2`, `nunit`) probe the test folder** for names the default
  context could not bind, as testhost does (`TestFolderProbe`): adapter packages copy their own dependencies there
  without a deps.json entry, and a suite can deploy an older copy of a dependency than its target was compiled against,
  which the default context refuses. xUnit v3, TUnit and MTP suites run as their own app, where nothing probes, so
  their hosts don't either.
- **Tests older than the agent start rolled forward**: a runtimeconfig asking for .NET before 8 (net6.0,
  netcoreapp3.1) would start a runtime the net8.0 agent can't load on, so its app starts with
  `dotnet exec --roll-forward LatestMajor`, on the newest .NET installed, where the old worker ran it on mutato's own.
  Its history setup is marked `latest-major:<N>;` with the newest release major installed beside mutato's runtime,
  so installing a new major stops reuse.
- **Tests with startup hooks off start from a one-switch copy of their runtimeconfig.** PublishAot and PublishTrimmed
  write `System.StartupHookProvider.IsSupported: false` into the build's runtimeconfig. A Debug build's
  runtimeconfig.dev.json turns hooks back on (for hot reload), so only a Release build is affected; its workers start
  with `dotnet exec --runtimeconfig <copy>`, the suite's file with that one switch on. The build output is untrimmed,
  so nothing the switch guards is missing. This is the one process-wide fact mutato still edits.
- **Tests with no runtimeconfig are refused at the gate**: there is no app to start.
- **The run history keys a setup by the tests' own runtimeconfig** (`WorkerPool.RuntimeKey`), the one file every
  worker and cold exec starts from. The verdict epoch moves to 20.
- **The TFM picker no longer caps at mutato's runtime** (#809): a net10 mutato measures net11 tests on net11.
- **`BindMissOdometer` stays, as a counter only**: it no longer resolves anything, and its #298 guard keeps its
  healthy half (the fixture's failure mode needed mutato's FSharp.Core in the trusted list, which can't happen now).

## Consequences

- Mutato.Cli no longer references xUnit, VSTest's ObjectModel or MTP; the drivers' packages never reach the tool
  package. `--worker` is gone.
- The orchestrator process and the worker process share source (the protocol, the host registry, the hosts), which
  the agent compiles from `src/Mutato.Cli/` by link; Cli.Tests keeps testing the hosts through Mutato.Cli.
- A suite that ships its own `Mutato.Runtime` at another version binds its own copy, not the agent's. That is fine
  while every copy aliases the same corlib state cells (MutantContext), as today.
- The cost is unchanged: the process count, the protocol and the hosts are the same, only the process's owner
  changed (spike: coverage and warm phases within noise on four suites).
- Rejected: isolating mutato inside the suite-loaded process by load contexts alone (the old model), which cannot
  change the runtime, the startup switches or the trusted list; and a separate launcher per framework, which the
  startup hook makes unnecessary, since the suite's app is already the right entry point.
