---
title: Configuration
description: The .mutato/config.json file, CLI flags, and the test hosts.
---

## `.mutato/config.json`

`mutato init` creates a `.mutato/` folder next to your solution holding the
config (`config.json`) and a `.gitignore` that keeps report output out of your
repo — reports land in `.mutato/reports/` by default. Config keys share the CLI
flag names, except that a key taking a list is plural (`projects` for
`--project`) and a few keys spell out what their value is (`json-report` for
`--json`); any CLI flag overrides the matching config value, and relative paths
resolve against the folder holding `.mutato/`.

```json
{
  "$schema": "https://mutato.dev/schema/v1/config.json",
  "projects": ["src/Polly.Core/Polly.Core.csproj"],
  "test-projects": ["test/Polly.Core.Tests/Polly.Core.Tests.csproj"],
  "filter": "Polly.Retry.RetryHelper",
  "workers": 4,
  "timeout": 10,
  "json-report": ".mutato/reports/report.json",
  "html-report": ".mutato/reports/report.html",
  "thresholds": { "high": 80, "break": 60 }
}
```

`filter` names the members, types or namespaces to mutate, `files` the source files, each
glob optionally narrowed to a line range (`"src/Parser.cs:120-180"`, see
[Scope a run](#scope-a-run)), and `timeout` is the per-mutant
timeout in seconds (at least 2). `thresholds` colour the score in the run summary, the
HTML report and the GitHub job summary: green at or above `high`, red below `break`,
and amber in between. With `break` alone, a score that clears it is green, and
when `break` is above `high` (say `--threshold-break` raises it), `high` counts
as `break`, so a score that fails the run is never green. `break`
also gates the exit code (see [Exit codes](#exit-codes) below;
`--threshold-break <n>` overrides it). Mutants with no covering test count as
survived in the mutation score (matching Stryker), and when more than 10% of
mutants have no covering test the summary names the files they are in. Unknown
keys print a warning rather than failing the run.

Where a key's name differs from its flag:

| Key | Flag |
| --- | --- |
| `projects` | `--project`, repeated |
| `test-projects` | `--test-project`, repeated |
| `test-classes` | `--test-class` |
| `exclude-test-classes` | `--exclude-test-class` |
| `test-assembly` | `--test-assembly` (or `--tests`) |
| `target-framework` | `--target-framework` (or `--tf`) |
| `msbuild-properties` | `--msbuild-property` (or `-p`), repeated `Name=Value` |
| `audit-percent` | `--audit-percent` (or `--audit`) |
| `json-report` | `--json` |
| `html-report` | `--html` |

A config that still uses one of these keys' old names (`project`,
`test-project`, `test-class`, `exclude-test-class`, `tests`, `tf`, `audit`,
`json`, `html`) is refused with the new name, rather than having the key
ignored.

A key that takes a list (`projects`, `test-projects`, `files`, `exclude-files`,
`test-classes`, `exclude-test-classes`, `operators`, `ignore-methods`,
`exclude-operators`) always takes a JSON array, even of one entry. On the command line, `--project` and
`--test-project` repeat, and `--files`, `--exclude-files`, `--test-class` and
`--exclude-test-class` take either repeats or a comma-separated list; `ignore-methods` and `exclude-operators` have
no flag, and the opt-in operators each have their own (below).

The opt-in mutation operators each have a flag (`--guard-removal`,
`--numeric-literals`, …; `mutato --help` lists them with what each does and
why it is off by default). In the config they are one list, by the same names:

```json
"operators": ["guard-removal", "call-removal"]
```

A flag turns its operator on whatever the config says, and a name the list
doesn't know prints a warning.

### Several projects and test projects

`projects` and `test-projects` each take an array, and `--project` and
`--test-project` can be given more than once (a flag replaces the config's
list). A test project tests every project under mutation that it references,
directly or through another project; nothing pairs them by hand. Every project
under mutation must be referenced by at least one test project, and every test
project must reference at least one of them, or the run stops before building.
Each test project is built once, and a project two of them reference compiles
once.

Each test project's suite runs once unmutated first, and all of them must pass
before any mutant runs. Then each test project runs the mutants of the projects
it references, in the order given, skipping any that an earlier one killed. A
mutant counts as killed if any test project killed it, and as survived only if
it survived every test project that covers it. The run has one score over every
project's mutants, and `thresholds.break` gates it. The summary prints a line
for each project and each test project under it, and the reports prefix each
covering or killing test with its test project's name.

```json
"projects": ["src/Lib/Lib.csproj", "src/Lib.Extras/Lib.Extras.csproj"],
"test-projects": ["test/Lib.Tests/Lib.Tests.csproj", "test/Lib.Integration.Tests/Lib.Integration.Tests.csproj"]
```

Given projects but no test projects, the run takes every test project that
references one of them and is named for one of them (`Lib.Tests` for `Lib`) or
references one directly; one named for a project the others depend on goes
first. It looks for them in the git checkout of the first project listed (the
working directory, outside git), and nowhere else: list `test-projects`
yourself when a test project lives outside it. Two test projects that load a
project built for different target frameworks are refused, since each loads the
framework its own reference picks and a run scores one build of each project:
make their references agree, pass a `--target-framework` they all target, or run
them apart.

### Leaving code out

Generated source is skipped without being asked: a C# file with a generated name
(`.g.cs`, `.gen.cs`, `.designer.cs`, `.generated.cs`), and a C# or F# file whose
leading comments say it was generated ("This code was generated by …", or an
`<auto-generated>` marker with "generat…" or "do not edit" beside it).
`--include-generated` mutates them anyway. An F# file with `#line` directives
(fsyacc and fslex output) is always skipped.

For checked-in generator output that doesn't say so, list its files in
`exclude-files` (or pass `--exclude-files`):

```json
"exclude-files": ["**/*DbGen.fs", "Migrations/*.cs"]
```

The globs are the same as `files`. An excluded file is never mutated, whatever
`files` and `--include-generated` say. Unlike `files`, `exclude-files` doesn't
narrow the run: a `--files` on the command line still leaves the config's
exclusions in force, and a detached run with only exclusions still defaults to the
branch's changes.

A type, member or local function marked `[ExcludeFromCodeCoverage]` gets no
mutants. Stryker.NET and coverage tools honour the same attribute, so no
mutato-specific marker is needed in your source.

A C# member that calls InlineIL.Fody (`IL.Emit…`, `IL.Return<T>()`) gets none
either: the weaver reads its compiled IL for exact patterns, and a mutant there
fails the build. If another build step after the compiler rejects a mutated file,
the build error names the file; leave it out with `exclude-files`.

For calls rather than declarations, such as your own throw helpers, list them in
`ignore-methods` (C# only; there is no CLI flag for it):

```json
"ignore-methods": ["*Exception.ctor", "MyLib.*.Throw*", "Guard.Against.*"]
```

The globs are Stryker.NET's: `*` matches within one dotted segment, a pattern
matches the end of a name (`Assert` matches `Debug.Assert`), a constructor is
`Type.ctor`, and case is ignored. A pattern matches the call as written or its
resolved `Namespace.Type.Method`, so `MyLib.*.Throw*` also reaches an unqualified
`ThrowWildcard()`. No mutant is made anywhere inside a matched call, and the
statement that only makes the call isn't removed either.

To turn an operator off for the whole project, list it in `exclude-operators`
(C# only; there is no CLI flag for it). It makes no mutants anywhere:

```json
"exclude-operators": ["block-removal", "string"]
```

An operator is named as the report's Mutator column names it, in kebab case
(`block-removal`) or as shown (`BlockRemoval`), in any letter case.

#### Disable comments

For one place rather than the whole project, such as a change no test should
notice, a comment takes the mutants out where they are (C# only):

```csharp
// mutation disable once : pool size is a tuning knob
var pool = new Pool(size: 32);

var full = count == capacity; // mutation disable equality : either way is correct

// mutation disable string, string-method : log text
Log($"retrying {name}");
Log(name.ToUpperInvariant());
// mutation restore
```

- `// mutation disable once` on its own line covers the statement or declaration
  below it.
- A `// mutation disable` at the end of a line of code covers the statement that
  line ends, however many lines it spans.
- A `// mutation disable` on its own line, without `once`, covers the rest of the
  braces it is in: a block, `switch`, initializer, type or namespace (at the top
  of a file, the rest of the file),
  until a `// mutation restore`. Each `disable` adds to what is disabled.
- After the verb, the operators to disable or restore, by the names
  `exclude-operators` takes, separated by commas or spaces. None means all of them.
- After a `:`, the reason the report gives. None reads "no reason given".

A disabled mutant is never run and isn't in the score. The reports list it as
Ignored, with the comment's reason as its `statusReason` in the JSON report.

The build summary counts what these left out, for example `not mutated: 20 types
excluded by [ExcludeFromCodeCoverage]; 47 files excluded by exclude-files; 6 mutants disabled by comments`. When
they leave no mutants to run at all, the run stops before the baseline and the same count says why; the reports are
still written when comments disabled some of them, listing those as Ignored. It
also warns about each comment that did nothing: a `disable` that left no mutant out, a `restore` with nothing to
restore, an end-of-line comment that ends no statement, or an operator name mutato doesn't know. A comment over
mutants `exclude-operators` drops isn't warned about, and nor is one over a forced condition while
`force-conditionals` is off.

`//` comments and trailing commas are allowed, the same leniency as
`appsettings.json` and `launchSettings.json`. The `$schema` line, which
`mutato init` writes for you, points editors at
[the config's JSON Schema](https://mutato.dev/schema/v1/config.json): you get
completion and hover docs for every key, typos are flagged, and VS Code stops
marking the comments as errors. GitHub's file view still marks comments in a
`.json` file as errors, so the config can also be named `.mutato/config.jsonc`:
mutato reads either name, and refuses to run when both exist. `mutato init`
writes `config.json`, with its optional settings as comments; rename it to
`config.jsonc` (`git mv`) to have GitHub show it clean.

`--config <file>` points at any other config file, under any name.

### Sharing keys between configs: `extends`

A second config for some runs (a target that needs different operators, a
nightly run with a higher bar) can inherit everything it doesn't change:

```json
{
  "$schema": "https://mutato.dev/schema/v1/config.json",
  "extends": "config.json",
  "exclude-operators": []
}
```

Saved as `.mutato/config.testing.json` and passed as `--config
.mutato/config.testing.json`, it takes every key of `.mutato/config.json` but
`exclude-operators`. `extends` is a path relative to the folder of the file
that names it, and the parent can extend another config in turn. Keys merge
like this:

- A key the file sets replaces the inherited one: a value, or a whole list.
  Lists aren't concatenated, and an empty list (`[]`) clears an inherited one.
- `thresholds` merges key by key: `{ "break": 90 }` keeps an inherited `high`.
- Each file's relative paths resolve as they would if it were read alone
  (against the folder holding `.mutato/` for a file inside it, else the file's
  own folder).
- There's no way to unset an inherited value other than giving another.

A parent that doesn't exist, or a chain that comes back to a file it already
read, stops the run with an error naming the file. Warnings about unknown keys
name the file the key is in. CLI flags still override the merged result.

## Coming from Stryker.NET

When `mutato init` finds a Stryker.NET config — `stryker-config.json` (or `.yml` /
`.yaml`, in Stryker's order) in the current directory, else in the test project's
folder — it offers to carry its settings over into the new `config.json` as real
keys. On a terminal it asks first, previewing what would and wouldn't carry over;
without one (piped, CI, `--plain`) it doesn't import unless told to, because an
imported `since` narrows every later run to the diff and `thresholds.break` gates
the exit code — not something a script should pick up from a file it never named.
Either way init prints a line saying what it found and what it did.

| Flag | Effect |
| --- | --- |
| `--from-stryker [path]` | Import without asking. With no path, the file Stryker itself would read (above); with one, that file. |
| `--no-stryker` | Leave the Stryker config alone: don't ask, don't import. |

What maps, and what doesn't:

| Stryker key | In mutato |
| --- | --- |
| `thresholds.high`, `thresholds.break` | `thresholds.high`, `thresholds.break`. |
| `thresholds.low` | Not imported: mutato's thresholds have only `high` and `break`. |
| `since` (enabled — an object without `enabled: false`) | `since` = `since.target` (Stryker's default: `master`). Note mutato diffs the working tree against `merge-base(<target>, HEAD)` and scopes to changed **lines**; Stryker diffs against the target's tree and mutates changed files. |
| `since.ignore-changes-in` | Not imported (no equivalent). |
| `concurrency` | `workers`. |
| `configuration` | `configuration`. |
| `target-framework` | `target-framework`. |
| `mutate` | `files`, where the glob means the same files: a leading `**/` is kept as-is, a project-relative path is rooted at the project's folder, match-everything (`**/*`) needs no key. `!` exclusions map to `exclude-files` by the same rules. `{start..end}` spans and a `**` mid-path are listed as not imported — and if any include can't be mapped, none are, since a partial list would mutate less than Stryker did; an exclusion that can't be mapped is left out on its own. |
| `test-projects` | `test-projects`, the whole list in its order, each path rebased from the Stryker config's folder. A `--test-project` given to init wins. |
| `project` | Checked against the discovered pair (and used to settle an ambiguous one, as `test-projects` is); discovery or your flags win a disagreement, and init says so. |
| `solution` | Not imported: mutato builds the target/test pair. |
| `additional-timeout`, `timeout-ratio` | Not imported: Stryker's slack on top of measured test time isn't mutato's per-mutant ceiling (`timeout`). |
| `ignore-methods` | `ignore-methods`, as-is: the glob syntax is the same. |
| `ignore-mutations` | `exclude-operators`: each mutator becomes the operators that make the same kind of change (the table below). An operator two mutators share, `pattern` (`Equality`, `Logical`), `forced-conditional` (`Boolean`, `Conditional`) or `null-handling` (`Assignment`, `NullCoalescing`), is excluded only when both are ignored, since an operator list can't split it; with one of them, init lists the entry as imported in part. A finer entry such as `linq.Sum`, and a mutator mutato has no counterpart to, are listed as not imported. |
| `mutation-level`, `reporters`, `dashboard-*`, `baseline`, … | Not imported (no equivalent). |

Every key that isn't imported is listed in init's output with the reason. YAML
configs are detected but not read — copy their settings by hand. An existing
`.mutato/config.json` is never rewritten, so the import only happens on the run
that creates it.

Stryker negates every `if` and `while` condition by default. mutato reaches the
same sites differently: a comparison, `!x`, pattern or `&&`/`||` condition gets
its own operator's mutants, and a condition that is a bare bool (`if (got)`,
`if (task.IsCompleted)`) is forced to `true` and to `false`. That is on by
default for a ternary and an `if`/`else`. For an `if` with no `else` it is
opt-in, because those survivors are often cancellation checks and logging
guards that tests rarely observe. To keep Stryker's negate-condition sites on
an `if` with no `else`, add `--bare-if-conditions`
(`"operators": ["bare-if-conditions"]`). A bare-bool `while` is forced only
under `--force-conditionals`, and only to `false`; that flag also turns on
`--bare-if-conditions` and forcing for every other kind of condition.

`// Stryker disable` comments carry over as they are: mutato reads them as
Stryker.NET 5.2 does, so the same mutants stay out, now listed as Ignored, and
init says how many it found. The rules are Stryker's, not those of the
`// mutation` spelling above:

- A comment applies to the code after it, so one at the end of a line covers the
  line below.
- Without `once`, a region ends at a `// Stryker restore` or with the block or
  member it is in.
- Each `disable` replaces what the one before it disabled, rather than adding to it.
- The names are Stryker's mutators, each standing for the operators that make the
  same kind of change:

| Stryker mutator | mutato operators |
| --- | --- |
| `Statement`, `Block` | `block-removal`, `call-removal`, `assignment-removal`, `guard-removal` |
| `Equality` | `equality`, `comparison`, and the `pattern` mutants that don't swap `and` and `or` |
| `Logical` | `logical`, and the `pattern` mutants that swap `and` and `or` |
| `Linq` | `linq`, `linq-unwrap` |
| `Boolean` | `boolean`, and the `forced-conditional` mutants on an `if` or `while` condition, which Stryker negates (not on `!x`, `==`, `!=` or a bare `is` pattern, which it leaves to other mutators) |
| `Conditional` | the `forced-conditional` mutants on a ternary's condition |
| `NullCoalescing` | the `null-handling` mutants that drop a side of `??` (opt-in, `--null-handling`) |
| `Assignment` | `assignment`, and the `null-handling` mutants that turn `??=` into `=` |
| `Arithmetic`, `Unary`, `Update`, `String`, `Bitwise`, `Math`, `StringMethod` | the operator of the same name |
| `Checked`, `Initializer`, `Regex`, `CollectionExpression` | none: mutato makes no such mutants |

A mutant Stryker has no counterpart to, such as a forced `for` condition or a removed `?.`, is covered only by `all`.

Rewriting a comment from `Stryker` to `mutation` means following the `mutation`
rules: move an end-of-line comment to the end of the line it covers, and use
mutato's operator names.


## Scope a run

A run mutates what its **selectors** name, narrowed further by `--since`:

- `--filter` (config `filter`) takes namespaces, types and members, comma-separated:
  `MyLib.Parsing` takes every type in the namespace, `MyLib.Parsing.Lexer` the type
  and the types nested in it, and `MyLib.Parsing.Lexer.Next` every overload of
  `Next`, with the lambdas and local functions written in it. Case is ignored.
- `--files` (config `files`) takes globs, each optionally narrowed to a line range:
  `"src/Parser.cs:120-180"` or `"Parser.cs:57"` takes the mutants whose span
  overlaps those lines, in every file the glob matches. Only a trailing `:LINE` or
  `:START-END` is a range. The lines are the ones an editor, a compiler or `grep -n`
  shows.

A member selector is the type's full name, then the member as C# names it:

| Selector | Selects |
| --- | --- |
| `MyLib.Lexer.Next(string, int)` | one overload, by parameter type: a keyword, simple or full name |
| `M:MyLib.Lexer.Next(System.String)` | one overload, by its documentation id |
| `MyLib.Lexer.Position`, `MyLib.Lexer.get_Position` | the property: its accessors and its initializer |
| `MyLib.Lexer..ctor`, `MyLib.Lexer.ctor` | the instance constructors (`.cctor` or `cctor` the static one) |
| `MyLib.Lexer.this[]` | the indexer |
| `MyLib.Span.op_Addition`, `MyLib.Span.operator +`, `MyLib.Span.+` | the `+` operator |
| `MyLib.Lexer.System.IDisposable.Dispose` | the explicit implementation of `IDisposable.Dispose` |
| `MyLib.Lexer.Sort<T>`, ``MyLib.Lexer.Sort`1`` | the generic overloads with one type parameter |

`mutato survivors`, `mutato mutant`, `results.json` and the MCP server print each
mutant's `member` in this form and, for C#, its `signature` (the documentation id)
too: either pastes back into `--filter`, the signature naming that one overload. An F# member is named by its binding alone
(`MyLib.Parse.token`): F# selectors take no parameter types, and code in a class's
`let` belongs to that `let`.

`--since` (config `since`) takes a git ref and keeps the mutants on lines changed
since your branch left it, uncommitted edits included. `--since auto` picks the
base for you: the pull request's own [in GitHub
Actions](/docs/ci/#what---since-auto-compares-with), and on your machine the
default branch (`origin/HEAD`, else `origin/main`, `origin/master`, `main` or
`master`). To name a branch that is itself called `auto`, write `refs/heads/auto`.

A `--since` run's score is a score of the changed lines, not of the project. The
summary and every report say so, and name what the run was compared with:
`Changed lines only, since origin/main (1a2b3c4d)`, where the commit is the merge
base. The JSON report carries it under `config.diff`. A diff with nothing to mutate
says that instead of giving a score, and exits 0.

Scopes intersect: `--since main --files "Parser.cs:120-180"` takes what changed in
those lines. A survivor list narrows the same way: `mutato survivors --files
"Parser.cs:120-180"`.

**An entry that names nothing stops the run** before the baseline, with exit 1 and
the nearest names:

```text
mutato: --filter entry 'MyLib.Parsing.Lexer.Nxet' names no type, namespace or member in MyLib. Did you mean MyLib.Parsing.Lexer.Next?
```

Each entry is checked on its own, so one that matches can't hide one that doesn't,
and against the code the targets declare, before `--since` or the other scope
narrows it. A glob that matches no source file is a miss, as is a range that
starts past the end of every file the glob matches. An entry that names real code
with no mutants left in it (a range over comments, a type with nothing but
declarations, a member whose code has no mutants, code `--since` didn't change) is an empty scope instead: the run
says what matched and ends with exit 0, as a run with nothing to mutate always has.
A stale entry in a checked-in config stops every run until it is fixed.
`--exclude-files` is not a selector, and an exclusion that matches nothing is fine.

## Common flags

| Flag | Purpose |
| --- | --- |
| `--project <csproj>` | The project to mutate (code under test). |
| `--test-project <csproj>` | The test project to build and run. Repeat it to run several against one project, in that order. |
| `--test-assembly <dll>` | Use a prebuilt test assembly and skip the build. |
| `--filter <selectors>` | Restrict mutation to these members, types or namespaces. See [Scope a run](#scope-a-run). |
| `--files <globs>` | Restrict mutation to source files matching these globs, each optionally to a line range (`Parser.cs:120-180`). |
| `--exclude-files <globs>` | Never mutate source files matching these globs. See [Leaving code out](#leaving-code-out). |
| `--test-class <classes>` | Run only these test classes. See [Choosing the tests](#choosing-the-tests). |
| `--exclude-test-class <classes>` | Never run these test classes. |
| `--target-framework <tfm>` | Target framework to build: the project's (its nearest build when it has none for `<tfm>`), and the test project's when it targets it. Default: the test project's newest, and the project's build matched to it. |
| `--configuration <name>` / `-c` | MSBuild configuration to build and mutate (default `Debug`). Match your CI: a suite only green in `Release` (allocation, GC-lifetime or timing assertions) needs `Release`, which also keeps `#if DEBUG` code that never ships out of the score. |
| `--msbuild-property <Name=Value>` / `-p` | MSBuild global property passed to builds and property evaluations (repeatable, e.g. `-p:EnableSourceLink=true`). Overrides mutato's non-authoritative build defaults (`RunAnalyzers`, `TreatWarningsAsErrors`, `WarningsAsErrors`, `EnforceCodeStyleInBuild`, `CodeAnalysisTreatWarningsAsErrors`, `EnableSourceLink`, `EmbedUntrackedSources`) and merges over `msbuild-properties` in the config. In `.mutato/config.json`, setting a property to `null` omits that default or inherited property so the project's own MSBuild settings decide. |
| `--workers <n>` | Number of warm worker hosts. Default: the machine's physical cores, at most logical CPUs minus one (Windows: logical CPUs minus one). Setting it also caps cold runs at the same number; by default they are limited by the CPU and memory in use, up to one per logical CPU. |
| `--timeout <seconds>` | Per-mutant timeout ceiling. |
| `--json <path>` | Write a Stryker-schema JSON report. |
| `--html <path>` | Write an HTML report. |
| `--config <file>` | Read a specific config file. |
| `--threshold-break <n>` | Exit 2 when the score is below `n`% (overrides `thresholds.break`). A `--since` run is [excused one miss](#exit-codes). |
| `--history <path>` | Where the [run history](#run-history) lives (default: in the user's cache, shared by every clone and worktree of the repository). |
| `--no-history` | Neither read nor write the run history. |
| `--reuse` | Run a [steady survivor](#run-history) against only its new or changed covering tests, or not at all when there are none. Off by default. |
| `--no-reuse` | Take nothing from the run history but which test runs first (overrides `--reuse` and `"reuse": true`). |
| `--no-precompile` | Don't [precompile](#precompiling-the-suite) the suite before the run. |
| `--no-optimize` | Compile the code under test [without optimizations](#optimized-code-under-test), as its configuration builds it. |
| `--gui` | Open a window beside the terminal that follows the run: its phases, a map of every mutant by source file that changes colour as workers take and score them, and each file's source with its mutants marked. It stays open after the run. Without a display, or without the `mutato-gui` binary the tool package carries (`MUTATO_GUI` can point at another), the run goes on without it. |
| `--mascot auto\|always\|never` | Draw the mascot: `auto` (default) only on a terminal that reports image support, not under tmux or ssh. `MUTATO_MASCOT` sets the default. |

Start with a narrow `--filter` on a single type; widen it once the baseline is
green and the score looks sane.

## Choosing the tests

By default every test in the test project can decide a verdict. To keep slow or
flaky tests out (end-to-end tests that spin up the real app, say), exclude their
classes:

```bash
mutato --exclude-test-class '*EndToEnd*'
mutato --test-class 'MyLib.Tests.*' --exclude-test-class SlowTests,FlakyTests
```

Both flags take a comma-separated list and can be repeated. A pattern is a class
name with `*` for any run of characters: `MyLib.Tests.ParserTests` matches that
class, a name without a dot (`ParserTests`, `*EndToEnd*`) also matches a class's
bare name in any namespace, and a nested class is `Outer+Inner` or `Outer.Inner`.
Case matters. A class is used if it matches any `--test-class` pattern (or there
are none) and no `--exclude-test-class` pattern.

For a repo that never wants some tests used for mutation, put it in the config
once:

```json
"exclude-test-classes": ["*EndToEnd*", "MyLib.Tests.Integration.*"]
```

The two keys are separate, so a `--test-class` on the command line still keeps
the config's exclusions.

mutato matches the patterns itself rather than handing them to the test
framework's own filter, so they mean the same thing on every host (xUnit, TUnit,
MTP, VSTest). Where a framework has to be told on its command line (the MTP host,
or a cold run that starts the test app directly), it gets the exact class names
the selection resolved to. The selection covers the coverage pass as well as
every warm rerun and cold run: a test left out never covers a mutant and never
kills one. A selection that matches no test stops the run before any mutant is
scored.

The selection is part of what the [run history](#run-history) records about
each run, so with `--reuse` repeating a run with the same selection reuses its
steady verdicts, and a run with another selection, or none, decides them again. The
order the patterns are written in doesn't matter.

## Run history

Every run ends by merging what it learned about each mutant into its run
history: the verdict, the test that killed it, how it was decided, and how
steady that has been. The next run uses it to run the right test first, and,
only if you ask, to skip mutants whose verdict it can take from the history.

**Known killers run first.** Every kill is still observed in the run that
reports it; the history only picks which test goes first.

- **Warm runs** put last run's killer at the front of the mutant's covering
  tests, so the run stops on it instead of first paying for every faster test.
- **Cold runs** (static initializers, code that only runs once per process) try
  the killer alone in a fresh process with the mutant active, instead of
  running the whole suite. That's tried only where a whole-suite run costs many
  times what starting a worker does, and never on a test that fails alone even
  without a mutant. On a TUnit suite whose 72 cold kills each ran a 16-second
  suite, run CPU fell by half.

If last run's killer no longer fails, the mutant is decided exactly as it would
be without a history.

**Steady survivors are reused, with `--reuse`.** By default every verdict in a
report is observed in the run that reports it. Pass `--reuse`, or set
`"reuse": true`, and a mutant that survived before runs only against the
covering tests it hasn't survived yet:

- No covering test is new or changed: it isn't run, and stays a survivor.
- Some are: it runs against those alone. If one fails, it's killed. If they all
  pass, it's a survivor of all its tests, since it passed the others before.
- A test that no longer covers it makes no difference.

Every kill is run again, the test that killed it last time first, so a stale
kill can't raise the score. The exception is a repeated **hang**, which costs a
timeout and a fresh worker each time. A hang isn't run again after three runs
in a row, while its covering tests are all unchanged: it's inferred from a time
budget, and a busy machine can fake one. Two runs are enough when each ran at least
five times as long as its tests take unmutated (a busy machine slows a run by
two or three times, not five), or crashed the test process on its own, as a
stack overflow does.

Both need everything else that decided the mutant to be unchanged: its own
source lines, the rest of the method, property
or field it sits in (an edit to a comment or to spacing doesn't count; in F#
indentation and line breaks do), how it
was run (warm or cold), mutato's version, the test host, the test project, the
target framework the tests ran against, the configuration, the
[test selection](#choosing-the-tests), the .NET runtime the tests ran on and
the settings in their `runtimeconfig.json` (`InvariantGlobalization`, GC
settings, your own `RuntimeHostConfigurationOption`s), and for a hang the
`--timeout`. A covering test
counts as unchanged when its name and its code are: the compiled code of the
test method and of everything it reaches in the test projects (helpers, fakes,
including one a container or `new T()` builds from a type argument or a
`typeof`, lambdas, its class's set-up, its data rows), plus its assembly's
attributes and embedded resources. A test whose display name can't be tied to one method is
checked against all the test code, and one that shares its class and display
name with another always counts as changed.

Some mutants can't be decided a few tests at a time. One that runs outside any
test, or in a static initializer, is reused only when the whole suite's test
names and code are unchanged, since any test can reach it. One that several
test projects cover, or whose code runs only on first touch, needs all its
covering tests unchanged. And a survivor runs all its tests when one of them is
new or changed and mutato can't tell which test really reached the mutant (its
code ran off the test's own flow), or the suite fails when it runs twice in one
process.

What isn't checked: a change to code outside the mutant's own method,
property or field (another method, or a field it reads) that alters what a
test sees, files a test reads (snapshots, data files), and package versions.
Most edits touch code like that, and a reused verdict counts toward the score
and `--threshold-break` just as an observed one does, which is why reuse is off
unless asked for. It pays where many tests cover each line, for reruns while you
add tests: survivors are the expensive part of a run, since each one runs every
covering test, where a kill stops at the first failure.

With or without `--reuse`, a kill that mutato normally reads twice (one hit
outside a test, or off its test's flow) is read once when last run saw the same
test kill it.
The other way round, a kill of a mutant that survived last run is read a
second time in a fresh worker. A test can fail on what an earlier mutant left
behind in the same worker, and such a kill doesn't repeat there, so it isn't
recorded as a flip.
And a survivor of a mutant last run saw killed, under the same code and tests,
is read again in a fresh worker before it's reported: a cache an earlier mutant
filled in the warm worker can hide what the mutant changes. A kill there counts
only if its failing test passes with no mutant active, in that worker or alone
in a new one; a test that fails alone either way (it needs another test's
set-up) leaves the mutant to a cold full-suite run, and its
verdict is kept as a cold one.

A mutant whose verdict has ever flipped between survived and killed under the
same covering tests is never reused: it's run every time. A verdict that
changes along with its covering tests (a new test now kills it) is explained by
that change, so it isn't counted as a flip, and editing the covering tests
forgets earlier flips: they were seen under other tests. Each run also re-runs a rotating twentieth of what
it could reuse and checks the history against it, so every reused verdict is
observed again, with all its tests, at least every 20 runs, and a disagreement stops it being
reused. A verdict no run has observed for 40 runs is re-checked whatever its
turn, for runs that alternate between `--filter` scopes. Reused verdicts say so in the report's status reason and on the trust
banner. A run without `--reuse` re-runs them all.

**Refresh it now and then, if you reuse.** The rotation bounds how many runs a verdict goes
unchecked, not how many days, and what reuse can't see (package versions,
files a test reads) drifts with time. When a run reuses verdicts that last ran
more than 30 days ago, it says how many and suggests a full run. A scheduled
run without `--reuse`, weekly say, re-runs everything and writes it all back, so
every run after it reuses fresh verdicts. In CI, see below.

**The second unmutated pass is remembered, with or without `--reuse`.** The default `--recheck` pass
runs the suite twice in one process, to check it can be run twice and to find
mutants that only run on first touch. Its answer depends on every test, all the
code under test and the packages they load, so the history keeps it against a
fingerprint of every file in the tests' output directory, which holds the
packages a test project copies there (a package loaded from elsewhere isn't in
it). A rerun with any
change there, even a comment edit, runs the pass again. A run where nothing in
it changed takes the answer instead, but only after two clean passes in a row
under that exact build, and never once a pass under it has failed. The pass
still runs every fifth run, so a test that fails only sometimes on its second
run still has a chance to show up, and once it does, that build never skips
the pass again. The run says when it took the answer, and so does the
trust banner. `--recheck` always runs the pass, and `--no-reuse` takes nothing
from the history.

If the second pass hangs or its worker dies, mutato continues scoring. The HTML
report and the survivors page name the affected suites. Without a first-touch
scan, a mutant in code that runs only once per process may appear to survive
without a "first touch" mark.

Which mutants a pass finds first-touch only can change between runs of a suite
that runs its tests in parallel: whichever test fills a cache first decides
what the second pass sees. So the history also marks each mutant a pass found,
and a run's first-touch set is its own answer plus every mark that still holds.
A mark holds until the mutant's own method, property or field changes, or any
test's name or code does, or mutato's version, the test host or the test
project, target framework, configuration or test selection.

**Where it lives.** In your user cache, not the repo: `~/.cache/mutato` on
Linux (or `$XDG_CACHE_HOME/mutato`), `~/Library/Caches/mutato` on macOS,
`%LOCALAPPDATA%\mutato` on Windows. Set `MUTATO_CACHE_DIR` to move it. There
is one file per project per repository, named after the `origin` remote, so a new
`git worktree` or a second clone starts with what the others learned. A
repository without an `origin` has one per clone. A verdict is only reused on the
operating system and processor it was seen on. It's protobuf,
about 45 bytes a mutant, and it isn't meant to be committed: it changes every
run.

**What survives an edit.** Mutants are matched by their file, member, operator
and source lines, not by line number, so an edit elsewhere in a file keeps its
mutants' history. Tests are matched by display name, so a history from one
checkout works in another. A run never replaces the file: worktrees on other
branches share it, so a mutant this run didn't see may still be someone's. What
no run has seen for 90 days is dropped. Two runs finishing together both land.

Set `history` in the config, or pass `--history <path>`, to keep it somewhere
else. `--no-history` skips it for one run.

### In CI

A pull request job doesn't need the history. `--since` limits it to the changed
lines, and on the projects we measured a restored cache saved it two seconds or
less.

A job that scores the whole target gains more, if it passes `--reuse`. Run it on
the default branch, and cache only the `history` folder, which is small. On
GitHub Actions (the rest of the workflow is in [Running in CI](/docs/ci/)):

```yaml
on:
  schedule:
    - cron: "0 3 * * 2-6" # Tuesday to Saturday, 03:00 UTC

# ... then, after checkout:
      - name: Restore mutato history
        uses: actions/cache/restore@v4
        with:
          path: ${{ runner.temp }}/mutato-cache/history
          key: mutato-history-${{ runner.os }}-${{ runner.arch }}-MyLib-${{ github.run_id }}
          restore-keys: mutato-history-${{ runner.os }}-${{ runner.arch }}-MyLib-

      - name: Mutation test
        run: mutato --reuse --plain
        env:
          MUTATO_CACHE_DIR: ${{ runner.temp }}/mutato-cache

      - name: Save mutato history
        if: always()
        uses: actions/cache/save@v4
        with:
          path: ${{ runner.temp }}/mutato-cache/history
          key: mutato-history-${{ runner.os }}-${{ runner.arch }}-MyLib-${{ github.run_id }}
```

A GitHub cache can't be overwritten, so each run saves under its own key and the
next restores the newest by prefix. Replace `MyLib` with the project, and add any
other matrix value, so that jobs don't restore each other's history. The save
runs on `always()` so a run that fails `--threshold-break` still keeps what it
learned. Any CI cache works the same way: restore the directory, run with
`MUTATO_CACHE_DIR` pointing at it, save it.

We suggest one full run a week. It re-runs every mutant, so whatever `--reuse`
can't see is out of date for a week at most. Nothing enforces it. Use the same
restore and save steps on a second schedule, with `--no-reuse`, which also
overrides a `reuse` in the config:

```yaml
on:
  schedule:
    - cron: "0 3 * * 1" # Mondays, 03:00 UTC

# ... the same restore and save steps as above, with:
      - name: Mutation test (full refresh)
        run: mutato --no-reuse --plain
        env:
          MUTATO_CACHE_DIR: ${{ runner.temp }}/mutato-cache
```

## Precompiling the suite

A run starts many test processes: the coverage pass, a worker per lane and a
fresh one each time a mutant hangs or crashes it, and a cold run for each mutant
that needs a fresh process. Each would JIT-compile the same framework, test and
target code. So after the build (and before the baseline), mutato compiles the
assemblies the suite's host loads in the tests' output folder to native code
(ReadyToRun) with crossgen2, once for the whole run, so the baseline validates
the exact images used to score mutants. Unused test-platform, code-coverage and
logger assemblies are left out, already-cached images are installed right away,
and cold-cache runs with too few mutants to pay back the compile cost (or
`--baseline-only`) skip compiling uncached assemblies. The run prints how many
it precompiled and how long that took.

- **Only optimized assemblies.** Packages are compiled, and so are your own
  assemblies when you build Release (`-c Release`) and the code under test,
  which mutato [compiles optimized](#optimized-code-under-test) by default. A
  Debug build of anything else (your test project) is left to the
  JIT: the runtime never recompiles a Debug assembly's code, so precompiled
  Debug code would run slower in hot loops than the JIT's, and left alone it
  behaves exactly as it always has. The IL stays in each file, and the runtime
  compiles any method whose native code it can't use.
- **Images are cached** in mutato's cache, by content, so a run only compiles
  assemblies it hasn't seen before or the build changed. An image no run has
  used for 30 days is deleted. In CI, the cache directory from
  [above](#in-ci) keeps them too.
- **It pays off with many fresh processes.** Suites whose mutants hang, crash
  or need cold runs often start many test processes and gain the most (10–30%
  CPU in our measurements); a suite that runs in a few long-lived lanes gains
  little. With everything cached, it costs a fraction of a second.
- **crossgen2 comes from NuGet.** It isn't part of the SDK (the SDK downloads it
  when a project publishes with `PublishReadyToRun`). mutato uses the one in your
  NuGet packages folder, or downloads the version matching your .NET runtime
  through your own NuGet sources the first time. If that fails (offline, a
  source that doesn't carry it), the run goes on without precompiling, says why,
  and tries again a day later.
- **Only in mutato's own build output.** With `--test-assembly` (a prebuilt test
  assembly), the folder is yours, and mutato leaves it alone.
- **Rarely, it changes a test's result.** crossgen2's native code doesn't
  always optimize as the JIT's does: it can keep a box or an allocation that
  the JIT folds away, so a test that asserts zero allocations can fail on it.
  When a suite that ran precompiled code has a red baseline, the run says so
  and names `--no-precompile` among the ways on. If the failing tests pass
  under `dotnet test`, run without precompiling.

Pass `--no-precompile`, or set `"precompile": false`, to turn it off.

## Each test process's folder

Tests often write files beside themselves: a generated header, an output
document, a fixture they move aside and put back. When every test process of a
run worked in the same output folder, a file one process left there, or was
writing at that moment, could fail a test in another, and a mutant was scored
Killed for a failure that had nothing to do with it.

So no test process runs in the build output itself. Each starts in a copy of
the tests' output folder, placed beside it at the same depth
(`bin/mutato-Debug/net8.0~mutato<pid>.<n>`), so a test that walks up from its
folder to find a fixture finds the same one:

- **The coverage pass, each cold run and each fresh worker** get a copy no other
  process has run in.
- **The warm workers share one copy**, unless the coverage pass saw the suite
  write into its folder. Then each of them gets its own as well, and the run says
  what was written:

  ```text
    folder    : the tests write into their output folder (10 added: TestDocuments/Out.docx, …) → every worker runs in a copy of its own
  ```

A copy goes when its process exits, and the rest when the run ends. A run that
was killed leaves its copies behind, and the next run removes them. On file systems that clone files (xfs, btrfs, APFS) a copy takes
milliseconds and no space; elsewhere it costs one copy of the folder per
process. The MTP host (`--host mtp`) runs every process in the build output, because its test ids can depend on the folder. When the coverage pass sees such a suite write there, the run warns.

## Optimized code under test

mutato compiles the projects it mutates with optimizations (`/optimize+`),
whatever the configuration. Everything else about the build stays as configured:
the configuration's defines (so `#if DEBUG` code and `Debug.Assert` still run in
a Debug build), and your test projects, which are built as usual.

- **It's faster.** Instrumented Debug code runs several times slower than
  optimized code. On a survey of 22 open-source libraries, suites with heavy
  tests ran 10–40% faster with it (Markdig 39%, Cronos 31%), and none got slower
  beyond noise.
- **It's closer to your own build in one way.** Instrumentation makes Debug
  stack frames larger. Unoptimized, a test that recurses deeply can overflow the
  stack under mutato alone, crashing the run's coverage pass or killing mutants
  that your own test run would let survive.
- **It can differ from Debug in others.** Optimized code ends a local
  variable's lifetime at its last use rather than at the end of the method, and
  compiles async methods to structs that don't allocate when they complete
  synchronously. A test that depends on the Debug behaviour, such as an object
  staying alive until the method returns, goes red. A red Debug baseline
  suggests `--no-optimize` for this reason.

Pass `--no-optimize`, or set `"optimize": false`, to build the code under test
exactly as its configuration says. Each choice keeps its own run history:
verdicts decided with optimized code are not reused without it, and the other
way round. F# targets are always built as configured.

## Exit codes

Survivors are the normal output of mutation testing, not a failure: a completed
run exits 0 whatever its score unless you set a break threshold.

| Code | Meaning |
| --- | --- |
| `0` | The run completed (and the score cleared `thresholds.break`, if one is set, or missed it by the one mutant [a diff is excused](#the-break-on-a-diff)). |
| `1` | No trustworthy result: red or empty baseline, build or instrumentation failure, bad flag or config. |
| `2` | The score is below `thresholds.break` / `--threshold-break` (only a run with no mutants, or a `--since` run with a single unscored one, passes unmeasured). |
| `130` | Aborted with Ctrl-C; the partial results are still reported. |

### The break on a diff

A `--since` run often has a handful of mutants, so a single one can decide its
score, and that one may be an equivalent mutant no test can kill. So a `--since`
run is excused one undetected mutant, survived or uncovered: it exits 2 only if
the score would still be below the break with one more mutant killed. With a
break of 80:

| Missed | Score | Exit |
| --- | --- | --- |
| 1 of 3 | 66.7% | 0, one miss excused |
| 3 of 3 | 0.0% | 2 |
| 9 of 40 | 77.5% | 0, one miss excused |
| 10 of 40 | 75.0% | 2 |

A run that passes only because of it says so beside its score, in the summary
and every report: `66.7% · below break (80%), one miss excused on a diff`. When
every mutant of the diff was left out of the score (unverified survivors,
unconfirmed kills), one such mutant is excused and two or more exit 2. A run
without `--since` is excused nothing.

## NUnit host

For **NUnit** 3.14 and later mutato drives the suite's own NUnit framework in-process (`--host nunit`, the
default). It loads the suite once per worker and runs each mutant's covering tests as one NUnit run, with no
VSTest adapter or NUnit engine in between: a run of a few tests costs a few milliseconds instead of the
adapter's ~50–70 ms, and a kill stops at its first failing test. The suite needs no `NUnit3TestAdapter`
package for it, only `nunit.framework.dll` beside the tests.

Tests see what `dotnet test` shows them: the test output folder as the work directory, the adapter's test
names, and no parallel workers. `[Explicit]` tests never run, as in a normal NUnit run. Two differences from the
adapter: `[Random]` arguments use one fixed seed, so every worker draws the same values, and the run history
keeps NUnit-host verdicts apart from VSTest-host ones, so the first run after the switch reuses nothing.

Older NUnit, and a test project that also carries another framework's VSTest adapter, run on the VSTest host.
`--host vstest` asks for the adapter on any NUnit suite that deploys `NUnit3TestAdapter`.

## xUnit v2 host

For **xUnit v2**, mutato drives the suite's own `xunit.execution.dotnet.dll` in-process (`--host xunit2`, the
default). It discovers test cases once per worker and executes filtered fail-fast runs in priority-ordered stages,
without instantiating `xunit.runner.visualstudio` per run. The suite needs no `xunit.runner.visualstudio` package
for it, only `xunit.execution.dotnet.dll` and `xunit.abstractions.dll` beside the tests.

It honours `xunit.runner.json` (and `<assembly>.xunit.runner.json`) for `preEnumerateTheories`, `methodDisplay`,
`methodDisplayOptions`, `failSkips`, and `culture`, running tests serially within each worker for exact coverage
attribution. Suites that declare a custom `[assembly: Xunit.TestFramework(...)]` or also deploy another
framework's VSTest adapter fall back to `--host vstest`, which also remains selectable explicitly when
`xunit.runner.visualstudio` is deployed.

## MSTest host

MSTest executables on Microsoft.Testing.Platform 2.3.1 or later in the 2.x series default to the
native MSTest host. It uses inline test boundary notifications for reliable per-test coverage.
Use `--host mstest` or `--host mtp` to require the native host. Classic MSTest and
unsupported MTP versions use the VSTest compatibility adapter when deployed, without applying native
runner settings. `--host vstest` also selects that adapter explicitly.

The native host uses the built `<test-assembly>.testconfig.json` and the test project's
`RunSettingsFilePath` for the selected target framework. MSTest itself rejects defining
MSTest settings in both formats. Mutato passes test parameters and environment variables
to all workers, intersects a configured filter with Mutato's class selection, and runs tests
serially within a worker. It ignores `maximum-failed-tests` to keep warm workers usable
after a failure, and checks `minimum-expected-tests` on the baseline only, when no `--test-class`
selection narrows it. It does not load optional test app extensions for retry, coverage or
reporting, so their `commandLineOptions` (such as `report-trx`) are left out, and setup names them.
An app that registers MSTest by calling `AddMSTest` itself is refused: the assemblies it names are
known only to its own code, so Mutato would score a different set of tests.

## TUnit host

For **TUnit** suites mutato runs TUnit's own engine in-process (`--host tunit`, the default; `tunit-runner` is an older spelling of it).
It discovers once per worker and runs each mutant's covering tests as one TUnit session, without the
per-run Microsoft Testing Platform pipeline (~85 ms/run), behind the same warm-pool, coverage and
timeout machinery. Hooks, constructor and property injection, data sources, conditional skips and
parallel constraints all run as TUnit runs them, so verdicts are TUnit's. If it can't bind the
suite's TUnit, the run uses the MTP host.
