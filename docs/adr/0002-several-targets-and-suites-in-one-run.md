# Several targets and several suites in one run

**Status:** accepted. Follows #570 / PR #580; related: #584. Config and CLI amended before the first release (below).

Today a run is one pair: one project under mutation (the **target**) and one test project (the **suite**).
Real repos are not shaped like that. Across the ~45 repos in the init corpus, most with more than one suite
have a target that two or more suites reach (CsvHelper, Markdig, NodaTime, cake, Kevlar, JustSaying, shouldly,
spectre.console…), and the pair shortlist `init` offers is a cross-product (Brighter: 123 pairs). This ADR
makes "N targets × M suites" the model, with the single pair as its 1 × 1 case.

## The run

A run has a set of **targets** and a set of **suites**. A suite **reaches** a target when the target is in its
`ProjectReference` closure. The mapping is derived, never declared: a suite tests every target of the run that
it reaches, and a target is tested by every suite of the run that reaches it. A target no suite reaches, or a
suite that reaches no target, is a configuration error named before anything builds. Reach is read from the
project files (the closure `ProjectDiscovery` already walks), not from an MSBuild evaluation; a reference with
`ReferenceOutputAssembly="false"` loads nothing into the suite, so reach doesn't follow it, in init's lists or in a run.

Reach is transitive on purpose. A suite that reaches a target only through a sibling still covers its code, and
coverage decides which mutants it runs, so a suite that never executes a target's code costs one coverage pass
and nothing else (see type initializers under Scoring for the one route that needed a change to keep that true).

## Mutant ids

Ids are global to the run, and dense. Each front-end still numbers a target's mutants from 1 (csc and fsc alike),
so a target's compiled output, catalog and instrument-cache stamp do not depend on which other targets share the
run. Once the catalogs are read, the CLI gives each target a **base**: with the run's targets in a stable order
(sorted by path), target *k*'s base is the sum of the earlier targets' spans, a target's span being its highest
local id (0 for a target with no mutants). Target *k*'s global ids are then base + 1 to base + span, right after
target *k − 1*'s. A single-target run has base 0, so its ids are unchanged.

Every instrumented assembly carries its own copy of `MutantContext`, and every copy aliases one process-wide
set of state cells: the active id, the coverage map, the per-test memo and the first-touch seen-array. So two
targets loaded by one test process must not share an id, and the memo and seen-array, which are indexed by id
and shared by every copy, must see global ids. Each copy reads its own base from `MUTATO_ID_BASES` (assembly
name → base) in its static constructor: `IsActive(local)` is true when the active id is `base + local`, and
`Hit(local)` records `base + local`. The ranges don't overlap, so a copy never matches another target's mutant.
Dense ids keep the memo under its cap (2¹⁸; the largest run seen has ~19k mutants), past which every hit takes
the lock. With no map set (outside a run) every base is 0. A run always sets the map, a single pair's included.
A woven copy that finds a map without its own assembly in it throws at each of its mutants, so the baseline goes red
and names it rather than scoring under base 0: its mutants came from a build the run didn't make, such as a target
an earlier run instrumented (#628). Two targets with the same assembly name are refused before building.

Everything downstream of the catalog (coverage map, ledger, verdicts, `RunOutcome`) is keyed by id and works on
the concatenated catalog unchanged. The worker protocol, `MUTANT_ACTIVE_ID` and the coverage files already carry
a bare id, which is now the global one.

## Build

Each suite is built once, through the wrapper, with every run target it reaches instrumented. The instrumentation
request names a list of targets, each with its project path, assembly name, target framework and catalog path. It
reaches the front-ends as a JSON file whose path is in one variable (the `--since` file list is the precedent: a
long list can outgrow a variable, and a framework name contains `,` and `=`). A compile picks its entry by
project path. Each target keeps its own instrument cache, stamped with its own entry and the run-wide keys only,
so adding a target to a run does not recompile the others.

The forced recompile of stale targets happens once, before the first suite builds; a later suite finds each
shared target up to date and copies the instrumented assembly MSBuild already built. A target therefore compiles
once per run however many suites reach it, unless its build rewrites one of its own inputs (a generated build-info
file): such a target is never up to date and compiles again in each suite's build. When that compile has the same
framework and mutant catalog, every suite that reaches the target is given the last suite's copy, so they still load one
build. The post-build checks (the compile ledger and its rebuild, #616; the
recovery check; the catalog-framework check) run per target.

A target has one target framework per run. When two suites would load different TFMs of one target, the run
refuses and names the suites and `--tf` (v1). It does so before building once #584 reads the TFM along the
reference path; until then the catalog-framework check refuses after the first suite's build. Scoring each
(target, TFM) apart is #584's follow-up.

The two-step path (`--tests <dll>`, `--target`) stays single-pair.

## Scoring

The run has two stages.

**Coverage.** Each suite's coverage pass (and recheck pass) runs, one after another, each in its own worker pool.
Every suite's baseline must be green before any mutant runs: a red suite aborts the run, as a red baseline does
today, and `--baseline-only` stops after this stage. Test selection (`--test-class`, `--exclude-test-class`)
applies to every suite; a suite it matches no test class in is skipped and said, and a selection that matches
nothing in any suite is refused as now. `--filter`, `--files` and `--since` scope the mutants of every target.

**Sweeps.** Then the suites sweep one after another, each with the run's full lane count and its own memory and
lane sizing, in config order (`init` writes them in dependency order: a suite named for a target others depend
on comes first). Each sweep is today's pipeline (warm sweep, cold phase, audits) over the mutants of the targets
its suite reaches, minus those an earlier suite killed. Warm workers are never shared between suites: a worker
hosts one test assembly. Running suites concurrently would split the same cores between them for no throughput
gain, add every suite's memory at once, and break the sizing that assumes one pool has the machine.

Each suite scores into its own ledger, and the run's verdict for a mutant is a pure merge of them:
**Killed** if any suite killed it (the report names the suite), else **Pending** if any suite left it pending,
else **Survived** if any suite covered it, else **NoCoverage**. Pending beats Survived because a survivor in one
suite with no answer from another is not a proven survivor.

A type-initialization mutant (a `.cctor` body and what only it reaches) runs once per process, so it goes to the
cold phase rather than a warm lane. In a run with more than one suite it goes to a suite's cold phase only if
that suite's coverage pass saw it execute (under a test or `*`); otherwise a suite that never loads the type
would pay a full-suite cold run and score a survivor it never ran. A single pair keeps today's routing.

Deferring a mutant to the suite whose test killed it last run, ahead of earlier suites, is a later measured
optimisation: within a suite the known killer already runs first.

## Run history

One history file per target, as now (`HistoryStore.DefaultPath(project)`), so a target keeps its history when a
run grows from one pair to several. An entry records every setup that decided it: the killing suite for a kill,
the suites that ran it for a survivor (`repeated sources` beside today's `source`, which old readers keep
reading; no format bump). A verdict is reused only under the same set of setups. Recheck and memory records are
per suite, and are written into the file of every target that suite reaches. The files are saved in path order,
so two runs never wait on each other's locks in opposite orders. An explicit `--history <file>` with several
targets writes `<file>.<target>.bin`.

## Reports and thresholds

The Stryker JSON groups mutants by source file, and the HTML report groups files under their target, so one report of
each kind holds every target. A mutant belongs to the target whose catalog it came from. A source file compiled into two
targets (a linked file) has mutants from both, each with its own id: the JSON's entry for the file holds both sets,
since its file node records no target, and the HTML shows the file under each target with that target's mutants. The run has one score, over every target's mutants, and `thresholds.break` gates that
score. The summary prints a line per target (and per suite: mutants it decided, wall time); the HTML report
groups files under their target. With more than one suite, a test named in `coveredBy`/`killedBy` is prefixed
with its suite, since two test assemblies can share a test id. The report title is the first target's name, with
"+ N" for the rest.

## Config and CLI

`project` and `tests-project` keep their names and take a string or an array of strings; `--project` and
`--tests-project` are repeatable. A flag replaces the config's list, as a flag replaces a config value today.
Today's configs load unchanged, and `init` writes a string when there is one value. The schema widens each key
to `string | string[]` and stays v1, since every v1 config is still valid. `tests` (a prebuilt assembly) stays a
single string. Stryker.NET's `test-projects` array now imports whole.

`--tests-project` alone still derives its target (`ProjectDiscovery.TargetForTests`), per suite: the suite's one
non-test `ProjectReference`, or the project named for the suite behind it (#570); a suite with several non-test
references derives nothing, and the run is refused as now. A run given
targets but no suites takes every suite that reaches one of them and is named for, or directly references, one
of them. The hooks package's `/t:Mutate` passes its own project as the one suite, so it stays a single-suite run
with a derived target.

**Amended before the first release.** With no released configs to keep loading, the compatibility above went:
`project` and `test-project` (renamed from `tests-project`, as its flag `--test-project` is, to match `--test-class`
and Stryker.NET's flag) take an array only, and `init` writes one even for a single value, so a second suite is a
line added rather than a value reshaped. The same holds for every list key (`files`, `test-class`,
`exclude-test-class`, `operators`). The schema changed in place in v1: nothing has linked it yet. The two-step
path keeps `--tests` and loses `--target`.

**Amended again before the first release.** A list key is now plural, as JSON lists and Stryker.NET's
`test-projects` are: `projects`, `test-projects`, `test-classes`, `exclude-test-classes`. The repeatable flags
stay singular (`--project a --project b`), so keys no longer mirror the flags letter for letter. In the same pass
`tf` became `target-framework` (Stryker's key; the flag is `--target-framework`, alias `--tf`), `tests` became
`test-assembly` (`--test-assembly`, alias `--tests`), and the report paths and the audit share say what their
value is: `json-report`, `html-report`, `audit-percent`. The old keys are refused with their new name rather
than ignored as unknown, so a config can't carry both spellings, and an old `project` can't silently leave the
run to discover a different target.

## `init`

Targets first, then suites, both multi-select. The first list is every non-test project at least one suite
reaches; checked by default are the targets some suite is named for (`Foo.Tests` → `Foo`), else the top-ranked
pair's target. The second list is the suites that reach the chosen targets, each showing what it reaches;
checked by default are those named for, or directly referencing, a chosen target. A suite that reaches a chosen
target only indirectly is listed unchecked.

`--yes` takes those defaults without asking. Without a terminal, `init` prints the defaults as one pasteable
`mutato init --project … --tests-project …` command and the suite → target table to edit it from, and exits 1
as now.

Repos with one target and one suite still never see a prompt.

## Cost

Build: one MSBuild invocation per suite; shared targets compile once. A single traversal build over all suites
(parallel MSBuild across suites) is a later measured optimisation.

Scoring: one coverage pass per suite, plus warm reruns only of the mutants each suite covers and no earlier one
killed. Memory is one suite's worker pool at a time, as now; the coverage stage holds every suite's coverage map.
A second suite that reaches a target costs its coverage pass and reruns of the survivors it covers; a suite named
for a different target costs what running it alone costs today.

## Considered and rejected

- **A fixed base per target baked into its ids** (target *k* from `k × 2²⁰`, each copy subtracting its base
  before indexing): the memo and seen-array are shared by every copy, so after subtracting, two targets' mutants
  collide in one slot and the second one's hit is dropped as already recorded. Indexing by the raw global id
  instead pushes every id past the first target beyond the memo cap. And a base that depends on the target's
  position changes, and recompiles the target, whenever the run's set of targets changes.
- **Declared pairs** (`pairs: [{project, tests-project}]`): restates the reference graph and goes stale with it.
  Coverage already prunes what a suite doesn't touch.
- **Every suite scores every mutant**: a per-suite kill matrix is informative but costs up to M× the reruns for
  the same score.
- **One ledger shared by every suite**: a later suite's coverage pass marks what it doesn't cover NoCoverage over
  an earlier suite's survivor; a merge of per-suite ledgers can't overwrite.
- **Concurrent suites, or one pool whose lanes host several suites**: the memory plan, cold admission and the CPU
  meter each assume one pool has the machine, so sharing it brings back the overcommit #609 fixed.
- **Plural keys** (`projects`, `tests-projects`): keys mirror the flags, and two spellings of one setting invite
  configs that set both. *Reversed by the second amendment above*: plural keys read as the lists they are, and
  refusing the old spellings keeps a config from setting both.
- **Suites first in `init`**: users come with "what do I want to mutate"; the suites follow from it mechanically.
