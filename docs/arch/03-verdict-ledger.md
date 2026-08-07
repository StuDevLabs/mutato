# Arch 3 — Give the verdict an owner

**Status:** implemented 2026-08-07 (see `src/Mutato/VerdictLedger.cs`; `Mutant` is verdict-free, the audit diffs two ledgers, `Report` renders a `RunOutcome`) · **Strength:** strong · **Category:** in-process
**Evidence verified:** 2026-08-07 against `slang25/edmonton` @ `38abd41`

## Problem

There is no run-state module. **The mutant catalog is the accumulator.** `Mutant.Status`,
`TestMillis`, `CoveringTests` and `Source` are all `{ get; set; }` (`src/Mutato/Mutant.cs:70–84`),
and the catalog list is created once in `BuildAndInstrument` then written to from five places,
concurrently, across N warm lanes and M cold subprocesses:

| Writer | Location |
|---|---|
| `MarkCoverage` sets `NoCoverage` | `Orchestrator.cs:889` |
| `WarmSweep.DriveAsync` sets `Status` + `TestMillis` | `:1079, 1087, 1093, 1123, 1129` |
| `RunColdPhaseAsync` sets `Status` | `:1239–1241, 1253` |
| `RunIsolationAuditAsync` **rolls back** `Status` and `TestMillis` | `:302–306` |
| `FirstTouchScan.Apply` moves mutants between the warm/cold lists it was handed | `:202` |

The rollback exists purely because there is nowhere else to put a second opinion
(`Orchestrator.cs:301–306`):

```csharp
// Restore the first pass's verdicts and timings — the audit observes, it never scores.
foreach (var m in sample)
{
    m.Status = first[m.Id];
    m.TestMillis = firstMs[m.Id];
}
```

The audit has to snapshot into two dictionaries, run a second `WarmSweep` over the *same objects*,
diff, and then undo itself. That's a workaround for a missing module, and it is load-bearing —
get the restore wrong and the reported score is the audit's, not the run's.

## The downstream symptom: `Report`

`Report` takes **14 parameters** (`Orchestrator.cs:1328`):

```csharp
private static int Report(RunUi ui, RunPlan plan, IReadOnlyList<Mutant> catalog,
    Dictionary<int, string[]> covMap, WarmSweep sweep, List<Mutant> warmCovered,
    int coldCount, string targetFileName, bool directHostEligible, PhaseTimes t,
    bool aborted, IsolationAudit? audit, FirstTouchScan firstTouch, ColdPhaseOutcome cold)
```

`plan` alone is 26 fields. `sweep` is a *live scheduler object* being read for eight mutable
counters (`WarmMs`, `TimeoutKilled`, `CrashKilled`, `Respawns`, `Requeued`, `UnderRanKilled`,
plus `HardKills` and `Inferred` collections). Because no phase returns its verdicts, `Report`
re-derives every number by rescanning the catalog (`:1332–1337`).

Of `Report`'s ~147 lines, roughly 130 are console prose wrapped around ~12 lines of verdict
arithmetic and 4 artifact writes. The four report sinks — stdout, HTML, Stryker JSON, the
`MUTATE_TIMING` TSV — are four inline `if` blocks (`:1438, 1449, 1467, 1468`), and `WriteReport`
is a local function declared mid-method at `:1456`.

Consequence: **the score cannot be exercised without a full build and sweep.** There is no way to
ask "given these verdicts, what's the score?" in a test.

## Related smells with the same root

- Constructing a `WarmSweep` **mutates its caller's coverage map in place** —
  `covMap[m.Id] = covMap[m.Id].OrderBy(...)` at `Orchestrator.cs:993` — so the `CoverageData`
  that `Report` later receives has been reordered as a side effect of building the scheduler.
- `EnsureDefaultHtmlReportPath` **creates a directory on disk** as a side effect of computing a
  display string (`:1350`).
- `ColdPhaseOutcome` has `public int Stalled, Deadline` as mutable fields taken by `ref`
  (`:1160, 1247–1248`).

## Proposed shape

```csharp
/// Every status transition goes through here. Phases write; nothing else does.
internal sealed class VerdictLedger
{
    public void Record(int mutantId, MutantStatus status, long millis, ...);
    public RunOutcome Snapshot();
    public static VerdictDivergence Compare(VerdictLedger first, VerdictLedger second);
}

/// The answer. Everything that renders or serialises consumes this.
internal sealed record RunOutcome(
    int Killed, int Survived, int NoCoverage, int Scored, double Score, ...);
```

`Mutant` becomes immutable data — identity, location, operator, source span. Verdicts live in the
ledger, keyed by id.

The audit then runs a second sweep into a **second ledger** and diffs the two. No snapshot, no
rollback, no shared mutable objects across two passes.

`Report` splits: `RunOutcome` is computed by the ledger, and `Report` becomes rendering only —
taking one outcome plus the presentation-time extras, not 14 positional parameters. The four
sinks all consume the same `RunOutcome`.

## Work plan

1. Introduce `RunOutcome` and compute it from the catalog exactly as `Report` does today, at the
   top of `Report`. Behaviour-identical; immediately unit-testable. *Ship this alone.*
2. Thread `RunOutcome` into the HTML, Stryker and TSV writers so all four sinks share one input.
3. Introduce `VerdictLedger`; have `WarmSweep`, `RunColdPhaseAsync` and `MarkCoverage` write to it
   *in addition to* `Mutant.Status`. Assert the two agree — a temporary belt-and-braces step that
   makes the migration verifiable rather than a leap.
4. Move the audit onto a second ledger; delete the rollback at `:301–306`.
5. Remove the `Mutant.Status` / `TestMillis` setters; make `Mutant` immutable. Everything reading
   status now reads the ledger.
6. Reduce `Report`'s parameter list to `(ui, RunOutcome, presentation-extras)`.

Steps 1–2 are worth doing on their own. Step 3's dual-write is what makes 4–5 safe.

## Tests this unlocks

- Score arithmetic: killed/survived/no-coverage, data-mutant exclusion, the zero-denominator
  case. Currently reachable only via a ~420 s E2E fixture.
- Ledger concurrency: N lanes recording simultaneously produce a deterministic snapshot.
- Audit divergence: two ledgers with known disagreement → the expected `VerdictDivergence`,
  with no rollback involved.
- Sink parity: HTML, Stryker JSON and the console ledger all report the same numbers from one
  `RunOutcome` — currently three independent rescans of the catalog.

## Risks / open questions

- **Ordering matters and is currently implicit.** Cold-phase writes must win over warm-phase
  writes for rerouted mutants; first-touch reroute moves a mutant between lists mid-run. The
  ledger needs an explicit last-write-wins or phase-priority rule, and today's behaviour has to be
  read out of the code rather than a spec. Step 3's dual-write assertion is how to discover it.
  *Resolved during implementation:* the reroutes all happen **before** any verdict is written
  (`.cctor`/`*`-coverage/first-touch move mutants out of the warm list ahead of `MarkCoverage`
  and the sweep), so each mutant is decided by exactly one phase and no cross-phase ordering rule
  is ever exercised — last-write-wins stands as the unexercised tie rule, and the dual-write
  migration step was unnecessary.
- `Mutant.Source` is also mutable and set during instrumentation, not scoring. It may not belong
  in the same migration — scope step 5 to the verdict fields.
- `IsolationAudit.Compare` currently takes `(sample, first, firstSweep.Inferred, auditSweep.Inferred)`.
  Its signature changes; check `tests/Engine.Tests/IsolationAuditTests.cs` still pins the same
  behaviour (it asserts on the Stryker JSON, so it should survive).
- `KnownVerdicts` is the regression net for all of this — a checked-in `expected-mutants.tsv`.
  Run it at every step; it will catch a transition rule getting silently reordered.

## Done when

- A verdict is written in exactly one module.
- `Mutant`'s verdict fields have no public setters.
- The audit diffs two ledgers instead of mutating and un-mutating shared objects.
- Score and status counts are covered by in-process tests in `Cli.Tests`.
- `Report` renders a `RunOutcome`; it does not compute one.
