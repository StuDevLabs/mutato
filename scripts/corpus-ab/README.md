# Corpus A/B harness

Measures a C# operator on a real target before it ships (#408, for the rows under #407).
It generalises [`experiments/E41_AssignmentRemoval`](../../experiments/E41_AssignmentRemoval),
which did this for one hard-coded flag. Give it any gated flag and a target's own mutato
arguments. Measuring a new row needs no edits here.

## Standing rules

- **The target's own suite must be green on this machine first.** Check it with
  `mutato … --baseline-only` before spending a scored run.
- **FusionCache needs `--host mtp`.**
- **Score deltas under ~1 point are noise** (#355). Judge an operator by the survivors it
  adds and by the per-file counts, never by a score difference.
- Compare rates **within one run**: the new set against the same run's shipped set. Never
  compare them against another target or another day.

## Running it

Build the CLI first (`dotnet build src/Mutato.Cli -c Debug`). `CLI=` overrides it, e.g.
`CLI="mutato"` for an installed tool or `CLI="dotnet path/to/Mutato.Cli.dll"` for another build.

```bash
# A gated flag (or several): run A with it off, run B with it on, analyse.
scripts/corpus-ab/run.sh flag ~/repos/shouldly /tmp/ab-sh --assignment-removal -- \
  --project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj

# A change that removes mutants instead of adding a gated category (the carve-out
# registry): save a control once, then compare a run against it.
CLI="dotnet /tmp/main-build/Mutato.Cli.dll" \
  scripts/corpus-ab/run.sh capture ~/repos/shouldly /tmp/ctl-sh -- <mutato args>
scripts/corpus-ab/run.sh control ~/repos/shouldly /tmp/new-sh /tmp/ctl-sh -- <mutato args>
```

Everything after `--` is passed to every run unchanged. The harness adds `--plain`,
`--baseline-only` (run A), the flags (run B) and the report paths. Don't pass
`--shared-output`, on the command line or in the target's config: the harness reads each
run's catalog from the target's `obj/mutato/`, and stops if a run resolved shared output.
Before every run it deletes the clone's persisted `obj/mutato/mutants.json` files. That
forces one re-instrumentation per run, and it means exactly one catalog exists afterwards:
the one this run wrote. More than one is an error rather than a guess.

What lands in the output directory:

| mode | files |
|---|---|
| `flag` | `A.catalog.json`, `A.log`, `B.catalog.json`, `B.report.json`, `B.report.html`, `B.log`, `survivors.tsv`, `analysis.txt` |
| `capture` / `control` | `catalog.json`, `report.json`, `report.html`, `capture.log` or `control.log`, plus `analysis.txt` for `control` |

`run.sh flag` exits 1 when the revert check fails. You can re-run `analyse.py` against
saved files without re-running mutato. `analyse.py flag -h` and `analyse.py diff -h` list
the knobs: `--sample N` and `--seed` for the survivor sample, `--list N` for diff listings.

## Reading `flag` output

A mutant counts as **new** when nothing in A matches its identity: file, span, category,
symbol and replacement. So a flag that adds a whole category (`AssignmentRemoval`) and a
flag that extends an existing one (new Linq or Bitwise swaps) are measured the same way.
You never have to tell the harness which category is new.

**1. Revert check.** This compares per-file counts of every category A already had, A
against B. `PASS: per-file counts identical` is the result you want. If any cell shows
**lost > 0**, the check FAILS: mutants the flag made disappear. That is the #357 hazard.
An invalid new mutant makes the backstop revert its whole file, so the score barely moves
but the file's mutants are gone. Read `B.log` for the revert, and fix the operator before
reading anything else. A cell with lost 0 and gained > 0 still passes: the flag extends
that category, and those mutants are in the new set.

**2. Survival of covered.** Survivors are counted as a share of COVERED mutants (Killed,
Survived or Timeout), all from
run B. The new set sits next to the shipped set (B minus new), then is broken down by
category, by symbol (operators label their sub-kinds there, e.g.
`remove ctor property assignment`) and by file. The disposition rule (#407) wants the new
set's rate not materially above the shipped set's. A high rate on one symbol, or one file
dominating, is the thread to pull in section 3.

**3. Survivors.** This is a seeded random sample of the new set's survivors, with id,
symbol, `Type.Method`, `file:line`, the source line and its replacement. `survivors.tsv`
lists all of them. Read this section for **composition**: is each survivor a genuine test
gap or an idiom nobody should assert? #361 shows that composition can fail an operator
even when the rate passes.

Each operator's numbers go into its evidence doc, `docs/wayfinder/<ROW>.md`.

## Reading `control` output

**1. Per-file, per-category counts.** Only the cells that changed are listed, with
`lost`/`gained` mutants that have no partner on the other side, followed by the totals for
each category that changed. For a carve-out change, every row should be attributable to a
carved context.

**2. Survival of covered.** Rates for the whole control and run, and for the removed
mutants (statuses from the control) and added mutants (statuses from the run). This needs
a report on that side, which `capture` always saves.

**3. Removed / added listings.** These are grouped by category, survivors first. They are
the list an evidence doc cites ("the removed survivors by context"). Pass `--list 0` to
`analyse.py diff` to see every mutant.

## Validated against E41

On 2026-10-02 the harness re-ran `--assignment-removal` on FusionCache @ `cfe6339` with E41's
arguments (`--test-class FusionCacheTests.DependencyInjectionTests --host mtp`). It reproduced
E41's [`results/fc.txt`](../../experiments/E41_AssignmentRemoval/results/fc.txt): A=2525,
B=3183, 658 new, per-file counts identical, and the new set at 348 covered / 233 survived
(67.0%) exactly. The shipped set's own rate moved (531 covered / 337 survived against E41's
531 / 385) because the engine has changed since 2026-09-03. A `capture` → `control` pass with
one CLI build on the same target diffed to "identical".

Tests for the analysis: `python3 -m unittest scripts/corpus-ab/test_analyse.py`.
