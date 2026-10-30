---
title: Configuration
description: The .mutato/config.json file, CLI flags, and the fast TUnit host.
---

## `.mutato/config.json`

`mutato init` creates a `.mutato/` folder next to your solution holding the
config (`config.json`) and a `.gitignore` that keeps report output out of your
repo — reports land in `.mutato/reports/` by default. Config keys mirror the CLI
flag names; any CLI flag overrides the matching config value, and relative paths
resolve against the folder holding `.mutato/`.

```json
{
  "$schema": "https://mutato.dev/schema/v1/config.json",
  "project": "src/Polly.Core/Polly.Core.csproj",
  "tests-project": "test/Polly.Core.Tests/Polly.Core.Tests.csproj",
  "filter": "Polly.Retry.RetryHelper",
  "workers": 4,
  "timeout": 10,
  "json": ".mutato/reports/report.json",
  "html": ".mutato/reports/report.html",
  "thresholds": { "high": 80, "break": 60 }
}
```

`filter` is a type or namespace prefix to mutate and `timeout` is the per-mutant
timeout in seconds. `thresholds` colour the score in the run summary, and
`break` also gates the exit code (see [Exit codes](#exit-codes) below;
`--threshold-break <n>` overrides it). Unknown keys print a warning rather than
failing the run.

`//` comments and trailing commas are allowed, the same leniency as
`appsettings.json` and `launchSettings.json`. The `$schema` line, which
`mutato init` writes for you, points editors at
[the config's JSON Schema](https://mutato.dev/schema/v1/config.json): you get
completion and hover docs for every key, typos are flagged, and VS Code stops
marking the comments as errors.

A legacy `./mutation-config.json` (the pre-`.mutato` shape) still loads when no
`config.json` exists, and `mutato init` migrates it. `--config <file>` points at
any other config file (one named `mutation-config.json` is read as the legacy
shape).

## Common flags

| Flag | Purpose |
| --- | --- |
| `--project <csproj>` | The project to mutate (code under test). |
| `--tests-project <csproj>` | The test project to build and run. |
| `--tests <dll>` | Use a prebuilt test assembly and skip the build. |
| `--filter <prefix>` | Restrict mutation to a type or namespace prefix. |
| `--test-class <fqn>` | Run only one test class (handy to dodge flaky baselines). |
| `--configuration <name>` / `-c` | MSBuild configuration to build and mutate (default `Debug`). Match your CI: a suite only green in `Release` (allocation, GC-lifetime or timing assertions) needs `Release`, which also keeps `#if DEBUG` code that never ships out of the score. |
| `--workers <n>` | Number of warm worker hosts. |
| `--timeout <seconds>` | Per-mutant timeout ceiling. |
| `--json <path>` | Write a Stryker-schema JSON report. |
| `--html <path>` | Write an HTML report. |
| `--config <file>` | Read a specific config file. |
| `--threshold-break <n>` | Exit 2 when the score is below `n`% (overrides `thresholds.break`). |

Start with a narrow `--filter` on a single type; widen it once the baseline is
green and the score looks sane.

## Exit codes

Survivors are the normal output of mutation testing, not a failure: a completed
run exits 0 whatever its score unless you set a break threshold.

| Code | Meaning |
| --- | --- |
| `0` | The run completed (and the score cleared `thresholds.break`, if one is set). |
| `1` | No trustworthy result: red or empty baseline, build or instrumentation failure, bad flag or config. |
| `2` | The score is below `thresholds.break` / `--threshold-break`. A run with no covered mutants is never below break. |
| `130` | Aborted with Ctrl-C; the partial results are still reported. |

## Fast TUnit host (`--host tunit-direct`)

For **TUnit** suites, `--host tunit-direct` drives the source-generated test
delegates directly and skips the per-run Microsoft Testing Platform pipeline
(~85 ms/run → sub-millisecond), behind the same warm-pool, coverage, and timeout
machinery.

It's a large win on **fast unit suites** and a smaller one on slow or async
suites where test time dominates. It handles parameterless and `[Arguments]`
tests plus any TUnit data source — `[MethodDataSource]` and custom generators are
expanded through TUnit's own `GetDataRowsAsync`. For anything it can't host
faithfully (constructor/property injection, lifecycle hooks) it **falls back to
the MTP host** for that run, so verdicts are never wrong.
