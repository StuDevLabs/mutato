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

## Repro

```
dotnet run experiments/E29_TUnitDirect/direct.cs -- sample/SampleLib.Tests/bin/Debug/net10.0/SampleLib.Tests.dll
```
