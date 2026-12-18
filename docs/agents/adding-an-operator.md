# Adding a C# mutation operator

A new operator ships in two commits: **gated** (behind a flag, measured on real targets), then
**default-on** (the gate removed) if the measurement passes #407's disposition rule. Worked
examples: `git show 6cdbf28` (call removal, #418: gated, measured, stays opt-in) and
`git show 078a900` (pattern operators, #416: gated, then default-on). When several operator
tickets run in parallel, also read [`delegating.md`](delegating.md).

## 1. The rewrite itself

- `src/Mutato.CscWrapper/`: `SchemataRewriter`, one partial file per operator family
  (`Binary.cs`, `Literals.cs`, `Calls.cs`, ...; the core and shared predicates in
  `SchemataRewriter.cs`). Add a `Visit*` override in its family's file, or a new file. It
  rewrites children first (`base.Visit…`), returns them unchanged when the operator is off
  or refuses the site, and otherwise emits `Schemata(node, rewritten, "<Category>", …)`.
  A new file also needs a `Compile` link in `tests/Rewriter.Tests/Rewriter.Tests.csproj` and
  in `web/wasm/Mutato.Playground.Wasm.csproj`, which both list the wrapper's files one by one
  (CI's site build fails on the second).
- `src/Mutato.CscWrapper/CarveOuts.cs`: the carve-out registry. Exception messages, log
  templates and trace output are never asserted. If the operator touches strings or calls,
  consult `CarveOuts`; don't write a private skip list. Declarative code (asserts, guards,
  `[ExcludeFromCodeCoverage]`) gets no mutants: [ADR 0001](../adr/0001-declarative-code-gets-no-mutants.md).
- `src/Mutato.FscWrapper/RewriteCore.fs` keeps its own copy of the registry and the string,
  DateTime and Math tables. When you change a C# table, change the F# one, or list the
  difference in `KnownDifferences` in `tests/FscRewriter.Tests/ParityTests.cs`; that test
  fails on any difference not listed there, gated operators and runtime cells included.
- Both rewriter folders are under the verdict guard (#668), so the Cli.Tests case
  `VerdictEpochTests.The_source_that_decides_verdicts_matches_its_pin` fails on any change to
  them that isn't a comment or layout. A new operator only adds mutants, which are new keys in
  the run history, so set `VerdictEpoch.SourcePin` to the hash the failure prints and leave
  `VerdictEpoch.Value` alone. Bump the epoch too when the change alters what the rewriter emits
  for mutants that already exist (the schema wrapper, a guard, a shared helper).

## 2. Tests (TDD seam)

- `tests/Rewriter.Tests/<Operator>Tests.cs` drives
  `Snippets.Rewrite(source, gated: [GatedOperator.<Operator>])`. Every case that emits mutants
  calls `Snippets.AssertMutatedCompiles`.
- Write a **refusal** test for each shape where the mutant can't compile or can't be
  observed. These are the shapes that broke past operators:
  - constant contexts: `const`, attribute arguments, case labels, parameter defaults
  - expression trees
  - variables declared inside the node (`out var v` → CS0165)
  - target-typed conversions: interpolated-string handlers, `FormattableString`,
    `string.Create`, and `+` concatenations of those
  - equivalent spellings of one call: `x?.M()`, `Ext.M(x)` and `x.M()`; literal suffixes
    such as `0`, `0L`, `0u`
  - receiver and argument side effects that skipping a call would also skip
- A new operator must pass `tests/Rewriter.Tests/HostileShapesTests.cs` with its flag on.
  That table rewrites every shape above (and every one a reviewer has caught since) with
  every opt-in operator on and the backstop off (`Snippets.RewriteWithEveryOperator` turns on
  every csc row of `GatedOperators.All`). When a reviewer finds a new shape that breaks an
  operator, add a row there as well as the fix.
- `dotnet run --project tests/Rewriter.Tests -c Debug` takes seconds; iterate on it.
  `tests/Engine.Tests` (about 8 minutes) and, when you touched `RewriteCore.fs`,
  `tests/FscRewriter.Tests` (1-3 minutes, ~8G) run once at the end, through `job run`.

## 3. The gate (first commit)

The CLI flag, the config's `operators` entry, the `MUTATO_GATED` wire name and the
`RewriteOptions.Gated` set all come from `GatedOperators`, so the gate is the enum value and
its arms beside it, plus the tables that pin them. `grep -rn AssignmentRemoval src tests`
finds every site:

| File | Change |
| --- | --- |
| `src/Shared/GatedOperators.cs` | Add an enum value **last** (the CSV order is a cache stamp), a `const string` flag name, and an arm in `Name()`, `Description()` (the `--help` text) and `HonouredBy()` → `Csc` |
| `src/Mutato.CscWrapper/<Family>.cs` | the `Visit*` override checks `_gated.Contains(GatedOperator.<Operator>)` |
| `web/public/schema/v1/config.json` | the flag name in `operators.items.enum`, with its description at the same index in `enumDescriptions` — the config's `operators` list takes every gated name (`MutationConfig.OperatorNames`), and `The_published_schema_lists_exactly_the_keys_the_loader_reads` fails until the schema lists it |
| `tests/Cli.Tests/InstrumentationRequestTests.cs`, `MutationConfigTests.cs` | add the new row to the expected lists |
| `tests/Engine.Tests/SelectionSentinelTests.cs` + `tests/fixtures/SelectionScope/SelectionScope/Alpha.cs` | a sentinel site in `Alpha.cs` and its row: each csc gate opens only its own category. The rows pin `Alpha.cs:<line>`, so after a rebase that moved `Alpha.cs`, re-read the line numbers before running Engine.Tests |
| `tests/FscRewriter.Tests/GatedTests.cs` | only if the F# front-end honours the gate |

## 4. Measure

Commit the gated operator **before** measuring. Evidence from an uncommitted build has
been thrown out in review and the run repeated. Then measure with batch mode
([`scripts/corpus-ab/README.md`](../../scripts/corpus-ab/README.md)), on each target the
ticket names plus one **held-out** target you didn't use while tuning refusals or carve-outs:

```bash
job status   # the box is shared; don't stack heavy runs
job run e<ticket> -- scripts/corpus-ab/batch.sh ~/.cache/corpus-ab/e<ticket> \
  lunr,shouldly,cake --at <gated commit> --<flag>
job wait e<ticket>   # run_in_background / Monitor, not a foreground sleep
```

Batch mode builds the CLI from `--at` into `~/.cache/corpus-ab/cli-<sha>` and checks out
each target at the SHA pinned in
[`scripts/corpus-ab/targets.tsv`](../../scripts/corpus-ab/targets.tsv). It also applies the
target's env, args and workers, and exits non-zero if any target failed. Don't write your own
driver loop, and don't build a CLI copy in `/tmp`.

- Pick targets from `targets.tsv` and read their `notes` first. **Add or update the target's
  row in `targets.tsv` when you learn a quirk** (a flaky test, a memory limit, an SDK pin, a
  build failure), and add a row for any new target, in the same PR.
- A `lost > 0` revert check means an invalid mutant reverted a whole file. Fix that first.
- When the question is V rather than N (the new set barely survives, but are its kills real
  assertions?), split the kills by cause: `experiments/E527_ExprIncrement/kills.py` reads each
  `statusReason` and counts runtime faults (index out of range, the loop budget) against
  failed assertions, for the new set and the same run's shipped set.
- mutato exits **2** when survivors exist. That's the CI gate, not a failure.
- Save raw output under `experiments/E<ticket>_<Name>/`, named for the ticket number
  (e.g. `E417_UnaryBitwise`), so parallel threads can't pick the same number. Include a
  `run.sh` that holds the exact `batch.sh` command. Write the evidence doc at
  `docs/wayfinder/<NAME>.md`.

Measure once per decision. A review fix that changes which sites the operator emits or
refuses needs a re-run on the targets it affects; a fix to naming, docs or tests does not.
Say which in the PR.

## 5. Default-on (second commit)

If the ticket's disposition rule passes, remove the gate: undo every row of the table in
step 3 and keep the `Visit*` body unconditional. Update the operator's row in
`docs/ROADMAP-MUTATORS.md`. Then re-run the Rewriter tests: the `gated:` argument disappears
from the operator's `Snippets.Rewrite` callers.

## 6. Ship

Push, open the PR, and put `Closes #<ticket>` in the body. Without it the ticket stays open
and keeps blocking its dependents.
