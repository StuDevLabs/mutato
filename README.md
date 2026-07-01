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

```bash
# Instrument SampleLib with Cecil, run TUnit via a warm MTP worker pool, score it.
dotnet run --project experiments/E16_CecilWarmPool -c Debug -- 4
#   -> baseline green, mutation score, survivors, + Stryker-schema JSON / HTML report in $TMPDIR

# Stryker.NET head-to-head on the same library:
cd sample/SampleLib.Tests && dotnet stryker --test-runner mtp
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
- `src/Mutator.Runtime/` — the dependency-free runtime (`MutantContext`) the instrumented code calls.
- `sample/` — `SampleLib` (code under test) + `SampleLib.Tests` (TUnit/MTP).
- `experiments/` — `E15_CecilRewrite` (the Cecil spike) and `E16_CecilWarmPool` (the engine on the
  warm pool) are current. `E1`–`E14` are the historical Harmony-era proofs and no longer build
  against the current engine API.
- `docs/` — findings, the Cecil migration, precision investigation, Polly results.
