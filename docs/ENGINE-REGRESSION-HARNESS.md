# Engine regression harness — handoff spec

**Goal:** give the mutation engine its own test suite, built around the two
invariants that today's Brighter run proved we cannot assume, so the eight
fixes landed in `1e130f0` / `ca4796f` can never silently regress.

> **Status (2026-07-04): IMPLEMENTED.** `tests/Engine.Tests` (11 tests, ~80s
> locally) + `tests/fixtures/` cover every row of the catalog; CI in
> `.github/workflows/engine-tests.yml` (mac+linux). Revert-verification ran
> against every fix: all five `1e130f0` reverts (dangling else, out-var,
> Any→All arity, generators, warnaserror backstop AND the /warn:0 rsp patch)
> and the `ca4796f` runner.json + ColdFilterArgs reverts each fail their
> fixture. Two honest gaps, both structural: (1) `FindAndRun`→`Run(cases)`
> is not distinguishable — xunit's executor re-applies collection ordering
> to a flat case list, and without an explicit orderer xunit v3's collection
> order is seeded-random per run, so no deterministic fixture can pin it
> (SerialSuite pins the runner.json/parallelism half plus a canonical-order
> tripwire); (2) the Hit() per-thread memo revert is below the HotLoopCoverage
> timing bound's detection threshold at fixture scale (2 threads, 8M hits —
> the bound is a gross-regression canary). Side finding from calibration: at
> 8 hammer threads even the MEMOIZED path pays ~26s of coverage recording
> (~32M hits) — per-hit test attribution (`ResolveTest`) is the ceiling, a
> future perf target, so don't raise the fixture's thread count.
>
> LinqEdges + OutVarCall deliberately run `MUTATO_NO_BACKSTOP=1`: with the
> backstop up, an arity/scope regression would be silently pruned instead of
> failing loudly. The rewriter must not OFFER invalid mutants.
>
> `KnownVerdicts` expectations: `tests/fixtures/KnownVerdicts/expected-mutants.tsv`,
> regenerate ONLY for intentional operator changes via
> `UPDATE_EXPECTED_MUTANTS=1 dotnet test tests/Engine.Tests` and audit the diff.
>
> **Status (2026-08-01): the pure-rewrite tier moved in-process.** The rewrite loop
> was extracted to `src/Mutato.CscWrapper/RewriteCore.cs` (Program.cs is now only the
> rsp/env adapter around it), and `tests/Rewriter.Tests` compiles the SAME sources in
> (`Support.cs`/`Backstop.cs`/`RewriteCore.cs`/`Injected.cs` are `<Compile Include>`
> links) to drive snippet-sized in-memory compilations: catalog assertions, an
> emit-must-compile check per snippet (the `MUTATO_NO_BACKSTOP` stance, with the
> diagnostic named on failure), baseline behavioural parity, and per-mutant activation
> via the shared MutantContext state cells. The former `RewriteParityTests` fixtures
> (BracelessIfElse, OutVarCall, DataTable, LinqEdges, GenericTypeFilter,
> CompoundSwapGate, GotoCaseConstSlot, CeProbe, IQueryableEscape, InputEdge) and
> DiagnosticMessage were ported there and deleted — same corpus code, same
> invariants, ~1.5 s instead of ~2 min of subprocess pipelines.
>
> **Layering policy:** a new engine bug gets a snippet-level test in
> `tests/Rewriter.Tests` FIRST. A new fixture + full-E2E run in `tests/Engine.Tests`
> is justified only when the bug lives in the layers the snippet harness replaces:
> orchestration/worker plumbing, MSBuild/restore/csc invocation, a real
> test-framework adapter, or source generators (Generators.cs is not linked into the
> snippet harness).
>
> **Status (2026-08-01, same PR): E2E ring consolidated + parallelized.**
> - Pure CLI logic demoted to in-process `tests/Cli.Tests` (via an
>   `InternalsVisibleTo` grant): `ColdBudget.For` boundary math, `Worker.StderrDigest`
>   crash-banner anchoring, the corlib-only HostContract purity check. The E2E runs
>   that used to be the only pin on those (`ColdBudgetTests`, `CoverageCrash`) stay as
>   single wiring checks.
> - One-run-many-assertions: `KnownVerdictsTests` also covers the direct host on a plain
>   TUnit suite, so `TUnitDirectHostTests` keeps only the fallback and leftover cases that
>   need their own fixtures.
>   `GeneratedCodeExclusionTests` dropped its parity wrap (catalog-membership
>   assertions need one full run, not four subprocesses).
> - Parallel by fixture: the assembly-wide `[NotInParallel]` became per-class
>   `[NotInParallel("fixture:<Name>")]` constraint keys (shared-obj races are
>   per-fixture, not global), a `ParallelLimiter` caps concurrent pipelines at 4, and
>   the timing-sensitive tests (cold budgets/stalls/hang drain, the coverage-overhead
>   bound) keep bare `[NotInParallel]` = fully exclusive. `InstrumentCacheTests` now
>   works on a scratch COPY of KnownVerdicts (`Harness.CopyFixture`) — it was editing
>   the shared fixture in place, which both blocked parallelism and left the tree
>   dirty on a crash.

## Why this exists (read this first)

Running the engine against Brighter (2026-07-04) exposed a bug class we had
no defense against: **instrumentation that changes behaviour with NO mutant
active**. The worst instance: statement schemata replaced the then-statement
of a brace-less `if/else` with an unbraced `if (Sel(id)!=id) {...}`, so the
original `else` re-bound to the schema (dangling else) — Brighter's
`SubscriberRegistry` silently dropped every second handler registration and
48 baseline tests failed deterministically. Nothing in the repo could have
caught it: the engine has no tests of its own, and the sample project's
code style never hits the construct.

The same run surfaced seven more (source generators absent from the analysis
compilation, warnaserror+nullable false backstop reverts, `Any()`→`All()`
arity, `out var` scope breaks, guards firing on the un-mutated baseline,
coverage-recording lock convoys, runner-config/ordering infidelity in the
warm host). Every one of them is a **fixture** below.

## The two invariants

### A. Baseline parity (the load-bearing one)

> An instrumented assembly with no active mutant must be observationally
> identical to the pristine assembly.

Concretely, for each fixture target:

1. Build the fixture test project **pristine**; run its tests; record the
   set of (test id → outcome).
2. Rebuild through **csc-mutato** (full mutation, no filter); run the same
   tests standalone (`dotnet exec`); the outcome set must be **identical** —
   not "same count", the same tests passing and failing.
3. Run `mutato --baseline-only --plain` against the fixture; it must exit
   `0` and report `baseline green`. This additionally covers the warm-host
   path (in-process runner, config honoring, ordering, coverage recording) —
   which is exactly where Brighter diverged even after standalone parity held.

Steps 2 and 3 are different bugs' nets: standalone catches rewrite bugs
(dangling else, guards), the host run catches runner-fidelity bugs
(xunit.runner.json parallelism, `Find`+`Run` ordering vs `FindAndRun`,
recording overhead).

### B. Known verdicts

> A fixture designed so every mutant's fate is forced must produce exactly
> that fate.

Write fixture code where each mutation point is either **definitely killed**
(an assertion pins the exact behaviour) or **definitely survives** (a
deliberate test gap, commented as such). Run `mutato --plain --json out.json`
and assert on the **Stryker JSON report** (machine interface — do not parse
console text):

- mutation score equals the fixture's documented expectation;
- the survivor set matches by (file, line, mutator) — not just by count;
- exit code is `2` when survivors exist, `0` when none.

When an operator is intentionally added/changed, the expectation file is
updated in the same PR — that's the point: verdict drift becomes a visible
diff instead of silent corruption.

## Fixture catalog

One small classlib + test project per row (or grouped where natural). Each
fixture is minimal — tens of lines — and its header comment names the bug it
pins. All are distilled from real incidents; do not "clean them up".

| Fixture | Pins | Incident |
|---|---|---|
| `BracelessIfElse` | brace-less `if/else`, `if/else if/else`, brace-less `for`/`while`/`using` bodies containing void-call statements, compound assignments, `++` — statement schemata must emit blocks | dangling else (Brighter SubscriberRegistry) |
| `GeneratedPartials` | class with `[LoggerMessage]` partial methods (Microsoft.Extensions.Logging.Abstractions generator) + a `[GeneratedRegex]` — mutants must exist in the file (generator output present in analysis + backstop compilations) | CS8795 whole-file reverts, 0 mutants in CommandProcessor |
| `WarnAsError` | project with `<TreatWarningsAsErrors>` + `<Nullable>enable</Nullable>` and code whose nullable FLOW analysis breaks under schemata (null-checked local used after a guard) — file must keep its mutants; the real build must still compile | CS86xx backstop reverts; `/warn:0` on the mutated rsp |
| `OutVarCall` | `M(out var x);` as a statement, `x` used afterwards — no removal mutant offered, no CS0103 | out-var scope break |
| `LinqEdges` | predicate-less `Any()` (no `All()` offered), `Count()` (no `LongCount` swap), `First(pred)`↔`Last(pred)` still offered; result feeding a `var` local used in an `int` argument two statements later | CS1501 / distant CS0266+CS1503 |
| `CompoundSwapGate` | compound-assignment swap (`+=`→`-=`) is type-gated: numeric `n += 1` still swapped, but `string s += "x"` and a type with `operator +` but no `operator -` are suppressed (backstop-off, so the CE mutant would break the build) | CS0019 compound swap on string/non-arithmetic operands (~8% default CE, #96) |
| `DeepCallChain` | recursion ~200 frames deep + a tight loop iterating well past 1M with no mutant active — must pass (guards gated on `ActiveId != 0`) and be roughly as fast as pristine | guards tripping baseline; 49 Brighter failures |
| `HotLoopCoverage` | a loop hammering one mutation point ~1M times while a second thread runs tests — baseline-only wall time within ~1.5× pristine (soft/logged bound in CI, hard locally) | Hit() global-lock convoy during COVER |
| `SerialSuite` | xunit v3 test project with `xunit.runner.json` `parallelizeTestCollections: false` and two tests that share mutable static state such that PARALLEL or REORDERED execution fails — host baseline must stay green | runner.json ignored; Find+Run ordering |
| `TestConfigSerial` | xunit v3 suite on MTP (`UseMicrosoftTestingPlatformRunner`) with `parallelizeTestCollections: false` only in `testconfig.json`, two collections racing on a static and two `.cctor` mutants — on 3.x, on 4.x (copy moved to 4.0.2) and on `--host mtp`, the baseline must stay green and the cold survivor must survive (#679) | testconfig.json ignored; Humanizer red baseline |
| `TheoryRows` | multi-row `[Theory]`s — coverage-progress counts must never exceed the case total (assert `done <= total` on the PRG stream if harness-visible; at minimum host baseline green) | 1673/829 progress overshoot |
| `ColdCctor` | `.cctor` mutants + a `--test-class` scoped run on an xUnit v3 target — cold mutants must not be spuriously Killed (native `-class`, not `--filter-class`) | ColdFilterArgs wrong runner flags |
| `XunitV3Four` | `ColdCctor` on xunit.v3 **4.0.0** (mutato pins 3.x) — auto-selection must route to the MTP host and score normally; explicit `--host xunit` must be refused (#363) | xunit.v3 major skew → 0 tests |
| `ColdCctor` (reused by `ZeroTestBaselineTests`) | `--host mtp --test-class <no such class>` — a baseline that discovers nothing must abort (exit 1, no report), not publish a score (#362) | zero-test baseline gate |
| `ColdBudget` | a `.cctor` mutant on a suite whose summed test time (12 × 1s, parallel) is ~20× its ~1s wall — the cold deadline/hard-kill must be sized off the WALL (10s/15s, not 53s/58s), and the cold tail must heartbeat with the in-flight mutant named | 110s deadline + 120s hard kill on a 4s suite; run read as hung at 379/381 (Polly, `--recheck`) |
| `ColdBail` | two `.cctor` mutants — one pinned by a test that fails at once, one pinned by nothing — on a suite with a cold-only unbounded `ManualResetEvent.WaitOne()`. The cold one-shot must EXIT at the first failure, and exit on the stall window when there is no failure; the stall must be reported as an inferred verdict | both ran to the 40s hard kill (cold 39.9s → 5.3s); Polly sat 41s on a verdict decided at 0.19s |
| `KnownVerdicts` | invariant B's fixture: ~20 mutation points, each forced killed or forced survivor, expectation file checked in | verdict drift |
| `ReleaseOnlyGreen` | one test asserting a synchronously-completing `ValueTask` path allocates nothing — red in Debug (class state machine), green in Release (struct). Default run must abort red and suggest `--configuration Release`; `--configuration Release` must go green without reusing the Debug catalog; Debug again must be a cache hit (catalogs coexist) (#389) | no `--configuration`: Kevlar GC-lifetime test, Dekaf `DeadlineMode_SuccessfulCall_AllocatesNothing` unrunnable |
| `NativeAssets` | a suite opening an in-memory `SqliteConnection` (Microsoft.Data.Sqlite's `e_sqlite3`, shipped only under `runtimes/<rid>/native`), on the tunit-runner, tunit-direct, mtp, xunit and vstest hosts — baseline must be green without `LD_LIBRARY_PATH`: the worker resolves native assets from the test's deps.json | thomhurst/Kevlar baseline NOT green, 34 EF Core tests: `SqliteConnection` type initializer threw |

Framework spread: make `SerialSuite`/`TheoryRows`/`ColdCctor` xUnit v3
(`xunit.v3.core.mtp-v2`, NOT the `xunit.v3` meta — it pulls the mtp-v1
adapter and the MTP host throws `MissingMethodException`), keep at least one
fixture on TUnit (the existing `sample/` already covers TUnit+MTP — reuse it
as the `KnownVerdicts` base if convenient), so both warm hosts stay covered.

## Harness architecture

- New `tests/Engine.Tests` project (xUnit v3), run via `dotnet test` /
  `dotnet exec`. Each fixture test:
  1. locates the fixture project under `tests/fixtures/<Name>/`;
  2. shells out to the built CLI (`dotnet exec <repo>/src/Mutato.Cli/bin/.../Mutato.Cli.dll …`)
     with `--plain` and env `NO_COLOR=1` (deterministic output; the live UI
     must never engage in CI);
  3. asserts on exit code + the `--json` Stryker report (and for parity
     fixtures, on the standalone `dotnet exec` outcome sets).
- Serialize fixture builds (csc-mutato invocations share obj state and delete
  obj-level assemblies to force target recompiles — parallel xunit
  collections here would race). One collection, sequential.
- Budget: the whole suite should stay **under ~3 minutes** — fixtures are
  tiny; the slow parts are the MSBuild invocations. Cache pristine builds;
  only the instrumented rebuild is per-run.
- CI: GitHub Actions, `macos-latest` + `ubuntu-latest`, .NET 10 SDK
  (`global.json` roll-forward). This is also the natural place to hang the
  future `--threshold-break` gate work (M2).

## Gotchas the implementer will hit (all previously paid for)

- **csc selection:** never `ls sdk/*/csc.dll | tail -1` — lexical sort picks
  SDK 9 over 10 (`CS1617: invalid /langversion 14.0`). Use the CLI's own
  `FindCsc()` (Version-parse ordering) or invoke through `mutato` only.
- **Forcing re-instrumentation:** the single-pass build only re-runs the
  target's Csc if its obj-level assembly is deleted; an up-to-date target
  silently yields an empty catalog (the CLI errors on truly-empty, but a
  STALE catalog from a previous filter is the sneaky variant — always start
  fixture runs from a clean obj or delete the obj dll explicitly).
- **Test-project inference:** referencing MTP makes the SDK default
  `IsPackable=false` and treat the project as a test app —
  fixture *targets* (classlibs) are unaffected, but keep
  `IsTestingPlatformApplication=false` off the harness project itself only
  if you add MTP packages to it (better: don't).
- **Env hygiene for spawned runs:** `DiffEngine_Disabled=true`,
  `Verify_DisableClipboard=true`, `TESTINGPLATFORM_TELEMETRY_OPTOUT=1`
  (the CLI sets these for its workers; set them for pristine standalone
  runs too so Verify-style fixtures behave). The CLI additionally *removes*
  `GITHUB_STEP_SUMMARY` from every test-host spawn (`TestHostEnv.Scrub`):
  frameworks with a GitHub reporter — TUnit's is on by default — append a
  results section per run, so a mutation run under Actions posts one section
  per mutant and every kill renders as a red `❌ … 1 failed` on a job that
  passed. `KnownVerdictsTests` asserts the summary file stays empty.
- **Exit-code contract:** `0` = clean, `1` = engine error OR red baseline
  (gate) OR a baseline that ran no tests (#362 — `0 passed / 0 failed` is
  not green, it is unmeasured; `--baseline-only` also exits 1 on it),
  `2` = survivors (and `--baseline-only` red). Assert exact codes.
- **Uid separator:** test uids may contain spaces (TUnit tree-node ids) —
  anything parsing worker protocol lines splits on `\t`/U+001F, never space.
- **The Brighter clone** (`~/conductor/workspaces/Brighter-mutation-test`,
  local commit `bdb7c1c`) is the reference reproduction for most of these
  bugs — useful while writing fixtures, but NOT a CI dependency. Distill,
  don't reference.

## Acceptance criteria

- [x] `dotnet test tests/Engine.Tests` green locally and in CI (mac+linux).
- [x] Reverting any single one of the five fixes in `1e130f0` makes at least
      one fixture fail (verify by actually reverting each, one at a time —
      this is the review gate for the harness itself). Verified 2026-07-04,
      including both halves of the warnaserror fix separately.
- [x] Reverting the runner.json / FindAndRun / ColdFilterArgs fixes in
      `ca4796f` fails `SerialSuite` / `ColdCctor` respectively. (runner.json +
      ColdFilterArgs verified; FindAndRun→Run(cases) is structurally
      unpinnable — see Status note.)
- [x] `KnownVerdicts` expectation file exists and doc-comments how to update
      it when operators change intentionally.
- [x] Total suite wall time ≤ ~3 min on CI hardware (~80s locally).
- [x] README gains a one-paragraph "engine tests" section.

## Suggested order

1. Harness skeleton + `KnownVerdicts` on the existing `sample/` (fastest
   path to a green pipeline; establishes the JSON-assert plumbing).
2. `BracelessIfElse` + `OutVarCall` + `LinqEdges` (pure-rewrite parity, no
   host subtleties, highest value per line).
3. `GeneratedPartials` + `WarnAsError` (wrapper compilation environment).
4. `SerialSuite` + `TheoryRows` + `ColdCctor` (host fidelity).
5. `DeepCallChain` + `HotLoopCoverage` (guards/perf; decide soft-vs-hard
   timing bounds last, once CI variance is known).
