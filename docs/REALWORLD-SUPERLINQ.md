# Real-world run: SuperLinq (xUnit v3 / MTP)

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — it predates the `vstest` host the bug required (2026-07-14).
> It is a default-settings run, so it can still mis-score first-touch mutants in either
> direction. Both caveats, the exposure rule and the per-document verdict:
> [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are unaffected
> either way.**

Date: 2026-07-09. Target: **viceroypenguin/SuperLinq** — "extends LINQ to Objects" with
~130 operators (a pure-logic, branch-dense extension-method library). Full clone at
`~/conductor/workspaces/mutation-testing-play/SuperLinq`.

## Target profile — a big, branchy xUnit v3 library on a hostile analyzer config

- `Source/SuperLinq/SuperLinq.csproj` multi-targets `netstandard2.0 … net11.0`; **tests**
  `Tests/SuperLinq.Tests` target `net8.0;net9.0;net10.0;net11.0`, **xunit.v3.mtp-v2 3.2.2**,
  `global.json` pins only `test.runner = Microsoft.Testing.Platform` (no SDK pin).
  Pristine suite: **3290 tests green in ~0.6 s** on net10 (1 explicit-skip).
- Everything is one partial static class `SuperLinq.SuperEnumerable` across 139 files.
- **Hostile build config** (the interesting part): `AnalysisLevel=latest-all`,
  `EnforceCodeStyleInBuild`, `<WarningsAsErrors>…;nullable;</WarningsAsErrors>`, plus
  **Meziantou.Analyzer** and the **Meziantou.Polyfill** source generator, and a custom
  project-referenced **`SuperLinq.Generator`** that emits operator overloads as an analyzer.
- Third prerelease-SDK box (`11.0.100-preview.5`, Roslyn 5.8) after Humanizer / ParsecSharp.

Runs use `--tf net10.0` (in-proc host runtime caps at net10; net11.0 is skipped).

## Result

Full library, `--tf net10.0`, host mtp (auto):

| mutants | killed | survived | no-coverage | covered score | overall | baseline | wall |
|---|---|---|---|---|---|---|---|
| 1883 | 1486 | 267 | 130 | **84.8%** | 78.9% | 3289 green | **30 s** |

1878 warm / 5 cold(.cctor), 11 workers. No reverts, no timeouts, no crashes, no false kills
(only Killed/Survived/NoCoverage statuses in the report). Survivors are genuine mutation signal:
the biggest cluster is the internal `UpdatablePriorityQueue` heap (60 survivors) — equivalent
`>=`/`>` sift comparisons, weak-oracle `_version++`→`_version--` (enumeration-invalidation counter
nobody asserts exactly), and exception-message string mutants; plus `WindowLeft`/`WindowRight`/
`Insert`/`CopyTo` boundary `<`→`<=` off-by-ones. Normal for a data-structure/LINQ library.

## Rough edges

### RE-1 (engine bug — FIXED) — loop-guard rewrite re-emits an empty statement, breaks under a no-empty-statement analyzer
A brace-less empty loop body (`for (…) ;`, used in `FillForward.cs` / `FillBackward.cs`) was
rewritten to `{ LoopStep(++__c); ; }` — the injected block **preserved the original bare `;`**.
Meziantou's **MA0037 "Remove empty statement"** flagged it and, under this project's
warnings-as-errors, **failed the instrumented build** — which is the *baseline* build, so the
per-mutant compile backstop couldn't recover (whole run aborts, 0 mutants). Fix: when the loop
body is an `EmptyStatementSyntax`, the guard call replaces it outright (`Block(step)`), never
re-emitting the `;` (`src/Mutato.CscWrapper/Support.cs`, `LoopWrapper.Wrap`). Pinned by a new
revert-verified fixture, `tests/fixtures/EmptyLoopBody` (+ `EmptyLoopBodyTests`). 1883 mutants
after the fix, 84.8%.

### RE-2 (deeper root cause — FIXED) — the temp-relocated rewrite loses path-based `.editorconfig` analyzer config
SuperLinq actually **suppresses** MA0037 in its `.editorconfig`
(`dotnet_diagnostic.MA0037.severity = none`), so its *real* build is clean even with the
`for (…) ;` idiom. csc-mutato writes the rewritten sources to `/private/tmp/cscmut/<rand>/`,
**outside the project tree**, so that path-glob-scoped editorconfig (and any analyzer severity it
sets) **does not apply** — the analyzer runs at its build-failing default. So the instrumented
compile was *stricter than the real build* for **any** editorconfig-configured rule; MA0037 was just
the one that bit here. Fix: the instrument compile now appends a **global AnalyzerConfig**
(`is_global = true; dotnet_analyzer_diagnostic.severity = none`) that disables all analyzer
*diagnostics* — source **generators still run** (they aren't gated by diagnostic severity), and the
backstop already judges REAL compiler errors, so the mutated assembly still compiles to valid IL and
runs. `src/Mutato.CscWrapper/Program.cs`. Revert-verified independently of RE-1 by the `EmptyLoopBody`
fixture (either fix alone keeps it green). Relates to the Brighter warnaserror backstop.

### RE-3 (ergonomics — FIXED) — no way to scope an extension-method library that is one partial type
The whole library is one partial static class `SuperLinq.SuperEnumerable`, so `--filter`
(type/namespace prefix) is all-or-nothing. Added **`--files <glob[,glob]>`** (env `CSC_MUT_FILES`,
also a `files` config key): restrict mutation to source files whose name or path matches a glob
(`*` within a segment, `**` across, `?` one char), matched against the bare filename or as a path
suffix. `--files "Window*.cs"` scoped the run to **141 mutants** (from 1883), baseline green, 89.4%
covered. Common shape for LINQ/Humanizer/guard-clause libraries.

### RE-4 (SDK resolution — FIXED) — child build's SDK followed mutato's cwd, not the target repo
Running `dotnet run --project …/Mutato.Cli` from the **banjul** repo (whose `global.json` pins SDK
10.0.300) made the child `dotnet build` of the SuperLinq test project use SDK 10, which **cannot
even evaluate net11.0** → `NETSDK1045`, whole run fails — even though mutato had announced it was
*skipping* net11.0 as newer-than-host (`-f net10.0` constrains the build, but restore still evaluates
every declared TFM). Fix: every child `dotnet` (build / msbuild / `--version` for csc discovery) now
runs with `WorkingDirectory` = the **target project's directory**, so `global.json` resolves the same
SDK the real build would — keeping the build SDK and the Roslyn csc the wrapper invokes consistent
(also avoids CS9057). `src/Mutato.Cli/BuildTooling.cs`. Verified: the exact banjul-cwd invocation that
failed now builds and runs.

## Takeaway
A dense, high-quality xUnit v3 target that produced correct results (84.8%, clean survivor profile).
The valuable find was **RE-2**: relocating rewritten sources to `/tmp` silently drops the project's
editorconfig-scoped analyzer configuration, so instrumented builds ran stricter than the real one.
All four rough edges are now **fixed** (RE-1 loop-guard `;`, RE-2 analyzer-diagnostic suppression,
RE-3 `--files` glob, RE-4 child-build SDK resolution); engine suite 14/14 green, full-lib re-run
1883 mutants / baseline green / 84.5% (timing noise).
