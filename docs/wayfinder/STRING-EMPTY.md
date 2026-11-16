# `string.Empty` in the String operator: measured

Ticket: [#528](https://github.com/StuDevLabs/mutato/issues/528). Date: 2026-11-16. Harness:
`scripts/corpus-ab` in flag mode. Raw output, the frequency counter and the run scripts are in
[`experiments/E528_StringEmpty`](../../experiments/E528_StringEmpty). Measured from `7741251`,
the commit with `--string-empty`, and frozen as `~/.cache/corpus-ab/cli-774125155b30`.

## Verdict

**Default-on, no flag.** String now mutates `string.Empty` (and `String.Empty`,
`System.String.Empty`: anything that binds to the field) to `"Mutato mutato mutato!"`, the marker
it has always given `""`.

| Row | Category | Disposition | Pooled survival of covered | Same runs' shipped set |
|---|---|---|---:|---:|
| `string.Empty` → `"Mutato mutato mutato!"` | `String` (symbol `string.Empty -> "Mutato mutato mutato!"`) | **default-on** | **18.6%** (11 / 59) | 17.7% (1066 / 6015) |

On all five targets the per-file counts of every shipped category are identical with the flag off
and on. Ten of the eleven survivors are genuine gaps.

## The question nobody had decided

The Stryker gap table (#58, row 12) marked `string.Empty`→`"Stryker was here!"` ❌ with *"Member
access, not a literal node — not mutated."* That explains why the code missed it. It is not a
disposition, and the roadmap synthesis (#60) never gave the candidate a row. The miss made the
String operator's result depend on spelling. `return "";` got `""`→marker, and `return
string.Empty;` got nothing. The Return-value family (`RETURN-VALUES.md`) refuses both as already
the default, which is right for a `return ""` mutant. It left the field spelling with no mutant
at all.

The ticket's evidence was the 2026-11-15 Stryker-vs-mutato benchmark on Dekaf @ `14e23ce3f`
(protocol reader/writer, `~/realworld/bench-1115`). Stryker made five `string.Empty` mutants that
mutato did not: one killed (`KafkaProtocolReader.cs:593`) and four with no coverage (`:614`,
`:624`, `:649`, `:692`). Two of those four are `return string.Empty;` branches that no test
reaches. Mutato's default run reported nothing on them.

## Frequency

`experiments/E528_StringEmpty/count.sh` re-runs #354's corpus: the same 38 projects and the same
file selection as `E38_SiteHistogram`, at each repo's HEAD on 2026-11-16 (SHAs in
`results/shas.txt`). It covers 9,533 files and 1,286,440 lines. The count is syntax-only, and
`results/summary.txt` has it per target.

| | sites | per kLOC (pooled) | per kLOC (median target) |
|---|---:|---:|---:|
| non-empty string literals (`"x"` → `""`) | 37,446 | 29.11 | 20.61 |
| `""` literals (`""` → marker) | 485 | 0.38 | 0.19 |
| `string.Empty` / `String.Empty` | **760** | **0.59** | **0.24** |

- **`string.Empty` is the dominant spelling of the empty string.** It outnumbers `""` 760 to 485,
  in 28 of 38 targets it appears at least once, and in 16 it is the more common spelling. 117 of
  the 485 `""` sites sit in constant contexts (`const`, attribute arguments, case labels, parameter
  defaults), where String refuses them. So String's `""` row today reaches 368 sites, and
  `string.Empty` adds 760.
- **Absolutely, it is rare.** It adds about 2% to String's site count. Against #354's absolute bar
  (S1, initializer members, was shelved at 0.79/kLOC) a *new* operator at 0.24/kLOC would be
  `not-yet` on frequency. That bar exists to stop rare operators from earning their maintenance.
  This row costs one visitor in an existing operator, with no new category, table or flag, and it
  completes a row that already ships. The frequency that matters here is the share of String's
  own empty-string sites it was missing: two thirds.

Contexts (each site classified by its nearest non-parenthesis parent):

| context | `""` | % | `string.Empty` | % |
|---|---:|---:|---:|---:|
| constant context | 117 | 24.1 | 0 | 0.0 |
| `x ?? string.Empty` (coalesce default) | 59 | 12.2 | 291 | 38.3 |
| argument (not carved) | 86 | 17.7 | 132 | 17.4 |
| arm of `?:` | 91 | 18.8 | 101 | 13.3 |
| initialiser (local, field, property, object-initializer member) | 39 | 8.0 | 90 | 11.8 |
| `return` / expression body | 45 | 9.3 | 64 | 8.4 |
| assignment | 15 | 3.1 | 63 | 8.3 |
| switch arm, comparison, `Equals`, concat, element, other | 33 | 6.8 | 19 | 2.5 |
| carve-out (exception / log / `Debug` / `Trace` / `ThrowIf*` argument) | 0 | 0 | 0 | 0 |

`string.Empty` is mostly a fallback value: a null default, the other arm of a ternary, an initial
value. 49 of its 132 argument sites are `Replace(x, string.Empty)`, a deletion. None of either
spelling is a message argument, which is unsurprising for an empty string.

## What was built

`SchemataRewriter.VisitMemberAccessExpression` (`src/Mutato.CscWrapper/Support.cs`). A member
access whose symbol is `System.String.Empty` becomes `(Sel(id)==id ? "Mutato mutato mutato!" :
string.Empty)`, in category `String`. That is the same category and marker as `""`, and the
symbol names the spelling (`String.Empty -> "Mutato mutato mutato!"`).

- **The same carve-outs as a literal**: `CarveOuts.IsCarvedArgument` (exception constructors, log
  calls, `Debug` / `Trace`, invariants) and `ExprMutable` (type filter, constant contexts,
  expression trees).
- **Constant contexts simplify.** `string.Empty` is a static readonly field, not a `const`, so it
  can't appear in a `const`, an attribute argument, a case label, a pattern or a parameter
  default. G1's usual hazard list mostly falls away.
- **New refusals**, for shapes a literal never meets (each compiled in `StringEmptyTests` and
  `HostileShapesTests`, and each failing without its refusal):
  - `nameof(string.Empty)` and `nameof(string.Empty.Length)`: CS8081 / CS8082.
  - a `ref` / `in` slot (`ref string.Empty`, `M(in string.Empty)`, `ref readonly var r = ref
    string.Empty`): the ternary is a value, not a variable (CS8156).
- **Other types' `Empty`** (`Guid.Empty`, `EventArgs.Empty`, a user type's) is not this value and
  is not touched. A bare `Empty` under `using static System.String;` is not matched either. The
  corpus has no such import.
- **Data tables.** `IsDataEntry` now accepts `string.Empty`, so a large static table holding it
  collapses into the A3 HOM as a table of `""` would. Without that, one `string.Empty` element
  would push the whole table back to per-element mutants. No corpus table changed: the three
  `string.Empty` elements in the 38 targets are in dictionary initializers or below the threshold.
- **Equivalence shapes, as for `""`.** `x == string.Empty` becomes `x == "Mutato mutato
  mutato!"`, which `x == ""` already does. It survives only where no test passes an empty string,
  and that is a gap. `s.Equals(string.Empty)`, `Replace(x, string.Empty)` and `string.Join` behave
  the same way. Return's `return ""` mutant still refuses `return string.Empty;`, and String now
  gives that statement the marker.
- **F#** (`src/Mutato.FscWrapper/RewriteCore.fs`) is not mirrored. Its String row skips `""`
  instead of giving it a marker, so skipping `String.Empty` too keeps the two spellings consistent
  there. The difference from C# is listed at the row and in the M5 comment.

## Targets

| Target | Role | SHA | `string.Empty` density |
|---|---|---|---|
| Cake.Core | named | `329e25375` | the densest `ok` row (35 sites at HEAD) |
| Shouldly | named | `ff69151de` | message generators, where the text is asserted |
| OpenTelemetry.Api | named | `454041748` | header parsing with out-parameter defaults |
| Dekaf (protocol reader/writer) | named | `14e23ce3f` | the benchmark that raised the ticket; new `targets.tsv` row |
| Html2Markdown | **held out** | `b9f7c5070` | ran only after the named batch settled the refusals |

## Results

| Target | A | B | New | Revert check | Shipped surv / cov | New surv / cov |
|---|---:|---:|---:|---|---:|---:|
| Cake.Core | 3057 | 3093 | 36 | PASS | 387 / 2423 (16.0%) | 7 / 20 |
| Shouldly | 2523 | 2538 | 15 | PASS | 393 / 1996 (19.7%) | 0 / 12 |
| OpenTelemetry.Api | 979 | 992 | 13 | PASS | 173 / 769 (22.5%) | 4 / 7 |
| Dekaf | 719 | 724 | 5 | PASS | 95 / 477 (19.9%) | 0 / 1 |
| Html2Markdown (held out) | 360 | 380 | 20 | PASS | 18 / 350 (5.1%) | 0 / 19 |
| **Pooled** | | | **89** | | **1066 / 6015 (17.7%)** | **11 / 59 (18.6%)** |

Beside String's own literal rows on the same runs (`results/ab/strings.txt`): `"x"` → `""` survives
at 146 / 732 (19.9%), and `""` → marker at 1 / 6 (Shouldly's are the only ones these targets
hold).

**Dekaf reproduces Stryker exactly**: the same five sites, with `:593` killed and the other four
reported NoCoverage. The two untested `return string.Empty;` branches are now on the report.

**The named targets alone run high.** Cake.Core and OpenTelemetry.Api together are 11 / 27
against their shipped sets' 17.5%, and the four named targets pooled are 11 / 40 (27.5%) against
18.5%. Html2Markdown, held out, killed 19 of 19, so the pooled verdict leans on it. Cake.Core's
rate comes from one file: `CakeReport.cs` holds 4 of its 7 survivors. The sample is small (59
covered), and the per-target rates spread from 0% to 57%. A wider sample could move the pooled
figure either way. The composition below is the steadier evidence.

The first named batch lost Dekaf to a harness bug. `run.sh` looked only for
`obj/mutato/mutants.json`, and a Release run writes `mutants.Release.json` (#389). The bug is fixed
in `run.sh`, and Dekaf was re-run alone from the same frozen CLI (`run.sh dekaf`).

## Composition: 11 survivors, 10 genuine

| # | Target | Site | Reading |
|---|---|---|---|
| 216, 218, 221, 223 | Cake.Core | `CakeReport.Add/AddFailed/AddDelegated`: `Add(task, string.Empty, …)`, the `SkippedMessage` of a task that was not skipped | genuine: the report printer adds a skip-reason column when any entry's message is non-empty, and no test asserts that a non-skipped entry has none |
| 134 | Cake.Core | `CakeEngine.SkipTask`: `var skippedMessage = string.Empty;`, kept when the skipping criterion has no message | genuine: no test skips a task through a criterion without a message and reads the report |
| 549 | Cake.Core | `AnsiConsoleRenderer`: `{ DefaultConsoleColor, string.Empty }`, the ANSI code for the default colour | genuine: no test renders default-coloured text and asserts its escape codes |
| 973 | Cake.Core | `StringExtensions.NormalizeLineEndings`: `value.Replace("\r", string.Empty)` | genuine: no test feeds a `\r` to the normaliser |
| 452, 493 | OpenTelemetry.Api | `TraceContextPropagator`: `tracestateResult = string.Empty;` before the null / empty early `return true` | genuine: the out value is the result on that path, and no test asserts it for a null or empty tracestate |
| 658 | OpenTelemetry.Api | `TraceStateUtils.GetString`: `if (traceState == null) return string.Empty;` | genuine: one of the ticket's untested fallback branches |
| 610 | OpenTelemetry.Api | `TryGetSingleValue`: `value = string.Empty;` before `return false` | **equivalent in practice**: an out-parameter default on a failure path, which callers ignore when the call returns false |

The only equivalent is the out-parameter-on-failure idiom, and `""` has the same one. Everything
else is the fallback path the row exists to reach: the null input, the absent message, the default
entry.

## Disposition by the rubric

- **G1 ✅.** Both arms of the ternary are `string`. The shapes where a value can't replace the field
  (`nameof`, `ref`/`in`) are refused and compiled, and constant contexts can't hold it.
- **G2 ✅.** Every mutant changes a string value. The one context where nobody reads that value
  (message arguments) is carved, as it is for literals.
- **Frequency.** On #354's absolute bar it would be `not-yet`, but this row completes a shipped one
  rather than adding a new operator. Within the empty-string row it covers two thirds of the sites.
  See [Frequency](#frequency).
- **V ✅.** A kill proves a test pinned the fallback value: the null input, the missing message, or
  the deletion in a `Replace`.
- **N ✅.** Pooled 18.6% against the shipped set's 17.7% on the same runs, with 10 of 11 survivors
  genuine. #407's rule (identical per-file counts, a rate not materially above the shipped set's,
  and a genuine composition) passes on all three.
- **C ✅.** One visitor in the existing operator, with no category, flag or table of its own.

**Is a separate gate warranted?** No. #419's Math pairs stayed opt-in on rate at 32.3% against
19.9%, though their survivors were genuine, and that precedent would gate this row had the
pooled rate looked like the named-target rate. It did not. The case for default-on is not only
the rate: `""` → marker has shipped default-on since String did. A gate on its field spelling
would keep scoring the same code differently by spelling, the defect `adding-an-operator.md`
names under "equivalent spellings". The gate was used to measure the row and is removed.

## Reproducing

```bash
experiments/E528_StringEmpty/clone.sh            # the #354 corpus, into ~/.cache/string-empty/corpus
experiments/E528_StringEmpty/count.sh            # frequency: results/summary.txt, results/sites/
# From a checkout at db01e59 or later (the harness's Release-catalog fix). run.sh builds the
# CLI from --at 7741251, the gated commit, so the flag exists whatever is checked out.
experiments/E528_StringEmpty/run.sh named         # cake, shouldly, otel-api, dekaf
experiments/E528_StringEmpty/run.sh heldout       # h2m
python3 experiments/E528_StringEmpty/strings.py ~/.cache/corpus-ab/e528 cake shouldly otel-api dekaf
```
