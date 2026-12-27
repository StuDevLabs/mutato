---
title: Troubleshooting
description: Diagnose and fix red baselines, host refusals, build errors, flaky verdicts, slow runs, and unmatched selectors.
---

This page is organised by the symptom you see. When iterating on a baseline or
build fix, pass `--baseline-only` so Mutato stops right after the unmutated
baseline without running the mutation sweep.

## Baseline is red, but `dotnet test` passes

Mutato stops before scoring whenever the unmutated baseline fails. If the same
tests pass under `dotnet test`, check the differences in how Mutato builds and
runs the suite:

- **Optimised code under test in `Debug` (`--no-optimize`)**: by default, Mutato
  compiles instrumented C# targets with `/optimize+` while keeping `Debug`
  defines (`#if DEBUG`, `Debug.Assert`). Optimised code shortens local variable
  lifetimes to their last use, compiles synchronously completing `async` methods
  into non-allocating structs, and can change exact stack frames. If a test
  relies on `Debug` lifetime or stack behaviour, retry with `--no-optimize` (or
  `"optimize": false` in `.mutato/config.json`).
- **Precompiled native images (`--no-precompile`)**: Mutato precompiles
  optimised assemblies with `crossgen2` (ReadyToRun) before the baseline. Native
  code can occasionally keep a boxing or heap allocation that the JIT would fold
  away, breaking zero-allocation assertions. Retry with `--no-precompile` (or
  `"precompile": false`).
- **Suite only passes in `Release` (`-c Release`)**: Mutato defaults to `Debug`.
  If your CI runs `dotnet test -c Release` — common for GC-lifetime, allocation
  or timing assertions — pass `-c Release` (or `"configuration": "Release"`).
  That also keeps `#if DEBUG` code out of the score.
- **Uncommitted Verify snapshots**: [Verify](https://github.com/VerifyTests/Verify)
  runs in assert-only mode under Mutato. A snapshot test without a committed
  `.verified.` file fails the baseline; commit the snapshots first.
- **Tests inspecting the target assembly's types or IL**: reflection, AOT or
  trimming tests that scan the library's own assembly can encounter Mutato's
  injected `Mutato.MutantContext` type. Exclude the test with
  `--exclude-test <Class.Method>`. The failed run prints the flag when it can
  name every failing test (up to ten). (If the failure stack trace is *inside*
  `Mutato.MutantContext` itself, please report it as a bug.)

## "Baseline ran NO tests" or host refused the suite

Mutato drives your test framework in-process rather than spawning `dotnet test`.
When a host refuses a suite or the baseline discovers zero tests, separate a
hosting problem from a broken test assembly with `mutato probe`:

```bash
mutato probe test/MyLib.Tests/bin/Debug/net10.0/MyLib.Tests.dll
```

`mutato probe` launches the built assembly over Microsoft.Testing.Platform (MTP)
server mode and asks the suite's *own* runner what it discovers — without
running tests, mutating code or binding platform types.

A healthy probe reports the platform version and test count:

```text
  platform:      test-anywhere 2.4.0
  protocol:      1.0
  multi-request: not advertised
  tests:         412 discovered in 0.8s
```

- **Probe discovers tests, but Mutato refuses the host**: the suite is healthy,
  and the refusal is a host-binding constraint (for example, an unsupported MTP
  major version). Check the refusal message and [Test frameworks](/docs/test-frameworks/).
- **Probe discovers 0 tests or fails to connect**: check whether
  `Microsoft.Testing.Platform.dll` is present beside the DLL (VSTest-only suites
  such as xUnit v2, classic MSTest and older NUnit do not speak MTP server
  mode). For an MTP suite, a 0-test probe means the suite's own runner finds no
  tests either.

Common host issues and fixes:

- **Mixed frameworks in one test project**: Mutato binds one host per test
  project. A project referencing both xUnit and NUnit may leave one framework's
  tests undiscovered. Split frameworks into separate test projects.
- **Custom `AddMSTest` entry point**: Mutato refuses an MSTest executable that
  registers MSTest in a custom `Main` calling `AddMSTest`, because only that
  custom code knows which assemblies it registers. Switch to MSTest's generated
  entry point (`EnableMSTestRunner`, no custom `Main`), or pass `--host vstest`
  if all tests live in that assembly.
- **MSTest on MTP older than 2.3.1**: native MSTest hosting requires MTP 2.3.1
  or later in the 2.x series for reliable per-test coverage. On MTP 2.0–2.3.0,
  upgrade MTP or pass `--host vstest` (when the VSTest adapter is deployed).
- **Missing test runner beside the DLL**: if Mutato reports no MTP, xUnit v3,
  NUnit 3.14+ or `*.TestAdapter.dll`, verify the test project references its
  runner/adapter package (or `EnableMSTestRunner` / `Microsoft.NET.Test.Sdk`).

## Build or instrumentation errors

### MSBuild defaults and overrides

Because a mutation build is private and non-authoritative, Mutato passes a small
set of global MSBuild properties so analyzer or style warnings do not break
instrumentation:

- `RunAnalyzers=false`
- `TreatWarningsAsErrors=false`
- `WarningsAsErrors=` (cleared)
- `EnforceCodeStyleInBuild=false`
- `CodeAnalysisTreatWarningsAsErrors=false`
- `EnableSourceLink=false`
- `EmbedUntrackedSources=false`

If your build depends on one of those properties (or another MSBuild property),
override it with `-p:Name=Value` / `--msbuild-property Name=Value`, or set
`msbuild-properties` in `.mutato/config.json`. Setting a key to `null` in
`.mutato/config.json` removes Mutato's default (or an inherited value) so the
project's own `.csproj` or `Directory.Build.props` decides:

```json
{
  "msbuild-properties": {
    "RunAnalyzers": null,
    "MyCustomBuildFlag": "true"
  }
}
```

### Post-compile IL weavers

Mutato automatically skips C# members that call `InlineIL.Fody` (`IL.Emit…`,
`IL.Return<T>()`), because the weaver expects exact IL patterns. If another
post-compile weaver rejects a mutated file, the build error names that file —
leave it out with `exclude-files` (see [Excluding code](/docs/excluding-code/)).

### Target framework mismatch across test projects

When a run includes several test projects that load the same target project
under different target frameworks, Mutato stops before building. Align the
frameworks referenced by those test projects, pass `--target-framework <tfm>`
for a TFM they all support, or run them separately. See
[Multiple projects and test projects](/docs/scoping/#multiple-projects-and-test-projects).

## Flaky verdicts or tests failing on the second baseline pass

Mutato reuses long-lived worker processes across mutants. Tests that pass once
in a fresh process can fail or produce inconsistent verdicts when run
repeatedly in parallel:

- **Leaked static state**: static caches, singletons, counters or registered
  handlers left behind by one test can fail a later run. Mutato's default second
  unmutated pass (`--recheck`) runs the suite twice in one process, names tests
  that fail on the second pass, and reroutes first-touch-only mutants to cold
  runs. If the second pass was skipped (for example on a >60 s coverage pass),
  run explicitly with `--recheck`.
- **Shared file paths across parallel workers**: Mutato isolates each worker in
  its own copy of the output folder whenever the coverage pass writes there
  (under `--host mtp`, Mutato cannot move the folder and warns instead). Each
  test process also gets its own temporary directory, so a fixed name under
  `Path.GetTempPath()` is safe. A path written out in full, such as
  `/tmp/my-tests`, or one in the source tree still collides across workers.
- **Tests that depend on the system's temporary directory**: a baseline that
  fails only under Mutato because a test expects `Path.GetTempPath()` to be a
  particular folder, or files another program left there, passes with
  `MUTATO_SHARED_TEMP=1`. Every worker then shares the system's directory.
- **Ports in use**: a test that fails with "address already in use" is run again,
  and a kill that still names a port is decided again after the sweep, with
  nothing else running. If the run reports many of those, let each worker
  [use its own ports](/docs/before-getting-started/#give-parallel-workers-their-own-ports).
- **Audit for cross-mutant leakage**: pass `--audit-percent 25` to re-decide 25%
  of warm mutants in a different lane composition and report any verdict that
  flips. See [Trusting the score](/docs/trusting-the-score/).
- **Verify older than 33.9.0**: Verify 33.9.0+ runs in assert-only, fail-fast
  mode under Mutato. Verify 19–33.8 writes shared `.received.` files on failure
  (forcing serial re-checks at the end of the run), and Verify 11–18 fails
  reruns. When upgrading from Verify 32 or earlier to 33+, the build stops with
  error `SC021` until the project declares the Verify
  [Open Source Maintenance Fee](https://github.com/VerifyTests/Verify/blob/main/docs/maintenance-fee.md)
  licence property.

## Runs are too slow or timing out

Start by measuring where the time goes:

```bash
mutato doctor --run
```

`mutato doctor --run` flags tests slower than a second, suites that spend most
of their wall time waiting, fixed delays, spin waits and memory usage, and
prints a ready-to-paste `exclude-test-classes` entry for slow classes.

From there, the highest-leverage fixes are:

1. **Leave heavy tests out**: exclude integration, browser or container tests
   by category (`--exclude-test-category`) or by class (`--exclude-test-class`),
   or keep them in a separate test project.
2. **Replace fixed waits and guard fake clocks**: replace `Thread.Sleep` and
   polling `Task.Delay` loops with real signals (`TaskCompletionSource`,
   `SemaphoreSlim`, `Channel`). Where tests control time with
   `FakeTimeProvider`, wrap it in `MutationTimeGuard.Wrap(...)`, and pass both
   your test framework's cancellation token and
   `MutationTesting.CancellationToken` into waits so hung mutants fail
   immediately instead of burning the timeout and respawning a worker. See
   [Before getting started](/docs/before-getting-started/) and
   [Cooperative hooks](/docs/hooks/).
3. **Avoid CPU spinning**: busy-wait loops (`SpinWait`, tight `while (!done)`)
   and parallel load tests starve sibling workers and cause spurious timeouts.
4. **Right-size concurrency and scope**: lower `--workers` if the machine is
   memory- or CPU-bound; narrow day-to-day runs with `--since`, `--filter` or
   `--files`; and pass `--reuse` on iterative reruns while writing tests (see
   [Performance and history](/docs/performance-and-history/)).

## Unmatched selector errors

If Mutato stops before the baseline with exit `1` and a message like:

```text
mutato: --filter entry 'MyLib.Parsing.Lexer.Nxet' names no type, namespace or member in MyLib. Did you mean MyLib.Parsing.Lexer.Next?
```

one of your `--filter` or `--files` entries did not match any declared code or
source file (or a line range started past the end of every matched file).

- Check the spelling against the suggestion, or paste `member` / `signature`
  straight from `mutato survivors`.
- Check `.mutato/config.json`: a stale `filter` or `files` entry left behind
  after renaming a type, method or file stops every run until updated.
- Note that matching real code with *no mutants left* (for example a comment
  range or code untouched by `--since`) is a valid empty scope and exits `0`,
  not `1`. See [Unmatched selectors vs empty scopes](/docs/scoping/#unmatched-selectors-vs-empty-scopes).

## Collecting diagnostics for a bug report

If Mutato crashes, mis-scores a mutant or hangs unexpectedly, collect these
before opening an issue:

1. **Plain log output**: re-run with `--plain` so every line is printed without
   live terminal redraws.
2. **Probe output (for host or discovery problems)**: include the output of
   `mutato probe <path/to/My.Tests.dll>`.
3. **Structured run trace**: set `MUTATO_TRACE` to a file path to record phases,
   workers, warm/cold readings, timings and stall details as JSON lines:

   ```bash
   MUTATO_TRACE=run.trace.jsonl mutato --plain
   ```

   `MUTATO_TRACE` is off by default, replaces the file on each run, and is
   scrubbed from test processes so it does not interfere with your suite. Each
   line is flushed immediately, so even a hard-killed or hung run leaves the
   in-flight span at the end of the file.

In your issue, include:

- Mutato version (`mutato --version`) and .NET SDK version (`dotnet --info`);
- operating system and CPU architecture;
- test framework and version (and Verify version, if used);
- the command line and `.mutato/config.json` (redacted if needed);
- the `--plain` log and, for performance, hang or verdict bugs, the
  `run.trace.jsonl` file.
