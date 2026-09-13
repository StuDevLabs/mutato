# Design: an in-process MTP warm host (framework-agnostic test runner)

Status: **BUILT — `src/Mutato.Cli/MtpWorker.cs`, opt-in via `--host mtp`** (E28 spike +
implementation, 2026-07-01). Validated on Polly.Core (xUnit v3) and SampleLib.Tests
(TUnit) through the same worker. The design below was written before building; the
**E28 findings** section at the end records where reality differed.

## Why

The current warm worker hosts xUnit v3 via `Xunit.v3.InProcessFrontController`. It works,
but it cost us the two worst surprises of the whole project:

- `TestContext.Current` threw on Polly's pooled/async threads (worked around by hardening
  `MutantContext.Hit`), and
- we had to reverse-engineer discovery/pipeline setup that a normal test host does for us.

And it's **framework-locked**: a TUnit or NUnit target needs a whole new adapter. MTP is the
sanctioned host that both xUnit v3 and TUnit already plug into, so hosting *through MTP*
removes the reverse-engineering and makes the runner framework-agnostic in one move.

## The key reframe: in-process **builder**, not server mode

Earlier I assumed "MTP host" meant MTP **server mode** — launching the test assembly as a
separate long-lived process and driving it over a protocol. That path needs cross-process
`ActiveId` (a memory-mapped file or similar), because the test process is not ours.

The right design is the **in-process MTP *builder*** — the same thing E16 already does for
TUnit (`experiments/E16_CecilWarmPool/Program.cs`):

```csharp
ITestApplicationBuilder builder = await TestApplication.CreateBuilderAsync(args);
TUnit.Engine.Framework.TestingPlatformBuilderHook.AddExtensions(builder, args); // framework hook
builder.TestHost.AddDataConsumer(_ => collector);                              // our results sink
using ITestApplication app = await builder.BuildAsync();
await app.RunAsync();
```

The **worker process is the MTP host**, so `MutantContext.ActiveId` is still a plain static
we set directly before each run — no cross-process state. This is strictly simpler than
server mode *and* framework-agnostic.

## What changes / what stays

- **Stays:** the whole orchestrator (`Program.cs`) — instrument, coverage pass, adaptive
  timeout, parallel sharding, cold `.cctor` subprocess, crash-respawn — and the worker's
  stdin protocol: `COVER <file>`, `RUN <id> <timeoutMs>\t<uid>…`, `RES <id> <p> <f> <cancelled>`,
  `BYE`. Only the *inside* of the worker's discover/run changes.
- **Changes:** `XunitV3Worker` becomes `MtpWorker`. Replace `InProcessFrontController` +
  `Find`/`Run` with the MTP builder above. Results come from an `IDataConsumer` that reads
  `TestNodeUpdateMessage` (Passed/Failed/Timeout states) — exactly E16's `Collector`.
- **Coverage** is unchanged in shape: during `COVER`, run the whole suite with
  `MutantContext.Recording = true`; the woven `Hit(id)` records `mutantId → covering test`.
  Per-test attribution needs the current test id at `Hit` time — via a `[BeforeEvery]`-style
  hook (TUnit, E16's `CoverageHook` setting `MutantContext.CurrentTest`) or MTP's per-test
  context. This is the one piece that is *slightly* framework-specific and must be handled
  per adapter (see open questions).
- **Coverage filtering** on `RUN`: pass the covering test uids as MTP `--filter-uid`
  arguments (E11/E16 proved this), so only covering tests run — same as today.

## Framework-agnostic bootstrap (the crux)

E16 hardcodes TUnit's `TestingPlatformBuilderHook.AddExtensions`. To be generic, the host
must invoke *the loaded test assembly's* framework registration. MTP's source generators
emit a hook type named `TestingPlatformBuilderHook` with a static
`AddExtensions(ITestApplicationBuilder, string[])`. So the host can, by reflection over the
test assembly + its referenced framework assemblies, find every such hook and invoke it:

```csharp
foreach (var asm in loadedFrameworkAssemblies)
    if (asm.GetType("...TestingPlatformBuilderHook") is { } hook)
        hook.GetMethod("AddExtensions").Invoke(null, new object[] { builder, args });
```

**Open question to verify first:** does xUnit v3 (`xunit.v3.mtp-v2`) expose the same
`TestingPlatformBuilderHook.AddExtensions` convention, or a different MTP registration entry?
A 30-minute reflection spike over `Polly.Core.Tests.dll`'s framework assemblies answers this
and de-risks the whole design. If the convention holds for both TUnit and xUnit v3, the host
is genuinely framework-agnostic; if not, keep a tiny per-framework registration shim.

## Tradeoffs vs today

- **Re-discovery per run.** The MTP builder discovers on each `RunAsync` (~30–50 ms,
  E11/E16-measured) rather than `InProcessFrontController`'s discover-once. With coverage
  `--filter-uid` this stayed ~58 ms/mutant in E16, comparable to today's ~57 ms — so the
  robustness/agnosticism is ~free. (If it ever matters, MTP may support discover-once via a
  reused app instance; not needed initially.)
- **Console hijack.** MTP takes over `Console.Out` during `RunAsync` (memory note). The
  worker already routes IPC to a raw stdout fd and diverts `Console.Out` to stderr, so this
  is handled — keep that.
- **Robustness.** MTP runs the assembly's real pipeline (fixtures, assembly startup), so the
  `TestContext`/pipeline-startup issues should not recur.

## Cancellation & the per-hang respawn (worth checking here)

The current biggest full-run cost is that Polly's hangs are uncancellable native waits, so
each costs a hard-kill + respawn (re-discovery). `RunAsync` takes a cancellation token —
**verify whether MTP cancels a hung run more cleanly than `InProcessFrontController` did**
(0–2/125 cancelled today). If MTP unwinds hangs cooperatively, the worker could stay alive
(no respawn) and the full-run wall time drops materially. This is the single highest-value
thing to measure while building the MTP host, and may matter more than the host swap itself.

## Step-by-step plan

1. **Spike (30 min):** reflect over `Polly.Core.Tests.dll` framework assemblies for
   `TestingPlatformBuilderHook.AddExtensions`. Confirm the convention for xUnit v3 (and TUnit).
2. `MtpWorker`: build the MTP host (builder + generic hook invocation + `IDataConsumer`
   collector reading `TestNodeUpdateMessage`). Reuse E16's `Collector`/`CoverageHook`.
3. Wire `COVER`/`RUN`/`RES` to it (protocol unchanged); `RUN` filters via `--filter-uid`;
   capture per-case durations for the adaptive timeout (as today).
4. Per-test coverage attribution: TUnit hook (E16) or MTP per-test context; make the
   attribution mechanism pluggable per framework.
5. Validate on Polly (xUnit v3): baseline green, 73–74 % score unchanged, wall time. Then
   validate on SampleLib.Tests (TUnit) through the *same* worker — the framework-agnostic proof.
6. Measure MTP cancellation behaviour on hangs; if it unwinds cleanly, drop the respawn path
   for cancellable frameworks.

## Files

- Replace/augment `src/Mutato.Cli/XunitV3Worker.cs` → `MtpWorker.cs`.
- Reference MTP packages (`Microsoft.Testing.Platform`) instead of (or alongside) the
  xUnit v3 in-proc runner packages. The framework DLLs still resolve from the target test
  dir at runtime (existing `AssemblyResolve` in `Program.cs`'s `--worker` branch).
- Orchestrator (`Program.cs`) is unchanged.

Prior art in-repo: `experiments/E16_CecilWarmPool` (MTP/TUnit warm pool + `--filter-uid`
coverage + `IDataConsumer`) is the working template to copy from.

---

## E28 findings (what the spike + build actually showed)

Spike scripts: `experiments/E28_MtpHook/` (`probe.cs`, `sig*.cs`, `host.cs`).

1. **The `TestingPlatformBuilderHook` convention does NOT hold for xUnit v3.** The MSBuild
   generator emits a per-assembly aggregator `<TestAsm>.SelfRegisteredExtensions.
   AddSelfRegisteredExtensions(ITestApplicationBuilder, string[])` (which registers
   telemetry/code-coverage/CI-logger extensions, *not* the framework), and xUnit's generated
   entry point only enters MTP mode for `--server` / `--internal-msbuild-node` — otherwise it
   runs the native console runner. xUnit's sanctioned MTP entry is
   `Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework.RunAsync(string[] args,
   Action<ITestApplicationBuilder, string[]> extensionRegistration)` in
   `xunit.v3.mtp-v2.dll` (name is protocol-versioned: probe `-v2` then `-v1`). The callback
   receives the builder — that is where our `IDataConsumer` goes. TUnit keeps the
   `TUnit.Engine.Framework.TestingPlatformBuilderHook.AddExtensions` convention. So: a small
   per-framework *invocation shim* (~15 lines of reflection each, `FrameworkShim` in
   `MtpWorker.cs`); collector, protocol, coverage, filtering all shared.

2. **The xunit adapter locates the test assembly via `Assembly.GetEntryAssembly()`**
   (proven by IL). A host must repoint it: `Assembly.SetEntryAssembly(testAsm)` — a **.NET 10
   API**, which is why `Mutato.Cli` retargeted net8.0 → net10.0 (a net10 runtime warm-hosts
   net8/net9 test assemblies; true per-TFM workers remain future work).

3. **MTP assembly versioning is strict-ish:** .NET binds found >= requested. The adapter is
   compiled against a specific MTP version (xunit 3.2.2 → MTP 2.0.2), and the xunit compile-time
   packages drag an OLD `Microsoft.Testing.Extensions.TrxReport.Abstractions` (1.9.1) into our
   bin which then LOSES to the adapter's 2.0.2 request. Fix: the CLI references the newest
   stable `Microsoft.Testing.Platform` + `Microsoft.Testing.Extensions.TrxReport.Abstractions`
   (2.2.3) so every adapter reference rolls forward onto ours.

4. **Uids line up.** xUnit v3's `TestContext.Current.TestCase.UniqueID` (read by the coverage
   resolver, compiled expression — beware: `UniqueID` lives on a base interface, plain
   `GetProperty` misses it) is the same id as the MTP `TestNode.Uid`, and `--filter-uid` is a
   platform-level option — the COVER→RUN roundtrip works unchanged. Same for TUnit via
   `TestContext.Current.TestDetails.TestId`.

5. **Per-test durations** come from the MTP `TimingProperty` on `TestNodeUpdateMessage` —
   the adaptive-timeout input survives the host swap.

6. **No cancellation token on `RunAsync`** (either framework path). In-process kills come from
   the woven deadline checkpoints + budget guard; truly-stuck runs still fall to the
   orchestrator's outer timeout (hard-kill + respawn), as before. The old cooperative-CTS
   path only ever caught 0–2/125 hangs, so nothing material was lost.

7. **Measured.** Scoped run (RetryHelper / 47 tests): identical kill results to the xunit host
   (25/11 of 36, 69.4%), ~114 ms/mutant vs ~55 — the re-discovery-per-run cost. TUnit
   SampleLib.Tests through the SAME worker: baseline green, 30/30 covered killed, 100%.
   **Full Polly.Core (1008 mutants, 11 workers, same machine, back-to-back):**

   | | xunit host | MTP host |
   |---|---|---|
   | score (covered) | 72.4% | 72.3% |
   | killed | 581 (7 coop + 119 hard-kill timeouts) | 580 (0 coop + 118 hard-kill) |
   | survived | 221 | 222 |
   | respawns | 119 | 118 |
   | warm ms/mutant | ~579 | ~610 |
   | wall | 151.2s | **136.6s** |

   The single-mutant kill delta is the lost cooperative-CTS kill (finding 6); everything else
   is noise. MTP was net *faster* on the full run despite per-mutant re-discovery.

8. **Host selection is automatic** (`--host` to override): xUnit v3 targets keep the in-process
   xunit host (battle-tested + cooperative cancel), everything else takes the MTP host.

---

## Addendum (2026-09-13): server mode is back on the table — as a diagnostic first

Microsoft shipped **`Microsoft.Testing.Platform.ServerMode.Client.Sources`** (2.4.0, 2026-09-02): a
**source-only**, MIT, dependency-free client for the server-mode JSON-RPC protocol. It ships no
assembly — the platform's own protocol + client source is injected as `internal` types under a
rebased `Microsoft.Testing.Platform.ServerMode.Client.Protocol.*` namespace, so it collides with
nothing and adds no dll to the tool package. That removes the cost that made server mode unattractive
in the first place: hand-rolling (and then chasing) the wire protocol.

What it does **not** remove is the reason above — the reframe stands for the *hot loop*. The API
carries no per-run parameters (launch-time env vars only, and no way to pass extra command-line
args), so a server-mode host would still need a cross-process `ActiveId` channel in the injected
runtime, plus an in-test-process current-test resolver for coverage attribution.

**Shipped now (the rung that needs none of that): `ServerModeProbe` + `mutato probe`.** Discovery
only. It is wired into the two refusals that previously ended in a guess:

- `HostGate`'s MTP 1.x gate (`HostDecision.ServerProbeWorthwhile`) — "is the suite itself healthy?"
- the "baseline ran NO tests" abort (#362) — "host binding, or an empty suite?"

Both are error paths, so the probe never touches a scoring run. Measured on SampleLib.Tests: 22
tests discovered in 0.2–0.5s.

### Findings from the probe spike (they decide whether a warm `--host server` is possible)

1. **`serverInfo` names the PLATFORM, not the framework** — `test-anywhere 2.4.0`. Which is the
   identity worth reporting here: the MTP version is exactly what the in-process hosts must bind
   and what the 1.x gate refuses.
2. **`multiRequestSupport` is advertised FALSE by MTP 2.4.0 — but the server serves repeated
   requests anyway.** Measured against Cli.Tests over one connection: discover #1 92 ms → discover
   #2 5 ms; filtered run #1 84 ms → identical run #2 **8 ms**. So a *warm* server-mode host is
   feasible in practice (the 10× is the same warm-process win the in-process hosts get), but today
   it would rely on behaviour the capability flag disclaims. Worth an upstream question before
   anything is built on it.
3. **Cancellation reaches the server** (`$/cancelRequest` on the run token), so bail-on-first-failure
   is expressible without the framework fail-fast flag we can no longer pass.
4. **The package defaults `LangVersion` to 12.0** via its `build/*.props` when the consumer has not
   set one — which silently downgraded Mutato.Cli (`\e` escapes stopped compiling). Mutato.Cli now
   pins `latest` explicitly.
