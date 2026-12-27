---
title: Migrating from Stryker.NET
description: Import stryker-config.json with mutato init, understand key and conditional-forcing differences, and carry over // Stryker disable comments.
---

If your repository already runs Stryker.NET, you can carry its configuration and
disable comments straight over to Mutato. For a higher-level architectural
comparison between the two tools, see [Mutato vs Stryker.NET](/vs-stryker/).

## Importing `stryker-config.json` with `mutato init`

When `mutato init` creates `.mutato/config.json`, it looks for an existing
Stryker.NET configuration file in Stryker's own precedence order
(`stryker-config.json`, then `.yml`, then `.yaml`) — first in the current
directory, then in the test project's folder and upwards towards the root.

- **On an interactive terminal**, `mutato init` previews what will and will not
  carry over and asks before importing.
- **Non-interactively** (piped output, CI or `--plain`), `mutato init` skips the
  import unless you pass `--from-stryker`. An imported `since` narrows every
  subsequent run to a diff and `thresholds.break` gates the exit code, so a
  script should opt in explicitly rather than inheriting them silently.

Either way, `mutato init` prints what it found and what it did.

| Flag | Effect |
| --- | --- |
| `--from-stryker [path]` | Import without asking. With no path, uses the file Stryker itself would find; with a path, reads that file. |
| `--no-stryker` | Ignore any Stryker config: do not prompt and do not import. |

`--from-stryker` and `--no-stryker` cannot be combined.

:::note[YAML configs and existing `.mutato/config.json`]
Stryker YAML files (`stryker-config.yml` / `.yaml`) are detected and reported,
but not parsed — copy their settings into `.mutato/config.json` by hand.
`mutato init` never overwrites an existing `.mutato/config.json`, so importing
only happens on the run that creates it.
:::

## Config key mapping

`mutato init` translates every key that maps faithfully and lists every key it
leaves behind with the reason.

| Stryker key | In Mutato |
| --- | --- |
| `thresholds.high`, `thresholds.break` | `thresholds.high`, `thresholds.break`. |
| `thresholds.low` | Not imported: Mutato thresholds have only `high` and `break`. |
| `since` (enabled — an object without `enabled: false`) | `since` = `since.target` (Stryker's default is `master`). Note that Mutato diffs the working tree against `merge-base(<target>, HEAD)` and mutates changed **lines**; Stryker diffs against the target's tree and mutates changed files. |
| `since.ignore-changes-in` | Not imported (no equivalent). |
| `concurrency` | `workers`. |
| `configuration` | `configuration`. If written as `Config\|Platform` (such as `Release\|AnyCPU`), the configuration name is kept; any platform other than `AnyCPU` is noted as not imported, because Mutato builds the project's default platform. |
| `target-framework` | `target-framework`. |
| `mutate` | `files`, where the glob matches the same files: a leading `**/` is kept as-is, a project-relative path is rooted at the target project's folder, and match-everything (`**/*`) needs no key. `!` exclusions map to `exclude-files` by the same rules. `{start..end}` spans and mid-path `**` globs are listed as not imported. If any include pattern cannot be mapped, no includes are imported (a partial list would mutate less than Stryker did); an unmappable exclusion is omitted on its own. |
| `test-projects` | `test-projects`, preserving order, with each path rebased from the Stryker config's folder. An explicit `--test-project` passed to `mutato init` wins. |
| `project` | Checked against the discovered project pair (and used to settle an ambiguous discovery, along with `test-projects`); explicit flags or discovery win any disagreement, and `init` says so. |
| `solution` | Not imported: Mutato builds the target/test project pair, not the solution. |
| `additional-timeout`, `timeout-ratio` | Not imported: Stryker's slack on top of baseline time is not Mutato's per-mutant ceiling (`timeout`). |
| `ignore-methods` | `ignore-methods`, verbatim — the glob syntax is the same (`*Exception.ctor`, `MyLib.*.Throw*`). |
| `ignore-mutations` | `exclude-operators`: each Stryker mutator maps to the Mutato operators making the same kind of change (see the table below). An operator shared by two Stryker mutators — `pattern` (`Equality`, `Logical`), `forced-conditional` (`Boolean`, `Conditional`) or `null-handling` (`Assignment`, `NullCoalescing`) — is excluded only when *both* are ignored; with only one ignored, `init` reports a partial import. Finer entries such as `linq.Sum` and mutators with no Mutato counterpart are listed as not imported. |
| `test-case-filter` | Not imported: Mutato has no VSTest filter expressions. Use `exclude-test-categories`, `exclude-tests`, `exclude-test-classes` or `test-classes`. See [Scoping runs and selecting tests](/docs/scoping/). |
| `mutation-level`, `reporters`, `report-file-name`, `dashboard-*`, `project-info`, `baseline`, `coverage-analysis`, `test-runner`, `break-on-initial-test-failure`, … | Not imported (no equivalent or handled differently — for example, Mutato always runs per-test coverage and always stops on a red baseline). |

## Conditional-forcing differences (`--bare-if-conditions`)

Stryker.NET negates every `if` and `while` condition by default. Mutato covers
most of those sites through dedicated operators instead: comparisons, `!x`,
patterns and `&&`/`||` conditions each get their own mutants.

Where a condition is a bare boolean expression (`if (got)`,
`if (task.IsCompleted)`), Mutato forces it to `true` and to `false`:

- **On by default**: ternary conditions and `if`/`else` statements over a bare
  boolean.
- **Opt-in for else-less `if`**: an `if` with no `else` over a bare boolean is
  off by default, because its survivors are frequently cancellation checks or
  logging guards that tests rarely observe. To match Stryker's negate-condition
  coverage on else-less `if` statements, enable `--bare-if-conditions` (or add
  `"bare-if-conditions"` to `"operators"` in `.mutato/config.json`).
- **Opt-in for `while` and all other conditions**: a bare-boolean `while`
  condition is forced (to `false` only) under `--force-conditionals`
  (`"operators": ["force-conditionals"]`). That flag also turns on
  `--bare-if-conditions` and forces comparison, negation, pattern and compound
  conditions as well.

See [Mutation operators](/docs/operators/) for the full operator list.

## `// Stryker disable` comments

You do not need to rewrite existing `// Stryker disable` (or
`/* Stryker disable */`) comments to adopt Mutato. Mutato reads them using
Stryker.NET 5.2's own rules, keeps the same mutants out of the score, lists them
as `Ignored` in reports, and counts them during `mutato init`.

Because Stryker's comment grammar differs from Mutato's
[`// mutation disable`](/docs/excluding-code/) grammar, Mutato honours Stryker's
rules verbatim whenever a comment starts with `Stryker`:

- **Leading and trailing trivia**: a comment applies to the code that *follows*
  it — including trailing trivia at the end of a line, which covers the line
  below.
- **`once`**: applies only to the single statement or node immediately after the
  comment.
- **Block and member scope**: without `once`, a region stays active until a
  `// Stryker restore` or the end of the enclosing block, member, accessor,
  local function, anonymous function or constructor initialiser.
- **Replace, not add**: each `// Stryker disable` replaces what an earlier
  `disable` had active, rather than adding to it. `// Stryker restore` removes
  its listed mutators from the active set.
- **Unknown-name warnings**: a comment naming an unrecognised Stryker mutator,
  listing no mutator, failing to parse, or leaving no mutant out produces a
  build warning. Any valid mutator names on the same comment still apply.

### Stryker mutator to Mutato operator mapping

| Stryker mutator | Mutato operators |
| --- | --- |
| `Statement`, `Block` | `block-removal`, `call-removal`, `assignment-removal`, `guard-removal` |
| `Equality` | `equality`, `comparison`, and `pattern` mutants that do not swap `and` / `or` |
| `Logical` | `logical`, and `pattern` mutants that swap `and` / `or` |
| `Linq` | `linq`, `linq-unwrap` |
| `Boolean` | `boolean`, and `forced-conditional` mutants on an `if` or `while` condition that Stryker negates (excluding `!x`, `==`, `!=` and bare `is` patterns, which Stryker leaves to other mutators) |
| `Conditional` | `forced-conditional` mutants on a ternary condition |
| `NullCoalescing` | `null-handling` mutants that drop a side of `??` (opt-in via `--null-handling`) |
| `Assignment` | `assignment`, and `null-handling` mutants that turn `??=` into `=` |
| `Arithmetic`, `Unary`, `Update`, `String`, `Bitwise`, `Math`, `StringMethod` | The Mutato operator of the same name |
| `Checked`, `Initializer`, `Regex`, `CollectionExpression` | None: Mutato makes no such mutants |

A mutant with no Stryker counterpart — such as a forced `for` condition or a
removed `?.` — is covered only by `all`.

### Rewriting to `// mutation disable`

If you later convert comments from `// Stryker disable` to
`// mutation disable`:

1. Move any end-of-line comment onto the end of the statement it is meant to
   cover (in Mutato's grammar, a trailing comment covers the statement ending on
   that line, not the line below).
2. Replace Stryker mutator names with Mutato's operator names (or omit them to
   disable all operators).
3. Remember that nested `// mutation disable` lines add to the disabled set
   rather than replacing it.

See [Excluding code](/docs/excluding-code/) for the complete `// mutation`
reference.
