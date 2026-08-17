# Real-world run: dotnet-aes-extra (MSTest.Sdk / MTP) — **streak run 1/4, TRIPPED → fixed in-session**

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — its test closure is C#-only, so the failing `FSharp.Core`
> bind the bug required cannot occur. It is a default-settings run, so it can still mis-score
> first-touch mutants in either direction. Both caveats, the exposure rule and the per-document
> verdict: [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are
> unaffected either way.**

Date: 2026-07-14. Target: **[dorssel/dotnet-aes-extra](https://github.com/dorssel/dotnet-aes-extra)**
@ `fc3b394` (2026-07-13) — additional AES algorithms (AES-CTR, AES-CMAC, SIV-AES, …) by Frans van
Dorsselaer. Full clone at `~/conductor/workspaces/dotnet-aes-extra`. Wayfinder **#46 streak run 1/4**,
dimension **MSTest-native on MTP** — mutato's **first MSTest target**.

**Outcome: the streak trips — then gets fixed in-session.** mutato hits a genuine engine bug — the
**VSTest in-process host crashes on MSTest discovery** because mutato's bundled
`Microsoft.Testing.Platform 2.3.1` shadows the target's newer `2.3.2` in the worker's default load
context. Per the map's rules a mutato-introduced friction event **resets the streak to 0**; because
this map carries execution, the fix (a private `AdapterLoadContext`, [#77](https://github.com/slang25/mutato/issues/77))
was made and validated this session, but its re-run does not count toward the streak.

## Target profile

- **Library** `AesExtra/AesExtra.csproj` → `AssemblyName = Dorssel.Security.Cryptography.AesExtra`,
  multi-targets **`netstandard2.0;net8.0`** (`RootNamespace = Dorssel.Security.Cryptography`,
  strong-named). netstandard2.0 leg pulls `Microsoft.Bcl.AsyncInterfaces` + `Microsoft.Bcl.Memory`.
- **Tests** two MSTest projects, both `Sdk="MSTest.Sdk"` **4.3.2**, both target `net10.0`
  (`$(MainTargetFramework)`):
  - `UnitTests/UnitTests.csproj` — references AesExtra pinned to **`netstandard2.0`**
    (`AdditionalProperties="TargetFramework=netstandard2.0"`).
  - `UnitTests8/UnitTests8.csproj` — references AesExtra as **net8.0** (default).
- `global.json` pins SDK **`10.0.301`** (`allowPrerelease:false`, `rollForward:disable`),
  `msbuild-sdks` MSTest.Sdk **4.3.2** + Microsoft.Build.NoTargets, and
  `"test": { "runner": "Microsoft.Testing.Platform" }`. Very strict repo:
  `TreatWarningsAsErrors`, `WarningLevel=9999`, `AnalysisLevel=latest-all`,
  `EnforceCodeStyleInBuild`, `CheckForOverflowUnderflow` (Debug), CPM + lock files, `GitVersion.MsBuild`.
- Baseline is healthy: `dotnet run` on `UnitTests` → **563 tests, all green, ~127 ms** (net10 MTP).

## What happened

1. **Full clone** (not `--depth 1`) because `GitVersion.MsBuild` is wired in — target-side yak-shaving,
   allowed and streak-neutral. Plain `dotnet build UnitTests` is green (0 warnings under the strict
   ruleset); the MTP baseline is green (563/563).
2. **Auto-TF picked `net8.0`** (the library's max TFM), but `UnitTests` consumes the **netstandard2.0**
   build → `target obj assembly not found (…/net8.0/…dll)` → *"single-pass build produced no mutant
   catalog"*. Steering `--tf netstandard2.0` (allowed CLI steering) fixed the TF and produced a clean
   instrumented build: **502 mutants (502 source-mapped), 0 cold(.cctor)**. *(Secondary rough edge —
   see below.)*
3. **The blocker.** With the build instrumented, mutato auto-selected the **VSTest in-process host**
   (`host: vstest`) — correct: MSTest is neither xUnit v3 native nor a bindable MTP shim
   (`--host mtp` explicitly rejects it: *"no MTP test framework found … looked for
   xunit.v3.mtp-v*.dll / TUnit.Engine.dll"*). The VSTest worker then **crashed before `READY`**:

   ```
   System.IO.FileLoadException: Could not load file or assembly
     'Microsoft.Testing.Platform, Version=2.3.2.0, …'.
     The located assembly's manifest definition does not match the assembly reference.
   ---> loading '…/UnitTests/bin/Debug/net10.0/Microsoft.Testing.Platform.dll'
     at System.Runtime.Loader.AssemblyLoadContext.LoadFromAssemblyPath(...)
     at Mutato.Cli.WorkerEntry…AssemblyResolve  (WorkerEntry.cs:25)
     at …MSTest…AssemblyEnumerator.GetTypes(Assembly)          ← MSTest reflecting over the test asm
     at …MSTest…UnitTestDiscoverer.DiscoverTests(...)
     at Mutato.Cli.AdapterSet.Discover (VsTestWorker.cs:403)
   → "worker failed to start"
   ```

## Root cause (proven)

Version census of the two `Microsoft.Testing.Platform.dll` copies in play:

| Assembly | Version | Location |
|---|---|---|
| `Microsoft.Testing.Platform.dll` | **2.3.2.0** | test output (shipped by MSTest.Sdk 4.3.2) |
| `MSTest.TestAdapter` / `MSTestAdapter.PlatformServices` → reference MTP | **2.3.2.0** | test output |
| `Microsoft.Testing.Platform.dll` | **2.3.1.0** | **mutato's own worker dir** (`Mutato.Cli` pins it for the MTP host) |

The worker runs as `dotnet exec Mutato.Cli.dll --worker --host vstest`, so its **default load
context** carries mutato's **2.3.1.0** (via `Mutato.Cli.deps.json`). During MSTest's in-process
discovery, `AssemblyEnumerator.GetTypes` reflects over the **test** assembly, which references MTP
**2.3.2.0**. mutato's 2.3.1 is already bound in the default context and **cannot satisfy the higher
2.3.2 reference**; the worker's blanket `AssemblyResolve` handler (`WorkerEntry.cs:21–26`,
`LoadFrom` by simple name) then tries to load the test-dir 2.3.2 file **into a context that already
holds 2.3.1** → manifest-mismatch `FileLoadException`. Crash.

**Minimal proof.** Move mutato's own `Microsoft.Testing.Platform.dll` out of the worker's output dir
and re-run the identical worker invocation: discovery succeeds and emits **`READY 563 PRG`** — all
563 tests found, no crash. With mutato's copy absent, the AppDomain `AssemblyResolve` fallback loads
the target's 2.3.2 from the test dir cleanly and the whole chain lives happily in the default context.

This is the same **"host MTP pin collides with the target's MTP"** collision class previously seen
with TUnit-on-MTP-1.x (EnumerableAsyncProcessor), now landing on the **in-process VSTest host** with
**MSTest**. It reproduces for **any** MSTest-native/MTP suite whose MTP version ≠ mutato's pinned
2.3.1 (independent of target TFM — it is a discovery-time reflection failure, not a mutation).

## The fix — a private `AdapterLoadContext` (shipped this run, `src/Mutato.Cli/VsTestWorker.cs`)

I first assumed this was foundational (touch the worker's platform-assembly resolution shared by the
MTP host). It isn't — the vstest path **never calls MTP itself**; only the target's MSTest adapter +
test assembly do. So the fix is scoped entirely to the VSTest host, **zero MTP-host blast radius**.
Two dead-ends on the way, both instructive:

1. **Pre-bind the target's MTP into the Default ALC first** (load the test-dir `Microsoft.Testing.Platform.dll`
   before the adapter reflects, so the target's copy wins by simple name). **Impossible:**
   `AssemblyLoadContext.Default.LoadFromAssemblyPath` of a **TPA-shadowed** assembly throws
   *"manifest definition does not match"* — the runtime refuses a second copy of a simple name that
   the worker's `deps.json` already pins (mutato's 2.3.1). Even loading Platform *first* on a clean
   slate fails, because loading any bundled extension (TrxReport, …) transitively pulls mutato's
   2.3.1 via `deps.json`. `Assembly.Load("Microsoft.Testing.Platform")` always returned **2.3.1.0**.
   → you cannot override a Default-context TPA pin from within the Default context.

2. **Adapter-only ALC won't work / test assembly loads into Default** — this was my earlier fear.
   In fact it *does* work: MSTest's `PlatformServices` loads the test source into **the same ALC as
   the adapter that requested it**, so isolating the adapter set carries the test assembly (and its
   MTP reference) into the private context with it.

**Shipped fix:** load the VSTest adapter set (and everything the test deployment drags in — the
target's `Microsoft.Testing.Platform*`, the MSTest framework, the test assembly, the mutated target)
in a dedicated `AdapterLoadContext : AssemblyLoadContext`, free of the worker's Default-context TPA
pin. Its `Load` override **defers to Default** (shared identity) for the VSTest **ObjectModel ABI**
(`Microsoft.VisualStudio.TestPlatform.*`) and Mutato's own runtime — so `ITestExecutor` / `TestCase`
/ `IFrameworkHandle` unify across the boundary — and **private-loads everything else from the test
dir**. The target's Platform binds at its own version; mutato's 2.3.1 is untouched in Default and
never consulted. Coverage/activation cross the boundary unharmed because `MutantContext` keeps all
state in the **process-global `AppDomain` data store** (corlib types), not per-ALC statics.

`AdapterSet.Load` swaps its `Assembly.LoadFrom(file)` for `alc.LoadFromAssemblyPath(file)`; that one
line + the ~20-line context class is the whole change.

**Validation:** `dotnet-aes-extra` now runs clean — **502 mutants, 342 killed / 157 survived / 3
no-coverage → 68.5% covered**, baseline green (563 tests), 9.6 s, no reverts/false-kills (survivors
are the crypto-typical profile: defensive `CryptographicOperations.ZeroMemory` block-removals,
`Length > 0`→`>= 0` guards, exception-message strings). New `tests/fixtures/MsTestMtpHost` fixture
(`Sdk="MSTest.Sdk/4.3.2"` → MTP **2.3.2** ≠ mutato's 2.3.1) + `VsTestHostTests.MSTest_on_MTP_…`
(exact warm-kill / covered-survivor / cold-.cctor verdicts), **revert-verified** (fails on the
pre-fix engine). Full engine harness **26/26 green** — the xUnit v2 and NUnit VSTest fixtures now
also route through the ALC with no change in verdicts, and the MTP / xUnit-v3 / TUnit hosts are
untouched. Ticket [#77](https://github.com/slang25/mutato/issues/77) resolved.

## Secondary rough edge (not the tripping cause)

**Auto-TF ignored the test's actual project reference.** `UnitTests` references AesExtra pinned to
`netstandard2.0`, but auto-detect picked the library's **max** TFM (`net8.0`) → phantom obj path →
*"no mutant catalog"*. `--tf netstandard2.0` steers around it (allowed), but auto-detect *should*
prefer the TFM the test project actually consumes when the `ProjectReference` pins one
(`AdditionalProperties="TargetFramework=…"`). Adjacent to the Nerdbank.MessagePack `--tf`-below-lib-max
finding (`ResolveTargetTf` clamp). Worth folding into the same session or a small follow-up; not the
blocker here.

## Streak bookkeeping

- **Streak: reset to 0** (mutato-introduced friction: the VSTest-host MTP-shadow crash). The fix was
  made **in-session** (map carries execution) and is validated above — but per the map's rules the
  fix's re-run does **not** count toward the streak; streak entries are fresh repos, first try.
- MSTest dimension keeps its slot; the fresh first-try re-attempt should use a **different** repo
  (dotnet-aes-extra is now "seen"): backups `dorssel/dotnet-debounce` (same clean MSTest.Sdk 4.3.2
  shape) or `microsoft/PowerApps-Tooling` (`--tf net10.0`).
- Everything up to the crash was already clean: strict build green, baseline 563/563 green, 502
  mutants instrumented — the engine's build/instrument path handled a strict CPM/analyzer MSTest
  repo with no changes. Only the **host** step tripped, and it now runs clean too.
