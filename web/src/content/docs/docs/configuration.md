---
title: Configuration
description: The .mutato/config.json file format, JSON Schema, extends inheritance, thresholds, and MSBuild properties.
---

`mutato init` creates a `.mutato/` directory next to your solution containing
`config.json` and a `.gitignore` that keeps report output (`.mutato/reports/`
and `.mutato/runs/`) out of source control.

Config keys share the CLI flag names, except that list keys are plural
(`projects` for `--project`) and a few keys spell out what they hold
(`json-report` for `--json`). Any CLI flag overrides the matching config value,
and relative paths resolve against the directory holding `.mutato/`.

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

## File discovery, comments, and JSON Schema

- **Default locations:** Mutato reads `.mutato/config.json` or
  `.mutato/config.jsonc` automatically. If both exist, Mutato refuses to run so
  it never guesses which one is authoritative.
- **Explicit path:** `--config <file>` reads any config file under any name;
  relative paths inside a file outside `.mutato/` resolve against that file's
  own folder.
- **Comments and trailing commas:** `//` comments and trailing commas are
  allowed, matching `appsettings.json` and `launchSettings.json`. `mutato init`
  writes `config.json` with optional settings commented out; rename it to
  `config.jsonc` (`git mv`) if you want GitHub's file view to highlight comments
  without warnings.
- **Editor support:** The `$schema` URL points at
  [mutato.dev/schema/v1/config.json](https://mutato.dev/schema/v1/config.json),
  enabling autocompletion, hover docs, typo checks, and comment support in VS
  Code and Rider.
- **Unknown keys:** Unknown keys print a warning naming the file rather than
  failing the run.
- **List keys:** Every key that takes a list (`projects`, `test-projects`,
  `files`, `exclude-files`, `test-classes`, `exclude-test-classes`,
  `exclude-tests`, `exclude-test-categories`, `operators`,
  `ignore-methods`, `exclude-operators`) is always a JSON array, even for one
  entry.

## All configuration keys

| Key | Type | CLI flag | Details |
| --- | --- | --- | --- |
| `$schema` | `string` | — | JSON Schema URL (`https://mutato.dev/schema/v1/config.json`). |
| `extends` | `string` | — | Relative path to a parent config file. See [Sharing keys with `extends`](#sharing-keys-with-extends). |
| `projects` | `string[]` | `--project` (repeated) | Target projects to mutate. Auto-discovered when omitted. See [Multiple projects](/docs/scoping/#multiple-projects-and-test-projects). |
| `test-projects` | `string[]` | `--test-project` (repeated) | Test projects to build and run in order. Auto-discovered when omitted. See [Multiple projects](/docs/scoping/#multiple-projects-and-test-projects). |
| `test-assembly` | `string` | `--test-assembly`, `--tests` | Prebuilt test assembly (`.dll`), skipping the test project build. |
| `target-framework` | `string` | `--target-framework`, `--tf` | Target framework moniker to build (default: the test project's newest). |
| `configuration` | `string` | `--configuration`, `-c` | MSBuild configuration (default: `"Debug"`). Match the configuration your CI tests against. |
| `msbuild-properties` | `object` | `--msbuild-property`, `-p` | MSBuild global properties passed to builds and evaluations. See [`msbuild-properties`](#msbuild-properties). |
| `filter` | `string` | `--filter` | Comma-separated namespaces, types, or members to mutate. See [Scoping runs](/docs/scoping/#scoping-by-namespace-type-or-member---filter). |
| `files` | `string[]` | `--files` | Source file globs, optionally with `:LINE` or `:START-END` ranges. See [Scoping runs](/docs/scoping/#scoping-by-file-and-line-range---files). |
| `exclude-files` | `string[]` | `--exclude-files` | Source file globs never to mutate (not a scope; wins over `files` and `include-generated`). See [Excluding code](/docs/excluding-code/#excluding-files-exclude-files). |
| `since` | `string` | `--since` | Mutate only lines changed since a git ref, or `"auto"`. See [Scoping to git changes](/docs/scoping/#scoping-to-git-changes---since-and---since-auto). |
| `test-classes` | `string[]` | `--test-class` | Test class patterns to include. See [Selecting tests](/docs/scoping/#selecting-and-excluding-tests---test-class----exclude-test-class). |
| `exclude-test-classes` | `string[]` | `--exclude-test-class` | Test class patterns to exclude (wins over `test-classes`). See [Selecting tests](/docs/scoping/#selecting-and-excluding-tests---test-class----exclude-test-class). |
| `exclude-tests` | `string[]` | `--exclude-test` | Single tests to exclude, by class and method. See [Single tests](/docs/scoping/#single-tests---exclude-test). |
| `exclude-test-categories` | `string[]` | `--exclude-test-category` | Test categories to exclude: `Slow`, or `Name=Value` for another trait. See [Categories](/docs/scoping/#categories---exclude-test-category). |
| `host` | `string` | `--host` | `"auto"` (default), `"xunit"`, `"tunit"` (alias `"tunit-runner"`), `"nunit"`, `"mstest"`, `"mtp"`, or `"vstest"`. See [Test frameworks and hosts](/docs/test-frameworks/). |
| `workers` | `integer` | `--workers`, `-w` | Parallel warm worker count (also caps cold runs). See [Worker concurrency](/docs/performance-and-history/#worker-concurrency-and-memory-sizing). |
| `timeout` | `integer` | `--timeout` | Per-mutant budget ceiling in seconds (default: `10`, minimum `2`). |
| `recheck` | `boolean` | `--recheck` / `--no-recheck` | Force or skip the second unmutated baseline pass. Default: auto (on when coverage takes ≤ 60 s). See [Trusting the score](/docs/trusting-the-score/). |
| `audit-percent` | `integer` | `--audit-percent`, `--audit` | Percentage (`0`–`100`) of warm mutants to re-decide in a second pass with different lane groupings. Default: `0`. See [Trusting the score](/docs/trusting-the-score/). |
| `operators` | `string[]` | `--<operator>` | Opt-in mutation operators to enable, by flag name (e.g. `["guard-removal", "call-removal"]`). See [Mutation operators](/docs/operators/#opt-in-c-operators) and [F# support](/docs/fsharp/#opt-in-f-operators). |
| `data-detail` | `boolean` | `--data-detail` | Expand large static data and range tables into a separate score-excluded data-coverage bucket. Default: `false`. |
| `ignore-methods` | `string[]` | *(config only)* | C# only. Stryker-style globs for calls to leave unmutated. See [Ignoring method calls](/docs/excluding-code/#ignoring-method-calls-ignore-methods). |
| `exclude-operators` | `string[]` | *(config only)* | C# only. Operators turned off project-wide, by report name or kebab-case. See [Disabling operators](/docs/excluding-code/#disabling-operators-project-wide-exclude-operators). |
| `include-generated` | `boolean` | `--include-generated` | Mutate generated source files too. Default: `false`. See [Generated files](/docs/excluding-code/#generated-files). |
| `json-report` | `string` | `--json` | Path for the Stryker-schema JSON report. See [Reports and live GUI](/docs/reports-and-gui/#stryker-json-report---json). |
| `sarif-report` | `string` | `--sarif` | Path for the SARIF 2.1.0 log of surviving and uncovered mutants. See [Reports and live GUI](/docs/reports-and-gui/#sarif-report---sarif). |
| `html-report` | `string` | `--html` | Path for the self-contained HTML report (default: `.mutato/reports/mutation-report.html`). See [Reports and live GUI](/docs/reports-and-gui/#the-self-contained-html-report). |
| `history` | `string` | `--history` | Custom path for the run history file. See [Run history](/docs/performance-and-history/#run-history). |
| `reuse` | `boolean` | `--reuse` / `--no-reuse` | Reuse steady survivors and repeated hangs from run history (`true`), disable all history reuse (`false`), or unset (default: observe every verdict, still use killer ordering and second-pass memory). See [Reusing steady verdicts](/docs/performance-and-history/#reusing-steady-verdicts---reuse). |
| `await-guard` | `boolean` | `--no-await-guard` | C# only. Route task waits in target code through Mutato's deadline guard. Default: `true`. See [How it works](/docs/how-it-works/). |
| `precompile` | `boolean` | `--no-precompile` | Precompile optimised test-output assemblies with `crossgen2`. Default: `true`. See [Precompiling the suite](/docs/performance-and-history/#precompiling-the-suite-crossgen2). |
| `optimize` | `boolean` | `--no-optimize` | C# only. Compile mutated targets with `/optimize+`. Default: `true`. See [Optimised code under test](/docs/performance-and-history/#optimised-code-under-test). |
| `thresholds` | `object` | `--threshold-break` | `{ "high": 80, "break": 60 }` — score colouring and CI break gate. See [`thresholds`](#thresholds). |

### Renamed keys

A config still using an older singular or short key name (`project`,
`test-project`, `test-class`, `exclude-test-class`, `exclude-test`,
`exclude-test-category`, `tests`, `tf`, `audit`,
`json`, `html`) is refused with the current key name rather than silently
ignored.

### Operators in config vs CLI

Opt-in operators each have a CLI flag (`--guard-removal`, `--numeric-literals`,
…) and share one `operators` array in config using the same names:

```json
"operators": ["guard-removal", "call-removal"]
```

A CLI operator flag turns that operator on regardless of what `operators` in the
config says. An unrecognised entry in `operators` prints a warning.

## Sharing keys with `extends`

A second config (for a nightly run with stricter thresholds, or a target that
needs different operators) can inherit from another file:

```json
{
  "$schema": "https://mutato.dev/schema/v1/config.json",
  "extends": "config.json",
  "exclude-operators": [],
  "thresholds": { "break": 90 }
}
```

Saved as `.mutato/config.nightly.json` and invoked with
`mutato --config .mutato/config.nightly.json`, it inherits every key from
`.mutato/config.json` except what it overrides. `extends` resolves relative to
the folder of the file declaring it, and parents can extend another config in
turn.

Merging rules:

- Any key set in the child replaces the inherited value or whole list. Lists are
  not concatenated, and `[]` clears an inherited list.
- `thresholds` merges key by key: `{ "break": 90 }` keeps an inherited `high`.
- Each file's relative paths resolve as if that file were read on its own
  (against the folder holding `.mutato/` for files inside `.mutato/`, otherwise
  the file's own folder).
- There is no way to unset an inherited scalar key except by setting another
  value (or `null` for an individual key inside `msbuild-properties`).
- A missing parent or a cycle stops the run with exit 1 and names the file.
- CLI flags override the final merged config.

## `thresholds`

`thresholds` takes `high` and `break` (integers `0`–`100`):

```json
"thresholds": {
  "high": 80,
  "break": 60
}
```

- **Score colours** (terminal summary, HTML report, GitHub job summary): green
  at or above `high`, red below `break`, amber in between. With `break` alone,
  passing scores are green. If `--threshold-break` raises `break` above `high`,
  `high` is raised to match so a failing score is never green.
- **Exit gate:** A score below `break` exits `2` (`--threshold-break <n>`
  overrides `thresholds.break`). A `--since` run is excused one undetected mutant
  so a single equivalent mutant doesn't fail a small diff; see
  [Exit codes](/docs/cli-reference/#exit-codes).
- **No-coverage mutants:** Mutants with no covering test count as survived in
  the score (matching Stryker). When more than 10% of mutants have no covering
  test, the summary names the files they sit in.

## `msbuild-properties`

By default, Mutato passes a small set of non-authoritative MSBuild properties
during instrumented builds so style analyzers, SourceLink, and
warnings-as-errors don't reject synthetic mutation code:

`RunAnalyzers`, `TreatWarningsAsErrors`, `WarningsAsErrors`,
`EnforceCodeStyleInBuild`, `CodeAnalysisTreatWarningsAsErrors`,
`EnableSourceLink`, and `EmbedUntrackedSources`.

Use `msbuild-properties` (or repeatable `-p:Name=Value` / `--msbuild-property`
flags) to pass custom build properties or override those defaults. Setting a
property to `null` in config omits Mutato's default or an inherited parent value
so the project's own MSBuild configuration decides:

```json
"msbuild-properties": {
  "EnableSourceLink": null,
  "MyFeatureFlag": "true"
}
```

CLI `-p` flags merge per key on top of `msbuild-properties`.

## Where related topics moved

Detailed guides for the larger configuration subsystems live on their own pages:

- **Scoping & test selection** (`filter`, `files`, `since`, multi-project runs, `test-classes`): [Scoping runs and selecting tests](/docs/scoping/)
- **Exclusions & disable comments** (`exclude-files`, `ignore-methods`, `exclude-operators`, `// mutation disable`): [Excluding and disabling mutants](/docs/excluding-code/)
- **Stryker.NET import & comment mapping**: [Migrating from Stryker.NET](/docs/migrating-from-stryker/)
- **Run history, `--reuse`, precompilation, `/optimize+`, and workers**: [Performance and run history](/docs/performance-and-history/)
- **Test hosts (`xunit`, `xunit2`, `tunit`, `nunit`, `mstest`, `mtp`, `vstest`)**: [Test frameworks and hosts](/docs/test-frameworks/)
- **CLI flags, exit codes, and environment variables**: [CLI reference](/docs/cli-reference/)
