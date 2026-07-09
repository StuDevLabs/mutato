# .NET Mutation Testing (prototype)

A prototype .NET mutation-testing engine that injects mutants by **rewriting source at compile
time**: a transparent `csc` wrapper (`csc-mutato`) intercepts the real compiler invocation inside the
normal MSBuild build, applies a **type-aware Roslyn schemata rewrite** to the sources, and hands
them to the real csc — so every mutant is woven into one instrumented copy of the target assembly,
the IL is **valid by construction**, and the active mutant is flipped by writing a single static
field. One recompile total, no recompilation per mutant. **MTP-first**, with xUnit v3 and TUnit
warm hosts.

> **History:** the approach was proven in three generations — a Harmony runtime-detour prototype
> (E1–E14), then a Mono.Cecil static IL weave (E15–E25), and finally the csc-wrapper source
> rewrite (E26+), which replaced the IL weave entirely: the semantic model makes the invalid-IL
> bug class structurally impossible, mutants map to exact source spans, and Release builds work
> too. See [`docs/CSC-WRAPPER-SPIKE.md`](docs/CSC-WRAPPER-SPIKE.md) for that migration.

👉 [`docs/CSC-WRAPPER-SPIKE.md`](docs/CSC-WRAPPER-SPIKE.md) — the source-rewrite front-end: the
csc hook, the schemata rewriter, the compile-error backstop, guard parity, full-Polly validation.
👉 [`docs/CECIL-REWRITE-SPIKE.md`](docs/CECIL-REWRITE-SPIKE.md) — the retired Cecil IL engine
(kept as the record of why source rewriting won).
👉 [`docs/FINDINGS-AND-PLAN.md`](docs/FINDINGS-AND-PLAN.md) — the original writeup, Stryker comparison, plan.
👉 [`docs/PRECISION-IL-VS-SOURCE.md`](docs/PRECISION-IL-VS-SOURCE.md) — how much source context IL
loses (the investigation that motivated the source front-end).
👉 [`docs/POLLY-RESULTS.md`](docs/POLLY-RESULTS.md) — running against **real Polly.Core + its xUnit tests**.

## Quick start

The `mutato` CLI (`src/Mutato.Cli`) is the productized runner — build the target project through
the bundled `csc-mutato` wrapper, then run its tests once per mutant in a pool of warm,
coverage-filtered, in-process hosts (with a cold subprocess for static-ctor mutants and
crash-respawn). The wrapper, target framework and output paths are all resolved automatically.

### As a `dotnet tool`

```bash
dotnet pack src/Mutato.Cli -c Release                 # -> artifacts/dotnet-mutato.<rid>.*.nupkg (all RIDs)
dotnet pack src/Mutato.Testing -c Release             # -> artifacts/Mutato.Testing.*.nupkg (+ Runtime)
dotnet tool install -g --add-source artifacts dotnet-mutato --prerelease

cd path/to/your/repo
mutato init      # discover the target/test pair, add the Mutato.Testing hooks
                 # package to the test project, write mutation-config.json
mutato           # first score
```

With no `--project`/`--tests`, `mutato` reads `./mutation-config.json` if present, otherwise
auto-discovers the target + test project pair under the current directory (preferring test projects
that reference `Mutato.Testing`). `mutato` also works without `init` — the hooks package is
optional, and either way there is nothing to deploy beside the tests: the runtime
(`MutantContext`) is compiled **into** the instrumented target as injected source. The tool uses
.NET 10 platform-specific packaging: one framework-dependent package per RID
(win/linux/osx × x64/arm64), each carrying a RID-correct `csc-mutato` apphost, behind a primary
`dotnet-mutato` manifest package. `dotnet build /t:Mutate` on a test project referencing the hooks
package runs a pass too (sugar shipped in the package's `buildTransitive` targets).

### Config file (`mutation-config.json`)

```jsonc
{
  "project":      "src/Polly.Core/Polly.Core.csproj",
  "testsProject": "test/Polly.Core.Tests/Polly.Core.Tests.csproj",
  "filter":       "Polly.Retry.RetryHelper",   // type / namespace prefix to mutate
  "files":        "Retry/*.cs",                 // OR scope by source-file glob (comma-separated);
                                                // use this for libraries that put everything in one
                                                // partial type, where a type filter can't sub-scope
  "workers":      4,
  "timeout":      10,
  "json":         "report.json",
  "html":         "report.html",
  "thresholds":   { "high": 80, "break": 60 }   // displayed now; exit-code gating is roadmap M2
}
```

Any CLI flag overrides the matching config value; relative paths resolve against the config file's
directory. Point at a different file with `--config <file>`.

### Fast TUnit host (`--host tunit-direct`, opt-in)

For **TUnit** suites, `--host tunit-direct` drives the source-generated test delegates directly and
skips the per-RUN Microsoft.Testing.Platform pipeline (~85 ms/RUN → sub-ms), behind the same
warm-pool/coverage/timeout machinery. It's a large win on **fast unit suites** (sample: 81 → 6
ms/mutant, ~11×, identical verdicts) and a smaller one on slow/async suites where test time dominates
(full Polly.Core TUnit port: 82 → 65 s). It handles parameterless + `[Arguments]` tests **and any
TUnit data source** — `[MethodDataSource]` / custom generators are expanded through TUnit's own
`GetDataRowsAsync`, so the whole Polly.Core port runs directly (353 mutants, **76.2%**, matching the
MTP host's 76.0%; scoped RetryHelper **78.3%**). For anything it still can't host faithfully
(constructor/property injection, lifecycle hooks) it **falls back to the MTP host** for that run, so
verdicts are never wrong.

### Explicit invocation (or from source)

```bash
dotnet run --project src/Mutato.Cli -c Debug -- \
  --project ../Polly/src/Polly.Core/Polly.Core.csproj \
  --tests-project ../Polly/test/Polly.Core.Tests/Polly.Core.Tests.csproj \
  --filter Polly.Retry.RetryHelper --test-class Polly.Core.Tests.Retry.RetryHelperTests \
  --workers 4 --json report.json --html report.html
#   -> baseline green, mutation score, survivors as exact source diffs,
#      + Stryker-schema JSON / HTML
```

`--tests-project` builds the test project (plain, incremental) and locates the test assembly;
pass a prebuilt `--tests <tests.dll>` to skip the build.

### Cooperative hooks (opt-in, test-author-owned)

Some mutants don't fail — they hang (inflated delays, broken completion conditions). The engine's
outer timeout + respawn always catches those, but a test author can convert many of them into
fast in-process kills by referencing the **optional `Mutato.Testing` package** (the
`Mutato.Testing` library — what `mutato init` adds) and wiring hooks where the tests already
control time or waiting. The library is inert under a normal test run, and both shipped assemblies
are strong-named so strong-named test projects don't need `NoWarn CS8002`.

- `MutationTesting.Report(magnitude)` — report the size of an operation about to start (a delay
  in ms, a retry count, …). The baseline pass learns each test's legit maximum; a mutant whose
  report exceeds its ceiling throws a catchable exception at the request site.
- `MutationTesting.Checkpoint()` — wall-clock deadline check for hand-rolled wait/poll loops.
- `MutationTesting.IsActive` / `IsMutantActive` — gate hooks so they only engage under the runner.
- `MutationTimeGuard.Wrap(timeProvider)` — a ready-made delegating `TimeProvider` adapter.

The Polly validation uses exactly this: `Polly.Core.Tests` adds a ~10-line
`GuardedFakeTimeProvider : FakeTimeProvider` that reports each timer request, and its
`new FakeTimeProvider()` sites construct that subclass instead — every `.Advance()` call and
identity assertion keeps working because it *is* a `FakeTimeProvider`. Not a silver bullet
(mutants that break a test's completion condition still ride the timeout), but it's the
extensibility point where suite-specific knowledge plugs in.

## How it works

- **csc hook** (`src/Mutato.CscWrapper` → `csc-mutato`) — MSBuild's `Csc` task honours
  `CscToolPath`/`CscToolExe`; the CLI points them at the bundled wrapper, which receives the exact
  argv the real csc would get, parses the response file with Roslyn's own command-line parser, and
  builds a real `CSharpCompilation` (semantic model) from it — no project-graph reconstruction.
- **Type-aware schemata rewrite** (`SchemataRewriter`) — each mutation point becomes a runtime
  selection on `MutantContext.ActiveId` (`Sel(id)==id ? mutant : original`); operators are chosen
  against the semantic model so only type-valid mutants are emitted, with exact source spans and
  replacement text in the catalog. Flip the active mutant by writing one static field (~0 µs).
- **Compile-error backstop** (`Backstop`) — the mutated compilation is verified in-process (under
  the real assembly name + strong-name key, so `InternalsVisibleTo` holds); any mutant that
  doesn't compile is dropped before the real csc ever runs.
- **Hazard guards** (`GuardRewriter`) — loop + recursion guards woven only into scopes that
  contain a mutation; infinite loops and broken base cases throw catchable exceptions in-process.
- **Cooperative budget guard** (`Mutato.Testing`, opt-in) — test-authored hooks call the
  domain-free `MutantContext.Report`/`Checkpoint` seams (via the `MutationTesting` facade); the
  baseline pass learns each test's legit magnitudes, and a mutant exceeding its ceiling dies at
  the request site.
- **Injected, state-cells runtime** (`Mutato.Runtime`) — the static surface (`MutantContext`)
  the instrumented code calls into. csc-mutato **injects its source into the target** (embedded from
  the one canonical `MutantContext.cs`), so the instrumented assembly is self-contained — no dll
  to deploy, no `deps.json` patching. Copies of the type may coexist (the injected one, the hooks'
  `Mutato.Runtime.dll`, the host's own): all state lives in **corlib-typed cells** shared through
  a process-global rendezvous, so every copy aliases the same state and they behave as one.
- **Warm host pool** (`XunitV3Worker` / `MtpWorker`) — one coverage pass → covering-test map;
  shard covered mutants across N long-lived worker processes; flip + run only covering tests;
  adaptive per-mutant timeouts; respawn on crash.
- **Reports** — `MutantPresenter` (exact text/HTML diffs spliced from the rewriter's replacement
  text), `ReportSchema` + `LiveDashboard` + `DashboardClient` drive Stryker's own viewer/dashboard
  via the standard schema.

## Engine tests

The engine has its own regression suite — `dotnet test tests/Engine.Tests` (xUnit v3, also run
in CI on macOS + Linux). It pins the two invariants real-world runs proved we cannot assume:
**baseline parity** (an instrumented assembly with no active mutant is observationally identical
to pristine — checked both standalone via `dotnet exec` and through the warm host's
`--baseline-only` path) and **known verdicts** (`tests/fixtures/KnownVerdicts` forces the fate of
every mutation point; the run must reproduce `expected-mutants.tsv` exactly, by file/line/
mutator/replacement/status — regenerate with `UPDATE_EXPECTED_MUTANTS=1` only for intentional
operator changes and review the diff). Every fixture under `tests/fixtures/` is distilled from a
real incident (dangling-else statement schemata, generator-backed partials, warnaserror+nullable
reverts, out-var scope, LINQ swap arity, runner.json fidelity, theory-row counting, cold-mutant
class filters, guard gating, coverage-recording overhead) — see
`docs/ENGINE-REGRESSION-HARNESS.md` for the catalog; don't "clean up" fixture code, the
weirdness is the point.

## Layout

- `src/Mutato.CscWrapper/` — the `csc-mutato` compiler wrapper: csc hook, `SchemataRewriter`,
  `GuardRewriter`, `TimeProviderWrapper` (auto-wrap), `Backstop`.
- `src/Mutato/` — reporting/presentation: `Mutant`, `MutantPresenter`, `ReportSchema`,
  `LiveDashboard`, `DashboardClient`.
- `src/Mutato.Cli/` — the `mutato` CLI: parameterized orchestrator (instrument → coverage →
  parallel warm + cold `.cctor` + respawn) with xUnit v3 and framework-agnostic MTP warm hosts.
- `src/Mutato.Runtime/` — the dependency-free runtime (`MutantContext`, state-cells design);
  its source is embedded into `csc-mutato` and injected into targets; also packs as
  `Mutato.Runtime` (the hooks package's dependency).
- `src/Mutato.Testing/` — the optional test-side hook library (`MutationTesting`,
  `MutationTimeGuard`); packs as `Mutato.Testing` (what `mutato init` adds to test
  projects) with a `buildTransitive` discovery marker + `/t:Mutate` target.
- `sample/` — `SampleLib` (code under test) + `SampleLib.Tests` (TUnit/MTP).
- `tests/` — `Engine.Tests` (the engine regression suite) + `fixtures/` (one minimal
  target/test project pair per pinned incident; see "Engine tests" above).
- `experiments/` — historical, kept as the proof record: E1–E14 Harmony era, E15–E25 Cecil/dnlib
  era, `E26_CscWrapper` (the source-rewrite spike this engine grew from), `E27_TimeGuard`
  (`validate_real.cs` still runs against the shipped assemblies), `E28_MtpHook`. They are not part
  of the solution build.
- `docs/` — findings, the Cecil migration, the csc-wrapper spike, precision investigation, Polly results.
