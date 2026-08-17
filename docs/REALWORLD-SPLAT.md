# Real-world run: reactiveui/Splat (Splat.Drawing / SplatColor) — TUnit + MTP

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — it predates the `vstest` host the bug required (2026-07-14).
> It is a default-settings run, so it can still mis-score first-touch mutants in either
> direction. Both caveats, the exposure rule and the per-document verdict:
> [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are unaffected
> either way.**

Date: 2026-07-05. Goal: exercise the shipped `mutato` CLI on a fresh, natively
TUnit/MTP OSS target (not Polly, not JustSaying, not Brighter) and log the experience
so we can improve the tool.

## Why this target

- Found via `gh search code 'PackageReference Include="TUnit"'`. Splat uses TUnit
  repo-wide (`src/Directory.Build.props`) with `global.json` → `"runner": "Microsoft.Testing.Platform"`.
  No xUnit-v2→v3 port needed (unlike Polly/Brighter).
- `Splat.Drawing` contains `SplatColor` (ARGB / HSL / known-color / hex-formatting logic) —
  pure, deterministic logic = ideal mutation-testing target. Dedicated tests exist:
  `tests/Splat.Drawing.Tests/Colors/{SplatColorTests,KnownColorTests,CoverageColorTests}.cs`
  and `SplatColorCoverageTests.cs`.
- Clone: `.external/splat` (shallow, gitignored).

## Setup / local edits (data points)

1. **Trimmed `Splat.Drawing` TFMs** `$(SplatUiFinalTargetFrameworks)` → `$(SplatModernTargets)`
   (net8/9/10/11). Upstream list includes Android/Apple/Windows TFMs that require workloads
   not installed on this box; restore would fail. Only Splat.Drawing carried platform TFMs;
   Splat core + all test projects are already net8-11 only.
   - *Tool implication:* a project whose TFM list includes workload-requiring targets can't be
     built at all on a box lacking those workloads, even though we only mutate one modern TFM.
     Candidate improvement: let the tool restore/build a single `--tf` in isolation.
2. Shallow clone + **Nerdbank.GitVersioning** — repo CLAUDE.md warns "no shallow clones."
   Watching for a versioning failure; will `git fetch --unshallow` if it bites.

## Timeline

1. **Baseline build/test (net10.0), green.** `dotnet build`+`run` of Splat.Drawing.Tests:
   **1446 tests, 0 failed, 12.7s**. Shallow clone did NOT break Nerdbank.GitVersioning
   (falls back to a 0.x version — fine for our purposes). No platform-flaky tests on
   headless macOS, so no `--test-class` pinning needed (contrast the JustSaying run).

2. **First run — 2 bugs surfaced (both real):**
   - `mutato --tf net10.0 --filter SplatColor` → **0 mutants**, then "worker failed to start".
   - **Bug A — filter is a namespace/type PREFIX match** (`Program.cs` CscWrapper `t == f ||
     t.StartsWith(f + ".")`). `SplatColor`'s namespace is `Splat` (RootNamespace), so the type
     is `Splat.SplatColor`; the bare `SplatColor` filter matched nothing. Correct form:
     `--filter Splat.SplatColor`. *(UX gap — silently zero mutants rather than "no type matched
     'SplatColor'; did you mean Splat.SplatColor?")*
   - **Bug B (the important one) — `--tf` only pins the LIBRARY TFM, not the test project.**
     The test project (`$(SplatModernTargets)` = net8/9/10/11) was `PickTf`'d independently to
     the newest = **net11.0**, while the lib was pinned net10.0.

3. **Second run — no `--tf`, `--filter Splat.SplatColor`** → both sides picked **net11.0**
   consistently, **80 mutants** catalogued… but STILL "worker failed to start".
   - Ran the worker by hand: `System.IO.FileNotFoundException: Could not load 'System.Runtime,
     Version=11.0.0.0'` thrown from `TUnitShim.Prime` (`RunModuleConstructor`).
   - **Root cause:** the warm host *is the `mutato` CLI process* (`dotnet exec Mutato.Cli.dll
     --worker`), which targets **net10.0**, and it loads the test assembly + instrumented
     target **in-process**. A net10 runtime cannot load a **net11** assembly. `PickTf` greedily
     chose a net11-**preview** TFM the host can never load.

## Tool fix applied (this session)

**`PickTf` now caps the chosen TFM at the host runtime's major version.** Both the test
assembly and the instrumented target are loaded in-process by the worker, so a TFM whose
major exceeds `Environment.Version.Major` is unloadable. `PickTf` filters candidates to
`major <= hostMajor` (emitting `! skipping TFM(s) newer than the net10 host runtime: net11.0`)
before the runtimeconfig-match / newest-fallback selection. `src/Mutato.Cli/Program.cs`.

This is the fix that matters for the ecosystem: **any repo multi-targeting a newer preview TFM
than the tool's own runtime (increasingly common as net11 previews land) would hit this.**
Before the fix the failure was opaque ("worker failed to start", stderr swallowed).

## Result (after fix) — `--filter Splat.SplatColor`, net10.0, green baseline

**80 mutants · 71 covered · score 73.2% (covered) · 19 survivors · 76.2s wall**
(build 28.8s · coverage 16.4s · warm 31.0s; ~403 ms/mutant; 11 workers, 4 respawns;
4 unguarded hard-kill tail = no cooperative time hooks wired, expected).

The 19 survivors are genuine Stryker-grade gaps, concentrated in the HSL colour math:
- **HSL conversion arithmetic largely unasserted** (`SplatColor.cs` ~299–363): `maxval - minval`
  → `+`, `/ diff` → `* diff`, `(maxval - r)` → `+`, and the hue-wrap/`sum > MaxChannelValue`
  boundaries all survive → `GetHue/GetSaturation/GetBrightness` results aren't checked precisely.
- **`Equals` operator flips survive** (line 384): `&&` → `||` on the A/R/G/B chain — no test
  compares colours that differ in exactly one channel.
- **Known-color parse case-sensitivity** (line 274): `Enum.Parse<KnownColor>(name, true)` →
  `false` survives — case-insensitive name lookup untested.
- **Boundary off-by-ones**: `n <= 0` → `n < 0` (line 243), `index >= 0` → `> 0` (line 474).
- Expected non-findings: debug-log message string blanked / statement removed (line 282) —
  logging isn't (and needn't be) asserted.

## Whole-library run + a coverage-stability finding

`mutato` on the whole `Splat.Drawing.dll` (no filter): **117 mutants · 115 warm + 2 cold ·
killed 65 · survived 29 · no-coverage 23 · score 69.1% · 54.8s**. Survivors spread across
`SplatColor` (12), `DefaultPlatformModeDetector` (12, mostly `Type.GetType(..., throwOnError)`
bool flips + design-mode returns — untested design-mode detection), `KnownColors` (4),
`BitmapLoader` (1).

**Finding — score/coverage is load-sensitive, not fully deterministic.** The same
`Splat.SplatColor` scope gave **19 survivors / 73.2%** then **18 / 74.6%** on a rerun, and the
whole-lib run showed only **12** SplatColor survivors — with the missing ~7 (the HSL-math
mutants at 274/299/314/342–345) shifting into **no-coverage**, even though
`CoverageColorTests.Color{Hue,Saturation,Brightness}HasCorrectValue` demonstrably exercise
those methods. Two mechanisms, both timing/watchdog-related:
- The **±1 run-to-run** swing tracks the **hard-kill tail** (4 vs 1 across the two scoped runs):
  a mutant that makes a covering test slow is hard-killed (counted *killed*) in one run and
  completes (counted *survived*) in another — the known unguarded-hang behaviour (no cooperative
  time hooks wired; matches Polly/Brighter).
- The **scoped-vs-full coverage shift** is the same watchdog acting **during the COVER phase**:
  under the full-lib run's heavier concurrency, slow covering tests get cut short before their
  hit is recorded, so those mutants log *no coverage* → the covered-score denominator changes
  with load. Coverage attribution ought to be load-independent.
  *Follow-up:* give the COVER phase a more generous / separate watchdog than the warm phase, or
  retry a test whose coverage-hit recording was interrupted, so the denominator is stable.

## Open tool improvements (ranked)

1. **DONE — `PickTf` host-runtime cap** (above).
2. `--tf` should also pin the *test project* TFM, not just the library — today they're picked
   independently and can diverge (was masked once #1 forced them to agree, but the two-knob
   split is still a latent footgun; a single `--tf` ought to govern both builds).
3. **Filter ergonomics**: when `--filter X` yields 0 source-mapped mutants, list the candidate
   type/namespace prefixes that WOULD match instead of reporting "0 mutants" + a doomed worker.
4. Workload-requiring platform TFMs (Android/Apple/Windows) block restore on a box without
   those workloads even when only one modern TFM is mutated — required trimming Splat.Drawing's
   TFM list. Consider building/restoring a single `--tf` in isolation.

