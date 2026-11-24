# Several targets and several suites in one run

**Status:** proposed (decisions marked ▸ are Stu's to confirm). Follows #570 / PR #580; related: #584.

Today a run is one pair: one project under mutation (the **target**) and one test project (the **suite**).
Real repos are not shaped like that. Across the ~45 repos in the init corpus, most with more than one suite
have a target that two or more suites reach (CsvHelper, Markdig, NodaTime, cake, Kevlar, JustSaying, shouldly,
spectre.console…), and the pair shortlist `init` offers is a cross-product (Brighter: 123 pairs). This ADR
makes "N targets × M suites" the model, with the single pair as its 1 × 1 case.

## The run

A run has a set of **targets** and a set of **suites**. A suite **reaches** a target when the target is in its
`ProjectReference` closure. ▸ The mapping is derived, never declared: a suite tests every target of the run that
it reaches, and a target is tested by every suite of the run that reaches it. A target no suite reaches, or a
suite that reaches no target, is a configuration error named before anything builds.

Reach is transitive on purpose. A suite that reaches a target only through a sibling still covers its code, and
coverage decides which mutants it runs, so a suite that never executes a target's code costs one coverage pass
and nothing else.

## Mutant ids

Ids are global to the run: target *k* (in a stable order: the run's targets sorted by path) numbers its mutants
from `k × 2²⁰`. A single-target run is `k = 0`, so its ids, catalogs and instrument-cache stamps are unchanged.

This is forced by the runtime. Every instrumented assembly carries its own copy of `MutantContext`, and every
copy aliases one process-wide active-id cell, so two targets loaded by one suite must not share an id. The
coverage memo and the seen-array are indexed by id and capped at 2¹⁸ (#591); the copy injected into target *k*
subtracts its own base before indexing them, so a high base costs nothing on the hit path. Both front-ends take
the base from the instrumentation request (`MUTATO_ID_BASE`, part of the cache stamp).

Everything downstream of the catalog (coverage map, ledger, verdicts, `RunOutcome`) is keyed by id and works on
the concatenated catalog unchanged.

## Build

Each suite is built once, through the wrapper, with every run target it reaches instrumented: `MUTATO_ONLY`
becomes a list, and each entry carries its own catalog path and id base (one instrument cache per target, as
now). The forced recompile of stale targets happens once, before the first suite builds; a later suite finds
each shared target up to date and copies the instrumented assembly MSBuild already built. A target therefore
compiles once per run however many suites reach it.

A target has one target framework per run. ▸ When two suites would load different TFMs of one target, the run
refuses before building and names the suites and `--tf` (v1). Scoring each (target, TFM) apart is #584's
follow-up.

The two-step path (`--tests <dll>`, `--target`) stays single-pair.

## Scoring

▸ Suites run one after another, each with the run's full lane count, in config order (`init` writes them in
dependency order: a suite named for a target others depend on comes first). Each suite is today's pipeline (its
own build output, worker pool, coverage pass, warm sweep, cold phase) over the mutants of the targets it
reaches, minus those an earlier suite killed. Warm workers are never shared between suites: a worker hosts one
test assembly.

A mutant's verdict across suites: **Killed** if any suite killed it (the report names the suite), else
**Survived** if any suite covered it, else **NoCoverage**. Pending stays pending. Running suites concurrently
would split the same cores between them for no throughput gain and add every suite's memory at once.

Every suite's baseline must be green: a red suite aborts the run, as a red baseline does today. `--baseline-only`
checks every suite.

Test selection (`--test-class`, `--exclude-test-class`) applies to every suite. `--filter`, `--files` and
`--since` scope the mutants of every target.

## Run history

One history file per target, as now (`HistoryStore.DefaultPath(project)`), so a target keeps its history when a
run grows from one pair to several. A verdict's setup names the suite that decided it: the killing suite for a
kill, the suites that ran it for a survivor. A mutant whose history names a kill by a later suite of this run
defers to that suite rather than running in earlier ones first. An explicit `--history <file>` with several
targets writes `<file>.<target>.bin`.

## Reports and thresholds

The Stryker JSON and the HTML report are already keyed by source file, so several targets are several groups of
files in one report. ▸ The run has one score, over every target's mutants, and `thresholds.break` gates that
score. The summary prints a line per target (and per suite: mutants it decided, wall time); the HTML report
groups files by target.

## Config and CLI

▸ `project` and `tests-project` keep their names and take a string or an array of strings; `--project` and
`--tests-project` are repeatable. Today's configs load unchanged, and `init` writes a string when there is one
value. The schema widens each key to `string | string[]` and stays v1, since every v1 config is still valid.
`tests` (a prebuilt assembly) stays a single string. Stryker.NET's `test-projects` array now imports whole.

`--tests-project` alone still derives its target (`ProjectDiscovery.TargetForTests`), per suite. A run given
targets but no suites takes every suite that reaches one of them and is named for, or directly references, one
of them.

## `init`

▸ Targets first, then suites, both multi-select. The first list is every non-test project at least one suite
reaches; checked by default are the targets some suite is named for (`Foo.Tests` → `Foo`), else the top-ranked
pair's target. The second list is the suites that reach the chosen targets, each showing what it reaches;
checked by default are those named for, or directly referencing, a chosen target. A suite that reaches a chosen
target only indirectly is listed unchecked.

▸ `--yes` takes those defaults without asking. Without a terminal, `init` prints the defaults as one pasteable
`mutato init --project … --tests-project …` command and the suite → target table to edit it from, and exits 1
as now.

Repos with one target and one suite still never see a prompt.

## Cost

Build: one MSBuild invocation per suite; shared targets compile once. A single traversal build over all suites
(parallel MSBuild across suites) is a later measured optimisation.

Scoring: one coverage pass per suite, plus warm reruns only of the mutants each suite covers and no earlier one
killed. Memory is one suite's worker pool at a time, as now. A second suite that reaches a target costs its
coverage pass and reruns of the survivors it covers; a suite named for a different target costs what running it
alone costs today.

## Considered and rejected

- **Declared pairs** (`pairs: [{project, tests-project}]`): restates the reference graph and goes stale with it.
  Coverage already prunes what a suite doesn't touch.
- **Every suite scores every mutant**: a per-suite kill matrix is informative but costs up to M× the reruns for
  the same score.
- **Plural keys** (`projects`, `tests-projects`): keys mirror the flags, and two spellings of one setting invite
  configs that set both.
- **Suites first in `init`**: users come with "what do I want to mutate"; the suites follow from it mechanically.
