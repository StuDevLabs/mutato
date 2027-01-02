# Mutato

**Break your code on purpose.** Mutation testing for .NET.

Mutato seeds small, deliberate bugs (*mutants*) into your code: a flipped `>=`, a swapped `+`, a
deleted statement. It reruns your tests against each one and reports which mutants your tests
still pass with. Each of those *survivors* is a gap in your suite that line coverage can't show.

## Install

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download). The test project needs a .NET
(Core) target framework; a test project that targets only .NET Framework isn't supported.

```bash
dotnet tool install -g mutato
```

Or run it once without installing:

```bash
dnx mutato
```

## Run

From the root of the repository you want to test:

```bash
mutato init      # pick the target and test projects, write .mutato/config.json
mutato           # your first mutation score
```

With no `init`, `mutato` discovers the project and test-project pair under the current directory.
Each run writes a self-contained HTML report to `.mutato/reports/mutation-report.html`, with every
survivor shown as a source diff. `--json` writes a report in the
[Stryker schema](https://stryker-mutator.io/), and `--sarif` a SARIF 2.1.0 log for GitHub code scanning.

## Highlights

- **Type-aware mutants**: operators run against Roslyn's semantic model, so mutants compile.
- **One compile**: a `csc` wrapper builds a single instrumented assembly that carries every mutant.
- **Warm runners**: in-process hosts for xUnit v3, TUnit, NUnit, MSTest and Microsoft Testing
  Platform rerun only the tests that cover each mutant.
- **C# and F#**: C# has full support; F# support is an early version.

## Links

- Docs: <https://mutato.dev/docs>
- Getting started: <https://mutato.dev/docs/getting-started>
- Source and issues: <https://github.com/StuDevLabs/mutato>
- Optional test-side hooks: [Mutato.Testing](https://www.nuget.org/packages/Mutato.Testing)

Mutato 0.9 is a preview: the command line, the config file and the report may still change
before 1.0.
