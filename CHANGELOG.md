# Changelog

All notable changes to the packages (`dotnet-mutato`, `Mutato.Testing`, `Mutato.Runtime`) are
listed here. Versions follow [Semantic Versioning](https://semver.org/). Before 1.0, a minor
version may change the command line, the config file or the report.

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
