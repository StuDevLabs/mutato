<div align="center">

<img src="assets/mutato-mascot.svg" alt="The Mutato mascot: a friendly mutant potato" width="208">

# Mutato

**Break your code on purpose.** Mutation testing for .NET.

[![NuGet](https://img.shields.io/nuget/v/mutato?logo=nuget&label=nuget)](https://www.nuget.org/packages/mutato)
[![engine-tests](https://github.com/StuDevLabs/mutato/actions/workflows/engine-tests.yml/badge.svg?branch=main)](https://github.com/StuDevLabs/mutato/actions/workflows/engine-tests.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![Docs](https://img.shields.io/badge/docs-mutato.dev-3fa34d)](https://mutato.dev)

[Website](https://mutato.dev) · [Docs](https://mutato.dev/docs) · [Getting started](https://mutato.dev/docs/getting-started) · [How it works](https://mutato.dev/docs/how-it-works)

<img src="assets/demo.svg" alt="mutato running against the bundled sample project: it discovers the project and test pair itself, builds one instrumented assembly, sweeps its 33 covered mutants across 8 warm lanes in under a second, and reports a 90.9% covered score with three surviving mutants printed as source diffs." width="900">

</div>

---

Your tests think they're good. **Mutato** breeds thousands of tiny, deliberate bugs — *mutants* —
into your code (a flipped `>=`, a swapped `+`, a deleted statement), reruns your suite against each
one, and reports which ones slipped past unnoticed.

A mutant your tests still pass with is a **survivor**: a real gap in your suite, hiding behind a
green checkmark. Line coverage tells you a line *ran*. Mutato tells you whether a test would
actually *notice* if that line were wrong.

> [!NOTE]
> Mutato 0.9 is a preview. It runs end-to-end on real repositories (Polly, Humanizer, Shouldly,
> Brighter, SuperLinq and [many more](docs/)), but the command line, config file and report may
> still change before 1.0.

## Quick start

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

**1. Install the tool** from [nuget.org](https://www.nuget.org/packages/mutato):

```bash
dotnet tool install -g mutato
```

Or run it once without installing: `dnx mutato`. To build it yourself, see
[Building from source](#building-from-source).
For tab completion in bash, zsh, PowerShell, fish or Nushell, see
[Shell completions](https://mutato.dev/docs/getting-started/#shell-completions).

**2. Initialize and run** from the root of the repository you want to test:

```bash
mutato doctor    # optional: check the test projects first (--run also times each suite)
mutato init      # pick projects and write .mutato/config.json (--yes accepts suggestions)
mutato           # your first mutation score
```

`mutato doctor` reports what would make mutation testing slow or noisy: the test framework and
its version, fixed waits and spinning in test code, slow tests, and state that leaks between runs.
[Before getting started](https://mutato.dev/docs/before-getting-started/) explains each finding.

`mutato init` presents suggested target and test projects as checklists (or asks nothing when a
repo has one of each). You can also run `mutato` directly without `init`: with no
`--project`/`--test-project`, it reads `.mutato/config.json` (or `config.jsonc`) if present, and otherwise
auto-discovers the project pair under the current directory. There is
nothing to deploy alongside your tests — the runtime is compiled *into* the instrumented assembly
as injected source.

**3. Start narrow, then widen:**

```bash
mutato --project src/YourLib/YourLib.csproj \
       --test-project test/YourLib.Tests/YourLib.Tests.csproj \
       --filter YourLib.Retry \
       --workers 4
```

## What a run looks like

Here is the demo above (`mutato --no-html`) in `--plain` mode — what CI and pipes get:

```
  discovered: SampleLib/SampleLib.csproj  (tests: SampleLib.Tests/SampleLib.Tests.csproj)
  single-pass: building SampleLib.Tests.csproj (net10.0) + instrumented SampleLib.dll (net10.0) via csc-mutato …
  built + instrumented in 3.9s -> SampleLib.Tests.dll
  precompile: 23 assemblies native (23 from cache, 0 compiled, 1 Debug left to the JIT) in 0.0s
mutato: 67 mutants (67 source-mapped) in all types — 67 warm, 0 cold(.cctor), 8 workers
  second unmutated pass (recheck; --no-recheck skips it): re-running the suite in the same process …
  baseline green (22 tests)
  history   : test code hashed in 0.1s — 22 test(s) by their own code, 0 by all the test code (a name not tied to one method)
  --recheck: unmutated suite ran twice clean, no first-touch-only mutants. State a mutant leaves behind isn't covered; --audit-percent N samples that
  budget    : + 1.71 ms/test of dispatch in the prediction (coverage pass: 66 ms wall over 22 measured cases)
  replay    : 30 kill(s) replayed their failing test with no mutant active in the same worker (0.1s of lane time)

  score     44.8%
  untested  34 of 67 mutants (51%) have no covering test — Operators.cs 34

  mutants   ✓ killed       30  █████████████████████▏
            ✗ survived      3  ██▏
            ○ no-cover     34  ████████████████████████

  phases    build        5.5s  ████████████████████████  89%
            coverage     0.3s  █▍                         5%
            warm         0.3s  █▍                         5%
            wall         6.2s

  workers   8 warm lanes · 33 mutants @ ~26 ms · 0 cold

  3 surviving mutants (test gaps):
╶─ Maths.cs ────────────────────────────────────────────────────
#29  Maths.cs:68:13                     Comparison  [SURVIVED]
      - if (qty > 10)
      + if (qty >= 10)
#30  Maths.cs:68:13                     Comparison  [SURVIVED]
      - if (qty > 10)
      + if (qty <= 10)
#31  Maths.cs:70:20                     Arithmetic  [SURVIVED]
      - return price * 0.9m; // 10% off for bulk
      + return price / 0.9m; // 10% off for bulk

  history   33 mutant(s) → ~/.cache/mutato/history/mutato-cf07973b21b0/SampleLib-5b117bebbef9.bin
```

`Operators.cs` has no tests at all, so the `untested` line calls it out and its 34 uncovered
mutants count as survived in the score (matching Stryker). The three surviving covered mutants all
live in `Maths.Discount`, which the suite executes without truly asserting on: every line runs under
test, yet `if (qty > 10)` can become `if (qty <= 10)` without a single test noticing. That is the
whole point of mutation testing in one method.

By default, every run also writes a self-contained **`.mutato/reports/mutation-report.html`**
(gitignored automatically) showing each survivor as an exact source diff. Reports follow the
standard [Stryker schema](https://stryker-mutator.io/), so `--json` output drops straight into any
Stryker viewer or dashboard. Mutants Mutato leaves out of its score, unverified first-touch survivors,
unconfirmed kills and data-table mutants, are `Ignored` there, with a `statusReason` that starts with
the verdict they had (`unverified: Survived`, `unconfirmed: Killed`, `data-coverage: Killed`), so a
viewer scores the run as the console does. A run that gives no score, because every warm run got stuck in the
suite's set-up, lists all of its mutants that way (`no score: Killed`). Passing `--no-html` prints survivor diffs to the terminal instead, as
above. Pressing `Ctrl-C` aborts gracefully: in-flight mutants finish and the partial report is
still written.

## Why it's different

- **Type-aware mutants.** Operators run against Roslyn's semantic model, so every mutant is a
  compilable, plausible bug rather than type-invalid noise. Anything that fails to compile is
  dropped before the real compiler runs.
- **One compile, not one per mutant.** A transparent `csc` wrapper (`csc-mutato`) rewrites your
  sources mid-build into a *single* instrumented assembly carrying every mutant. Switching the
  active mutant is one static field write (~0 µs).
- **Coverage-filtered, warm execution.** One coverage pass maps tests to mutants; a pool of
  long-lived in-process hosts then reruns only the covering tests in parallel, with adaptive
  timeouts, crash respawn, and cold subprocesses for static-constructor mutants.
- **Zero pollution of your build output.** Instrumented builds are redirected to a private
  `obj/mutato` + `bin/mutato-<config>` tree, so mutated assemblies can never leak into a later
  `pack` or `publish`, and your incremental build state stays intact.
- **Honest about its own verdicts.** Built-in isolation checks and `--audit-percent` measure whether your
  score is genuinely reproducible (see [Trusting the score](#trusting-the-score)).

## How it works

1. **Mutate** — During a normal build, `csc-mutato` rewrites your sources into one assembly
   carrying every mutant, selectable at runtime.
2. **Cover** — A single coverage pass maps which tests reach which mutants.
3. **Run** — Warm in-process hosts activate one mutant at a time and rerun only its covering tests
   in parallel, with adaptive timeouts and crash respawn.
4. **Score** — Killed, survived, timed-out, and no-cover verdicts are tallied into a mutation score
   and report showing exactly where each survivor hides.

For the full walkthrough, see [mutato.dev/docs/how-it-works](https://mutato.dev/docs/how-it-works)
and [`docs/CSC-WRAPPER-SPIKE.md`](docs/CSC-WRAPPER-SPIKE.md) for the source-rewrite front-end.

## Test frameworks

Mutato supports **C#** (full) and **F#** (MVP via `fsc-mutato` — see
[`docs/ROADMAP-MUTATORS-FSHARP.md`](docs/ROADMAP-MUTATORS-FSHARP.md)). It is **MTP-first** and
automatically picks the cheapest host that can run your suite:

| Suite | Host | Notes |
| --- | --- | --- |
| xUnit v3 3.x and 4.x | in-process xUnit runner | Auto-selected first; the suite's own xUnit, discovered once per worker. |
| TUnit | in-process TUnit engine | Auto-selected; skips the MTP pipeline (~85 ms/run saved) while keeping TUnit's hooks, injection, and skips. |
| xUnit v3 on `xunit.v3.core.mtp-v2` (another major, or `--host mtp`) | Microsoft Testing Platform | Framework-agnostic. |
| NUnit 3.14 and later | in-process NUnit framework | Auto-selected; the suite's own NUnit without the VSTest adapter (~50 ms/run saved), so the adapter is optional. A suite that also deploys another framework's VSTest adapter falls back to the VSTest host when no higher-priority host applies. |
| xUnit v2 | in-process xUnit v2 runner | Auto-selected (`host: xunit2`); binds the suite's own `xunit.execution.dotnet.dll` directly with priority-ordered staging and `xunit.runner.json` support, so `xunit.runner.visualstudio` is optional. Suites with a custom `[assembly: Xunit.TestFramework]` or another framework's VSTest adapter fall back to `vstest`. |
| MSTest executable on MTP 2.3.1–2.x | native MSTest on Microsoft.Testing.Platform | Auto-selected (`host: mstest`). Uses MSTest's native runner settings in coverage, warm reruns and cold one-shots. |
| Classic MSTest, or MSTest on another MTP version | in-process VSTest adapter | Compatibility path (`host: vstest`); does not use native MTP runner settings. |
| Older NUnit, custom xUnit v2 frameworks | in-process VSTest adapter | Fallback; no `vstest.console` or `testhost`. |

### Troubleshooting test discovery

If Mutato refuses your suite, or a run aborts with `"baseline ran NO tests"`, ask the suite's own
runner what it sees:

```bash
mutato probe test/My.Tests/bin/Debug/net10.0/My.Tests.dll
```

`probe` launches the test assembly in Microsoft Testing Platform **server mode** — discovery only,
with no tests executed and nothing mutated — and reports the platform version and test count.
Because it speaks JSON over a socket instead of loading platform types, it runs against the
suite's *own* MTP version: a healthy result means the issue is how Mutato hosts the suite, not the
suite itself. Mutato also runs this probe automatically on both failure modes above.

## Configuration

`mutato init` creates a `.mutato/` directory containing `config.json` (whose keys share the CLI flag
names, plural for a list) and a `.gitignore` to keep report output out of source control.

- Any CLI flag overrides the matching config value.
- Relative paths resolve against the directory holding `.mutato/`.
- `--config <file>` points at any other config file.
- A key that takes a list (`projects`, `test-projects`, `files`, `test-classes`, `operators`, …) is
  always a JSON array, even of one.
- `//` comments and trailing commas are allowed (as in `appsettings.json`), unknown keys warn
  rather than fail, and `$schema` enables editor autocomplete and validation.

```json
{
  "$schema": "https://mutato.dev/schema/v1/config.json",
  "projects": ["src/Polly.Core/Polly.Core.csproj"],
  "test-projects": ["test/Polly.Core.Tests/Polly.Core.Tests.csproj"],
  "filter": "Polly.Retry.RetryHelper",
  "files": ["Retry/*.cs"],
  "since": "origin/main",
  "workers": 4,
  "timeout": 10,
  "json-report": ".mutato/reports/report.json",
  "html-report": ".mutato/reports/report.html",
  "thresholds": { "high": 80, "break": 60 },
  "ignore-methods": ["*Exception.ctor", "MyLib.*.Throw*"]
}
```

Key options at a glance:

- **Scoping:** `filter` names namespaces, types or members, `files` matches by source-file glob (optionally to lines), and
  `since` mutates only code changed since a git ref.
- **Limits & thresholds:** `timeout` sets the per-mutant ceiling in seconds. `thresholds` colours
  the summary score, and `break` gates the exit code (see [Exit codes](#exit-codes);
  `--threshold-break <n>` overrides it).
- **Excluding code:**
  - Generated files (`.g.cs`, `.gen.cs`, `.designer.cs`, a header that says "This code was
    generated by …", or an `<auto-generated>` header whose leading comments also say "generat…" or
    "do not edit/modify") are skipped by default; pass `--include-generated` to mutate them anyway.
    A bare `// <auto-generated/>` on its own, as source-package libraries put on their hand-written
    code, doesn't count.
  - The same header check applies to F# files. Checked-in generator output that doesn't say it is
    generated goes in `exclude-files` (`--exclude-files`), globs like `files` that are never mutated,
    whatever `files` and `--include-generated` say.
  - Any type, member, or local function marked `[ExcludeFromCodeCoverage]` is never mutated.
  - A member that calls InlineIL.Fody (`IL.Emit…`, `IL.Return<T>()`) is never mutated (C# only): the
    weaver reads its compiled IL for exact patterns, and a mutant there fails the build.
  - `ignore-methods` (C# only, config only) skips calls matching Stryker.NET-style globs (`*`
    matches within a dotted segment, patterns match the end of the name, constructors are
    `Type.ctor`). Matching applies to both the call as written and its resolved
    `Namespace.Type.Method`: no mutant is created inside the call, and removing the call is not a
    mutant either.
  - `exclude-operators` (C# only, config only) turns operators off for the whole project, by the
    names the report shows: `["block-removal", "string"]`.
  - A `// mutation disable` comment (C# only) takes the mutants out of one statement, or of the
    rest of a block until `// mutation restore`, with an optional `: reason`. The reports list
    those mutants as Ignored, and the score leaves them out.

Full option reference: [mutato.dev/docs/configuration](https://mutato.dev/docs/configuration).

### Migrating from Stryker.NET

When `mutato init` finds a `stryker-config.json` (in the current directory or the test project's
folder), it offers to import compatible settings:

- **Imported:** `thresholds.high`/`break`, `since` target, `concurrency` → `workers`,
  `configuration`, `target-framework`, `ignore-methods`, `ignore-mutations` → `exclude-operators`,
  compatible `mutate` globs → `files` (and `!` exclusions → `exclude-files`), and
  `test-projects` (pre-checked in the checklist). Anything else is listed as not imported.
- **`// Stryker disable` comments:** Mutato reads them as Stryker.NET does, so the same mutants
  stay out of the score, listed as Ignored with the comment's reason.
- **Automation flags:** Interactive terminals prompt before importing; non-interactive runs skip
  import by default. Pass `--from-stryker [path]` to import without asking, or `--no-stryker` to
  skip it.

See the full mapping table at
[mutato.dev/docs/migrating-from-stryker](https://mutato.dev/docs/migrating-from-stryker/).

### Flags worth knowing

| Flag | What it does |
| --- | --- |
| `--filter <selectors>` / `--files <glob>` | Scope by namespace, type or member (`--filter "MyLib.Parser.Parse(string)"`), or by source file, optionally to a line range (`--files "src/Parser.cs:120-180"`). An entry that names nothing stops the run with the nearest names. |
| `--exclude-files <glob>` | Never mutate matching source files (checked-in generator output); not a scope, so it applies under any `--files`. |
| `--since <git-ref>` | Mutate only code changed since a git ref (merge-base semantics, uncommitted edits included) — ideal for PR gates. `--since auto` picks the base itself: the pull request's in GitHub Actions, the default branch on your machine. The score is the changed lines', and every report says so. See [`docs/SINCE-SCOPE.md`](docs/SINCE-SCOPE.md). |
| `--host <xunit\|xunit2\|mtp\|tunit\|nunit\|mstest\|vstest>` | Override auto-detected test host (see note below). |
| `--workers <n>` / `--timeout <s>` | Warm lane count and per-mutant timeout ceiling. |
| `--configuration <name>` | Build configuration (default `Debug`). Use `Release` for suites that only pass optimised, or to skip `#if DEBUG` code. |
| `--json` / `--html` / `--no-html` | Control report outputs. |
| `--sarif <path>` | Write surviving and uncovered mutants as a SARIF 2.1.0 log, for GitHub code scanning. |
| `--plain` | Byte-stable, non-interactive output for CI and pipes. |
| `--threshold-break <n>` | Exit `2` when the score falls below `n`% (overrides `thresholds.break`). A `--since` run is [excused one miss](#exit-codes). |

> [!TIP]
> **When to override `--host`:** TUnit suites default to `tunit` (TUnit's in-process engine; `tunit-runner` still works as an older spelling).
> NUnit 3.14+ suites default to `nunit` (the framework driven in-process) unless another
> framework's VSTest adapter is beside the tests; when NUnit3TestAdapter is deployed, `--host vstest`
> runs them through it instead.
> xUnit v2 suites default to `xunit2` (the suite's own `xunit.execution.dotnet.dll` driven in-process)
> unless a custom `[assembly: Xunit.TestFramework]` or another framework's VSTest adapter is present;
> `--host vstest` runs them through `xunit.runner.visualstudio` instead.
> A native MSTest app on MTP 2.3.1 or later in the 2.x series uses `mstest` with auto selection or `--host mtp`.
> `--host vstest` explicitly selects the compatibility adapter.
>
> Whatever the host, the tests run inside their own test app (`dotnet exec tests.dll`) on the runtime and with the
> settings its `runtimeconfig.json` names, with Mutato's small worker loaded as a .NET startup hook. None of Mutato's
> own dependencies is ever in the tests' process, so a suite can ship any version of Roslyn, FSharp.Core or a test
> framework. Tests that target a runtime older than .NET 8 run on the newest .NET installed instead.

The native MSTest host reads the built `<test-assembly>.testconfig.json` (copied from
`testconfig.json` by MTP) and the project's MSBuild `RunSettingsFilePath`, resolved relative to
the test project. This includes MSTest settings, test run parameters, and test environment
variables. MSTest itself rejects configuring its settings in both formats at once. Mutato
combines `--test-class` with a configured MSTest filter and runs tests serially *within* each
worker for coverage attribution; `--workers` still controls concurrency across mutants.
It ignores MTP's `maximum-failed-tests` setting because MSTest's native stop would also
stop subsequent runs in the same worker, and checks `minimum-expected-tests` only on the
baseline, and only when no `--test-class` selection narrows it. Cold one-shots use Mutato's existing first-failure
handling. Mutato registers MSTest, not the test app's optional retry, coverage or reporting extensions, so it
leaves out their `commandLineOptions` (such as `report-trx`) and names them at setup. An app that calls
`AddMSTest` itself is refused: its assembly list is the app's own code, which Mutato doesn't run.

### Run history

Mutato stores per-mutant verdicts and killing tests in your user cache (`~/.cache/mutato`,
`~/Library/Caches/mutato`, or `%LOCALAPPDATA%\mutato`), shared by every clone and worktree of a
repository so it never needs committing:

- **Faster reruns:** The next run tries each mutant's previous killer first (every kill is still
  re-observed in the current run). Pass `--no-history` to skip history for a single run.
- **Reused verdicts, opt-in:** With `--reuse`, a survivor whose own code is unchanged runs only the
  covering tests that are new or changed since it survived, and none when nothing is. Kills are
  always run again. It doesn't see changes elsewhere in the code under test, files a test reads or
  package versions, so it is off by default.
- **Flakiness detection:** Each run flags mutants whose verdict flipped between survived and killed
  when neither the code nor its covering tests changed — pointing straight at a flaky test or
  leftover worker state.

In CI, pull request jobs don't need the history: `--since` already limits them to the changed lines. A
scheduled job that scores the whole target can keep it, by pointing `MUTATO_CACHE_DIR` at a cached
directory and passing `--reuse`. On GitHub Actions:

```yaml
- uses: actions/cache/restore@v4
  with:
    path: ${{ runner.temp }}/mutato-cache/history
    key: mutato-history-${{ runner.os }}-${{ runner.arch }}-MyLib-${{ github.run_id }}
    restore-keys: mutato-history-${{ runner.os }}-${{ runner.arch }}-MyLib-

- run: mutato --reuse --plain
  env:
    MUTATO_CACHE_DIR: ${{ runner.temp }}/mutato-cache

- if: always()
  uses: actions/cache/save@v4
  with:
    path: ${{ runner.temp }}/mutato-cache/history
    key: mutato-history-${{ runner.os }}-${{ runner.arch }}-MyLib-${{ github.run_id }}
```

Each run saves under a unique key (GitHub caches are immutable) and the next restores the newest.
Name the project and any matrix value in the key, so jobs don't restore each other's history. We
suggest a weekly run with `--no-reuse`, which re-runs every mutant. See
[mutato.dev/docs/performance-and-history](https://mutato.dev/docs/performance-and-history/).

### GitHub Actions job summary

In GitHub Actions a run writes its score, its counts, the surviving mutants (linked to their lines) and a score per
file into the job summary, with nothing to configure. One `actions/github-script` step before it also has the HTML
report uploaded as an artifact and linked from there. See
[mutato.dev/docs/ci](https://mutato.dev/docs/ci/).

### Exit codes

Survivors are normal mutation-testing output, not a failure: a completed run exits `0` regardless
of score unless a break threshold is set.

| Code | Meaning |
| --- | --- |
| `0` | Completed (and cleared `thresholds.break`, if set, or was [excused one miss on a diff](#exit-codes)). |
| `1` | No trustworthy result: red or empty baseline, build/instrumentation failure, or invalid flag/config. |
| `2` | Score fell below `thresholds.break` / `--threshold-break` (only a run with no mutants, or a `--since` run with a single unscored one, passes unmeasured). |
| `130` | Aborted with `Ctrl-C`; partial results are still reported. |

A `--since` run is excused one undetected mutant (survived or uncovered), because one can decide the score of a small
diff: it exits `2` only if the score would still be below the break with one more mutant killed. At a break of 80, 1 of
3 missed passes, and 3 of 3 fails. A run that passes only that way says so beside its score: `66.7% · below break
(80%), one miss excused on a diff`.

## Trusting the score

A warm lane is one long-lived process draining many mutants, so state cached on first touch gets
frozen by whichever mutant hits it first — which can fabricate verdicts in *both* directions.

### Static routing for type initialization

Static constructors, static field/property initializers, and private helpers reached **only** from
them run once per process, before any warm mutant is active. The C# rewriter statically routes all
of their mutants to cold one-shot subprocesses so they get real verdicts without extra
measurement.

This analysis is deliberately conservative: helpers with any other caller, methods referenced as
delegates/method groups or via `nameof`/strings, non-private/virtual/interface members, and lambdas
that may execute later stay warm and are covered by the runtime checks below.

### Runtime isolation checks

Five checks measure warm-lane isolation instead of assuming it away:

- **Second baseline pass** *(default on; `--no-recheck` skips, `--recheck` forces)* — Runs the
  unmutated suite twice in one process. If pass 2 fails, the suite isn't idempotent in-process and
  Mutato warns that verdicts aren't reproducible. Mutants reached only on first touch (static
  memos, `Lazy<T>`, one-time registration) are detected and rerouted to cold one-shot runs.
  - Because this adds one serial suite run, it stands down automatically (and prints why) when the
    coverage pass alone exceeds one minute.
  - On a run scoped by `--since`, `--files` or `--filter`, the pass re-runs only the tests that reach the run's
    mutants, since the warm lanes run no others. `--recheck` re-runs the whole suite.
  - Once two consecutive clean passes are recorded and the test output directory hasn't changed,
    Mutato reuses the [run history](#run-history)'s result and re-verifies every fifth run.
  - Skipping the pass saves time, but unrouted first-touch mutants (memos, `Lazy<T>`, dependency
    state) can appear as false survivors.
- **Clean replay** *(default on; `MUTATO_CLEAN_REPLAY=0` disables)* — Replays a warm kill's failing
  test in the same worker with no mutant active. If it still fails, an earlier mutant poisoned the
  worker (typically via a stale cache), so Mutato recycles the worker and re-decides the mutant in
  a fresh one. A kill verified in a fresh worker whose replay fails still stands, and its worker is
  replaced so it can't taint the next mutant.
  - Overhead: ~6–11% warm-lane time on VSTest suites, ~20–26% on MTP suites (per-request overhead).
    Repeat runs skip replays for kills already seen by the same test in [run history](#run-history).
- **Unreached recheck** *(default on; `MUTATO_UNREACHED_RECHECK=0` disables)* — The runtime notes
  whether, and in which tests, the active mutant's own code ran. A warm survivor whose code didn't run
  in some or all of its passing tests (they found what that code builds already cached in the worker:
  a pattern cache, a table filled on first use) wasn't tested by them, so Mutato reads it again in a
  fresh worker, where the mutant is active before anything is cached. A kill there is vetted like any
  other fresh read's. This catches what the second baseline pass can't: caches keyed on input, and
  suites the pass stands down on. First-touch mutants the pass left warm over its budget have a read
  of their own (below).
  - Overhead: 2–8% of warm-lane time on NodaTime.Text, Cronos, SmartFormat and Scriban.
- **First-touch read** *(default on; `MUTATO_FIRST_TOUCH_READ=0` disables)* — A survivor among the
  first-touch mutants the second baseline pass left warm over its budget is read again in a fresh
  worker, where the mutant is active before anything is cached. That read runs every test covering
  a warm mutant in the same source file: its own covering tests are whichever built the cache, seldom
  the one that would catch it. A kill there is vetted like any other fresh read's, and the file's
  tests must also pass in the same order with no mutant active, so it isn't one test failing after
  another; if they don't, the read is void and the warm verdict stands. Such a kill counts.
  A survivor stays unverified (out of the score), since a suite whose tests depend on what ran before
  them can pass a subset that the whole suite would fail.
  - Against sending every first-touch mutant cold: Scriban 40 of 46 kills, Fluid all, Humanizer 215
    of 457, with no false kill. Each read costs 0.35–1 s, against 4–30 s for a cold run.
- **Shared-failure check** *(default on for MTP; `MUTATO_SHARED_FAILURES=0|1`)* — Re-decides a kill
  in a fresh worker when its failing test produces the exact same failure message as another mutant
  (in another file or the same worker), until a fresh worker proves the failure belongs to the
  mutant. This catches xUnit's MTP teardown message (`"Waiting 10 seconds for foreground threads to
  exit."`) leaking into the next run's captured console. Stops checking new failures after 40
  consecutive unoverturned checks.
- **Alone re-score** *(always on)* — A kill by timeout or hard kill beside other lanes may be a busy
  machine's doing, so it is read again with nothing else running, once the sweep is over. The pass
  stops after 5 in a row are killed again. Any it didn't reach are reported as unconfirmed kills, out
  of the score; scope a run to them with `--workers 1` to decide them.
- **Order audit** *(opt-in: `--audit-percent <percent>`)* — Re-decides a deterministic slice of warm
  mutants in a second pass with different lane assignments and reports any whose verdict changed
  from execution order alone.

Background and the real-world reproduction behind these checks:
[`docs/REALWORLD-CSLA-ISOLATION.md`](docs/REALWORLD-CSLA-ISOLATION.md).

### Framework quirks (Verify)

Some test libraries intentionally refuse a second run in the same process. Mutato handles
[Verify](https://github.com/VerifyTests/Verify) automatically: inside its test hosts, Mutato calls
`VerifierSettings.DisableRequireUniquePrefix()` before the first verification (logged on a `quirks`
line) without modifying your project. On older Verify versions without that switch (v11–18), Mutato
runs the idempotence check even under `--no-recheck` and reports whether warm verdicts can be
trusted.

Every process that runs your suite also starts with `Verify_AssertOnly=true` and `Verify_FailFast=true`, the
modes Verify 33.9 added for external runners. On Verify 33.9+ a failing snapshot test writes no `.received.` file
beside your sources, `AutoVerify` can't accept a mutant's output as the new snapshot, and a mismatch fails without
building a diff, so kills are final and cheaper. Older Verify ignores the variables; Mutato then rechecks kills that
name a `.received.` file (two lanes can share one) and deletes the files the run left behind. Upgrading to Verify
33.9+ is recommended. Set `MUTATO_NO_QUIRKS=1` to disable all of this handling.

## Cooperative hooks (optional)

Some mutants don't fail — they *hang* (inflated delays, broken completion conditions). The outer
timeout always catches them, but referencing the optional **`Mutato.Testing`** package
(`mutato init --hooks`) lets you turn many hangs into fast in-process kills by reporting operation
magnitudes where tests already control time. The library is inert during normal test runs. See
[mutato.dev/docs/hooks](https://mutato.dev/docs/hooks).

## Use with an agent

### Built-in MCP server

Add Mutato's built-in MCP server in one line so an agent can inspect configuration, start and wait
on runs, list and view survivors, recheck them after adding tests, and cancel runs (the server
never edits your code — the agent writes the tests):

```bash
claude mcp add mutato -- dnx --yes mutato mcp
```

> [!NOTE]
> On Windows, where `dnx` is a `.cmd` shim, invoke it through `cmd`:
> `claude mcp add mutato -- cmd /c dnx --yes mutato mcp`

### Detached CLI workflow

Agents with shell access (or scripts) can drive the same workflow directly. Because runs can take
minutes to hours, start them detached and inspect them as they progress:

```bash
mutato run --detach            # start in background (scoped to changes vs default branch)
mutato status --wait 60        # poll phase, progress, ETA, or final summary
mutato survivors               # page through survived / untrusted / no-coverage handles
mutato mutant <handle>         # show one mutant's diff, reason, and covering tests
mutato recheck <handle>...     # re-verify specific mutants after adding tests
mutato cancel                  # graceful stop (like Ctrl-C); partial results stay readable
```

Detached runs outlive the shell that started them and store status, logs, and reports in
`.mutato/runs/<id>/`. Without `--since`, `--files`, or `--filter`, a detached run mutates only
working-tree changes against the default branch (pass `--all` for the whole repo), running one at a
time per clone. See [mutato.dev/docs/agents](https://mutato.dev/docs/agents).

## Documentation

| Where | What's there |
| --- | --- |
| [mutato.dev/docs](https://mutato.dev/docs) | User docs: install, configure, hooks, how it works |
| [`docs/ROADMAP.md`](docs/ROADMAP.md) | Where this is going (M1 ship → M2 CI → M3 mutant control → …) |
| [`docs/ROADMAP-MUTATORS.md`](docs/ROADMAP-MUTATORS.md) | The mutation operator catalog: shipped, opt-in, rejected |
| [`docs/ENGINE-REGRESSION-HARNESS.md`](docs/ENGINE-REGRESSION-HARNESS.md) | The test suites and what each fixture pins |
| [`docs/FINDINGS-AND-PLAN.md`](docs/FINDINGS-AND-PLAN.md) | The original writeup and Stryker comparison |
| `docs/REALWORLD-*.md` | One writeup per real repository Mutato has been run against |

## Building from source

Needs the SDK version in `global.json`: `10.0.404` or a later 10.0 feature band (an SDK 11 alone won't do).

```bash
git clone https://github.com/StuDevLabs/mutato
cd mutato

# A new version for every build: NuGet caches a package by id and version, so reusing one
# would install the previous build. 0.0.0-local also never mixes it up with a published release.
v=0.0.0-local.$(date +%Y%m%d%H%M%S)

dotnet pack src/Mutato.Runtime -c Release -p:Version=$v   # -> artifacts/Mutato.Runtime.*.nupkg
dotnet pack src/Mutato.Testing -c Release -p:Version=$v   # -> artifacts/Mutato.Testing.*.nupkg
dotnet pack src/Mutato.Cli -c Release -p:Version=$v       # -> artifacts/mutato.*.nupkg (one per RID)
dotnet tool install -g --add-source artifacts mutato --version $v --allow-downgrade
```

Releases are cut by tagging `v<Version>`; see [`.github/workflows/release.yml`](.github/workflows/release.yml)
and [CHANGELOG.md](CHANGELOG.md). Each release is also a
[GitHub Release](https://github.com/StuDevLabs/mutato/releases) carrying that version's changelog.

## Contributing

Issues and PRs are welcome — see [CONTRIBUTING.md](CONTRIBUTING.md) for the repo layout, how to
build and run the test suites, and what a good change looks like.

The most valuable contribution right now is a **real-world run**: point Mutato at a repository it
hasn't seen yet and tell us what broke. Bug reports are most helpful with the target repo (or a
minimal reproduction), the `mutato` command line, and the `--plain` output.

## License

[MIT](LICENSE) © Stuart Lang
