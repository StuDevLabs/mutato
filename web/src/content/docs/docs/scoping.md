---
title: Scoping runs and selecting tests
description: Narrow mutation runs with --filter, --files, and --since, score multiple projects and test suites together, and choose which test classes decide verdicts.
---

A mutation run does not have to score an entire repository. You can narrow the
code under mutation with **selectors** (`--filter` and `--files`) and a git diff
(`--since`), score several projects and test suites in one pass, and control
which test classes are allowed to decide verdicts.

Scopes **intersect**. Passing `--since main --files "Parser.cs:120-180"` mutates
only the changed lines that also fall inside lines 120–180 of `Parser.cs`.
Detached-run survivor queries accept the same file and line-range syntax:

```bash
mutato survivors --files "Parser.cs:120-180"
```

## Scoping by namespace, type or member (`--filter`)

`--filter` (config key `filter`) takes a comma-separated list of namespaces,
types or members by full name. Matching is case-insensitive.

- A namespace (`MyLib.Parsing`) selects every type in that namespace.
- A type (`MyLib.Parsing.Lexer`) selects that type and any types nested inside
  it.
- A member (`MyLib.Parsing.Lexer.Next`) selects every overload of that member,
  together with any lambdas and local functions written inside it.

To target specific members in C#, append the member name to the type's full
name:

| Selector | Selects |
| --- | --- |
| `MyLib.Lexer.Next(string, int)` | One overload, by parameter type (keyword, simple name or full name) |
| `M:MyLib.Lexer.Next(System.String)` | One overload, by its XML documentation ID |
| `MyLib.Lexer.Position`, `MyLib.Lexer.get_Position` | The property: its accessors and initialiser |
| `MyLib.Lexer..ctor`, `MyLib.Lexer.ctor` | Instance constructors (`.cctor` or `cctor` for the static constructor) |
| `MyLib.Lexer.this[]` | The indexer |
| `MyLib.Span.op_Addition`, `MyLib.Span.operator +`, `MyLib.Span.+` | The `+` operator |
| `MyLib.Lexer.System.IDisposable.Dispose` | Explicit interface implementation of `IDisposable.Dispose` |
| `MyLib.Lexer.Sort<T>`, ``MyLib.Lexer.Sort`1`` | Generic overloads with one type parameter |

`mutato survivors`, `mutato mutant`, `results.json` and the MCP server print
each mutant's `member` in this form — and, for C#, its `signature`
(documentation ID) as well. Either value pastes directly back into `--filter`,
with `signature` pinning a single overload.

:::note[F# member selectors]
In F#, a member is named by its binding alone (for example,
`MyLib.Parse.token`). F# selectors do not take parameter types, and code inside
a class's `let` binding belongs to that `let`. See [F# support](/docs/fsharp/).
:::

## Scoping by file and line range (`--files`)

`--files` (config key `files`, a JSON array) takes source-file globs, repeatable
or comma-separated on the command line:

```bash
mutato --files "Window*.cs,**/Retry/*.cs"
mutato --files "src/Parser.cs:120-180" --files "src/Lexer.cs:57"
```

Append `:LINE` or `:START-END` to a glob to keep only mutants whose source span
overlaps those lines in every matched file. Only a trailing `:LINE` or
`:START-END` is parsed as a line range, using standard 1-based line numbers (the
same numbers shown by your editor, the compiler or `grep -n`).

`--exclude-files` (config key `exclude-files`) uses the same glob syntax, but it
is **not** a scope:

- Passing `--files` on the command line leaves `exclude-files` from
  `.mutato/config.json` in force.
- An excluded file is never mutated, even if `--files` or `--include-generated`
  would otherwise include it.
- A [detached run](/docs/agents/) whose config sets only `exclude-files` still
  defaults to mutating the branch's changes rather than the whole repository.

See [Excluding code](/docs/excluding-code/) for all exclusion mechanisms.

## Scoping to git changes (`--since` and `--since auto`)

`--since <ref>` (config key `since`) mutates only the lines changed since your
branch diverged from `<ref>`, **including uncommitted working-tree edits**.
`<ref>` can be any branch, tag, or commit hash (full or abbreviated to 4 or more
hex digits, with optional `~N` or `^N` suffixes).

Mutato uses merge-base semantics — the working tree is compared against
`merge-base(<ref>, HEAD)`, matching what a pull request diff shows.

`--since auto` picks the comparison base for you:

- **Locally**: the repository's default branch (`origin/HEAD`, falling back to
  `origin/main`, `origin/master`, `main` or `master`).
- **In GitHub Actions**: the pull request's or merge queue's base commit (or the
  whole scope on non-PR events such as `push`). See
  [What `--since auto` compares with](/docs/ci/#what---since-auto-compares-with)
  for exact `fetch-depth` requirements and event rules.

If you have a git branch literally named `auto`, pass `refs/heads/auto`.

### How diff scores are reported

A `--since` run scores the changed lines, not the whole project. The terminal
summary, HTML report, JSON report (`config.diff`), and GitHub summary all label
the run with the comparison ref and merge-base commit:

```text
Changed lines only, since origin/main (1a2b3c4d)
```

If the diff contains no mutable code, Mutato reports that there is nothing to
mutate instead of printing a score, and exits `0`. When a break threshold is
configured (`--threshold-break` or `thresholds.break`), a `--since` run is
excused one undetected mutant so a single equivalent mutant does not fail a
small diff — see [The break on a diff](/docs/cli-reference/#the-break-on-a-diff).

## Unmatched selectors vs empty scopes

Mutato checks every `--filter` and `--files` entry before running the baseline.
**An entry that matches nothing stops the run with exit `1`** and suggests the
nearest declared names:

```text
mutato: --filter entry 'MyLib.Parsing.Lexer.Nxet' names no type, namespace or member in MyLib. Did you mean MyLib.Parsing.Lexer.Next?
```

- Each entry is validated on its own, so a valid entry cannot hide a typo in
  another.
- Validation runs against the code declared by the target projects *before*
  `--since` or another scope narrows it.
- A `--files` glob that matches no source file — or a line range whose start
  line is past the end of every matched file — is an error.
- A stale `filter` or `files` entry left in `.mutato/config.json` after a rename
  stops every run until it is updated or removed.

By contrast, an entry that names real code with no mutants left to run is an
**empty scope**, not an error: a line range over comments, a declaration-only
type, a member with no mutable expressions, or real code untouched by `--since`.
In that case Mutato reports what matched and exits `0`.

Because `--exclude-files` is an exclusion rather than a selector, an exclusion
glob that matches no files is allowed.

## Multiple projects and test projects

`projects` and `test-projects` in `.mutato/config.json` both take JSON arrays,
and `--project` and `--test-project` can be repeated on the command line (a CLI
flag replaces the config's list):

```json
{
  "projects": ["src/Lib/Lib.csproj", "src/Lib.Extras/Lib.Extras.csproj"],
  "test-projects": [
    "test/Lib.Tests/Lib.Tests.csproj",
    "test/Lib.Integration.Tests/Lib.Integration.Tests.csproj"
  ]
}
```

Mutato wires targets and test projects automatically from the project reference
graph:

- **Automatic matching**: each test project tests every target project it
  references, directly or transitively. Every target project must be referenced
  by at least one test project, and every test project must reference at least
  one target project, or the run stops before building.
- **Build once**: each test project builds once, and a target referenced by
  several test projects compiles once.
- **Baseline all suites first**: every test project runs unmutated before any
  mutant is scored, and every suite must be green.
- **Sequential scoring**: test projects run in the order listed, skipping any
  mutant an earlier test project already killed. Put your fastest unit-test
  project first. A mutant is killed if any suite kills it, and survived only if
  every covering suite lets it pass.
- **Combined score**: the run produces one mutation score across all targets,
  gated by `thresholds.break`. The summary prints a breakdown per target and per
  test project beneath it, and reports prefix covering and killing test names
  with their test project name.

### Auto-discovery when `test-projects` is omitted

When you give `projects` without `test-projects`, Mutato searches the git
checkout containing the first target project (or the current working directory
outside git) and selects every test project that references one of those targets
and either matches its name (`Lib.Tests` for `Lib`) or references it directly.
A test project named for a base target that other targets depend on runs first.
If a test project lives outside that checkout, list `test-projects` explicitly.

### Target framework alignment

A run scores a single build of each target project. If two test projects load
the same target project built for different target frameworks, Mutato refuses
the run rather than mixing results. Make their target frameworks agree, pass a
`--target-framework` they all target, or run them separately.

## Selecting and excluding tests (`--test-class` / `--exclude-test-class`)

By default, every test in each test project can cover and kill mutants. To focus
on specific test classes or keep slow and flaky ones out, filter by test class:

```bash
mutato --exclude-test-class '*EndToEnd*'
mutato --test-class 'MyLib.Tests.*' --exclude-test-class SlowTests,FlakyTests
```

Or persist exclusions in `.mutato/config.json`:

```json
{
  "exclude-test-classes": ["*EndToEnd*", "MyLib.Tests.Integration.*"]
}
```

To leave out less than a class, name [single tests](#single-tests---exclude-test)
or [categories](#categories---exclude-test-category).

### Pattern syntax and precedence

- Pass patterns as comma-separated values or repeated flags (`test-classes` and
  `exclude-test-classes` JSON arrays in config).
- `*` matches any sequence of characters.
- A full name (`MyLib.Tests.ParserTests`) matches that class.
- A pattern without a dot (`ParserTests`, `*EndToEnd*`) also matches a class's
  bare name in any namespace.
- Nested classes match either `Outer+Inner` or `Outer.Inner`.
- **Matching is case-sensitive.**
- A test class runs if it matches at least one `--test-class` pattern (or none
  are set) and matches **no** `--exclude-test-class` pattern. Exclusions always
  win, and because the two keys are separate, passing `--test-class` on the
  command line still honours `exclude-test-classes` from your config.

### Single tests (`--exclude-test`)

`--exclude-test` leaves out one test of a class and keeps the rest:

```bash
mutato --exclude-test ParserTests.Reads_a_huge_file
mutato --exclude-test 'MyLib.Tests.ParserTests.Reads_a_huge_file,DownloadTests.*_live'
```

In config, use `"exclude-tests": ["ParserTests.Reads_a_huge_file"]`.

- Name the test by its class and method, with or without the namespace. A pattern
  without a dot matches the method's name in any class.
- `*` matches any sequence of characters, and matching is case-sensitive.
- A parameterized test is left out whole: you can't name one of its rows.
- An inherited test is named by the class that runs it, not by the base class.
- A pattern that matches no test is named in a warning at the start of the run.

When the baseline fails and Mutato can name every failing test (up to ten), it
prints the `--exclude-test` flag for them, ready to paste. It never leaves a test
out by itself.

### Categories (`--exclude-test-category`)

If your tests already carry categories, leave them out by category:

```bash
mutato --exclude-test-category Slow,Integration
```

In config, use `"exclude-test-categories": ["Slow", "Integration"]`.

| Framework | `Slow` leaves out | `Kind=Network` leaves out |
| --- | --- | --- |
| xUnit | `[Trait("Category", "Slow")]` | `[Trait("Kind", "Network")]` |
| NUnit | `[Category("Slow")]` | `[Property("Kind", "Network")]` |
| MSTest | `[TestCategory("Slow")]` | `[TestProperty("Kind", "Network")]` |
| TUnit | `[Category("Slow")]` | `[Property("Kind", "Network")]` |

The test framework says which categories a test is in, so categories set on a class
or an assembly, inherited ones and your own category attributes all count.
Categories match regardless of case, and have no wildcards.

:::caution[A test you leave out can't kill a mutant]
Leave out tests that are slow, flaky or need something outside the process. If one
of them is the only test that checks some code, mutants in that code will survive
or be reported as not covered.
:::

:::note[TUnit]
TUnit's own filter names a method without its class. When `--exclude-test` leaves
out one test and keeps another with the same method name, the run stops and says
so. Leave out both, leave out the class, or rename one.
:::

### Host-agnostic matching, coverage and history

Mutato matches patterns itself rather than forwarding framework-specific
filter strings, so the same patterns work identically on every host (xUnit,
TUnit, NUnit, MSTest, MTP and VSTest). Where a runner requires command-line
filters (such as the MTP host or a cold one-shot run), Mutato passes the exact
resolved class and method names, and the categories.

- The selection applies to the coverage pass, every warm rerun, and every cold
  run: an excluded test never covers a mutant and never kills one.
- A selection that matches no tests stops the run before scoring.
- The active test selection is recorded in the
  [run history](/docs/performance-and-history/) (pattern order does not matter).
  With `--reuse`, rerunning with the same selection reuses steady verdicts,
  while changing the selection re-decides them.
