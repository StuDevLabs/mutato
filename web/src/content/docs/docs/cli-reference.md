---
title: CLI reference
description: Complete reference for Mutato commands, flags, exit codes, and environment variables.
---

Running `mutato` with no subcommand executes a mutation run — the same as
`mutato run`. Any CLI flag overrides the matching key in `.mutato/config.json`
(see [Configuration](/docs/configuration/) for config file syntax and key
names).

## Commands overview

| Command | Purpose | Guide |
| --- | --- | --- |
| `mutato` / `mutato run` | Build, baseline and score mutants in the foreground (or background with `--detach`). | [Getting started](/docs/getting-started/) |
| `mutato init` | Create `.mutato/config.json` and `.mutato/.gitignore`, optionally importing Stryker.NET config or adding `Mutato.Testing`. | [Getting started](/docs/getting-started/) |
| `mutato doctor` | Audit test projects for frameworks, libraries and patterns that slow down or destabilise mutation runs (`--run` also times the baseline). | [Before getting started](/docs/before-getting-started/) |
| `mutato setup` | Print what a run in the current directory would use (config, projects, default detached scope, active run) without building anything. | [Agents and background runs](/docs/agents/) |
| `mutato status [id]` | Show phase, progress, ETA and outcome of a detached run. | [Agents and background runs](/docs/agents/) |
| `mutato survivors [id]` | Page through a detached run's `survived`, `untrusted`, `noCoverage` and `ignored` mutants. | [Agents and background runs](/docs/agents/) |
| `mutato mutant <handle>` | Show one mutant's full source diff with context, verdict, trust notes and covering tests. | [Agents and background runs](/docs/agents/) |
| `mutato recheck <handle>...` | Start a scoped detached run over the files containing the given handles after adding tests. | [Agents and background runs](/docs/agents/) |
| `mutato cancel [id]` | Stop a detached run gracefully, letting in-flight mutants finish and writing partial results. | [Agents and background runs](/docs/agents/) |
| `mutato mcp` | Run the Model Context Protocol (MCP) server over stdio for coding agents. | [Agents and background runs](/docs/agents/) |
| `mutato probe <tests.dll>` | Run discovery-only Microsoft.Testing.Platform server mode on a built test assembly to diagnose hosting issues. | [Troubleshooting](/docs/troubleshooting/) |
| `mutato completions script [shell]` | Output a static tab-completion script for `bash`, `zsh`, `pwsh`, `fish` or `nushell`. | [Getting started](/docs/getting-started/#shell-completions) |

## `mutato` / `mutato run` flags

### Project and build

| Flag | Description |
| --- | --- |
| `--config <file>` | Read this config file instead of `.mutato/config.json` or `.mutato/config.jsonc`. |
| `--project <csproj>` | Target project to mutate (repeatable). Replaces `projects` in config. |
| `--test-project <csproj>` | Test project to build and run against the targets (repeatable, scored in order). Replaces `test-projects` in config. |
| `--test-assembly <dll>`, `--tests <dll>` | Run a prebuilt test assembly (`.dll`) instead of building a test project. |
| `--target-framework <tfm>`, `--tf <tfm>` | Target framework to build for the targets (nearest match if absent) and for test projects that target it. Default: the test project's newest TFM. |
| `--configuration <name>`, `-c <name>` | MSBuild configuration to build and mutate (default: `Debug`). Match your CI configuration if tests require `Release`. |
| `--msbuild-property <Name=Value>`, `-p <Name=Value>` | MSBuild global property passed to builds and property evaluations (repeatable, e.g. `-p:EnableSourceLink=true`). Overrides Mutato's non-authoritative build defaults and merges over `msbuild-properties` in config. |
| `--wrapper <path>` | Override the `csc-mutato` compiler wrapper path (default: bundled beside `mutato`). |
| `--no-optimize` | Compile instrumented C# target projects without `/optimize+`, using the configuration's own optimisation setting. |
| `--no-precompile` | Skip ReadyToRun precompilation of the suite's optimised assemblies with `crossgen2` before the baseline. |

### Scoping and test selection

| Flag | Description |
| --- | --- |
| `--filter <selectors>` | Comma-separated namespaces, types, members or documentation IDs to mutate. Exits `1` if any entry matches nothing. See [Scoping](/docs/scoping/). |
| `--files <globs>` | Source-file globs to mutate, repeatable or comma-separated, each optionally with `:LINE` or `:START-END` (`src/Parser.cs:120-180`). Exits `1` on an unmatched glob or out-of-range start line. |
| `--exclude-files <globs>` | Source-file globs never to mutate (repeatable or comma-separated). Not a scope; wins over `--files` and `--include-generated`. |
| `--since <ref\|auto>` | Mutate only lines changed since `merge-base(<ref>, HEAD)`, including uncommitted edits. `auto` selects the PR/merge-queue base in GitHub Actions or the default branch locally. |
| `--test-class <classes>` | Run only tests in matching classes (repeatable or comma-separated, `*` wildcards, case-sensitive). |
| `--exclude-test-class <classes>` | Never run tests in matching classes (repeatable or comma-separated). Wins over `--test-class`. |
| `--exclude-test <tests>` | Never run these tests, named by class and method, such as `ParserTests.Reads_a_date` (repeatable or comma-separated). See [Single tests](/docs/scoping/#single-tests---exclude-test). |
| `--exclude-test-category <categories>` | Never run tests in these categories (`Slow`), or with this trait or property (`Name=Value`) (repeatable or comma-separated). See [Categories](/docs/scoping/#categories---exclude-test-category). |

### Execution and hosts

| Flag | Description |
| --- | --- |
| `--host <flavour>` | Warm-host flavour: `xunit`, `xunit2`, `tunit` (alias `tunit-runner`), `nunit`, `mstest`, `mtp` or `vstest`. Default: auto-detected from the test project. See [Test frameworks](/docs/test-frameworks/). |
| `--workers <n>`, `-w <n>` | Number of parallel warm workers (also caps cold-run concurrency). Default: physical cores, at most logical CPUs minus one (Windows: logical CPUs minus one). |
| `--timeout <seconds>` | Per-mutant timeout ceiling in seconds (default: `10`, minimum: `2`). |
| `--no-await-guard` | Disable Mutato's in-process deadline guard on target task waits (`await`, `.Wait()`, `.Result`, `.GetAwaiter().GetResult()`). |
| `--baseline-only` | Instrument, build and run the unmutated baseline, then stop without scoring mutants. |

### Isolation and run history

| Flag | Description |
| --- | --- |
| `--recheck` | Force the second unmutated baseline pass over the full suite (overrides `"recheck": false`, the 60 s coverage stand-down, and scoped-run narrowing). |
| `--no-recheck` | Skip the second unmutated baseline pass. Faster by one suite run, but first-touch-only mutants may read as false survivors in warm lanes. |
| `--audit-percent <n>`, `--audit <n>` | Isolation audit: re-decide `<n>`% of warm mutants in a second pass with different lane composition and report any verdict flips (default: off; try `25`). |
| `--history <path>` | Override the run history file path (default: in the user cache, shared across clones and worktrees). |
| `--no-history` | Neither read nor write the run history for this run. |
| `--reuse` | Reuse steady survivors (running only new or changed covering tests) and repeated hangs from the run history. Off by default. See [Performance and history](/docs/performance-and-history/). |
| `--no-reuse` | Take nothing from run history except which killer test to try first (overrides `--reuse` and `"reuse": true`, and disables remembered second passes and repeat-kill shortcuts). |

### Operators and exclusions

| Flag | Target | Description |
| --- | --- | --- |
| `--numeric-literals` | C#, F# | Also mutate numeric literals (off by default). |
| `--data-detail` | C# | Mutate every entry of large static data tables as a separate data-coverage bucket (excluded from the score) instead of collapsing each table to one mutant. |
| `--include-generated` | C#, F# | Also mutate generated files (`.g.cs`, `.gen.cs`, `.designer.cs`, `.generated.cs`, or `<auto-generated>` headers). F# files with `#line` directives are still skipped. |
| `--bare-if-conditions` | C# | Force else-less `if` statements whose condition is a bare boolean to `true` and `false`. |
| `--force-conditionals` | C#, F# | Force `if`, ternary and loop conditions (includes `--bare-if-conditions`). |
| `--guard-removal` | C# | Delete else-less `if` guard clauses whose body is a `throw` or `return`. |
| `--assignment-removal` | C# | Delete simple assignment statements where locals are already definitely assigned. |
| `--call-removal` | C# | Delete non-void call statements whose return value is discarded. |
| `--linq-unwrap` | C# | Unwrap `Enumerable.Where`, `Distinct` and `Reverse` to their receiver. |
| `--math-methods` | C# | Swap `System.Math` / `System.MathF` twin methods (`Min`/`Max`, `Floor`/`Ceiling`, `Round`/`Truncate`). |
| `--date-time-units` | C# | Swap units on `DateTime`/`DateTimeOffset` adders and `TimeSpan` factories. |
| `--numeric-unary` | C# | Flip numeric sign (`-x` ↔ `+x`) and drop bitwise complement (`~x` → `x`). |
| `--for-increments` | C# | Swap `++` and `--` in `for`-loop incrementors. |
| `--pattern-bounds` | C# | Shift relational pattern bounds (`>=` ↔ `>`, `<=` ↔ `<`). |
| `--pattern-constants` | C#, F# | Mutate character and string constants inside patterns, `switch` arms and `case` labels. |
| `--null-handling` | C# | Mutate `??`, `?.`, `?[]` and `??=`. |
| `--collection-literals` | F# | Remove one element at a time from small F# collection literals. |
| `--option-defaults` | F# | Neutralise `Option.defaultValue` and `defaultArg` fallbacks. |
| `--blank-predicates` | F# | Swap `String.IsNullOrEmpty` and `String.IsNullOrWhiteSpace`. |

In `.mutato/config.json`, the opt-in operators above are enabled by name in the
`"operators"` array (for example `"operators": ["guard-removal", "numeric-literals"]`).
See [Mutation operators](/docs/operators/) for details.

### Reports, thresholds and output

| Flag | Description |
| --- | --- |
| `--html <path>` | Write the self-contained HTML report to `<path>` (default: `.mutato/reports/mutation-report.html`). |
| `--no-html` | Skip writing the HTML report and dump surviving mutants to stdout as source diffs instead. |
| `--json <path>` | Write a Stryker-schema JSON mutation report to `<path>`. |
| `--sarif <path>` | Write the surviving and uncovered mutants to `<path>` as a SARIF 2.1.0 log, for GitHub code scanning. See [SARIF report](/docs/reports-and-gui/#sarif-report---sarif). |
| `--threshold-break <n>` | Exit `2` when the mutation score is below `<n>`% (`0`–`100`). Overrides `thresholds.break`. Default: no gate. |
| `--plain` | Line-oriented output with no live terminal dashboard (automatic when output is redirected or `NO_COLOR` is set). |
| `--gui` | Open the live `mutato-gui` companion window beside the terminal. Cannot be combined with `--detach`. See [Reports and GUI](/docs/reports-and-gui/). |

### Detached runs

| Flag | Description |
| --- | --- |
| `--detach` | Start the run in the background, print its run ID to stdout and return immediately. With no `--since`, `--files` or `--filter` (on CLI or in config), scopes to working-tree changes against the default branch. |
| `--all` | Only with `--detach`: mutate the entire repository instead of the default branch-diff scope. |

## Subcommand flags

### `mutato init`

| Flag | Description |
| --- | --- |
| `--project <csproj>` | Target project to mutate (repeatable; skips interactive project selection when provided). |
| `--test-project <csproj>` | Test project to run (repeatable). |
| `--hooks` | Add the optional `Mutato.Testing` package to every chosen test project. |
| `--from-stryker [path]` | Import an existing Stryker.NET config without prompting (default: Stryker's auto-detected path). |
| `--no-stryker` | Do not prompt for or import an existing Stryker.NET config. |
| `--yes`, `-y` | Accept the default target and test project suggestions without prompting (does not import Stryker config unless `--from-stryker` is also set). |
| `--plain` | Never prompt; print a pasteable command and project table when choices are ambiguous. Automatic when non-interactive or when `NO_COLOR`/`CI` is set. |
| `--mascot <mode>` | Control the init mascot: `auto` (default — only on terminals reporting image support, not under `tmux` or `ssh`), `always` or `never`. Default can be set with `MUTATO_MASCOT`. |
| `--source <source>` | Extra NuGet package source when adding `Mutato.Testing`. |

### `mutato doctor`

| Flag | Description |
| --- | --- |
| `--project <csproj>` | With `--run`: target project to mutate (repeatable; default from config or derived from test projects). |
| `--test-project <csproj>` | Test project to inspect (repeatable; default from config or all test projects referencing another project). |
| `--config <file>` | Config file to read (default: `.mutato/config.json` or `.mutato/config.jsonc`). |
| `--run` | Build and run each suite once unmutated through Mutato's baseline pass to time tests and check for leaked state. |
| `--no-restore` | Do not restore projects to read their packages; report unrestored projects as unread. |
| `--plain` | Never prompt, and use line-oriented output (automatic when redirected or `CI` is set). |

### `mutato probe <tests.dll>`

| Argument / Flag | Description |
| --- | --- |
| `<tests>` | Path to the built test assembly (`.dll`) to probe over Microsoft.Testing.Platform server mode. |
| `--timeout <seconds>` | Probe budget in seconds covering launch, connect and discovery (default: `60`). |

### `mutato setup`

| Flag | Description |
| --- | --- |
| `--json` | Print the resolved setup as JSON. |
| `--plain` | Plain text output (default unless `--json` is set). |

### `mutato status [id]`

| Argument / Flag | Description |
| --- | --- |
| `[id]` | Run ID under `.mutato/runs/` (default: the latest run). |
| `--wait <seconds>` | Block up to `<seconds>` for the run to finish before reporting (returns early when it ends). |
| `--json` | Print the run state as JSON. |

### `mutato survivors [id]`

| Argument / Flag | Description |
| --- | --- |
| `[id]` | Run ID (default: the latest run). |
| `--files <globs>` | Filter to source files matching these globs, with optional `:LINE` / `:START-END` ranges (repeatable or comma-separated). |
| `--group <name>` | Show one group only: `survived`, `untrusted`, `noCoverage` or `ignored` (default: a page of each). |
| `--offset <n>` | Skip `<n>` mutants in each group. |
| `--limit <n>` | Maximum mutants per group (default: `10`, maximum: `100`). |
| `--json` | Print the page as JSON. |

### `mutato mutant <handle>`

| Argument / Flag | Description |
| --- | --- |
| `<handle>` | Mutant handle printed by `mutato survivors`. |
| `--run <id>` | Read from a specific run (default: the newest run containing the handle). |
| `--json` | Print the mutant details as JSON. |

### `mutato recheck <handle>...`

| Argument / Flag | Description |
| --- | --- |
| `<handles>` | One or more mutant handles from `mutato survivors` to re-evaluate in a scoped detached run. |
| `--run <id>` | Run the handles belong to (default: the newest run that has each). |
| `--wait <seconds>` | Wait up to `<seconds>` for the recheck to complete before printing status. |
| `--json` | Print the run state as JSON. |

### `mutato cancel [id]`

| Argument / Flag | Description |
| --- | --- |
| `[id]` | Run ID to cancel (default: the active run in this clone, else the latest). |
| `--json` | Print the run state as JSON. |

### `mutato mcp`

Takes no flags. Starts the stdio MCP server for coding agents. See
[Agents and background runs](/docs/agents/#the-mcp-server).

### `mutato completions script [shell]`

| Argument | Description |
| --- | --- |
| `[shell]` | Shell name: `bash`, `zsh`, `pwsh`, `fish` or `nushell`. Omitted: inferred from `$SHELL` (PowerShell on Windows). |

## Exit codes

Survivors are the expected output of mutation testing, not an error. A completed
run exits `0` regardless of score unless a break threshold is set.

| Code | Meaning |
| --- | --- |
| `0` | The run completed (and cleared `thresholds.break` / `--threshold-break` if set, or missed it by the single mutant [excused on a diff](#the-break-on-a-diff)). |
| `1` | No trustworthy result: red or empty baseline, build or instrumentation failure, unmatched selector, or invalid flag/config. |
| `2` | The score is below `thresholds.break` / `--threshold-break` (only a run with no mutants, or a `--since` run with a single unscored mutant, passes unmeasured). |
| `130` | Aborted with Ctrl-C; partial results are still reported. |

### The break on a diff

A `--since` run often has only a handful of mutants, so a single equivalent
mutant can dominate the percentage. To avoid noisy CI failures, a `--since` run
is excused one undetected mutant (survived or uncovered): it exits `2` only if
the score would *still* be below the break threshold with one more mutant
killed. With `thresholds.break` set to `80`:

| Missed | Score | Exit |
| --- | --- | --- |
| 1 of 3 | 66.7% | `0`, one miss excused |
| 3 of 3 | 0.0% | `2` |
| 9 of 40 | 77.5% | `0`, one miss excused |
| 10 of 40 | 75.0% | `2` |

When a run passes only because of this rule, the summary and reports note it
beside the score (`66.7% · below break (80%), one miss excused on a diff`). If
every mutant in the diff was excluded from the score (unverified survivors or
unconfirmed kills), one such mutant is excused and two or more exit `2`. Runs
without `--since` are excused nothing.

## Environment variables

### Mutato options

| Variable | Effect |
| --- | --- |
| `MUTATO_CACHE_DIR` | Overrides Mutato's cache directory (the default home for run history and precompiled ReadyToRun images). |
| `MUTATO_GUI` | Path to the `mutato-gui` binary launched by `--gui`, replacing the binary bundled beside `mutato`. |
| `MUTATO_SHARED_TEMP` | When set to `1`, test processes share the system's temporary directory instead of each getting its own. |
| `MUTATO_MASCOT` | Default value for `mutato init --mascot`: `auto`, `always` or `never`. |
| `MUTATO_NO_GITHUB_SUMMARY` | When set, disables appending the mutation summary to the GitHub Actions job summary. |
| `MUTATO_NO_ARTIFACT_UPLOAD` | When set, disables automatic HTML report artifact upload in GitHub Actions even when the runtime token is exported. |
| `MUTATO_NO_PR_ARTIFACTS` | When set, disables publishing reports to the GitHub pull request Artifacts tab even when `GITHUB_TOKEN` is set. |
| `MUTATO_GITHUB_ANNOTATIONS` | When set to `1`, a run in GitHub Actions annotates the lines that have surviving mutants. Off by default. |

For bug reports and performance investigation, `MUTATO_TRACE=<file>` writes a
JSON-lines run trace; see [Troubleshooting](/docs/troubleshooting/#collecting-diagnostics-for-a-bug-report).

### Standard environment variables honoured

| Variable | Effect |
| --- | --- |
| `NO_COLOR` | Disables live dashboard redraws and colour output (equivalent to `--plain`) and disables interactive prompts in `init` and `doctor`. |
| `CI` | Disables interactive prompts and live terminal redraws in `init`, `doctor` and runs. |
| `XDG_CACHE_HOME` | On Linux, sets the default parent directory for Mutato's cache (`$XDG_CACHE_HOME/mutato`, falling back to `~/.cache/mutato`) unless `MUTATO_CACHE_DIR` is set. |
| `GITHUB_TOKEN`, `GH_TOKEN` | Used by Mutato in GitHub Actions to publish pull request artifacts (never forwarded to test worker processes). See [Running in CI](/docs/ci/). |
