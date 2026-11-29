<div align="center">

<img src="assets/mutato-mascot.svg" alt="The Mutato mascot: a friendly mutant potato" width="190">

# Mutato

**Break your code on purpose.** Mutation testing for .NET.

[![engine-tests](https://github.com/StuDevLabs/mutato/actions/workflows/engine-tests.yml/badge.svg?branch=main)](https://github.com/StuDevLabs/mutato/actions/workflows/engine-tests.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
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
> Mutato is an active prototype. It runs end-to-end on real repositories (Polly, Humanizer,
> Shouldly, Brighter, SuperLinq and [many more](docs/)), but the packages are **not on nuget.org
> yet** — install from source, as below. Interfaces and packaging may still change.

## Quick start

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download) (`10.0.302` or newer).

```bash
git clone https://github.com/StuDevLabs/mutato
cd mutato

dotnet pack src/Mutato.Cli -c Release          # -> artifacts/dotnet-mutato.<rid>.*.nupkg
dotnet pack src/Mutato.Testing -c Release      # -> artifacts/Mutato.Testing.*.nupkg (+ Runtime)
dotnet tool install -g --add-source artifacts dotnet-mutato --prerelease
```

Then, from the root of the repository you want to test:

```bash
mutato init      # pick the projects to mutate, then the test projects that reach them,
                 # and write .mutato/config.json (two checklists with suggestions checked;
                 # a repo with one of each asks nothing; --yes takes the suggestions)
mutato           # your first mutation score
```

`mutato` works without `init` too: with no `--project`/`--tests-project` it reads
`.mutato/config.json` (or a legacy `./mutation-config.json`) if present, otherwise auto-discovers
the target and test project pair under the current directory. There is nothing to deploy alongside your tests — the runtime is compiled
*into* the instrumented assembly as injected source.

Start narrow, then widen:

```bash
mutato --project src/YourLib/YourLib.csproj \
       --tests-project test/YourLib.Tests/YourLib.Tests.csproj \
       --filter YourLib.Retry \
       --workers 4
```

## What a run looks like

That's the demo above (`mutato --no-html`), in `--plain` form — what CI and pipes get:

```
  discovered: SampleLib/SampleLib.csproj  (tests: SampleLib.Tests/SampleLib.Tests.csproj)
  single-pass: building SampleLib.Tests.csproj (net10.0) + instrumented SampleLib.dll (net10.0) via csc-mutato …
  built + instrumented in 3.9s -> SampleLib.Tests.dll
  precompile: 23 assemblies native (23 from cache, 0 compiled, 1 Debug left to the JIT) in 0.0s
mutato: 67 mutants (67 source-mapped) in all types — 67 warm, 0 cold(.cctor), 8 workers
  second unmutated pass (recheck; --no-recheck skips it): re-running the suite in the same process …
  baseline green (22 tests)
  history   : test code hashed in 0.1s — 22 test(s) by their own code, 0 by all the test code (a name not tied to one method)
  --recheck: unmutated suite ran twice clean, no first-touch-only mutants. State a mutant leaves behind isn't covered; --audit N samples that
  budget    : + 1.71 ms/test of dispatch in the prediction (coverage pass: 66 ms wall over 22 measured cases)
  replay    : 30 kill(s) replayed their failing test with no mutant active in the same worker (0.1s of lane time)

  score     90.9% covered · nice and tight where tested · 44.8% of all mutants (34 no-cover)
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

The covered score is about the code the tests reach. `Operators.cs` has no tests at all, so the
`untested` line names it and the all-mutants score counts its 34 mutants as survived. The three
survivors are all in `Maths.Discount`, which the sample suite calls but never really asserts on.
Every line of it runs under test, and yet `if (qty > 10)` can become `if (qty <= 10)` without a
single test noticing. That is the whole point of the tool in one method.

Every run also writes a self-contained **`.mutato/reports/mutation-report.html`** (gitignored by
default): each survivor as an exact source diff, rendered through the standard
[Stryker schema](https://stryker-mutator.io/) so
`--json` output drops into any Stryker viewer or dashboard. `Ctrl-C` aborts gracefully — in-flight
mutants finish, the partial report is still written. (`--no-html` prints the survivor diffs to the
terminal instead, as above.)

## Why it's different

- **Type-aware mutants.** Operators are chosen against Roslyn's semantic model, so every mutant is a
  compilable, plausible bug — never type-invalid noise. Anything that doesn't compile is dropped
  before the real compiler ever runs.
- **One compile, not one per mutant.** A transparent `csc` wrapper (`csc-mutato`) rewrites your
  sources mid-build so a *single* instrumented assembly carries every mutant; the active one is
  selected by writing one static field (~0 µs). One recompile total.
- **Coverage-filtered, warm execution.** A single coverage pass maps tests to mutants, then a pool
  of long-lived in-process hosts reruns only the covering tests — in parallel, with adaptive
  timeouts, crash respawn and a cold subprocess for static-constructor mutants.
- **It never touches your build output.** Mutant builds are redirected to a private
  `obj/mutato` + `bin/mutato-<config>` tree, so a mutated assembly can't leak into a later `pack`/`publish`,
  and your incremental build state survives the run.
- **Honest about its own verdicts.** A second baseline pass (on by default) and `--audit` measure
  whether the score is actually reproducible (see [Trusting the score](#trusting-the-score)).

## Test frameworks

Mutato is **MTP-first**, and picks the cheapest host that can run your suite:

| Suite | Host | Notes |
| --- | --- | --- |
| xUnit v3 (same major as mutato's pin) | native runner | auto-selected first |
| TUnit | in-process TUnit engine | auto-selected; one TUnit session per run without the Microsoft Testing Platform pipeline (~85 ms per run saved); hooks, injection and skips run as TUnit runs them |
| xUnit v3 on `xunit.v3.core.mtp-v2` (incl. any other xunit.v3 major) | Microsoft Testing Platform | ALC-isolated, framework-agnostic |
| xUnit v2, NUnit, MSTest | in-process VSTest adapter | fallback; no `vstest.console`, no `testhost` |

Languages: **C#** (full), **F#** (MVP via `fsc-mutato` — see
[`docs/ROADMAP-MUTATORS-FSHARP.md`](docs/ROADMAP-MUTATORS-FSHARP.md)).

If mutato refuses your suite, or a run aborts with "baseline ran NO tests", ask the suite's own
runner what it sees:

```bash
mutato probe test/My.Tests/bin/Debug/net10.0/My.Tests.dll
```

`probe` launches the test assembly over Microsoft Testing Platform **server mode** — discovery
only, no test is run, nothing is mutated — and reports the platform version and the test count.
Because it speaks JSON over a socket instead of loading platform types, it runs against the
suite's *own* MTP version, so a healthy result there means the problem is how mutato hosts the
suite, not the suite. The same probe runs automatically behind those two failures.

## Configuration

`mutato init` creates a `.mutato/` folder holding the config (`config.json` — keys mirror the CLI
flag names) and a `.gitignore` that keeps report output out of your repo. Any CLI flag overrides
the matching value; relative paths resolve against the folder holding `.mutato/`. (A legacy
`./mutation-config.json` still loads; `mutato init` migrates it. `--config <file>` points at
any other config file.)

Coming from Stryker.NET? `mutato init` finds a `stryker-config.json` (here, or in the test
project's folder) and offers to import it: `thresholds.high`/`break` (with `thresholds.basis: "all"`,
since Stryker's score counts uncovered mutants as survived), the `since` target,
`concurrency` → `workers`, `configuration`, `target-framework` → `tf`, `ignore-methods` as-is, and
the `mutate` globs that mean the same as `files`. Its `test-projects` are the test projects `init`
checks by default. Everything else is listed as not imported. mutato
doesn't read `// Stryker disable` comments. `init` lists each one: a region that covers whole
declarations gets a suggested `[ExcludeFromCodeCoverage(Justification = "<reason>")]`, and any
other region is named with the reason it has no equivalent. `init` never edits your source. On a terminal it asks; pass
`--from-stryker [path]` to import without asking (non-interactive runs don't import by default)
or `--no-stryker` to skip it.

```json
{
  "$schema": "https://mutato.dev/schema/v1/config.json",
  "project": "src/Polly.Core/Polly.Core.csproj",
  "tests-project": "test/Polly.Core.Tests/Polly.Core.Tests.csproj",
  "filter": "Polly.Retry.RetryHelper",
  "files": "Retry/*.cs",
  "since": "origin/main",
  "workers": 4,
  "timeout": 10,
  "json": ".mutato/reports/report.json",
  "html": ".mutato/reports/report.html",
  "thresholds": { "high": 80, "break": 60 },
  "ignore-methods": ["*Exception.ctor", "MyLib.*.Throw*"]
}
```

`filter` scopes by type/namespace prefix, `files` by source-file glob instead, `since` mutates
only code changed since a git ref, and `timeout` is the per-mutant ceiling in seconds.
`thresholds` colour the score in the summary, and `break` gates the exit code (see
[Exit codes](#exit-codes); `--threshold-break <n>` overrides it). Unknown keys warn rather than
fail. `//` comments and trailing commas are allowed, the same leniency as `appsettings.json`.
The `$schema` link (which `mutato init` writes) gives editors completion and validation, and tells
VS Code the comments are fine.

Generated code (`.g.cs`, `.designer.cs`, `<auto-generated>` headers) is skipped by default;
`--include-generated` mutates it anyway. A type, member or local function marked
`[ExcludeFromCodeCoverage]` is never mutated, as Stryker.NET and coverage tools leave it out too.
`ignore-methods` (C# only, config only) lists calls to leave alone, such as your own throw helpers. It
uses Stryker.NET's globs: `*` matches within one dotted segment, a pattern matches the end of the
name, and a constructor is `Type.ctor`. Patterns match the call as written and its resolved
`Namespace.Type.Method`. No mutant is made inside a matched call, and removing it isn't a mutant
either. Full option reference:
[mutato.dev/docs/configuration](https://mutato.dev/docs/configuration).

### Flags worth knowing

| Flag | What it does |
| --- | --- |
| `--filter <prefix>` / `--files <glob>` | Scope by type/namespace, or by source file when one partial type holds everything. |
| `--since <git-ref>` | Mutate only what changed since a ref (merge-base semantics, uncommitted edits included) — what a PR gate wants. See [`docs/SINCE-SCOPE.md`](docs/SINCE-SCOPE.md). |
| `--host <xunit\|mtp\|tunit-direct\|tunit-runner\|vstest>` | Override host selection (default: auto-detect). TUnit suites default to `tunit-runner`, TUnit's own engine in-process; `tunit-direct` is a few percent faster on suites it can run and falls back to MTP on the rest. An xUnit v3 suite that ships another version of an assembly mutato carries itself, and uses its internals (Roslyn scripting, say), runs on `mtp`: the in-process xUnit host would bind mutato's copy in place of the suite's. |
| `--workers <n>` / `--timeout <s>` | Warm lane count and per-mutant timeout ceiling. |
| `--configuration <name>` | Build configuration (default `Debug`). Use `Release` for a suite that is only green optimised — and to stop scoring `#if DEBUG` code. |
| `--json` / `--html` / `--no-html` | Report outputs. |
| `--plain` | Byte-stable, non-interactive output for CI and pipes. |
| `--threshold-break <n>` | Exit 2 when the score is below `n`% (overrides `thresholds.break`). |
| `--threshold-basis covered\|all` | The score the verdict and the break read (overrides `thresholds.basis`). `covered` (default) leaves out mutants no test reaches; `all` counts them as survived, as Stryker's score does. The summary prints both scores either way. |

### Run history

Each run records every mutant's verdict and the test that killed it, and the next run tries that
test first. Every kill is still observed in the run that reports it. The history lives in your
user cache (`~/.cache/mutato`, `~/Library/Caches/mutato` or `%LOCALAPPDATA%\mutato`), shared by
every worktree of a clone, so it never needs committing. `--no-history` skips it for one run.
A run lists the mutants whose verdict moved between survived and killed since the last run with
nothing that decides them changed (same code, same covering tests): one of the two runs got each
one wrong, through a flaky test or state an earlier mutant left in a worker.

In CI, cache it between runs by pointing `MUTATO_CACHE_DIR` at a cached directory. On GitHub
Actions:

```yaml
      - uses: actions/cache/restore@v4
        with:
          path: ${{ runner.temp }}/mutato-cache
          key: mutato-history-${{ runner.os }}-${{ github.ref_name }}-${{ github.run_id }}
          restore-keys: |
            mutato-history-${{ runner.os }}-${{ github.ref_name }}-
            mutato-history-${{ runner.os }}-

      - run: mutato --since origin/main --plain
        env:
          MUTATO_CACHE_DIR: ${{ runner.temp }}/mutato-cache

      - if: always()
        uses: actions/cache/save@v4
        with:
          path: ${{ runner.temp }}/mutato-cache
          key: mutato-history-${{ runner.os }}-${{ github.ref_name }}-${{ github.run_id }}
```

Each run saves under its own key (GitHub caches can't be overwritten) and the next restores the
newest: its own branch's, else the default branch's. See
[mutato.dev/docs/configuration#run-history](https://mutato.dev/docs/configuration#run-history).

### Exit codes

Survivors are the normal output of mutation testing, not a failure: a completed run exits 0
whatever its score unless you set a break threshold.

| Code | Meaning |
| --- | --- |
| `0` | The run completed (and the score cleared `thresholds.break`, if one is set). |
| `1` | No trustworthy result: red or empty baseline, build or instrumentation failure, bad flag or config. |
| `2` | The score is below `thresholds.break` / `--threshold-break`. On the default `covered` basis a run with no covered mutants is never below break; with `thresholds.basis: "all"` only an empty run is. |
| `130` | Aborted with Ctrl-C; the partial results are still reported. |

### Trusting the score

A warm lane is one process draining many mutants, so state cached at first touch is frozen by
whichever mutant reaches it first — which can fabricate verdicts in *both* directions.

Type initialization is the case mutato settles statically. A static constructor, a static field
or property initializer, and every private helper reached **only** from those (directly or
through other such helpers) run once per process, before any warm mutant is active. The C#
rewriter routes all of their mutants to cold one-shot runs at instrumentation time, so they get a
real verdict with no measurement. It is deliberately conservative: a helper with any other caller,
one passed out as a method group or delegate, one named by `nameof` or a string (reflection), a
non-private, virtual or interface member, or a lambda that may run later all stay warm and are
left to the checks below.

Three checks measure the rest instead of assuming it away:

- **The second baseline pass (on by default; `--no-recheck` skips it)** runs the unmutated suite
  twice at baseline. If pass 2 fails, the suite isn't idempotent in-process and no verdict in the
  run is reproducible — it says so. Mutants that only execute on first touch (static memo,
  `Lazy<T>`, one-time registration) are detected and rerouted to cold one-shot runs where their
  verdict is actually observed. It costs
  one more serial suite run, so the default stands down (and says so) when the coverage pass
  alone takes over a minute; `--recheck` forces it. When nothing in the tests' output directory
  has changed since two clean passes in a row, the default takes the
  [run history](#run-history)'s answer instead, and still runs the pass every fifth run; that keeps the first-touch reroute. Skipping the pass outright
  (`--no-recheck`, or the default standing down) saves that run, but first-touch
  mutants the static routing above cannot see (a memo, a `Lazy<T>`, state in a dependency) then
  read as false survivors.
- **The clean replay (on by default)** runs a warm kill's failing test again in the same worker
  with no mutant active. If it fails there too, something an earlier mutant left in the worker
  failed it (most often a cache built while that mutant was active), so the worker is replaced and
  the mutant re-decided in a fresh one. A kill decided in a fresh worker whose replay fails stands,
  but its worker is replaced, since the mutant poisoned it for the next one. On VSTest suites it
  costs about 6–11% more warm-lane time; on Microsoft.Testing.Platform suites, where each run pays
  a fixed request overhead, about 20–26%. A repeat run skips the replay for kills the
  [run history](#run-history) saw last run by the same test. `MUTATO_CLEAN_REPLAY=0` turns it off.
- **The shared-failure check (on by default on the MTP host)** re-decides a kill in a fresh worker when its
  failing test failed word for word the same way for another mutant, in another file or the same worker, until a
  fresh worker shows the failure is the mutants' own. It exists for a line xUnit's MTP adapter writes at a session's
  teardown ("Waiting 10 seconds for foreground threads to exit.") that lands in the next run's captured console and
  fails a test that was passing. A run stops checking new failures after 40 checks with none overturned.
  `MUTATO_SHARED_FAILURES=0` turns it off; `=1` turns it on for any host.
- **`--audit <percent>`** (opt-in) re-decides a deterministic slice of the warm mutants in a second pass with
  different lane composition and reports any whose verdict changed on execution order alone.

Background and the reproduction they were built against:
[`docs/REALWORLD-CSLA-ISOLATION.md`](docs/REALWORLD-CSLA-ISOLATION.md).

Some test libraries refuse a second run in one process by design, and those are handled for you.
[Verify](https://github.com/VerifyTests/Verify) throws when a snapshot test runs twice, so inside
its own test hosts mutato calls Verify's public `VerifierSettings.DisableRequireUniquePrefix()`
before the first verification (the run prints a `quirks` line saying so). Nothing changes in your
project. On a Verify too old to have that switch (11–18), mutato runs the idempotence check even
under `--no-recheck` and says whether the warm verdicts can be trusted. `MUTATO_NO_QUIRKS=1` turns
this off.

### Cooperative hooks (optional)

Some mutants don't fail — they *hang* (inflated delays, broken completion conditions). The outer
timeout always catches those, but referencing the optional **`Mutato.Testing`** package
(`mutato init --hooks`) lets test authors convert many into fast in-process kills by reporting
operation magnitudes where the tests already control time. The library is inert under a normal test
run. See [mutato.dev/docs/hooks](https://mutato.dev/docs/hooks).

## Use with an agent

Mutato has a built-in MCP server, so an agent can operate it with no setup beyond one line:

```bash
claude mcp add mutato -- dnx --yes dotnet-mutato mcp
```

On Windows, where `dnx` is a `.cmd` shim, start it through `cmd`:
`claude mcp add mutato -- cmd /c dnx --yes dotnet-mutato mcp`.

Its tools describe the setup, start a run, wait on it, list the survivors, show one, recheck them
after new tests, and cancel a run. The server never edits your code: the agent writes the tests.

An agent with a shell (or a script) can use the same commands directly. A run takes minutes to
hours, so it starts in the background and is checked on later:

```bash
mutato run --detach            # prints the run id; scoped to your changes against the default branch
mutato status --wait 60        # phase, progress, time left; the outcome in words once it ends
mutato survivors               # once the run has ended: survived / untrusted / no-coverage, a page at a time, each with a stable handle
mutato mutant <handle>         # one mutant: the diff with context, why, and the covering tests
mutato recheck <handle>...     # after writing tests: look at just those mutants again
mutato cancel                  # stop it as Ctrl-C would; the partial results stay readable
```

A detached run outlives the shell that started it and keeps its status, log and report in
`.mutato/runs/<id>/`. With no `--since`/`--files`/`--filter` it mutates only the working tree's
changes against the default branch (`--all` for the whole repo), and a clone runs one at a time.
See [mutato.dev/docs/agents](https://mutato.dev/docs/agents).

## How it works

1. **Mutate** — during a normal build, `csc-mutato` rewrites your sources into one assembly carrying
   every mutant, selectable at runtime.
2. **Cover** — a single coverage pass maps which tests touch which mutant.
3. **Run** — warm in-process hosts flip one mutant at a time and rerun just its covering tests, in
   parallel, with adaptive timeouts and crash respawn.
4. **Score** — killed, survived, timed-out, no-cover — tallied into a mutation score and a report
   that shows each survivor exactly where it hides.

The long version: [mutato.dev/docs/how-it-works](https://mutato.dev/docs/how-it-works), and
[`docs/CSC-WRAPPER-SPIKE.md`](docs/CSC-WRAPPER-SPIKE.md) for the source-rewrite front-end itself.

## Documentation

| Where | What's there |
| --- | --- |
| [mutato.dev/docs](https://mutato.dev/docs) | User docs: install, configure, hooks, how it works |
| [`docs/ROADMAP.md`](docs/ROADMAP.md) | Where this is going (M1 ship → M2 CI → M3 mutant control → …) |
| [`docs/ROADMAP-MUTATORS.md`](docs/ROADMAP-MUTATORS.md) | The mutation operator catalog: shipped, opt-in, rejected |
| [`docs/ENGINE-REGRESSION-HARNESS.md`](docs/ENGINE-REGRESSION-HARNESS.md) | The test suites and what each fixture pins |
| [`docs/FINDINGS-AND-PLAN.md`](docs/FINDINGS-AND-PLAN.md) | The original writeup and Stryker comparison |
| `docs/REALWORLD-*.md` | One writeup per real repository Mutato has been run against |

## Contributing

Issues and PRs are welcome — see [CONTRIBUTING.md](CONTRIBUTING.md) for the repo layout, how to
build and run the test suites, and what a good change looks like. The most valuable contribution
right now is a **real-world run**: point Mutato at a repository it's never seen and tell us what
broke. Bug reports are most useful with the target repo (or a minimal reproduction), the `mutato`
command line, and the `--plain` output.

## License

[MIT](LICENSE) © Stuart Lang
