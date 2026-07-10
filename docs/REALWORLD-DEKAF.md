# Real-world run: Dekaf (TUnit 1.58 / MTP)

Date: 2026-07-10. Target: **thomhurst/Dekaf** — "Taking the Java out of Kafka": a pure-C#,
zero-dependency Apache Kafka client for .NET 10+ (Span/ref-struct hot paths, Native-AOT-clean).
By the TUnit author. Shallow clone at `/tmp/Dekaf`.

## Target profile — first run on a repo that already does mutation testing (Stryker)

- **Library** `src/Dekaf/Dekaf.csproj`, `net10.0`, `Nullable`, `TreatWarningsAsErrors`,
  `EnforceCodeStyleInBuild`, `AnalysisLevel=latest-recommended`, a curated `NoWarn` list. Direct dep
  on `Microsoft.Extensions.Logging.Abstractions` (10.0.9) — relevant below.
- **Tests** TUnit 1.58.0 on MTP. Dekaf ships *purpose-built* mutation-test projects that link a
  curated subset of the unit suite (comment: "MTP cannot yet select covering tests per mutant, so
  keep this campaign scoped"), each with `<AssemblyName>Dekaf.Tests.Unit</AssemblyName>`:
  - `tests/Dekaf.Tests.Mutation.Protocol` → mutate `Protocol/KafkaProtocolReader.cs`,
    `KafkaProtocolWriter.cs`.
  - `tests/Dekaf.Tests.Mutation.Producer` (+NSubstitute) → mutate `Producer/RecordAccumulator.cs`,
    `BrokerSender.cs`, `KafkaProducer.cs`.
- Existing Stryker configs (`src/Dekaf/stryker-config.json`, `stryker-producer-config.json`,
  `dotnet-stryker` 4.15/4.16) gave exact scopes to **mirror and compare**.

## Results

| Campaign | scope | mutants | killed | survived | no-cov | score (covered) |
|----------|-------|--------:|-------:|---------:|-------:|----------------:|
| Protocol | Reader+Writer | 491 | 237 | 85 | 169 | **73.6%** |
| Producer | Accumulator+Sender+Producer | 1674 | 489 | 437 | 748 | **52.8%** |

Protocol baseline green (210 tests); Producer baseline green (313 tests). Protocol score was
**identical (73.6%) under both SDK 10.0.301 and SDK 11-preview** once the build fix below was in.
Producer's 220 timeouts (93 coop + 127 hard-kill/respawn) are the expected hang tail of async
producer loops; the 748 no-coverage reflect the deliberately-narrow linked test subset. Survivors
are genuine test-gaps, not engine noise — e.g. every `_bytesWritten += n` → `-= n` in the writer
survives (no test asserts the running byte count on those paths), and the `<=`/`<`/`>` boundary
flips around `StackallocCharThreshold` / `short.MaxValue`.

## Engine fix shipped — analyzer/warnaserror strictness on PASSTHROUGH projects

**Dekaf has no `global.json`.** On a box whose newest installed SDK is a major ahead
(11-preview here), it rolls forward to it, and SDK-11 `latest-recommended` escalates `IDE0008`
(`var`)/`IDE0300`/`IDE0301`/`IDE0350`/`IDE0160` to warnings → **errors** under
`TreatWarningsAsErrors`. A plain `dotnet build` fails too (~7000 errors), so this is partly
environmental — but it exposed a real mutato gap.

The csc-mutato wrapper already shields the **instrumented target** from analyzer/warnaserror
strictness (`/warnaserror-` + a `severity = none` global analyzerconfig on the relocated sources —
the SuperLinq/EmptyLoopBody fix). But a single-pass `--tests-project` build *also* compiles the
**test project and sibling deps UNREWRITTEN**, and those kept full strictness — so the whole build
bricked on style rules in the test project's own `.cs` (e.g. `IDE0008` in `PrimitiveEncodingTests`).
A mutato build is private and non-authoritative (only has to compile+run), so this shouldn't block a
run.

Fix (`src/Mutato.Cli/BuildTooling.cs`, `BuildViaWrapper`): demote at the **MSBuild layer** so every
project in the single-pass build is covered —
`/p:TreatWarningsAsErrors=false /p:EnforceCodeStyleInBuild=false /p:CodeAnalysisTreatWarningsAsErrors=false`.
Analyzers **and source generators still run** (generators share the analyzer pipeline and may emit
symbols the compile needs) — only their power to *fail the build* is removed. Real compiler errors
(CSxxxx) still fail. (A csc-level `severity=none` analyzerconfig can't win here: SDK
`latest-recommended` sets these via a *category-specific* global config
`dotnet_analyzer_diagnostic.category-Style.severity` which out-specifies a bulk `severity=none`.)

Result: Protocol now builds+baselines under SDK 11 with **no global.json** (73.6%, matching SDK 10).

- New fixture **`AnalyzerStrict`** (`tests/fixtures/`): a test project with `EnforceCodeStyleInBuild`
  + `TreatWarningsAsErrors` and a `.editorconfig` raising `IDE0008` to error, plus a deliberate
  `var`. A dedicated test (`AnalyzerStrictTests`, direct `Harness.Mutate`, **not** `Parity.Check` —
  a plain pristine build of this project fails by construction) asserts baseline-green.
  **Revert-verified**: without the fix it fails with the exact `IDE0008` brick. Harness **16/16**.

## Open rough edge (NOT fixed) — single-pass build drops a transitive ref intermittently

The **Producer** single-pass `--tests-project` build fails ~every time via mutato with a phantom
`CS0234`/`CS0246`: `Microsoft.Extensions.Logging` "does not exist" in
`BrokerSenderMuteOrderingTests.cs` (which needs `ILogger`/`LogLevel`/`EventId`, transitively from
Dekaf's `Microsoft.Extensions.Logging.Abstractions` dep). Unique to Producer because only its linked
subset uses that transitive reference; Protocol's doesn't, so Protocol is unaffected.

Investigation (extensive, not root-caused):
- A **plain `dotnet build`** of the same test project reproduces it too — but only *intermittently*
  and in bursts (succeeds 3/3, then fails 3/3 with an identical command from a clean tree). So it is a
  **NuGet/MSBuild restore race on the transitive package flow**, not a mutato correctness bug. Under
  both SDK 10.0.301 and SDK 11-preview.
- A full `dotnet restore` (TF-agnostic) then `--no-restore` build succeeded. mutato is
  **disproportionately exposed** because it always builds fresh (clean obj, forced recompile).
- Ruled out as the cause (each replicated in isolation and mostly *passed*): the csc wrapper
  redirection, `UseSharedCompilation=false`, the `-p:TargetFramework` `GetProp` preamble, CWD =
  target dir, the demote props, and stripping inherited `MSBuild*` env from the child build (tried a
  patch — did **not** help, reverted). No single mutato factor reproduces it reliably.
- **Workaround that is reliable:** the legacy two-step — plain-build the test project (reliable),
  then `mutato --project … --tests <prebuilt.dll> --files …`. That instruments the target separately
  and never touches the flaky combined build. This is how the 52.8% Producer number was obtained.

Suggested future hardening (unverified): have the single-pass path do a controlled `dotnet restore`
before the build, or retry the build once on a `CS0234`-shaped transitive-ref failure, or fall back
to the two-step automatically.

## What worked cleanly / firsts

- First target that **already runs mutation testing** (Stryker) — scopes mirrored 1:1.
- First **purpose-built mutation-test projects** (curated `<Compile Include>` subsets, shared
  `AssemblyName`) — engine handled the file-glob scope + shared assembly name fine.
- TUnit 1.58 / MTP auto-detected and drove both campaigns; baselines green first try (once building).
- The score-critical survivors are real and match what the narrow campaigns are designed to leave
  uncovered.
