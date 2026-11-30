# Proposal: ALC-isolated MTP warm host (retire the platform-version treadmill)

**Status:** PROMOTED (2026-07-21) — the isolated driver IS `--host mtp` now
(`mtp-isolated` remains as an alias; the legacy default-context path survives as
`--host mtp-inproc` for A/B triage, slated for removal). Spike results in §7.1,
promotion evidence in §7.2.
**Author handoff:** written for another agent to pick up cold — all context is inline.
**Scope:** the MTP warm host (`--host mtp`) in `src/Mutato.Cli`. No orchestrator changes.
**Related:** renovate PR #64 (TUnit 1.61) is the triggering symptom; #69 (mstest v4) is a separate deliberate-pin issue, out of scope here.

---

## 1. Why we're doing this

### The symptom

Renovate PR **#64 (TUnit → 1.61.0)** fails CI with:

```
System.IO.FileLoadException: Could not load file or assembly
'Microsoft.Testing.Platform, Version=2.3.2.0, ...'.
The located assembly's manifest definition does not match the assembly reference.
 ---> ... 'tests/fixtures/KnownVerdicts/KnownVerdicts.Tests/bin/Debug/net10.0/Microsoft.Testing.Platform.dll'
```

TUnit 1.61 pulls **MTP 2.3.2** into the test project's output, but the warm host
(`src/Mutato.Cli/Mutato.Cli.csproj`) pins **MTP 2.3.1**. There is one MTP allowed per
load context; the host's copy loads first, then TUnit's engine needs 2.3.2, and
`2.3.1 < 2.3.2` → hard fail.

### The root cause (this is the important part)

The warm worker runs as `dotnet exec Mutato.Cli.dll --worker`, so the process identity
is **mutato**, and mutato's `deps.json` puts mutato's copy of `Microsoft.Testing.Platform`
on the primary probe path. The only reach-through to the user's copy is a *fallback* event
in `src/Mutato.Cli/WorkerEntry.cs:47-52`:

```csharp
AppDomain.CurrentDomain.AssemblyResolve += (_, e) => {
    var name = new AssemblyName(e.Name).Name!;
    var p = Path.Combine(wDir, name + ".dll");
    return File.Exists(p) ? Assembly.LoadFrom(p) : null;
};
```

`AssemblyResolve` only fires *after* the default binder already resolved (or failed). So:

1. Host code touches MTP → default binder finds **mutato's 2.3.1** in mutato's bin, binds it. Event never fires.
2. TUnit's engine (from the test dir) needs MTP **2.3.2** → 2.3.1 already loaded → manifest mismatch. The fallback then `LoadFrom`s 2.3.2, but now two MTPs exist in different contexts and the type identities don't line up.

**The invariant the whole design silently depends on:**
> mutato's baked MTP version ≥ every user adapter's MTP version, forever, in a shipped binary.

That's a one-directional treadmill. Roll-forward means we only break when the user is
**newer** than us (they upgraded TUnit/xunit past our release) — but a shipped `dotnet tool`
cannot be newer than a framework released after it. The csproj comment
(`Mutato.Cli.csproj`, the MTP `<ItemGroup>`) literally documents the mitigation
("keep these at the newest stable so any adapter's reference rolls forward onto them") —
i.e. it's a known, accepted treadmill. CI is just the honest early-warning; real users on
arbitrary versions hit it worse, as an opaque `FileLoadException` in *their* CI.

### The key realisation

If the **user's** copy won the first bind, #64 passes with **no version bump at all** —
our 2.3.1 reference rolls forward onto their 2.3.2. The entire problem is bind *order*:
our copy is authoritative at runtime instead of theirs. ALC isolation fixes this at the
root by giving the test side its own load context where the user's MTP is the only MTP.

### Alternatives considered (and why ALC)

- **A. Bump the host MTP to 2.3.2** (what #64 needs today). Works, but pays down the
  treadmill one lap. Do it as a stopgap; it is not the fix.
- **B. Relaunch the worker under the test project's `deps.json`/`runtimeconfig.json`**
  (`dotnet exec --depsfile tests.deps.json ...`) so the test graph wins the bind. Cheapest
  root fix, but makes mutato's own private assemblies resolve through a foreign graph
  (diamond risk) and is coarser (whole process adopts the test identity).
- **C. ALC isolation (this proposal).** Most robust: the test side gets its own load
  context; mutato's host context never references MTP at all. Slightly more engineering,
  but mutato is unusually well-suited to it (see §3). This is the textbook plugin-isolation
  pattern (Roslyn/MSBuild isolate analyzers/tasks the same way).

---

## 2. What the code looks like today (orientation for the next agent)

All in `src/Mutato.Cli/`:

- **`WorkerEntry.cs`** — worker entrypoint (`dotnet exec Mutato.Cli.dll --worker`). Sets
  `APP_CONTEXT_BASE_DIRECTORY` / `APP_CONTEXT_DEPS_FILES` to the test dir (fidelity hacks,
  `:21-39`), installs the fallback `AssemblyResolve` (`:47-52`), then dispatches to a host
  (`HostSelect.Auto`, `:93-121`): `xunit` / `mtp` / `vstest` / `tunit-direct`.
- **`MtpWorker.cs`** — the framework-agnostic MTP warm host. This is the file the refactor
  centres on. Key shape:
  - `MtpWorker.Run(testDll, testClass)` — stdio protocol loop (`READY`/`COVER`/`RUN`/`RES`/`BYE`),
    watchdog, bail-on-first-failure, adaptive timeout. **Touches no MTP types directly** —
    only corlib + `MutantContext` + calls into the shim/collector.
  - `FrameworkShim` (abstract) + `XunitMtpShim` / `TUnitShim` — the ONLY framework-specific
    code. `RunAsync(string[] mtpArgs, MtpCollector)` builds+runs a fresh MTP app per call
    and registers the collector. **This is MTP-typed** (`ITestApplicationBuilder`,
    `TestApplication.CreateBuilderAsync`, `builder.TestHost.AddDataConsumer`, `ITestApplication`).
  - `MtpCollector : IDataConsumer` — consumes `TestNodeUpdateMessage`, reads
    `TestNodeStateProperty` / `TimingProperty` / `node.Uid.Value`. **Heavily MTP-typed.**
- **`MutantContext.cs`** (in `src/Mutato.Runtime/`) — the mutation-control runtime. Critical:
  see §3.

### What actually touches MTP types

Only two things: `FrameworkShim` (+ its subclasses) and `MtpCollector`. Everything in
`MtpWorker.Run` itself is corlib + `MutantContext`. That containment is what makes the
boundary small.

### MtpCollector's output surface is already corlib-only

`MtpCollector` (`MtpWorker.cs:468-483`) exposes to the host: `int Passed/Failed`,
`List<string> Failures`, `Dictionary<string,double> CaseMillis`, and the callbacks
`Action OnFirstFailure/OnAnyResult`, `Action<string> OnCaseStarting/OnCaseFinished`.
**Not one MTP type.** The boundary contract is therefore trivially version-stable.

---

## 3. The enabling property: MutantContext is already isolation-agnostic

This is why mutato is a good candidate and why the *hard* part of in-process isolation is
already solved.

`src/Mutato.Runtime/MutantContext.cs` holds **zero state in its own statics**. Every cell
(active id, coverage map, recording flag, deadline, envelope, loop budget) is stored in
`AppDomain.CurrentDomain.SetData` keyed by an interned string, acquired-or-created in the
static ctor (`MutantContext.cs:53-102`):

```csharp
const string Key = "Mutato.MutantState.v2";
lock (string.Intern(Key)) {
    if (domain.GetData(Key) is Dictionary<string,object> existing) cells = existing;
    else { cells = new(){ ["ActiveId"]=new int[1], ... }; domain.SetData(Key, cells); }
}
_activeId = (int[])cells["ActiveId"]; // ... every field aliases a corlib cell
```

There is exactly **one `AppDomain`, shared across every `AssemblyLoadContext`**, and its
data store is corlib-owned. `string.Intern` returns the one process-wide instance. So a
`MutantContext` copy loaded in a *child* ALC and the *host's* copy acquire the **same cells**.

The class doc (`MutantContext.cs:19-25`) states the intent directly:
> "this type is COPIED, not shared … every copy aliases the SAME cells … Only the shared
> surface needs shared identity, and the cells are all corlib, the one assembly every party
> already shares."

Consequences for ALC isolation, **all requiring zero code change**:

- **Active-mutant flip** (`ActiveId` setter, `:118-121`) — host writes its copy's cell;
  the target's injected copy in the child ALC reads the same cell.
- **Coverage `Hit` / `Sel`** (`:165-213`) — runs in the target (child ALC), records into
  the shared corlib dict.
- **Guards** (`LoopStep`/`Checkpoint`/`GuardStack`, `:350-451`) — read the shared cells.
- **Guard exception types** are explicitly per-copy and caught by nobody across assemblies
  (`:454-457`) — ALC-safe.

**MutantContext must NOT be shared** across the ALCs. The host copy and the target's
injected copy coexisting as *distinct* types is the existing, intended model. The ALC
resolver simply lets each context keep its own copy; the corlib cells reunite them.

---

## 4. Proposed design

### 4.1 Load-context layout

| Context | Contents | Assemblies resolve from |
|---|---|---|
| **Default ALC** (host) | `MtpWorker` stdio loop, `MutantContext` (host copy), shared contract | mutato's bin |
| **Child ALC** (one per worker, rooted at the test dll) | test assembly, framework adapter (`xunit.v3.mtp-v2` / `TUnit.Engine`), **the user's `Microsoft.Testing.Platform`**, a mutato **driver** assembly (`FrameworkShim` + `MtpCollector`), the test's transitive closure | the test's `deps.json` via `AssemblyDependencyResolver` |
| **Shared** (one identity, both ALCs) | corlib + `Mutato.HostContract.dll` (interfaces only) | parent/default |

Inside the child ALC there is **exactly one MTP — the user's**. mutato's driver, compiled
against a *floor* MTP version (whatever we build against), rolls **forward** onto the user's
copy (`user ≥ floor ✓`) because no older copy is present to win first. mutato's compiled MTP
version becomes an API floor, never a runtime ceiling. #64 passes with no bump.

The **host stops referencing MTP entirely.** The pin moves out of `Mutato.Cli` and into the
driver assembly, where it is a compile-time floor that rolls forward.

### 4.2 The boundary contract (corlib-only — version-stable)

New assembly `Mutato.HostContract.dll`. Interfaces only; **references nothing but corlib.**
(Enforceable/CI-checkable: it must have zero non-framework references.)

```csharp
namespace Mutato.HostContract;

// Host implements; the child ALC's collector calls this as results arrive.
public interface IMutatoRunSink {
    void CaseStarting(string uid);
    void CaseFinished(string uid);
    void Result(string uid, bool passed, double millis, string? failDetail);
}

// The child ALC's driver implements; the host calls it.
public interface IMutatoDriver {
    System.Threading.Tasks.Task<int> RunAsync(string[] mtpArgs, bool failFast, IMutatoRunSink sink);
    void Prime();                            // TUnit module-ctor priming; no-op for xunit
    System.Func<string?>? BuildCurrentTestResolver();
    string[] ClassFilterArgs(string testClass);
    string[] FailFastArgs();
}
```

Because both interfaces resolve to the **same shared assembly** in both ALCs, host↔child
calls are ordinary virtual calls — **no serialization, no reflection, no remoting** (the
thing that made legacy AppDomain isolation slow). MTP types never leave the child ALC.

### 4.3 Responsibility split

- **`MtpWorker.Run`** (default ALC) keeps its entire structure — stdio protocol, watchdog,
  bail-on-first-failure, adaptive timeout, PRG heartbeats. It stops calling `shim.RunAsync`
  directly and instead calls `driver.RunAsync(args, failFast, sink)` where `sink` is a
  host-side `IMutatoRunSink`. The counting/first-failure/timing logic currently in
  `MtpCollector.OnResult` moves host-side into the sink implementation (it's all corlib).
- **The driver** (`Mutato.MtpDriver.dll`, loaded into the child ALC) holds today's
  `FrameworkShim`/`XunitMtpShim`/`TUnitShim` and a thin `MtpCollector` that now translates
  `TestNodeUpdateMessage` → `sink.CaseStarting/CaseFinished/Result` calls back across the
  boundary. `IMutatoDriver.RunAsync` wraps `shim.RunAsync`.
- **`BuildCurrentTestResolver`** stays child-side: it returns a `Func<string?>` closing over
  the framework's `TestContext.Current` (child-ALC types) but returning a `string`
  (`MtpWorker.cs:386-399` xunit, `:429-446` TUnit). It's created AND invoked in the child ALC
  (the woven `Hit` runs in the target, also child ALC), so it never crosses the boundary as a
  typed thing — only the resulting `string` does. The host sets it into the shared cell via
  `MutantContext.CurrentTestResolver`.

### 4.4 The combined resolver (the fiddly bit — get this right first)

The child `AssemblyLoadContext.Load(AssemblyName)` must route by policy:

- **`Mutato.HostContract` and corlib** → return `null` (defer to the default/parent context)
  so they keep a single shared identity. This is what makes the contract calls virtual, not
  cross-context.
- **MTP, the adapter, the test assembly, and the test's transitive closure** → resolve via
  `new AssemblyDependencyResolver(testDllPath)` (reads `tests.deps.json`) and `LoadFromAssemblyPath`.
- **The driver `Mutato.MtpDriver.dll`** → load from mutato's bin, but its `Microsoft.Testing.Platform`
  dependency must resolve via the **test** resolver (so the driver binds the user's MTP, not
  mutato's). Practically: compose two `AssemblyDependencyResolver`s (one for the test dll, one
  for mutato's bin) and try the test resolver first for anything not deferred to parent.

This is the single most error-prone piece. Recommended: a small explicit allow-list for
"defer to parent" (`Mutato.HostContract`, `System.*`/`Microsoft.Extensions.DependencyModel`
if needed), test-resolver for everything else, and log every resolution during the spike to
eyeball that MTP/adapter come from the test dir and the contract comes from the parent.

### 4.5 What stays / what can retire

- Keep `MtpWorker.Run`'s stdio protocol, watchdog, bail, adaptive timeout — **unchanged**.
- Keep the `AppContext.BaseDirectory` / `APP_CONTEXT_DEPS_FILES` pokes in `WorkerEntry.cs`
  for now. **They address a different axis** (file-probing / `DependencyContext.Default`
  graph scanning by suites like Carter/WebApplicationFactory) than assembly *binding*. ALC
  fixes binding; these pokes remain relevant to file-probing fidelity. The ALC's own
  resolver may make the version-sensitive part of them redundant later — evaluate, don't
  assume.
- The fallback `AssemblyResolve` (`WorkerEntry.cs:47-52`) is superseded *for the MTP host*
  by the child ALC, but other hosts (`xunit`, `vstest`, `tunit-direct`) still run in the
  default context and may still rely on it. Scope any removal to the MTP path only.

---

## 5. Compatibility analysis

**Wins**
- Hot path (control/coverage/guards) unchanged — corlib cells (§3), verified in source.
- The child ALC drives resolution from the **test project's own `deps.json`** — the closest
  thing to a real testhost, strictly *more* faithful than today's "mutato's graph wins."
- `MutantContext` copy-tolerance is the existing model; nothing new to prove there.

**Risks to hold**
1. **Boundary purity** — if any type crossing the contract is an MTP type, cross-ALC identity
   mismatch. Mitigation: `Mutato.HostContract` references only corlib; add a build/CI check.
2. **The combined resolver** (§4.4) — most likely to bite; de-risk first, log resolutions.
3. **Non-collectible, worker-lifetime ALC** — keep the child ALC alive for the whole worker
   and **do not** make it collectible. Dodges all the collectible-ALC caveats (pinning,
   leaked static delegates). A new target build = a new worker process, as today.
4. **`Environment.Exit` / process-global `AppContext.BaseDirectory`** — unchanged from today's
   in-process behaviour; the watchdog's deliberate `Environment.Exit(87)` (`MtpWorker.cs:236`)
   still works.
5. **Framework statics per ALC** — fresh per child ALC. Fine (even desirable) as long as the
   ALC is reused across mutants; see the TUnit re-run risk in §6/§7.

---

## 6. Performance analysis

- **Per-mutant inner loop: byte-identical to today.** ActiveId flip = write to a corlib
  `int[]` cell (`MutantContext.cs:120`); coverage/guards corlib. Nothing crosses the boundary.
- **Per-run cost:** the same fresh-MTP-app build+run happens (the code already rebuilds per
  RUN — `MtpWorker.cs:17` comment), now inside the child ALC. Only new cost is a handful of
  virtual interface calls per run (one `sink.Result` per test result) — nanoseconds vs
  ms-scale test execution.
- **One-time ALC setup:** creating the ALC + parsing `tests.deps.json` once *replaces*
  today's `Assembly.LoadFrom` of the same DLLs. Sub-ms to a few ms, **once per worker**,
  amortised over thousands of activations → below the noise floor (warm hosts run
  ~6–80 ms/mutant per prior measurements).
- **Memory:** no duplication of the big assemblies — the host no longer loads MTP/adapters at
  all; only corlib + the tiny contract are common.

**The one caveat to measure:** it hinges on keeping **one persistent** child ALC and
rebuilding the MTP app inside it per run. That already works in a single process today
(xunit stateless per run; TUnit primed once via `RunModuleConstructor`,
`MtpWorker.cs:455-463`). An ALC is just a loading scope, so it should hold — but confirm it.

---

## 7. Spike plan (do this before any real refactor)

Narrow, measurable, ~1 day. Put it behind a new `--host mtp-isolated` so it sits **beside**
the current host for A/B (add a `HostSelect` value + a `WorkerEntry` branch; do not replace
`mtp`).

**Steps**
1. Create `Mutato.HostContract.dll` (the two interfaces, §4.2; corlib-only).
2. Create `Mutato.MtpDriver.dll` holding today's `FrameworkShim`/`XunitMtpShim`/`TUnitShim`
   + a `MtpCollector` that calls `IMutatoRunSink`. Implement `IMutatoDriver`.
3. Implement the child ALC + combined resolver (§4.4). Instantiate the driver in the child
   ALC via `Activator.CreateInstance` on the `IMutatoDriver` impl type, hand it back to the
   host as `IMutatoDriver`.
4. Wire `MtpWorker.Run` to drive `IMutatoDriver` with a host-side `IMutatoRunSink`.
5. Run **one xunit.v3.mtp-v2 fixture** and **one TUnit fixture** end-to-end.

**Acceptance criteria**
- **(a) Verdict parity:** identical score + survivors vs `--host mtp` on a
  `KnownVerdicts`-style fixture (`tests/fixtures/KnownVerdicts`), and the engine regression
  suite (`tests/Engine.Tests`) green for the isolated host on the fixtures it covers.
- **(b) Treadmill fixed:** a fixture whose adapter needs an MTP **newer** than mutato's
  compiled floor now passes (synthesise the #64 scenario — e.g. a TUnit version that drags a
  newer MTP than the driver was built against). This is the whole point; it MUST pass.
- **(c) TUnit re-runs in one ALC:** N repeated `RUN`s in one persistent child ALC with no
  double-registration (watch for `[Before(Test)]` firing twice / mock call-counts doubling —
  the failure mode `MtpWorker.cs:455-463` guards against).
- **(d) Timing parity:** per-mutant wall-time within noise of `--host mtp` on a mid-size
  fixture; ALC setup amortised (measure cold worker start + steady-state ms/mutant).

**If (a)–(d) hold:** the full extraction is a contained refactor of `MtpWorker.cs` + the new
resolver — not a rewrite — and it retires the version treadmill at the root while making
deps-graph fidelity *better*. Promote `mtp-isolated` to the default `mtp` path and drop the
host's MTP `PackageReference`.

**If (c) fails** (TUnit can't rebuild its app in one reused ALC): fall back to a fresh
*collectible* child ALC per run and re-measure (d); if the per-run ALC cost is too high,
reconsider option B (§1) for TUnit specifically while keeping ALC for xunit.

### 7.1 Spike results (2026-07-20)

All four acceptance criteria **pass**. Implementation notes and deltas from the plan:

- **Shape:** rather than a parallel `IsolatedMtpWorker`, `MtpWorker.Run` itself was
  split along the §4.2 boundary and now drives `IMutatoDriver` for BOTH paths —
  `--host mtp` constructs `MtpTestDriver` in the default context (bind behaviour
  byte-identical to before: `Assembly.LoadFrom`, mutato's MTP wins), `--host
  mtp-isolated` constructs the same driver inside `TestScopedLoadContext`
  (`src/Mutato.Cli/IsolatedMtpHost.cs`). One protocol loop, one counting sink
  (`RunSink`, host-side), zero duplication; the A/B differs only in where the driver
  loads. `Mutato.Cli` no longer has a direct MTP `PackageReference` — the pin lives in
  `src/Mutato.MtpDriver/` as the documented compile-time floor.
- **Contract delta:** `FailFastArgs()` folded into `RunAsync(args, failFast, sink)`
  (the driver appends its framework's flag itself); `Prime()`/`ClassFilterArgs`/
  `BuildCurrentTestResolver` as proposed. The driver also exposes `TestAssembly`
  (corlib type) so the non-isolated path keeps serving the tunit-direct PROBE;
  the isolated host answers not-eligible (unreachable in practice — the probe only
  runs under auto-host, and mtp-isolated is never auto-selected).
- **(a) Verdict parity:** KnownVerdicts (TUnit shim) reproduces
  `expected-mutants.tsv` exactly under `mtp-isolated` — 33/33 mutants, survivors
  included, report-diff identical to a `--host mtp` run. TheoryRows (xunit mtp-v2
  shim) baseline-greens at exactly 25 theory cases with theory-row-uid kills intact.
- **(b) Treadmill fixed:** new fixture `tests/fixtures/MtpRollForward` — TUnit 1.61
  drags MTP **2.3.2** against the driver's **2.3.1** floor (the literal renovate-#64
  scenario). `--host mtp` fails it with the exact
  `FileLoadException: Microsoft.Testing.Platform, Version=2.3.2.0` from §1;
  `--host mtp-isolated` runs it green, 3/3 killed. The engine test also asserts the
  fixture's MTP stays *ahead* of the driver floor, so the fixture can't silently
  stop testing roll-forward when the floor is bumped.
- **(b′) The other direction, added 2026-09-13:** `tests/fixtures/MtpOlderFloor` —
  TUnit 1.0.0 drags MTP **2.0.1**, *below* the 2.3.1 floor (2.0.1 is the bottom of
  the supported range; 1.x is refused by `HostGate`). It runs green, 3/3 killed, so
  the published 2.x range 2.0.1 → 2.4.0 is covered end to end. Nothing about the ALC
  guarantees this: the floor is an API *minimum*, so it holds only while the driver
  confines itself to APIs that existed in 2.0, and the day it reaches for a later
  2.x API every older suite breaks silently. This fixture is what makes that loud —
  with the mirror-image guard (its MTP must stay *behind* the floor) and a
  `renovate.json` rule to keep the pin still.
- **(c) TUnit re-runs in one ALC:** the full KnownVerdicts sweep reuses one
  persistent child ALC across all warm RUNs — no double-registration, no verdict
  drift (drift would have broken (a)).
- **(d) Timing parity:** KnownVerdicts, 2 workers, back-to-back runs:
  `mtp` warm ~17 ms/mutant vs `mtp-isolated` ~20 ms/mutant, wall time identical
  (7.2s both). The delta is first-touch ALC resolution noise on a tiny suite.
- **Resolver notes (§4.4):** implemented as proposed — contract deferred to parent;
  `AssemblyDependencyResolver` over the test's deps.json first, then a test-dir file
  probe; a mutato-bin fallback ONLY for `Microsoft.Testing.*` (a broad fallback would
  quietly reintroduce mutato's copies); everything else defers to the default context
  (framework/corlib). `MUTATO_ALC_LOG=1` logged every resolution to stderr (removed in #716).
- **Regression pinning:** `tests/Engine.Tests/IsolatedMtpHostTests.cs` pins (a), (b)
  and the corlib-only contract purity check (§8's CI check — it fails the suite if
  `Mutato.HostContract.dll` ever grows a non-framework reference).

### 7.2 Promotion (2026-07-21)

Real-world gate: **Polly.Core** (`slang25/xunit-v3-mtp` port, xunit.v3.mtp-v2,
762 tests), full-library A/B at `--workers 4` — **381/381 mutants
verdict-identical** between `mtp` and `mtp-isolated` (325 killed / 56 survived /
85.3% covered both; the only delta was hard-kill respawn counts, 35 vs 31 —
hang-tail routing noise, verdict-neutral). Warm-phase wall time comparable
(~35–40 s both).

Promoted: `--host mtp` now constructs the driver in the child ALC everywhere,
including the tunit-direct fallback. `mtp-isolated` stays as an alias;
`--host mtp-inproc` keeps the legacy default-context binding reachable for triage
and is exercised by the engine suite (the MtpRollForward test asserts it still
FAILS the newer-suite-MTP fixture — proving the isolation is what does the work).
The tunit-direct PROBE now goes through `IMutatoDriver.TestAssembly` (corlib type):
the probe's discovery is pure reflection and finds TUnit.Core via
`AppDomain.GetAssemblies()`, which spans load contexts, so the hint survives
isolation (verified by TUnitDirectHintTests).

**Remaining:** evaluate retiring the `WorkerEntry` `AssemblyResolve` fallback for
the MTP path per §4.5, and eventually delete `mtp-inproc` once the isolated
default has broader real-world mileage.

---

## 8. Concrete first-PR checklist

- [x] `src/Mutato.HostContract/` project (interfaces, corlib-only) + CI check that it has no
      non-framework references (`IsolatedMtpHostTests.Host_contract_references_only_the_framework`).
- [x] `src/Mutato.MtpDriver/` project referencing MTP (floor version) + the contract; holds
      `FrameworkShim`/shims/`MtpCollector`→sink.
- [x] `IsolatedMtpHost` (child ALC + combined resolver) in `src/Mutato.Cli/`.
- [x] `WorkerEntry` branch for `--host mtp-isolated` (additive; `mtp` unchanged and still
      the auto-selected default; `GateHost` MTP-1.x gate covers the new value).
- [x] `MtpWorker` split: host-side sink (`RunSink`) + driver invocation (both paths).
- [x] New fixture reproducing the newer-MTP-than-floor scenario (acceptance (b)):
      `tests/fixtures/MtpRollForward`.
- [x] Spike results written back into this doc (§7.1) before promoting to default.

## 9. Out of scope (don't get pulled in)

- The other in-process hosts (`xunit`, `vstest`, `tunit-direct`) — they couple to the
  *framework* API version, a separate axis; leave them.
- PR #69 (mstest v4) — that's a deliberate legacy-adapter fixture pin
  (`tests/fixtures/MsTestClassic`), not a binding problem. Handle via a renovate ignore, not here.
- The `AppContext.BaseDirectory` / `DEPS_FILES` file-probing fidelity hacks — orthogonal;
  keep them.
