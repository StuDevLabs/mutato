# Prior art: is per-rerun degradation a known VSTest / xunit / MTP re-entry pathology?

Resolves [#295](https://github.com/StuDevLabs/mutato/issues/295) (research), a child of the
warm-path-verdicts map [#293](https://github.com/StuDevLabs/mutato/issues/293) and an input to the
diagnosis ticket [#298](https://github.com/StuDevLabs/mutato/issues/298).
Date: 2026-08-11.

## Question

mutato keeps one test process alive and re-enters a test adapter to run **the same tests** hundreds
of times in that process. [`docs/WARM-HOST-DRIFT.md`](../WARM-HOST-DRIFT.md) measured the result:
each rerun costs **~0.15 s more than the last** — 0.48 s at rerun 1, 6.22 s at rerun 40, a 13×
linear drift, **independent of what the tests touch** and **flat in the number of tests run**. So it
is a per-entry fixed cost that grows linearly with the number of prior entries.

Has someone upstream already paid for this answer? For each of VSTest, the xunit.v2 adapter,
xunit.v3/MTP, and other process-reusing tools: a specific documented accumulation with its
mitigation, or "nothing found — treat as ours".

## The shape being asked about

What mutato actually re-enters, per host (read from `src/Mutato.Cli/`):

| host | constructed once | constructed **per `RUN`** |
|---|---|---|
| `vstest` (`VsTestWorker.cs`) | adapter ALC, discoverers, `TestCase` list | a fresh `ITestExecutor`, `StubRunContext`, `RunHandle`; then `exec.RunTests(cases, ctx, handle)` |
| `xunit-v3` (`XunitV3Worker.cs`) | `InProcessFrontController`, discovery, options | `XunitMessageSink`, a linked CTS, a re-set of `TestContext.SetForInitialization` (AsyncLocal); then `controller.Run(...)` |
| `mtp` (`IsolatedMtpHost.cs` + `Mutato.MtpDriver`) | the test-scoped ALC, the framework shim | for TUnit: **a whole new `ITestApplication`** — `CreateBuilderAsync` → `BuildAsync` → `RunAsync`. For xUnit v3: a fresh static `TestPlatformTestFramework.RunAsync(args, register)` |

The drift was measured on the **`vstest` host driving `xunit.runner.visualstudio`** (Giraffe, xunit.v2).

## TL;DR

- **VSTest platform: nothing found — treat as ours.** Not a shallow search: *nobody upstream runs
  this shape*. VSTest is one-testhost-per-run by architecture, the only reuse mechanism it shipped
  was experimental and was **deleted** in 2026, and Stryker.NET asked Microsoft for exactly our
  capability and was refused.
- **xunit.v2 adapter: no upstream issue (a clean negative over all 264 of them) — but a pile of hard
  source findings.** Every `RunTests` constructs a **new non-collectible `AssemblyLoadContext`** and
  loads a duplicate adapter assembly into it that is never unloaded; it also **enumerates every type
  in the test assembly twice** and leaks an undisposed `ExecutionSink` handle. This is the sweep's
  strongest lead, and it is cheap to test.
- **xunit.v3 / MTP: nothing found on drift — but the supported/unsupported answer is sharp and
  differs per platform.** MTP's own protocol spec says *"the expected lifetime of the test runner is
  a single run"* and its server ships `MultiRequestSupport: false`; xUnit v3, by contrast, ships two
  purpose-built repeat-callable in-process surfaces and one of them explicitly resets a process-global
  that mutato's path does not.
- **Everyone else recycles rather than fixes.** StrykerJS `maxTestRunnerReuse`, PIT
  `mutationUnitSize`, Surefire `reuseForks`, NCrunch memory-threshold recycling, pytest-xdist
  `--max-worker-restart`. **No tool in the survey fixed an accumulating test host; they all bound its
  lifetime** — and none of them documents a *timing* drift. Every documented trigger is memory,
  correctness, or crash.

---

## 1. VSTest / `Microsoft.TestPlatform.ObjectModel`

**Verdict: nothing found — treat as ours.**

### No upstream report

microsoft/vstest issues and PRs searched for `memory leak`, `leak`, `slows down`,
`performance degrades`, `testhost reuse`, `repeated runs`, `subsequent runs`, `linear slowdown`,
`accumulate`, `unbounded`, `TestPluginCache`, `TestSessionMessageLogger`, `TestProperty.Register`,
`GetTestExtensions`, `MetricsCollector`, `test session pool`. **No issue describes per-rerun cost
growth inside a reused process.** The memory hits are unrelated:
[#2907](https://github.com/microsoft/vstest/issues/2907) (net472 x64 address-space stepping in 4 GB
chunks), [#4553](https://github.com/microsoft/vstest/issues/4553) (a pre-start busy-poll CPU
regression), [#2474](https://github.com/microsoft/vstest/issues/2474) (rhetoric about per-run list
size).

### Why the absence is expected, not a search miss — the decisive evidence

[**vstest #4355**](https://github.com/microsoft/vstest/issues/4355) was filed by the **Stryker.NET**
maintainers describing our shape verbatim ("we run a project's unit tests many many times for all
different possible mutants"). Maintainer **@nohwnd**:

> "None of these features are good candidate for you unfortunately… And then there is testhost pool
> which makes you reuse the same testhost between **single discovery, and a single run of the same
> dll, but not between multiple runs**, or between different assemblies."

and on closing:

> "This is a new feature and won't be implemented, we are focusing on adding new features to
> Testing.Platform instead."

[**vstest PR #16231**](https://github.com/microsoft/vstest/pull/16231) — *"Remove the experimental
test session feature"*, merged 2026-07-08:

> "`StartTestSession`/`StopTestSession` shipped in the translation layer marked
> `[Obsolete("This API is not final yet and is subject to changes.")]`. It never got finalized.
> Visual Studio and `dotnet test` don't use it, and the only external consumers I could find are two
> abandoned repositories. The feature drags along its own wire messages, ObjectModel payloads and
> events, a **process-wide `TestSessionPool` static**… a fair amount of surface for something nobody
> runs."

Warm-testhost reuse remains an **open ask**, not shipped policy
([#3193](https://github.com/microsoft/vstest/issues/3193)), and there is **no RFC** for it — the
`vstest-docs/RFCs` folder contains only `0011-Test-Session-Timeout`,
`0019-Disable-Appdomain-While-Running-Tests`, `0025-Test-Host-Runtime-Provider`. Related:
[#3595](https://github.com/microsoft/vstest/issues/3595) — nohwnd, *"we don't want to endorse in
process execution."*

### Is repeated `ITestExecutor.RunTests` in one process supported?

**Undefined rather than unsupported — no contract we are violating, and equally none any adapter
author was ever held to.**

- `ITestExecutor`'s XML docs say only *"Runs only the tests specified by parameter 'tests'."*
- [RFC 0004 Adapter Extensibility](https://github.com/microsoft/vstest-docs/blob/main/RFCs/0004-Adapter-Extensibility.md)
  states the opposite baseline: *"Currently there is a different host process that gets launched for
  discovery and execution."*
- [RFC 0003 Test-Execution-Protocol](https://github.com/microsoft/vstest-docs/blob/main/RFCs/0003-Test-Execution-Protocol.md)
  describes one host process per run.
- In vstest's own engine (`BaseRunTests.cs`) the executor comes from a cached `LazyExtension`, so a
  testhost reuses the *same* executor instance — but that testhost serves one run and exits on
  `SessionEnd`. **In every shipped configuration `RunTests` is called at most once per process.**
  mutato's fresh-executor-per-call is strictly more conservative; the untested axis is the process.

### Source audit of the process-globals we actually load — mostly negative

- [`TestProperty.Properties`](https://github.com/microsoft/vstest/blob/main/src/Microsoft.TestPlatform.ObjectModel/TestProperty/TestProperty.cs)
  — process-global `Dictionary`, but `Register` is idempotent and bounded by distinct ids × owner
  types. **Not a growth source.**
- [`TestObject._store`](https://github.com/microsoft/vstest/blob/main/src/Microsoft.TestPlatform.ObjectModel/TestObject.cs)
  — per-instance `ConcurrentDictionary` keyed by `TestProperty`; re-setting properties on our cached
  `TestCase` objects **overwrites rather than appends**.
- **No static events exist anywhere in ObjectModel or CoreUtilities** (grep `static.*event`: zero
  hits). `EqtTrace` has no buffer.
- `TestPluginCache`, `TestSessionMessageLogger`, `DataCollectionEvents` live in
  `Microsoft.TestPlatform.Common` — a vstest.console/testhost assembly **a direct-ABI driver never
  loads**. They cannot be our leak.

One real append-forever bug, offered as *a cheap thing to rule out, not the answer*:
[`TraitCollection.Add`](https://github.com/microsoft/vstest/blob/main/src/Microsoft.TestPlatform.ObjectModel/TraitCollection.cs)
does `traits.Union(newTraits)` where [`Trait`](https://github.com/microsoft/vstest/blob/main/src/Microsoft.TestPlatform.ObjectModel/Trait.cs)
overrides neither `Equals` nor `GetHashCode`, so `Union` dedupes nothing and every re-add on a
reused `TestCase` appends a duplicate (O(n²) over reruns). **HARD** that the code is as quoted;
**INFERENCE**, and a weak fit — the cost would scale with test count and we measured it *flat* in
test count. `testCase.Traits.Count()` at rerun 1 vs 40 settles it in 60 seconds.

(`TestServiceLocator.Resolves` — a static `List` appended on every `Get<T>()`, each entry capturing
`Environment.StackTrace`, never cleared — is textbook unbounded growth but is `#if DEBUG`, absent
from the Release nupkg.)

## 2. xunit.runner.visualstudio (the xunit.v2 adapter)

**Verdict: nothing found upstream — a clean negative — but several hard source findings, one of
which is the best lead in this document.**

**The negative is thorough.** All **264** issues in `xunit/visualstudio.xunit` were enumerated, plus
keyword searches across both repos (`leak`, `memory`, `DiaSession`, `slower`, `repeated`, `reuse`,
`twice`, `second run`, `in-process`, `AssemblyLoadContext`, `not disposed`, `XunitFrontController`,
`ExtensibilityPointFactory`). **There is no issue about repeated in-process re-entry, no
memory/handle-leak issue, and no maintainer statement about `ITestExecutor`/`XunitFrontController`
lifetime across multiple runs in one process.** Nobody upstream has exercised this shape.

Sources read: adapter `v2` branch @ `e1ace41` (2.8.3-pre — the line loaded for a v2 suite), adapter
`main` @ HEAD, xunit `v2` @ `055b428`, spot-check of tag `2.4.5`.

### Good news first: we are on the cheap path

`RunTests(IEnumerable<TestCase>, …)` **does not re-run discovery** when given a non-empty TestCase
list — it maps back via `controller.BulkDeserialize(serializations)` reading
`SerializedTestCaseProperty`
([VsTestRunner.cs L481-500](https://github.com/xunit/visualstudio.xunit/blob/e1ace41fc55f2b92fff7779ac9bdcd0b7b2265c8/src/xunit.runner.visualstudio/VsTestRunner.cs#L407-L569)).
The discover-then-filter path only fires when the list is empty. mutato's cached-`TestCase` shape
avoids re-discovery.

### Finding A (hard, source) — a non-collectible ALC is created and leaked on every entry

[`AssemblyHelper_NetCoreApp.cs`](https://github.com/xunit/visualstudio.xunit/blob/e1ace41fc55f2b92fff7779ac9bdcd0b7b2265c8/src/xunit.runner.visualstudio/Utility/AssemblyResolution/AssemblyHelper_NetCoreApp.cs),
also verified on `xunit/xunit@v2`:

```csharp
class AssemblyHelper : AssemblyLoadContext, IDisposable      // L17
    var assembly = LoadFromAssemblyPath(assemblyFileName);   // L38
    Default.Resolving += OnResolving;                        // L58
    public void Dispose() { if (assemblyCache is not null) Default.Resolving -= OnResolving; }  // L62-66
```

`VsTestRunner` calls `AssemblyHelper.SubscribeResolveForAssembly(...)` **once per `RunTests` call**
(L391) and once per `DiscoverTests` (L231). Each one constructs a **new `AssemblyLoadContext`** via
the protected parameterless ctor — `isCollectible` defaults to `false`
([MS docs](https://learn.microsoft.com/en-us/dotnet/api/system.runtime.loader.assemblyloadcontext.-ctor):
*"The default value is `false` because there is a performance cost associated with enabling
unloading"*) — and loads a **fresh duplicate copy of the adapter assembly into it**. `Dispose()`
detaches only the `Resolving` handler; **the ALC and its assemblies are never unloaded and stay
rooted for the life of the process.** N reruns ⇒ N leaked non-collectible ALCs + N duplicate
assembly loads. The 3.x adapter on `main` does it **twice** per run (adapter at L386, *test
assembly* at L503 — the latter also retaining a full `DependencyContext` +
`DependencyContextAssemblyCache` forever).

- **HARD:** the per-call construction, the non-collectibility, and the never-unload are all source
  facts.
- **INFERENCE, explicitly flagged:** that this is what costs ~0.15 s/rerun. It is the only
  globally-rooted, never-released, per-call allocation in the adapter, and a growing set of loader
  allocators plausibly makes gen2 GCs progressively more expensive — which is *independent of what
  the tests touch* and *flat in test count*, exactly the measured signature. Nobody upstream has
  measured it and neither have we.

**Cheapest confirming experiment:** count `AssemblyLoadContext.All` and
`AppDomain.CurrentDomain.GetAssemblies().Length` before/after each rerun. If both climb by one (or
two) per run, this is it.

### Finding B (hard, source) — the per-call floor: two full type enumerations of the test assembly

Unconditionally, on every `RunTests`:

- L434 `new VisualStudioSourceInformationProvider(...)` → `DiaSessionWrapper` → `new DiaSession(...)`
  (opens the PDB) **plus** `new DiaSessionWrapperHelper(assemblyFileName)`, which does
  `Assembly.Load(...)`, `assembly.GetTypes()`, and builds a `Dictionary<string,Type>` of **every type
  in the test assembly**
  ([DiaSessionWrapperHelper.cs L52-78](https://github.com/xunit/visualstudio.xunit/blob/e1ace41fc55f2b92fff7779ac9bdcd0b7b2265c8/src/xunit.runner.visualstudio/Utility/DiaSessionWrapperHelper.cs#L52-L78)).
  There is **no `RequireSourceInformation` guard** on this. Note 2.4.5 did *not* do this on the
  execution path — it is a **2.5+ per-run cost regression**.
- L435 `new XunitFrontController(...)` → `Xunit2Discoverer` → `TestCollectionFactoryHelper.GetTestCollectionDefinitions`
  = `assemblyInfo.GetTypes(false)` + a custom-attribute read on **every type**.

**A large constant per-call cost, flat in tests run** — a direct candidate for the *other* half of
the measurement ("one rerun of ONE test costs 0.48 s where the whole 427-test suite costs 1.16 s").
It does not explain growth.

*Correction to an earlier reading:* [visualstudio.xunit #317](https://github.com/xunit/visualstudio.xunit/issues/317)
("Slow performance on discovery/running due to discovering TestReporters", 1-3 s per phase from
scanning every type in every DLL in the output folder) is **largely historical** — current
`RunnerReporterUtility` globs `*reporters*.dll`, so the scan is narrow and constant. Do not chase it;
the two type enumerations above are the better explanation for the floor.

### Finding C (hard, source) — smaller per-call leaks and a cross-run disposal race

- **`ExecutionSink` is never disposed** (created L553, used L555-559, no `using`). Its `Dispose`
  releases `Finished` + `stopEvent`, so that is **one leaked `ManualResetEvent`/kernel handle per
  run**. Same on `main` (L623).
- `ExtensibilityPointFactory` holds a **process-global static cache keyed on the message sink**
  (`ConcurrentDictionary<Tuple<Type, IMessageSink>, object>`) plus a static `DisposalTracker`. Our
  sink is a fresh instance per run, so **every extension point is re-created from scratch each rerun
  and never reused**. It is cleared by
  [`TestFramework.Dispose()`, which is `async void` and `await Task.Delay(1)`s first](https://github.com/xunit/xunit/blob/055b428274f62130f0d91d3c7e8aab7fb8699b0a/src/xunit.execution/Sdk/Frameworks/TestFramework.cs#L41-L51)
  — in a tight rerun loop that fire-and-forget clear lands *after the next run has started*, clearing
  and disposing the next run's entries. **A cross-run race, not just a leak.** Upstream context:
  [xunit#2232](https://github.com/xunit/xunit/issues/2232), closed because **v3 deleted the caching
  entirely**; v2 still has it. Plausibly related:
  [visualstudio.xunit#396](https://github.com/xunit/visualstudio.xunit/issues/396), random
  `ObjectDisposedException: Safe handle has been closed` on CI, unresolved.
- Ruled out: **no thread leak.** With `DisableParallelization=true` the adapter sets
  `SetSynchronousMessageReporting(true)` ⇒ `SynchronousMessageBus`, no `XunitWorkerThread`;
  `MessageBus.Dispose` joins anyway. `ExecutionSink`'s long-running-detection thread only starts if
  `LongRunningTestTime > 0`.

### Precedent that this adapter's object lifetimes have bitten before

[xunit #662 — "OutOfMemoryException caused by Visual Studio Test Runner"](https://github.com/xunit/xunit/issues/662):

> "I have traced the cause of the problem to be the fact that the test runner does not dispose any
> **XunitFrontController** instances until all tests have been executed, causing increased memory
> load."

Fixed by a `using`. Cited because it establishes the axis: the front controller is expensive and its
lifetime has caused an unbounded-growth bug in this exact adapter before.

## 3. xunit.v3 and Microsoft.Testing.Platform

**Verdict: nothing found on drift on either — but the "is it supported?" answer is sharp, and
differs.**

### MTP — the spec says one run per process

[`docs/mstest-runner-protocol/001-protocol-intro.md`](https://github.com/microsoft/testfx/blob/main/docs/mstest-runner-protocol/001-protocol-intro.md):

> "Since, in most cases the runner loads and runs user code in the runner's process, **the expected
> lifetime of the test runner is a single run.**"

> "**Note:** If server does not have `experimental_multiRequestSupport` capability, **the process
> needs to be exited after each individual request.**"

> "**Experimental:** The client currently uses this variable to determine if the test runner process
> can handle multiple discover/run requests. If true, then the client can keep the process alive.
> This has a potential performance benefit, where startup time and time to load test
> assemblies/sources only needs to occur once."

And MTP's own server advertises it as **false** —
[`ServerTestHost.RequestExecution.cs`](https://github.com/microsoft/testfx/blob/main/src/Platform/Microsoft.Testing.Platform/Hosts/ServerTestHost.RequestExecution.cs):

```csharp
// Current implementation of testing platform and VS doesn't allow multi-request.
MultiRequestSupport: false,
```

**This corrects a premise in the ticket.** MTP server mode is *not* what VS/VS Code drive as
one-process-many-runs: contractually the process exits after each request. mutato is on an
experimental path with essentially no upstream operational experience behind it — which explains the
total absence of leak reports far better than "it is leak-free".

`TestApplication.RunAsync()` delegates to `_host.RunAsync()`, whose `finally` calls
`DisposeServiceProviderAsync(…, isProcessShutdown: true)`
([`CommonTestHost.cs`](https://github.com/microsoft/testfx/blob/main/src/Platform/Microsoft.Testing.Platform/Hosts/CommonTestHost.cs)).
**HARD:** one `RunAsync` tears its whole service graph down flagged as process shutdown. There is no
re-entry guard, so a second call on the same `TestApplication` runs against a disposed graph rather
than failing cleanly. **INFERENCE:** calling it twice is unsupported and untested. mutato's MTP host
sidesteps this by building a **whole new `ITestApplication` per `RUN`** — correct, but also the
largest per-entry construction of any of our hosts.

When MTP *does* repeat (server mode), its isolation model is **rebuild, not reset**: per-RPC
`ServiceProvider.Clone()`, a fresh `ITestFramework`, fresh `MessageBusProxy`, everything
non-root-owned disposed in a `finally`. `ServerTestHost` itself holds only bounded per-request state.

**Issue search: nothing.** microsoft/testfx searched for `server mode` (30 results), `memory leak`
(8), `hot reload`, `multiple runs`, `reuse test host process`, `session leak`, `performance
degrades`, `experimental_multiRequestSupport`. Only marginally relevant hits:
[#4822](https://github.com/microsoft/testfx/issues/4822) and
[#6307](https://github.com/microsoft/testfx/issues/6307) (an MSTest 3.10.0 OOM regression).
**Nothing about degradation across repeated sessions in one process.**

**#4822 is nonetheless the canonical example of the bug class we are hunting** —
*"Investigate potential memory leak in `TestRunCancellationToken`"*:

> "`TestRunCancellationToken` maintains a list of registered callbacks… I think this means that all
> created `TestContext` will remain alive in memory as we **don't unregister the callbacks any
> where**."

A long-lived object accumulating never-unregistered callbacks. That is precisely the shape to grep
for in mutato's own per-`RUN` bookkeeping.

**MTP's one genuinely-supported many-runs loop is Hot Reload**, and it resets by hand:
`Microsoft.Testing.Extensions.HotReload`'s invoker is
`while (await hotReloadHandler.ShouldRunAsync(...)) { … ExecuteRequestAsync … }` against one loaded
`ITestFramework`, containing:

> "Reset the shared coverage accumulator at the start of every hot-reload cycle so each cycle reports
> only its own coverage and **a prior cycle's threshold-failure verdict cannot carry over**."

**HARD evidence that cross-cycle carryover is a known, real bug class in MTP's repeat loop** — but
handled ad hoc, one accumulator at a time. There is **no general reset contract** and no
recycle-after-N guidance; the
[docs](https://learn.microsoft.com/en-us/dotnet/core/testing/microsoft-testing-platform-hot-reload)
mention only "console mode only".

### xUnit v3 — repeat-callable by construction, with one unreset global

- `ConsoleRunner` has an explicit one-shot guard — but on an **instance** field:
  `if (executed) throw new InvalidOperationException("The EntryPoint method can only be called once.");`
  ([ConsoleRunner.cs L64-66](https://github.com/xunit/xunit/blob/main/src/xunit.v3.runner.inproc.console/ConsoleRunner.cs)).
  xUnit's own launcher constructs a **new `ConsoleRunner` per launch**. So re-entering the *same*
  instance is forbidden; re-running via a fresh instance is xUnit's own pattern.
- xUnit ships a **purpose-built repeat-callable in-process entry point**:
  [`ConsoleRunnerInProcess`](https://github.com/xunit/xunit/blob/main/src/xunit.v3.runner.inproc.console/ConsoleRunnerInProcess.cs)
  reached via the `InProcessTestProcessLauncher.Instance` singleton, each `Run` building a fresh
  `ProjectAssemblyRunner`. `ProjectAssemblyRunner` has no once-guard, calls
  `TestContext.SetForInitialization` at *both* its `Discover` and `Run` entry points (confirming
  mutato's AsyncLocal finding is by design), and disposes `TestContextInternal.Current` in `finally`.
- **The one concrete accumulation candidate, and it is checkable:**
  `ConsoleRunnerInProcess`'s disposal calls `SerializationHelper.ResetInstance()` — a
  `THIS METHOD IS FOR INTERNAL PURPOSES ONLY` reset of a **mutable process-global**
  (`public static SerializationHelper Instance { get; private set; } = new();`) into which
  `AddRegisteredSerializers(assembly, warnings)` is **additive**
  ([SerializationHelper.cs](https://github.com/xunit/xunit/blob/main/src/xunit.v3.common/Serialization/SerializationHelper.cs)).
  **`ConsoleRunner.EntryPoint` calls `AddRegisteredSerializers` and never resets it.** *(INFERENCE:
  a host re-entering via `EntryPoint` therefore appends to an ever-growing static serializer table,
  whose per-run duplicate-detection work also grows. Unverified as a cost driver — and note mutato's
  xunit-v3 host drives `InProcessFrontController.Run`, not `EntryPoint`, so this needs confirming
  against our actual path before it is a lead.)*
- xUnit v3's **MTP adapter explicitly supports many sequential sessions**: a `sessions` dictionary
  keyed by `SessionUid`, add/remove on create/close, UID reuse rejected
  (*"Attempted to reuse session UID '{0}' already in progress"*), and a fresh `ProjectAssemblyRunner`
  + pipeline per request
  ([TestPlatformTestFramework.cs](https://github.com/xunit/xunit/blob/main/src/common/MicrosoftTestingPlatform/TestPlatformTestFramework.cs)).
  **The cleanest supported multi-run surface across all three platforms.**
- **Issue/doc search: nothing.** `run twice`, `multiple runs`, `in-process runner reuse`,
  `second run`, `memory leak`, `slows down each run`, plus discussion search. No statement anywhere
  that a test assembly can only be run once per process; no drift report.

### TUnit

Multi-session is handled deliberately: `ConcurrentDictionary<string, TUnitServiceProvider>
_serviceProvidersPerSession`, `GetOrCreateServiceProvider(context)` per request, `TryRemove` on
`CloseTestSessionAsync`
([TUnitTestFramework.cs](https://github.com/thomhurst/TUnit/blob/main/src/TUnit.Engine/Framework/TUnitTestFramework.cs)).
Bounded, cleaned up. Every `ExecuteRequestAsync` also *overwrites* ambient statics
(`GlobalContext.Current`, `TestSessionContext.Current`, …) — rewritten, not accumulated.

The only primary source on TUnit multi-session is
[thomhurst/TUnit#6001](https://github.com/thomhurst/TUnit/issues/6001) — **which is self-authored
(`slang25`), so it is not independent prior art.** Its fixed half is corroborated upstream:
`TestsCollector` drained `Sources.*` queues on the first session so a second `runTests` RPC ran 0
tests; PR #2600 removed it. That is the canonical multi-session failure mode
(*first-session-consumes-global-state*) and it is a **correctness** bug, not a cost bug.

## 4. Other tools that reuse a process across runs

**Verdict: rich prior art — and the universal mitigation is to bound the process's lifetime, not to
fix the accumulation.**

### StrykerJS — `maxTestRunnerReuse` (the direct hit)

[Configuration docs](https://stryker-mutator.io/docs/stryker-js/configuration/#maxtestrunnerreuse-number),
verbatim, default **`0`**:

> "Restart each test runner worker process after `n` runs. **Not recommended unless you are
> experiencing memory leaks that you are unable to resolve.** Configuring `0` here means infinite
> reuse."

Implementation is ~30 lines — a counter decorator
([max-test-runner-reuse-decorator.ts](https://github.com/stryker-mutator/stryker-js/blob/master/packages/core/src/test-runner/max-test-runner-reuse-decorator.ts)),
composed unconditionally into the chain
(`RetryRejected → ReloadEnvironment → MaxTestRunnerReuse → Timeout → ChildProcessTestRunnerProxy`),
shipped v4.0.0-beta.10.

**The maintainer argument is the load-bearing part.** Origin issue
[#2419](https://github.com/stryker-mutator/stryker-js/issues/2419) — the requester wanted a restart
"after `x` amount of mutant runs (a default of perhaps `20`)". **nicojs pushed back hard**:

> "**I don't want to restart after x times. This decorator would punish you if your tests and test
> runner don't have a memory leak.** Test runner processes can be really expensive."

> "**it is far better to prevent memory leaks in the first place, instead of dealing with the
> consequences of them IMO.**"

He also rejected leak *detection* as unreliable — *"a growing memory between runs isn't a smoking gun
for a memory leak"*. It shipped anyway, **default-off**, as
[PR #2472](https://github.com/stryker-mutator/stryker-js/pull/2472).

**In practice they use it as a diagnostic bisect, not a fix.**
[#2989](https://github.com/stryker-mutator/stryker-js/issues/2989), on non-reproducible scores:

> "**StrykerJS will reuse test runner processes, so tests run many times in the same process.** You
> can troubleshoot this theory by setting `maxTestRunnerReuse` to 1."

then, once it worked:

> "**using maxTestRunnerReuse of [1] is a shotgun approach. Sure it fixes most problems, but the cure
> is almost worse then the decease.**"

**Always-on fallback: crash-then-recycle.** *"Test runner process ran out of memory. You probably
have a memory leak in your tests. Don't worry, Stryker will restart the process, but you might want
to investigate this later, because this decreases performance."* `MAX_RETRIES = 2`. Detection is the
V8 heap crash — no growth monitoring.

**And the one *fix*-shaped precedent worth copying.** The vitest runner clears the specific structure
that grows, every run
([vitest-test-runner.ts](https://github.com/stryker-mutator/stryker-js/blob/master/packages/vitest-runner/src/vitest-test-runner.ts)):

```ts
private resetContext() {
  // Clear the state from the previous run
  // Note that this is kind of a hack, see https://github.com/vitest-dev/vitest/discussions/3017
  this.ctx!.state.filesMap.clear();
}
```

They found what accumulated, got the framework maintainer to confirm it accumulates across
programmatic `start()` calls, and clear it per run — admitting in the comment that it is a hack.
**Given our drift is flat in test count, this per-run-cleared-structure hunt is the closest analogue
to a real fix.**

Also notable: StrykerJS's timeout formula
(`netTimeMs * timeoutFactor + timeoutMS + overheadMs`) is baselined once on the dry run and never
recalibrated — **structurally the same exposure mutato has**, which is what #297 exists to remove.

### Stryker.NET — two runners, two lifecycles, **no recycle-after-N**

The injected `MutantControl` header states the split outright:

> "It supports both **environment variable-based control (for VSTest runner)** and **file-based
> control (for MTP runner with process reuse)**."

> "**The test host process is reused across mutant runs and has no per-run reset hook**, so reading
> every call (rather than caching) is what keeps this correct."

- **VsTest runner (default): a fresh testhost per mutant** (`StrykerVsTestHostLauncher` →
  `Process.Start`; active mutant pushed via an inherited env var). What is reused is the
  `vstest.console` *server* wrapper. **So Stryker.NET does not re-enter an adapter in-process at
  all** — and #4355 above is them asking Microsoft for the closer thing and being refused.
- **MTP runner (preview): a warm host, restarted only on failure.** Every restart trigger is a
  **failure**, never a count: `RestartAsync(force: true)` on timeout; `PrepareVsTestConsole()` on
  hang, on a cancellation exception (`// recycle the session`) and on a non-clean session end
  (`// if the session did not end properly, we recycle the session as a precaution`);
  `MaxAttempts = 3`. An `_instanceCount` field counts recycles but never *triggers* one. Issue
  [#1977](https://github.com/stryker-mutator/stryker-net/issues/1977) includes *"Fix existing VsTest
  recycling logic which was not working"* — the recycle path had been silently dead.
- **Known state contamination in the reused host, open:**
  [#3742](https://github.com/stryker-mutator/stryker-net/issues/3742) — provably-equivalent mutants
  reported *Killed* on CSLA because "the `mtp` shared test-server is reused across
  concurrently-evaluated mutants"; `--concurrency 1` → 0 false kills. The fix shape in
  [PR #3695](https://github.com/stryker-mutator/stryker-net/pull/3695) is **isolate, not reset**:
  "Static state in the code under test initializes **once per process** — under whichever mutant is
  active when the type first loads — which breaks verdicts in both directions." (mutato reproduced
  and addressed this class in #170/#171 with `--audit` + `--recheck` cold routing.)
- **Nothing found:** no Stryker.NET issue reporting progressive per-rerun slowdown. Nearest is
  [#3628](https://github.com/stryker-mutator/stryker-net/issues/3628) — a constant ~3.5 s/mutant tax
  from `File.Exists` on every `IsActive()`, a **flat** tax, not drift.

### PIT (Java) — the closest architectural twin, and it ships the dial

PIT is exactly our shape (one long-lived minion JVM, many mutants inside it) and **bounds it by
design**. From
[so_you_want_to_build_mutation_testing_system.md](https://github.com/hcoles/pitest/blob/master/so_you_want_to_build_mutation_testing_system.md):
*"Multiple mutants can be analysed in one minion (process startup is expensive)"* … *"The separate
JVM processes also robustly ensure that any state in the JVM (e.g. static variables) cannot cause one
mutation to effect the result of a different mutation."* The knob is `mutationUnitSize`
(`ConfigOption.java`, default `0` = one unit per class); `MutationTestUnit` spawns a **fresh JVM per
unit**, and `mutationUnitSize=1` gives a JVM per mutant — *"very very slow but should guarantee
complete isolation"*. **INFERENCE:** PIT has no reported drift because the recycle bound already
exists as a side effect of its *isolation* policy, not as a leak fix.

### Maven Surefire — recycle-after-1-class, documented, for state isolation

[Fork options and parallel execution](https://maven.apache.org/surefire/maven-surefire-plugin/examples/fork-options-and-parallel-execution.html):

> "The parameter `reuseForks` is used to define whether to **terminate the spawned process after one
> test class and to create a new process for the next test in line** (`reuseForks=false`), or whether
> to reuse the processes to execute the next tests (`reuseForks=true`)." Default is `reuseForks=true`.

> "Using `reuseForks=true` (by default) and forking the test classes in reusable JVMs may lead to the
> same problem with shared *static code* across *@BeforeClass* class initializers… Therefore setting
> `reuseForks=false` may help."

Twenty-year-old precedent that "reuse the worker" and "state carries over" are a package deal, with
a first-class knob to turn reuse off.

### NCrunch — recycle on a *memory threshold*, and the best .NET statement of the thesis

NCrunch pools and reuses long-lived test-runner processes, and ships recycle-on-threshold:

- [Test process memory limit](https://www.ncrunch.net/documentation/reference_global-configuration_test-process-memory-limit)
  (default `0` = off): *"the maximum number of bytes allowed before the process is marked for
  automatic recycling"*; *"If the memory utilisation exceeds the limit, the test process will be
  terminated to prevent it from being later re-used by the engine."*
- [Build process memory limit](https://www.ncrunch.net/documentation/reference_global-configuration_build-process-memory-limit)
  (default **125 MB, ON**) states the thesis directly: *"**Because NCrunch re-uses build processes
  for the life of its engine activation, memory leaks are a much bigger problem** when compared with
  the transient build actions triggered from your IDE or the command-line."*
- [Performance tuning](https://www.ncrunch.net/documentation/guides_performance-tuning): *"When
  working with tests or builds that tend to **accumulate (leak?) memory over time**…"*
- Per-test opt-out: the [`Isolated`](https://www.ncrunch.net/documentation/reference_runtime-framework_isolated-attribute)
  attribute — *"the process will be torn down and will not be reused for other tests."*
- **No max-runs-per-process knob.** Triggers are bytes or LRU pool eviction — never a run count.

### pytest-xdist — restart-on-crash with a budget

`--max-worker-restart` = *"maximum number of workers that can be restarted when crashed (set to zero
to disable this feature)"*
([distribution docs](https://pytest-xdist.readthedocs.io/en/stable/distribution.html)); default is a
budget (4× node count) added so repeated crashes cannot loop forever. Trigger is **crash**, never
degradation.

### Infection (PHP) — the negative case

Does **not** reuse a process: `ParallelProcessRunner` starts a fresh PHP process per mutant and drops
it; `threads` is a concurrency cap only. No restart-after-N concept because there is nothing to
restart.

### JetBrains Rider / ReSharper, VS Live Unit Testing — nothing found

Rider's [Test Runner options](https://www.jetbrains.com/help/rider/Reference__Options__Tools__Unit_Testing__Test_Runner.html)
document shadow-copying, env vars, .runsettings and two hang timeouts — **no reuse/recycle/max-runs
setting**. YouTrack has plenty of Rider *backend/IDE* leak tickets but none about the test-runner
process being reused across runs. Live Unit Testing docs cover Start/Stop/Pause/Restart and persisted
coverage only. `dotnet watch test` / MTP hot reload: nothing on host reuse, per-run reset, or
cross-reload state.

---

## What this rules IN and OUT for #298

**Ruled OUT (do not spend diagnosis budget here):**

- **A known upstream bug with a ready fix.** There isn't one, on any of the four platforms. #298
  starts from our own process with no prior to test.
- **"We are holding it wrong" as an explanation, and equally "we are safe because it is supported".**
  VSTest leaves adapter lifetime undefined; MTP's spec says the expected runner lifetime is a single
  run and ships `MultiRequestSupport: false`; xUnit v3 is the only one that ships repeat-callable
  in-process surfaces on purpose. There is no rule to comply with and no guarantee to lean on.
- **The VSTest ObjectModel layer as the accumulator.** Audited directly: every process-global we
  actually load is keyed and idempotent, there are no static events, and the singletons that could
  have grown live in an assembly a direct-ABI driver never loads.
- **`TestCase` property-bag growth from reusing cached `TestCase` objects.** `TestObject._store` is
  keyed; re-setting overwrites. (`TraitCollection.Add`'s broken `Union` is the exception and a poor
  fit for a cost flat in test count — rule it out in 60 seconds, don't chase it.)
- **Re-discovery on every `RunTests`.** The v2 adapter takes the `BulkDeserialize` path when handed a
  non-empty `TestCase` list, which is what mutato does.
- **visualstudio.xunit #317's reporter scan.** Largely historical; current `RunnerReporterUtility`
  globs `*reporters*.dll`. Constant and small.
- **A thread leak in the v2 adapter.** Ruled out in source under our runsettings.

**Ruled IN (ordered, cheapest first):**

1. **Count non-collectible ALCs and loaded assemblies across reruns.**
   `AssemblyLoadContext.All.Count()` and `AppDomain.CurrentDomain.GetAssemblies().Length` at rerun 1
   vs 40 on the vstest host. xunit's `AssemblyHelper` **is** an `AssemblyLoadContext`, constructed
   per adapter entry, loading a duplicate adapter assembly, never unloadable — hard-confirmed in
   source, upstream-unreported. Strongest lead in the document and a five-line experiment.
2. **Our own per-`RUN` bookkeeping, in the shape of testfx #4822** — token registrations, sink
   callbacks and the per-run watchdog `Task` in `WarmHostLoop.RunMutantAsync`. The bug class is "a
   long-lived object accumulates never-unregistered callbacks", and it is the class that actually bit
   a comparable .NET test platform.
3. **The `ExtensibilityPointFactory` cross-run race** (`TestFramework.Dispose` is `async void` with a
   `Task.Delay(1)`, so a run's cleanup lands inside the *next* run). Worth knowing about regardless
   of the drift — it is a correctness hazard in a tight rerun loop, and v3 deleted the caching
   entirely.
4. **The per-call fixed cost, separately from the drift** — the v2 adapter enumerates every type in
   the test assembly **twice** per `RunTests` (`DiaSessionWrapperHelper`'s type map plus
   `TestCollectionFactoryHelper`'s collection scan), unguarded by `RequireSourceInformation`, and it
   is a 2.5+ regression over 2.4.5. Flat in tests run — a direct candidate for the 0.48 s floor that
   #293 currently lists as "not yet specified".
5. **Per-host generalisation is genuinely open.** Nothing found says MTP or xunit.v3 do or do not
   drift, and mutato's MTP host builds an **entire new `ITestApplication` per `RUN`** — a much larger
   per-entry construction than the vstest host's. #294's per-host drift table is doing real work, not
   confirming a foregone conclusion. On the xunit-v3 host specifically, check whether our
   `InProcessFrontController.Run` path accumulates `SerializationHelper.Instance` registrations the
   way `ConsoleRunner.EntryPoint` does; xUnit's own repeat-callable surface calls
   `SerializationHelper.ResetInstance()` every run.

**Ruled IN as a legitimate fallback, with precedent:**

- **Recycle after N reruns.** StrykerJS (`maxTestRunnerReuse`), PIT (`mutationUnitSize`), Surefire
  (`reuseForks`), NCrunch (memory threshold), pytest-xdist (`--max-worker-restart`) are five
  independent tools that bound the worker's lifetime rather than fix what accumulates in it. If #298
  ends at "third-party and unfixable", that is the shape the ecosystem has converged on.
- **But copy StrykerJS's posture, not just its knob:** default-off, count-based, and used primarily
  as a **diagnostic bisect** ("set it to 1 to confirm the theory"). Their maintainer's objection is
  the one we would raise — *"this decorator would punish you if your tests and test runner don't have
  a memory leak"* — and their considered view of the cure is *"a shotgun approach… almost worse then
  the decease."* A *default-on* recycle hands back the performance the warm host exists to win.
  #293's self-observing budget (#297) plus cold routing (#299) is the better version: a budget derived
  from what this lane has actually been costing cannot fabricate a kill no matter what degrades
  underneath.
- **Caveat on the whole transfer: every prior-art mitigation above is aimed at memory, correctness or
  crashes — never at timing.** No tool in this survey documents a per-run *time* drift. Our symptom
  is measured in seconds, not megabytes, and the two need not share a cause. If #298 confirms one,
  it is worth an upstream issue: it appears to be undocumented prior art in the .NET test-host space.
