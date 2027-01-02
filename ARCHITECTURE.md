# Architecture

This is the agreed map of the code's modules: a fix lands against it, and moving code toward it is the cleanup. Its
order of work is done. What it still asks for and isn't built:

- a stats record per module, in place of `WarmSweep`'s counters;
- the file names under **Names** that don't match their types;
- a map of its own for each hotspot under **Outside this map**;
- one definition of the recovery record beside the catalog (see **Processes**).

Vocabulary is from the `codebase-design` skill: a **module** has an **interface** (everything a caller must know)
and an implementation. It is **deep** when a lot of behaviour sits behind a small interface. Domain terms
(target, suite, verdict, budget, …) are in `CONTEXT.md`.

## Processes

A run spans four kinds of process. Their seams are real (stdio, exit codes, files), and they are the only seams the
project boundaries enforce today.

| Process | Projects | Talks to the CLI through |
|---|---|---|
| **CLI**: plans, builds, schedules, decides and reports | `Mutato.Cli` | — |
| **Compiler front-ends**: write mutant schemata into each target | `Mutato.CscWrapper`, `Mutato.FscWrapper`, `Shared` | `InstrumentationRequest` in, catalog file out |
| **Mutated target**: the code under test, plus the injected runtime | `Mutato.Runtime` | state cells set by the worker |
| **Worker**: the suite's own process, driving one framework | `Mutato.Agent`, `Mutato.HostContract`, the four `*Driver` projects | `WorkerProtocol` on stdio, cold exit codes |

The catalog file is the compiler seam's contract, defined once: `CatalogMutant` in `Shared/MutantCatalog.cs`, beside
`InstrumentationRequest`. The C# wrapper writes it and the CLI reads it. The F# writer keeps its own record, which
leaves out the fields the F# front-end never sets, and a parity test in `FscRewriter.Tests` holds it to
`CatalogMutant`. The recovery record beside the catalog (`<catalog>.recovery`) is still written out three times: in
the C# wrapper's `Recovery.cs`, in the F# writer, and in the CLI's `InstrumentationRecovery`.

The worker's code lives in `src/Mutato.Agent/` and compiles only there, so CLI code can't call a host. What both
sides must agree on is in `src/Mutato.Agent/Contract/`, which the CLI compiles in as linked source: the CLI ships no
reference to the agent, and the agent carries nothing extra into the suite's process.

## The CLI process today

`Mutato.Cli` has one folder and namespace per module below. `Run/`'s `Orchestrator.cs` only orders the phases. Each suite goes through them as a `SuiteRun`: the `Suite` its
build settled (Setup), its `SuiteHistory`, its `SuiteCoverage` and its `SuiteSweep`, each its own module's. In
`Sweep/`, `MutantRead` reads one warm mutant in named phases, and `DriveLaneAsync` only runs its lane's worker
through the queue (**The sweep** below).

## Modules in the CLI process

Each module has a folder and a namespace (`Mutato.Cli.<Module>`).

| Module | Owns | Interface (sketch) | Today | Lines |
|---|---|---|---|---|
| **Commands** | Verbs, argument parsing, printing a failure. The only module that ends the process. | `CliApp.BuildRoot()` | `CliApp` `Program` `RunCommands` `ProbeCommand` `DoctorCommand` `InitCommand` `McpServer` | 3,408 |
| **Run** | The order of phases for one run, and nothing else: no policy, no counters, no output. | `RunAsync(RunPlan, IRunUi) → RunOutcome` | `Orchestrator` (`RunPlanAsync`, `ScoreAsync`) | 427 |
| **Setup** | Which targets, suites, hosts and TFM a run uses: discovery, config, the init pickers, doctor. | `RunPlan.Resolve(MutateOptions)` | `ProjectDiscovery` `ProjectPicker` `MultiSelect` `MutationConfig` `MutatoDir` `Stryker*` `Doctor` `TfmPolicy` `SdkVersionComparer` `HostGate` `MSTestConfiguration` (an MSTest app's own runner settings, staged for its workers) `LinkedSources` `ServerModeProbe` `MutateOptions` (the parsed command line) `RunPlan` `Suite` (one suite of a run: its tests, targets, host, worker pool and ledger) | 6,922 |
| **Scope** | Which mutants are in: `--since`, `--files`, filters. | `RunScope.Narrow(RunPlan, catalog)` | `GitScope` `SinceAuto` (the base `--since auto` picks) `AbbreviatedHash` `LineDiff` `GitDirs` `RunScope` | 2,670 |
| **Build** | Instrumented builds, the catalog, output-folder copies, precompile. | `SuiteBuilds.Run(RunPlan) → BuiltSuites` | `SuiteBuilds` (every suite's build, and whether they make one run) `SuiteBuild` `RunBuild` `BuildTooling` `InstrumentCache` `InstrumentationRecovery` `Precompile` `OutputFolder*` | 5,458 |
| **Coverage** | The baseline and coverage passes, and routing each mutant (warm, cold, first-touch, uncovered). | `SuiteCoverage.CoverAsync`, then `Route` | `SuiteCoverage` (the pass, its gates and refusals, memory sizing, routing) `CoverageMap` `FirstTouchScan` `BaselineFailures` `RecheckLeak` `SharedFailures` `IsolationAudit` `SuiteBaseline` `SuiteRoutes` | 2,781 |
| **History** | Remembering verdicts between runs, and saying when one may be reused. | `SuiteHistory` (keys and priors), `RunObservations.Observe`/`Save` | `RunHistory` `HistoryStore` `OriginRemote` `TestSet` (the tests a survivor has survived) `TestCodeFingerprint` `VerdictEpoch` `IdBases` `RecheckMemory` `HistoryReuse` `SuiteHistory` (a suite's setup, what earlier runs left, what keys each mutant) `RunObservations` (what the run observed, over every suite) | 5,257 |
| **Sweep** | Lanes, workers, the cold phase, admission, budgets and memory: getting readings. | `new SuiteSweep(Suite, SuiteHistory, SuiteCoverage).RunAsync(...)` | `SuiteSweep` (one suite's sweep: reuse, the warm lanes, the cold phase beside them, the audit and rechecks) `SuiteRun` (a suite's phases as they hand each other on) `SweptSuite` `SweepPriors` `AfterSweep` (what a sweep is given, and what the passes after it are) `IWorkerPool` `IWorker` `WorkerPool` `LaneSizing` `CpuTopology` `MemoryLimit` `MemoryPlan` `ColdAdmission` `ColdProbePlan` `SweepBudget` `BudgetedTests` `SpinWatch` `DriftDetector` `WarmTimeShare` `SweepEta` `TestHostEnv` `ColdOutput` `WarmSweep` (its lanes take mutants from a `LaneQueue` and read each in a `MutantRead`) `ColdHandover` (which mutants go cold, and who sent each) `SweepDoubts` `WarmKills` `HeldKill` `CollisionKill` `WarmRunStats` (how the warm runs went, frozen into `SweepStats`) `FreshReadStats` (the fresh reads, by what sent each mutant there) `SweepStats` `ColdSweep` `ColdPhaseOutcome` `UnmutatedRuns` (how tests did with no mutant active, and the kills that puts in doubt) `Rechecks` (the audit, and the passes after the sweep in their order) | 11,542 |
| **Verdicts** | Turning readings and priors into a verdict, with no I/O: `MutantDecision` (#723), suite merge, reasons. | `MutantDecision.Settle(WarmReading) → Settlement`, `SuiteVerdicts.MergeRun` | `MutantDecision` (a warm reading, answered or not) `ColdDecision` (how a cold run ended) `Readings` (what the rules ask of one run) `ReadingPath` (how a reading came about) `RecheckPlan` `KillTrust` `AloneRescore` `UnstableTally` `SuiteVerdicts` `VerdictReason` `VerdictLedger` | 1,701 |
| **Records** | What a run leaves behind, and reading it back: results, state, detached runs, queries, HTML, JSON and SARIF reports, the GitHub Actions job summary and the reports on a pull request. | `RunResults` write/read, `RunQueries`, `MutantQueries` | `RunResults` `RunState` `RunStatusView` `RunQueries` `MutantQueries` `CoveringTests` `DetachedRun` `RunReporter` `HtmlReport` `ReportSchema` `SarifReport` `ReportTests` `MutantPresenter` `RunReport` `ReportContext` `TrustNotes` (the report's trust banner) `DiffScope` (what a `--since` run's score covers, for every output) `SuiteReports` (the report over a run's suites, and the trace's totals) `StepSummary` `ArtifactUpload` `PullRequestArtifact` `HttpRetry` `SurvivorAnnotations` `GitHubActionsRun` (the GitHub Actions job summary, the report artifact, the pull request's artifacts and the survivor annotations) | 7,149 |
| **Presentation** | Everything the user sees during a run: terminal, GUI feed, mascot. With `Commands`, the only module that writes to the console. | `IRunUi` events | `RunUi` `LiveRunUi` `GuiRunUi` `GuiSession` `GuiFeed` `RunCards` `RunSummary` `Mascot*` `CursorGuard` `SetupLog` `Out` `BuildProgress` | 5,531 |
| **Tracing** | The opt-in run trace. | `RunTrace` | `RunTrace` `RunTraceListener` `BuildTimeline` (a traced build) `ITracedWorker` | 1,017 |
| **Model** | The in-memory mutant: identity, source span, status. Everything may reference it. | `Mutant`, `MutantStatus`, `SourceInfo` | `Mutant` `SweepKind` | 219 |
| **Worker contract** | What both sides of the worker seam must agree on. Lives in `src/Mutato.Agent/Contract/`. | protocol records, exit codes, host registry | `WorkerProtocol` `TestSelection` `TestHostRegistry` `ColdBudget` `SuitePass` `SnapshotFiles` `Collisions` (failures another test process can cause) `AssemblyAttributes` `QuirkSwitches` | 1,813 |
| **Infra** | Small file and process helpers, and what the exit codes mean. | — | `AtomicFile` `FileLock` `PathCanon` `ShortHash` `RunTemp` `TestSlot` (one live test process's number and temp directory) `AbortSignal` `ExitCodes` `ExitException` `Posix` | 901 |

**Worker side** (`src/Mutato.Agent/`, outside the CLI): `AgentEntry` `HostFactory` `WarmHostLoop` `RunSink`
`FixtureCredit` `SetUpCarriers` `CarriedExceptions` `SuiteQuirks` `BindMissOdometer` `IsolatedMtpHost` and the five hosts. Its tests
are `tests/Agent.Tests`.

### The sweep

Most of what a run gets wrong about a mutant, it gets wrong here: a warm worker remembers earlier mutants, and a busy
machine slows this one. So a mutant's first run is seldom the whole story, and the code is arranged around what
happens next.

```
SweptSuite + SweepPriors ─► WarmSweep: lanes ─► MutantRead, one per mutant ─► VerdictLedger
                               │    ▲                 │       │
                          IWorkerPool                 │       ├─► ColdHandover ─► ColdSweep
                               │                      │       └─► SweepDoubts ──► Rechecks.AfterSweepAsync
                               ▼                      ▼
                            IWorker      RecheckPlan, KillTrust, MutantDecision
```

- **What it is given.** `SweptSuite` is what every sweep of a suite shares. `SweepPriors` is what coverage and the
  history say of each mutant before any is read.
- **Reading one mutant.** `MutantRead` runs the worker, and asks what to run next: `RecheckPlan` which second read a
  reading gets, `KillTrust` what a kill has to pass, `MutantDecision` what to record. Those are pure functions of the
  reading (`Readings`), how it came about (`ReadingPath`) and the mutant's priors. A new rule goes there, with a table
  of tests, and the phase in `MutantRead` only runs what it asks for. The order in which a survivor's fresh read is
  vetted is still `MutantRead`'s own.
- **Where a mutant goes that a lane can't settle.** To a cold run through `ColdHandover`, which sends each once however
  many ask, or into `SweepDoubts` for the passes after the sweep. `Rechecks.AfterSweepAsync` holds the order of those
  passes and the reason for it.
- **The worker seam.** The sweep and its passes know workers only as `IWorkerPool` and `IWorker`. `WorkerPool` starts
  real processes; `SimulatedSuite` in `Cli.Tests` answers from what a scenario says each test does. So the whole sweep
  runs in a test, in milliseconds, with no process started.

### Dependency direction

```
Commands ──► Run ──► Setup, Scope, Build, Coverage, History, Sweep, Records, Presentation
                         │
                         ▼
              Verdicts, Tracing, Infra, Model
```

- No module references `Commands` or `Run`.
- The modules of a run's phases may reference each other and the row below. `Presentation` is one of them: a module
  speaks to the user through the run's UI (`IRunUi`), or through `SetupLog` and `Out` before the run UI exists or
  after it stops (§ Effects at the edges), and `Presentation` renders the other modules' records.
- `Verdicts` references nothing but `Model`. That keeps verdict policy unit-testable without a worker.
- `Tracing` references `Model`, `Infra`, and `Presentation`'s `Out` for its own warnings. `Infra` and `Model`
  reference no module.
- The worker contract and `src/Shared` are open to every module: `Verdicts` reads the worker's `RunResult` and its
  exit codes.
- `Sweep` asks `Verdicts` what to do next. It doesn't decide.
- The worker side references `Worker contract` and `HostContract` only.

`ModuleDependencyTests` checks the CLI's side of this. It compiles the CLI and fails on any name that binds to a
module its row doesn't allow, with the file, the line, both modules and the name.

## Conventions

These fix the inconsistencies that make the surfaces look accidental.

**Names.** Each suffix means one thing:

| Suffix | Means | Example |
|---|---|---|
| `Options` | The parsed command line, nothing else | `MutateOptions` |
| `Config` | `.mutato/config.json` | `MutationConfig` |
| `Plan` | An immutable decision made before work starts | `RunPlan`, `ColdProbePlan`, `MemoryPlan` |
| `Budget` | Time arithmetic for a run or a mutant | `SweepBudget` |
| `Store` | Persistence for one kind of record | `HistoryStore` |
| `Command` | One CLI verb | `DoctorCommand` |
| `Host` | Worker-side adapter for one test framework | `NUnitHost` |
| `Driver` | The framework-typed assembly behind `HostContract` | `Mutato.XunitDriver` |

`Settings`, `Info`, `Helper`, `Manager` and `Util` are not used. A file holds one concept and is named after its
main type. Today `ColdBudget.cs` also holds `ColdVerdict` (the cold exit codes, part of the worker contract), and
`RunState.cs` and `SuitePass.cs` have no type of their name.

**Effects at the edges.**
- Only `Commands` ends the process. A module that has to stop the run throws `ExitException`, which carries the
  exit code and message, and `CliApp` prints the message and returns the code. The one exception is a second
  Ctrl-C, which `AbortSignal` ends from the signal's own thread.
- Only `Presentation` and `Commands` (a verb's own output) write to the terminal. Before the run UI exists, or after
  it stops, a module says things through `SetupLog` (`Refuse` for a refusal that ends the run) or `Out`; during the
  run, through the run's UI. `EffectsAtEdgesTests` checks both rules.
- Environment variables are read only through `EnvKnobs`.

**State.**
- A static class holds pure functions or constants. A module's mutable state lives in an instance that is
  passed in.
- Each module owns a small stats record with its own summary line, which sums itself (`Plus`) so no caller adds
  fields up by hand. The warm sweep counts into two structs of plain fields that a lane adds to with `Interlocked` on
  the field: `WarmRunStats` (how its runs went, frozen into `SweepStats` for the report) and `FreshReadStats` (its
  readings in a fresh worker, one part per reason: history, first-touch, unreached, clean replay, cold tries,
  re-decided kills).
- Types are `internal`. `public` means nothing in an executable.

**Comments.** See `CODING_STANDARDS.md` § Comments.

## Outside this map

These have their own hotspots and get their own map later. `RewriteCore.fs` is 5,667 lines in one file.
`Mutato.CscWrapper/Program.cs` is 813. `Mutato.Runtime/MutantContext.cs` is 1,549. `TestCodeFingerprint.cs` is
2,154.

## Order of work

Every step is a separate PR with no behaviour change, except 7 and 8.

1. **Agree this map** and the comment rule.
2. **Fold the `Mutato` library into the CLI**, and delete its dead Stryker live-viewer and dashboard-upload code.
3. **Strip issue numbers and history from comments**, one project per PR. Comment edits don't move
   `VerdictSource`'s pin, because comments are trivia to its hash.
4. **Move the worker side out of `src/Mutato.Cli/`**, into the agent's project, with the contract shared by both.
   The process seam then becomes a compile-time seam. Moved paths change `VerdictSource.Scope`.
5. **Folders and namespaces** for the CLI modules, as pure `git mv` plus `namespace` lines.
6. **Carve `Orchestrator`**, one module per PR, smallest risk first: Setup (`ResolvePlan`), Build, the warm sweep
   (`WarmSweep` as it is, into `Sweep`), the cold phase (`ColdSweep`, likewise), then Records (`Report`), History (reuse), Coverage (the baseline).
   Records and History read the sweeps' types, so they wait for it. Routing shares `SuiteRun`'s state with the sweep,
   so it moves in step 7.
7. **Typed hand-offs, Sweep and Verdicts** (#723): routing first (`SuiteRoutes.Route` returns where each mutant is
   read, with its own tests), then `Lane` + `MutantDecision`, then the cold phase. `MutantDecision.Settle` and
   `SettleUnanswered` decide a warm reading, answered or not, and the fresh-read vetting rules (`FreshRead`,
   `KillRecheckStands`, `KillStandsOnAbort`) sit beside them. `RecheckPlan` picks the rechecks a reading gets
   (`ForKill`, then `ForSurvivor`). The lane still runs them and sequences the vetting's control runs. Then `Run`
   shrinks to the phase order: each suite's phases are `Suite` (Setup), `SuiteHistory`, `SuiteCoverage` and
   `SuiteSweep`, and the run's end is `SuiteVerdicts.MergeRun`, `RunObservations` and `SuiteReports`. Last, the cold
   phase reads how each run ended (`ColdReading`) and `ColdDecision.Settle` turns it into a verdict. Done.
8. **Effects at the edges**: process exits and console writes move to `Commands` and `Presentation`. Done.

## Decided

- **Enforcement:** an assembly boundary at the worker seam (step 4). Everywhere else, namespaces plus one test
  that checks the dependency direction above (`ModuleDependencyTests`).
- **Issue numbers:** none in code, tests included. A regression test is named after the bug it pins, not the issue
  number.
- **The `Mutato` library** goes: its files move into the CLI's modules (step 2), and the dashboard code is deleted.
- **Process rules** for review-bot hardening and deleting replaced paths (#734) are not added. The Design and
  Comments rules are enough for now.
