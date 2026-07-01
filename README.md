# .NET Mutation Testing (prototype)

A prototype .NET mutation-testing engine that injects mutants by **rewriting source at compile
time**: a transparent `csc` wrapper (`csc-mut`) intercepts the real compiler invocation inside the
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

The `mutate` CLI (`src/Mutator.Cli`) is the productized runner — build the target project through
the bundled `csc-mut` wrapper, then run its tests once per mutant in a pool of warm,
coverage-filtered, in-process hosts (with a cold subprocess for static-ctor mutants and
crash-respawn). The wrapper, target framework and output paths are all resolved automatically:

```bash
dotnet run --project src/Mutator.Cli -c Debug -- \
  --project ../Polly/src/Polly.Core/Polly.Core.csproj \
  --tests-project ../Polly/test/Polly.Core.Tests/Polly.Core.Tests.csproj \
  --filter Polly.Retry.RetryHelper --test-class Polly.Core.Tests.Retry.RetryHelperTests \
  --workers 4 --json report.json --html report.html
#   -> baseline green, mutation score, survivors as exact source diffs,
#      + Stryker-schema JSON / HTML
```

`--tests-project` builds the test project through the wrapper too (in wrap-only mode): the test
assembly is located automatically **and** every value flowing into a `System.TimeProvider` slot is
routed through the cooperative budget guard (`MutationTimeGuard.Wrap`), so a mutant that inflates
a delay/backoff is killed at the request site instead of hanging to the timeout. Pass a prebuilt
`--tests <tests.dll>` instead to skip the wrap.

## How it works

- **csc hook** (`src/Mutator.CscWrapper` → `csc-mut`) — MSBuild's `Csc` task honours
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
- **Cooperative budget guard** (`Mutator.Testing`) — a delegating `GuardedTimeProvider` reports
  delay requests to the domain-free `MutantContext.Report` seam; the baseline pass learns each
  test's legit magnitudes, and a mutant exceeding its ceiling dies at the request site.
- **Dependency-free runtime** (`Mutator.Runtime`) — the single static surface (`MutantContext`)
  the instrumented code calls into (netstandard2.0, no dependencies).
- **Warm host pool** (`XunitV3Worker` / `MtpWorker`) — one coverage pass → covering-test map;
  shard covered mutants across N long-lived worker processes; flip + run only covering tests;
  adaptive per-mutant timeouts; respawn on crash.
- **Reports** — `MutantPresenter` (exact text/HTML diffs spliced from the rewriter's replacement
  text), `ReportSchema` + `LiveDashboard` + `DashboardClient` drive Stryker's own viewer/dashboard
  via the standard schema.

## Layout

- `src/Mutator.CscWrapper/` — the `csc-mut` compiler wrapper: csc hook, `SchemataRewriter`,
  `GuardRewriter`, `TimeProviderWrapper` (auto-wrap), `Backstop`.
- `src/Mutator/` — reporting/presentation: `Mutant`, `MutantPresenter`, `ReportSchema`,
  `LiveDashboard`, `DashboardClient`.
- `src/Mutator.Cli/` — the `mutate` CLI: parameterized orchestrator (instrument → coverage →
  parallel warm + cold `.cctor` + respawn) with xUnit v3 and framework-agnostic MTP warm hosts.
- `src/Mutator.Runtime/` — the dependency-free runtime (`MutantContext`) the instrumented code calls.
- `src/Mutator.Testing/` — the `TimeProvider` budget-guard adapter (`MutationTimeGuard`).
- `sample/` — `SampleLib` (code under test) + `SampleLib.Tests` (TUnit/MTP).
- `experiments/` — historical, kept as the proof record: E1–E14 Harmony era, E15–E25 Cecil/dnlib
  era, `E26_CscWrapper` (the source-rewrite spike this engine grew from), `E27_TimeGuard`
  (`validate_real.cs` still runs against the shipped assemblies), `E28_MtpHook`. They are not part
  of the solution build.
- `docs/` — findings, the Cecil migration, the csc-wrapper spike, precision investigation, Polly results.
