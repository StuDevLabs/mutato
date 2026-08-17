# Real-world run: Shouldly (xUnit v3 / MTP)

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — it predates the `vstest` host the bug required (2026-07-14).
> It is a default-settings run, so it can still mis-score first-touch mutants in either
> direction. Both caveats, the exposure rule and the per-document verdict:
> [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are unaffected
> either way.**

Date: 2026-07-09 (re-run). Target: **shouldly/Shouldly** — the .NET assertion library.
Full clone at `~/conductor/workspaces/mutation-testing-play/shouldly` (the dir name **must**
contain a `shouldly` segment right before `src` — Shouldly's own approval-path scrubber regex
only scrubs then; see the 2026-07-05 note below).

This is the **second** run on Shouldly. The first (2026-07-05, engine at the `Mutator.*` era)
found and fixed the injected-runtime **public-API-pollution** rough edge (the compiled-in
`MutantContext` / guard exceptions landed on the target's public surface and broke Shouldly's
`ApprovePublicApi` + `StackTraceTests` convention tests → +3 baseline failures). That fix
(`RuntimeVisibilityRewriter`, flips the injected tree's top-level `public`→`internal`) is pinned
by `tests/Engine.Tests/InjectedRuntimeVisibilityTests.cs`.

## Why re-run
Two things had changed since 2026-07-05:
- **The engine** — ~13 commits of real-world fixes (data-table collapse A3/B1, dictionary-table
  collapse, the Humanizer backstop/baseline-error fixes, the SuperLinq editorconfig-loss +
  `--files` + child-build-SDK fixes, CLI migration to System.CommandLine, legible target-build
  failures).
- **The target** — Shouldly gained a large body of new Unicode/diff-rendering code (commit
  `dc0d22b` "Replace character width heuristics with vendored wcwidth tables": `UnicodeWidth`,
  `GraphemeClusterHelper`, `StringDifferenceHighlighter`, `EditDistanceAligner`,
  `FormattedDetailedDifferenceString`).

So this run is both a **regression check** (does the public-API fix still hold after the CLI
rewrite?) and a **fresh target-surface test** (does the engine handle the new wcwidth code?).

## Target profile — the tool's native happy path
- `src/Shouldly.Tests` targets `net10.0`, **xunit.v3.mtp-v2 3.2.2**; `global.json` pins
  `test.runner = Microsoft.Testing.Platform`. The Shouldly lib maxes at `net9.0`
  (`netstandard2.0;net8.0;net9.0`).
- Strong-named (`mutato.snk`-style `.snk`), `TreatWarningsAsErrors`, `Nullable enable` — all
  handled by existing backstop machinery.
- **Omit `--tf`** (do NOT copy `--tf net10.0` from other recipes): `PickTf` reads the tests'
  runtimeconfig major (10), finds no target TFM with major 10, and falls through to newest =
  net9.0 (correct; the tests bind the net9.0 build). Forcing `--tf net10.0` makes csc-mutato look
  for a non-existent `obj/Debug/net10.0/Shouldly.dll`.

## Result — clean, no engine changes needed

Command (from the clone dir):
```
dotnet run --project <lincoln>/src/Mutato.Cli -c Debug -- \
  --project src/Shouldly/Shouldly.csproj \
  --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj \
  --json /tmp/shouldly-mutation.json --plain
```

| mutants | killed | survived | no-coverage | covered score | overall | baseline | wall |
|---|---|---|---|---|---|---|---|
| 1844 | 1232 | 236 | 376 | **83.9%** | 66.8% | **856 green** | **41.4 s** |

1820 warm / 24 cold(.cctor), 11 workers (28 respawn). Phases: build 23.7 s · coverage 1.9 s ·
warm 15.8 s @ ~44 ms/mutant · cold overlapped. **Baseline green first try (856 tests)** — the
public-API-pollution fix holds through the System.CommandLine CLI rewrite. The JSON report is
well-formed and carries only `Killed` / `Survived` / `NoCoverage` statuses — **no reverts, no
false kills, no timeouts-to-error, no crashes.** 28-mutant hard-kill tail (unguarded hangs in
`EditDistanceAligner` comparison flips and `ShouldCompleteIn*` block removals — no cooperative
hooks wired; expected, absorbed into the 15.8 s warm phase).

## No rough edges

**No engine bugs surfaced and no engine changes were made.** The prior fix held and the new
wcwidth/grapheme code mutated and ran cleanly. This joins ParsecSharp and PolyType as a
"worked first try" run — evidence the engine has stabilised on the xunit.v3.mtp-v2 path.

### On the numbers
- **83.9% covered** (was 84.2% on 2026-07-05). The small dip is entirely **target-side**: the
  new diff-rendering code (`GraphemeClusterHelper`, `StringDifferenceHighlighter`, `UnicodeWidth`,
  `FormattedDetailedDifferenceString`) is boundary-comparison-dense (`>=`↔`>`, `<`↔`<=` on Unicode
  block edges against char literals like `'֐'`) and the suite doesn't pin those exact visual-width
  boundaries → a fresh cluster of genuine survivors. Not a regression in the tool.
- **376 no-coverage (20%) is legitimate, not a coverage-analysis miss.** It clusters in
  `Numerics.cs` (100) + `FloatingPointNumerics.cs` (22) — exhaustive per-type comparison branches
  (float/double/decimal/long/uint/Half), many never exercised — and in **failure-path** rendering
  code (`ExpressionStringBuilder` 81, `SourceCodeTextGetter`/`StringHelpers`/`GraphemeClusterHelper`)
  that only runs when an assertion *fails*; tests asserting the passing case never reach it.

## Takeaway
A clean regression-plus-new-surface pass: baseline green on the first try, correct results
(83.9% covered, honest survivor/no-coverage profile), **no engine fixes required**. Engine
suite unaffected. See also `docs/REALWORLD-PARSECSHARP.md`, `docs/REALWORLD-POLYTYPE.md`.
