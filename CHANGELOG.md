# Changelog

All notable changes to the packages (`dotnet-mutato`, `Mutato.Testing`, `Mutato.Runtime`) are
listed here. Versions follow [Semantic Versioning](https://semver.org/). Before 1.0, a minor
version may change the command line, the config file or the report.

## Unreleased

- **`mutato doctor` checks a repo before you set it up.** It reads each test project's packages
  and test code and reports what makes mutation testing slow or noisy: the test framework and its
  version (and the host mutato runs it on), Verify before 33.9.0 (the first with an assert-only
  mode), browser and container libraries,
  `Thread.Sleep` and `Task.Delay`, spin waits, disk and process use, and test categories mutato
  can't select by. `--run` also runs each suite once, unmutated, and reports slow tests (with an
  `exclude-test-classes` line to paste), a suite that mostly waits, and tests that fail a second
  run in the same process. The new [Before getting started](https://mutato.dev/docs/before-getting-started/)
  page explains each finding.
- **Your tests run in their own process.** Each test worker is now your test project's own app
  (`dotnet exec tests.dll`) with mutato's small worker loaded as a .NET startup hook, instead of
  mutato's process with your tests loaded into it. Your tests get the runtime, dependencies,
  settings and folder that `dotnet test` gives them, and none of mutato's own dependencies (Roslyn,
  FSharp.Core, its test-framework packages) is in the process. This fixes, among others: a `net8.0`
  suite running on .NET 10, suites whose own Roslyn or FSharp.Core clashed with mutato's (#565,
  #340), and source-generator tests that saw mutato's assembly list (#766). Tests that target a
  runtime older than .NET 8 (`net6.0`, `netcoreapp3.1`) start on the newest .NET installed, as
  before. (ADR 0003)
- **xUnit v3 3.x suites run on the suite's own xUnit**, like 4.x ones, so a 3.x release newer than
  mutato's is no longer read through an older copy. (#729)
- **A multi-targeted project is no longer capped at .NET 10**: a `net10.0;net11.0` library tested
  by `net11.0` tests is mutation-tested as its `net11.0` build. (#809)
- **NUnit before 3.14 no longer crashes on a test that writes to stderr.** Under NUnit3TestAdapter
  4.x, each line a test wrote to `Console.Error` came back to mutato as an adapter message, which
  mutato wrote to `Console.Error` again, where NUnit captured it again. The coverage pass then died
  of a stack overflow, or spent seconds and gigabytes on one line. (#819)
- The first run after this update reuses no verdicts from earlier runs.

## 0.9.1 (2026-12)

```bash
dotnet tool update -g dotnet-mutato
```

- **.NET 11 test projects run.** Test workers now start on the tests' own runtime when it is newer
  than mutato's (.NET 10), so a suite that targets `net11.0` no longer fails with `worker failed to
  start`. Workers also take the tests' runtimeconfig properties (InvariantGlobalization, GC
  settings, TieredPGO and your own `RuntimeHostConfigurationOption`s), as `dotnet test` would. A
  suite that relied on them, such as one built for invariant globalization, no longer has a red
  baseline under mutato. (#803)
- **No more temp-file litter.** Each run keeps its temp files in one directory and deletes it on
  every way out, including a failed build, Ctrl-C, and the next run after a killed one. Before,
  coverage files were left behind on every run, and MSTest under the VSTest host left a
  `Deploy_*` directory per killed mutant. (#806)
- **Shell completions:** `mutato completions script <shell>` writes a tab-completion script for
  bash, zsh, PowerShell, fish or Nushell. See
  [Shell completions](https://mutato.dev/docs/getting-started/#shell-completions).
- Updated System.CommandLine to 3.0.0 and the terminal UI packages.

A multi-targeted test project is still run on its newest framework no newer than .NET 10, so a
`net10.0;net11.0` suite is mutation-tested on `net10.0` only.

Run history from 0.9.0 is not reused: verdicts may differ on suites that set runtime properties,
so the first 0.9.1 run re-scores every mutant.

## 0.9.0 (2026-12)

The first release on nuget.org.

```bash
dotnet tool install -g dotnet-mutato
```

What's in it:

- **C# mutation testing**, with type-aware operators run against Roslyn's semantic model, so every
  mutant compiles. A `csc` wrapper (`csc-mutato`) builds one instrumented assembly that carries
  every mutant, instead of one compile per mutant.
- **F# mutation testing**, an early version, through the `fsc-mutato` wrapper.
- **Warm in-process test hosts** for xUnit v3, TUnit, NUnit 3.14+, MSTest and Microsoft Testing
  Platform suites, with VSTest as the fallback for xUnit v2 and older NUnit. A coverage pass maps
  tests to mutants, and each mutant reruns only the tests that cover it.
- **`mutato init`** picks the target and test projects and writes `.mutato/config.json`. It can
  import an existing `stryker-config.json`.
- **Reports**: a self-contained HTML report with each survivor shown as a source diff, and JSON in
  the Stryker schema (`--json`).
- **`--since <ref>`** mutates only code changed since a git ref, for pull request gates.
- **Run history**: verdicts and killing tests are kept in the user cache, so a repeat run tries
  each mutant's last killer first, and verdicts that flip without a code change are flagged.
- **Trust checks**: a second unmutated pass (recheck), `--audit-percent` sampling, and isolation
  checks report when a suite's shared state makes warm verdicts unreliable.
- **`mutato --gui`** (early): a native window beside the terminal that shows the run as it goes,
  with its phases, a map of every mutant by source file, and each file's source with its mutants
  marked. Each RID's tool package carries its own window; so far it has been checked on macOS
  arm64 only.
- **Agents**: a built-in MCP server (`mutato mcp`) and detached runs
  (`mutato run --detach`, `status`, `survivors`, `mutant`, `recheck`, `cancel`).
- **`Mutato.Testing`**: optional hooks (`MutationTesting.CancellationToken`,
  `DeclareOperationSize`, `MutationTimeGuard.Wrap`) that turn hanging mutants into fast kills.

Known limits: the tool needs the .NET 10 SDK; test projects that target only .NET Framework are
not supported; Windows packages ship but are not yet covered by CI.
