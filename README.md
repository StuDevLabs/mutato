# .NET Mutation Testing (prototype)

A prototype .NET mutation-testing engine that injects mutants by **statically rewriting IL with
[Mono.Cecil](https://github.com/jbevain/cecil)** — weaving every mutant into one instrumented copy
of the target assembly, loaded once, with the active mutant flipped by writing a single static
field. No recompilation per mutant, no live detours. **MTP-first**, with **TUnit** sample tests.

> **History:** the approach was first proven with a Harmony runtime-detour prototype (E1–E14). We
> only ever used Harmony in a patch-once way, so we replaced it with a Cecil static rewrite — same
> schemata model, one fewer native dependency, and the Stryker-style "instrument the assembly on
> disk" loading that fixes the assembly-identity/JIT-inline hazards. See
> [`docs/CECIL-REWRITE-SPIKE.md`](docs/CECIL-REWRITE-SPIKE.md) for that migration.

👉 [`docs/CECIL-REWRITE-SPIKE.md`](docs/CECIL-REWRITE-SPIKE.md) — the Cecil engine: design, the
exception-region/loop-guard validation, and the end-to-end warm-pool result.
👉 [`docs/FINDINGS-AND-PLAN.md`](docs/FINDINGS-AND-PLAN.md) — the original writeup, Stryker comparison, plan.
👉 [`docs/PRECISION-IL-VS-SOURCE.md`](docs/PRECISION-IL-VS-SOURCE.md) — how much source context IL
loses (and the PDB/Roslyn recovery).
👉 [`docs/POLLY-RESULTS.md`](docs/POLLY-RESULTS.md) — running against **real Polly.Core + its xUnit tests**.

## Quick start

The `mutate` CLI (`src/Mutator.Cli`) is the productized runner — instrument a target
assembly, run its xUnit v3 tests once per mutant in a pool of warm, coverage-filtered,
in-process hosts (with a cold subprocess for static-ctor mutants and crash-respawn):

```bash
dotnet run --project src/Mutator.Cli -c Debug -- \
  --target bin/Polly.Core.dll --tests bin/Polly.Core.Tests.dll \
  --filter Polly.Retry.RetryHelper --test-class Polly.Core.Tests.Retry.RetryHelperTests \
  --workers 4 --json report.json --html report.html
#   -> baseline green, mutation score, survivors as code, + Stryker-schema JSON / HTML
```

Or drive the engine directly from an experiment (TUnit/MTP path on SampleLib):

```bash
dotnet run --project experiments/E16_CecilWarmPool -c Debug -- 4
cd sample/SampleLib.Tests && dotnet stryker --test-runner mtp   # Stryker head-to-head
```

## How it works

- **Static schemata weave** (`SchemataWriter`) — splice every mutant for a method into it once:
  coverage `Hit(id)` calls + an `if (ActiveId == id) goto mutated` dispatch chain, plus a loop
  guard at every back-edge. Flip the active mutant by writing one static field (~0 µs).
- **Instrument on disk** (`CecilInstrumenter`) — scan → weave → write the instrumented assembly;
  the test host binds to it by normal loading, the way Stryker runs.
- **Dependency-free runtime** (`Mutator.Runtime`) — the single static surface (`MutantContext`)
  the instrumented IL calls into; the rewritten assembly references only this (~6 KB, no Cecil).
- **Warm MTP/TUnit pool** (`E16`) — one coverage pass → covering-test map; shard covered mutants
  across N long-lived worker processes; flip + run only covering tests; respawn on crash.
- **Loop guard** neutralises infinite-loop mutants in-process (throws past a budget = killed).
- **Reports** — `SourceMapper` (PDB→source), `MutantPresenter` (text/HTML diffs), `ReportSchema` +
  `LiveDashboard` + `DashboardClient` drive Stryker's own viewer/dashboard via the standard schema.

## Layout

- `src/Mutator/` — the engine: `MutationScanner`, `MutationOperators`, `SchemataWriter`,
  `CecilInstrumenter`, `SourceMapper`, `MutantPresenter`, `ReportSchema`, `LiveDashboard`,
  `DashboardClient`.
- `src/Mutator.Cli/` — the `mutate` CLI: parameterized orchestrator (instrument → coverage →
  parallel warm + cold `.cctor` + respawn) with a pluggable xUnit v3 warm-host adapter.
- `src/Mutator.Runtime/` — the dependency-free runtime (`MutantContext`) the instrumented code calls.
- `sample/` — `SampleLib` (code under test) + `SampleLib.Tests` (TUnit/MTP).
- `experiments/` — `E15_CecilRewrite` (the Cecil spike) and `E16_CecilWarmPool` (the engine on the
  warm pool) are current. `E1`–`E14` are the historical Harmony-era proofs and no longer build
  against the current engine API.
- `docs/` — findings, the Cecil migration, precision investigation, Polly results.
