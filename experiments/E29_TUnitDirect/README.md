# E29 — direct TUnit host spike (no MTP)

**Question:** the MTP host pays a per-RUN pipeline tax (fresh `TestApplication` build + DI +
re-discovery, ~50–100ms even for one covering test — the "discover-once" lever open since E11).
Can we host TUnit tests directly and make the per-mutant floor disappear?

**Verdict: yes — the mechanism works and the overhead all but vanishes.** `direct.cs`, run
against SampleLib.Tests (TUnit 1.57):

```
discovered 21 runnable test cases in 13 ms   (once)
warm full-suite : 0.05  ms/run  (21 tests)   ← the MTP pipeline costs ~85 ms/RUN here
warm single-test: 0.004 ms/run
wrong-row invoke: threw AssertionException   ← failure detection works (mutant = killed)
```

## How

TUnit's source generator registers everything into **public static state in TUnit.Core** at
module-initializer time — no engine required to read it:

- `RuntimeHelpers.RunModuleConstructor(testAsm)` triggers registration.
- `TUnit.Core.Sources.TestEntries` — `ConcurrentDictionary<Type /*test class*/, TestEntrySource<T>>`.
- Each `TestEntry<T>` carries the generated delegates directly:
  `CreateInstance : Func<Type[], object[], T>`,
  `InvokeBody : Func<T, int /*methodIndex*/, object[], CancellationToken, ValueTask>`
  (a REAL cancellation token per invocation — better than either warm host today),
  plus `MethodIndex`, `TestDataSources`, spans, categories, dependencies.
- Per test case: `inst = CreateInstance([], [])` → `await InvokeBody(inst, methodIndex, argRow, ct)`;
  an exception = fail. `TUnit.Assertions` needs **no ambient TestContext** (proven — all 21 pass).
- `[Arguments]` rows come straight off the attribute's `Values` property.

Notes from the dig (see `dump.cs`/`ctors.cs`/`probe.cs`/`registry.cs`):
- `TestMetadata.TestInvoker` (the tidy-looking public property) is **null** on materialized
  metadata — the live delegate is `IndexedInvokeBody`/`TestEntry.InvokeBody`. Drive the entries.
- The full engine path (`TUnitServiceProvider` → `TestBuilderPipeline` → `TestCoordinator`) is
  constructible via reflection but wants MTP objects (`ExecuteRequestContext`, `IMessageBus`,
  capabilities, a framework `IServiceProvider`) — stubbable, but the entry-driven path makes it
  unnecessary for the core loop.

## What this buys the engine (if promoted to a `--host tunit-direct` worker)

- Per-mutant floor drops from ~85ms (MTP pipeline) to ~test-execution time. For fast suites the
  warm phase becomes build-and-baseline dominated.
- Coverage attribution gets SIMPLER: we own the loop, so set `MutantContext.CurrentTest`
  directly around each invocation — no resolver, no AsyncLocal hook.
- Per-test cooperative cancellation via `InvokeBody`'s token + per-test timing for free.

## Honest limitations (why this is a spike, not the default host)

- Only parameterless + `[Arguments]` data sources handled. `MethodDataSource`/class data/
  generators need TUnit's `TestBuilder` (or its reimplementation).
- **No hooks run** (`Before/After` test/class/assembly/session, property injection, `[Repeat]`,
  `[DependsOn]`, parallel limits). The hook delegates are all sitting in `TUnit.Core.Sources`
  (public), so a fuller host can execute them — real work, not magic.
- `TestContext.Current` is not established; tests that use it (output, token, object bag) would
  NRE. Needs either engine-built contexts or a minimal context of our own.
- `_entries` is a private field and TUnit internals move fast — version-fragile by nature.
  A production host should feature-detect and FALL BACK to the MTP host when the suite uses
  anything the direct path doesn't cover.

## Extension — Polly.Core.Tests ported to TUnit + measured end-to-end

To test the direct host against REAL code, `port_polly_tests.py` mechanically ports
Polly.Core.Tests to TUnit (`.external/Polly/test/Polly.Core.TUnitTests`): [Fact]/[Theory]→[Test],
[InlineData]→[Arguments], [MemberData]→[MethodDataSource], static test classes de-static'ed
(TUnit's generator can't host them), FsCheck [Property] methods removed, xunit Assert/TheoryData/
ITestOutputHelper shimmed (`XunitShims.cs`), IVT granted via `InternalsVisibleToProject`.
`drop_loop.py` then deletes files that still don't compile. **Yield: 628 tests green (vs 777
xunit), 35 files dropped** — mostly `static class` argument-type tests and TheoryData shapes
TUnit's binder rejects. Two gotchas: Polly's `Timeout` namespace shadows `System.Threading.Timeout`
and `TimeProvider.System` shadows the `System` namespace inside provider subclasses; and
**file-based apps default `PublishAot=true`, which flips `IsDynamicCodeSupported=false` even under
`dotnet run`, breaking NSubstitute** — `#:property PublishAot=false`.

Results (Polly.Core, 353 mutants; MTP numbers from `mutate --tests-project …TUnitTests.csproj`):

| | MTP host (11 workers) | direct host (1 process, `direct_mutate.cs`) |
| --- | --- | --- |
| full run | 82.0s wall, ~466 ms/mutant, **76.0%** | 189s wall (sequential), ~594 ms/mutant, 73.6% |
| scoped RetryHelper (23) | ~279 ms/mutant, **78.3%** (= xunit verdicts) | ~185 ms/mutant, 54.5% (!) |
| single-test warm | ~85–114 ms pipeline floor | **0.012 ms** |

**Interpretation (the honest spike verdict):**
- The TUnit port itself is a first-class citizen TODAY through the MTP host: 76.0% full /
  78.3% scoped, matching the xunit suite's verdicts and survivors.
- The direct host's pipeline saving (~90–100 ms/mutant) is real but SECONDARY on Polly-shaped
  suites, where per-mutant cost is dominated by actual test execution and the hang tail. It is
  transformative only for fast-test suites (SampleLib: 85 ms → sub-ms).
- The direct host's verdict gap is the [MethodDataSource] limitation biting on real code:
  RetryHelper's jitter kills live in MemberData-driven tests the direct path skips → 5 lost
  kills. Promotion REQUIRES engine-grade data-source expansion, not just [Arguments].
- Sequential single-process is also the wrong architecture: abandoned hung mutants keep spinning
  and contaminate later timings (594 vs 466 ms/mutant on the full run). A promoted direct host
  must keep the worker-pool + respawn structure — same orchestrator, cheaper RUN.

## Repro

```
dotnet run experiments/E29_TUnitDirect/direct.cs -- sample/SampleLib.Tests/bin/Debug/net10.0/SampleLib.Tests.dll
python3 experiments/E29_TUnitDirect/port_polly_tests.py .external/Polly   # (re)creates the port
python3 experiments/E29_TUnitDirect/drop_loop.py .external/Polly
dotnet run experiments/E29_TUnitDirect/direct_mutate.cs                    # E29_FILTER=<type> to scope
```
