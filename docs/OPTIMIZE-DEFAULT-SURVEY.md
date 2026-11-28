# Optimized code under test by default: the survey

#664 added `/optimize+` for the instrumented compiles behind `MUTATO_OPTIMIZE=1`, off by default until it was
measured on more than Markdig. This is that measurement, from 2026-11-28. It is why optimize is now the default
(`--no-optimize` / `"optimize": false` turns it off).

## Method

- Tool: main at `ec014e90` (after #664 and #667), installed with `scripts/realworld/install-mutato.sh`.
- 22 libraries: the 19 non-NodaTime repos of the Nov 27 sweep (`docs/REALWORLD-OSS-SWEEP-*.md`, same commits and
  `.mutato/config.json`), plus lunr, Shouldly and Cake at their `scripts/corpus-ab/targets.tsv` pins. NodaTime
  (95 minutes a run) was skipped.
- Each run used `--no-history`, a fresh `MUTATO_CACHE_DIR`, and the only difference between arms was
  `MUTATO_OPTIMIZE=1` or unset. Runs were timed by `/usr/bin/time -v`, one at a time, under the shared timing lock.
  19 targets ran off, on, off, on. Fluid, Markdig and Parlot ran one pair each.
- Net wall time is wall time minus the build phase. The box was shared, and load ran from about 6 to 50.
- Flipped verdicts were ground-truthed with `scripts/realworld/groundtruth.py`: the mutant applied to a clean
  checkout, judged by a plain Debug `dotnet test` (the user's own build).

## Results

Same-arm flips are the Killed/Survived differences between the two off runs, then between the two on runs: the
noise floor. Consistent flips are mutants where both on runs disagree with both off runs (on a single pair, any
difference).

| Target | Mutants | Runs off/on | Net wall (s) | Δ | CPU (s) | Δ | Same-arm flips | Consistent flips |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| superpower | 795 | 2/2 | 5.6 → 6.4 | +15% | 71 → 67 | −5% | 0, 0 | 0 |
| guardclauses | 96 | 2/2 | 2.0 → 2.4 | +17% | 25 → 24 | −3% | 0, 0 | 0 |
| erroror | 78 | 2/2 | 1.9 → 1.8 | −3% | 27 → 22 | −19% | 0, 0 | 0 |
| cronexpr | 528 | 2/2 | 8.8 → 8.8 | 0% | 91 → 90 | −1% | 0, 0 | 0 |
| ncrontab | 272 | 2/2 | 3.2 → 3.1 | −3% | 38 → 35 | −8% | 0, 0 | 0 |
| stateless | 972 | 2/2 | 18.6 → 18.6 | 0% | 103 → 98 | −4% | 0, 0 | 0 |
| ulid | 596 | 2/2 | 13.9 → 13.2 | −5% | 161 → 159 | −1% | 7, 7 | 0 |
| fluentvalidation | 3,037 | 2/2 | 36.1 → 35.1 | −3% | 316 → 311 | −2% | 1, 0 | 0 |
| pidgin | 1,169 | 2/2 | 45.1 → 40.4 | −11% | 523 → 447 | −15% | 1, 2 | 0 |
| ncalc | 647 | 2/2 | 22.4 → 21.8 | −3% | 115 → 101 | −12% | 0, 0 | 0 |
| dynamicexpresso | 1,548 | 2/2 | 42.9 → 44.4 | +3% | 486 → 477 | −2% | 0, 0 | 0 |
| morelinq | 1,236 | 2/2 | 33.2 → 27.2 | −18% | 328 → 280 | −15% | 0, 0 | 0 |
| lunr | 737 | 2/2 | 5.1 → 5.2 | +2% | 73 → 67 | −8% | 0, 0 | 0 |
| shouldly | 2,803 | 2/2 | 94.6 → 90.5 | −4% | 708 → 635 | −10% | 5, 0 | 0 |
| cake | 3,235 | 2/2 | 31.9 → 31.4 | −2% | 273 → 255 | −6% | 0, 0 | 0 |
| cronos | 893 | 2/2 | 100.6 → 69.4 | −31% | 1,076 → 801 | −26% | 7, 0 | 0 |
| handlebars | 2,988 | 2/2 | 168.1 → 148.3 | −12% | 1,566 → 1,615 | +3% | 46, 18 | 2 |
| yamldotnet | 4,317 | 2/2 | 180.1 → 160.8 | −11% | 2,081 → 1,826 | −12% | 7, 57 | 7 |
| scriban | 8,109 | 2/2 | 184.6 → 180.7 | −2% | 2,181 → 2,328 | +7% | 11, 2 | 1 |
| fluid | 9,652 | 0/1 | — → 523.6 | — | — → 7,678 | — | — | — |
| markdig | 7,745 | 1/1 | 674.8 → 412.5 | −39% | 6,393 → 3,917 | −39% | — | 3 |
| parlot | 13,825 | 1/1 | 1,509.8 → 1,575.8 | +4% | 9,271 → 13,050 | +41% | — | 48 |

- **Mutants.** The catalog was identical off and on for all 21 paired targets. No baseline went red.
- **Speed.** Suites with heavy tests gain the most, and the coverage pass got faster or stayed the same everywhere
  (Markdig 32 → 17 s, Cronos 15 → 8 s, Scriban 11 → 6 s). The suites under 10 s of net time are inside timing
  noise. Part of the gain is that the instrumented assembly is no longer a Debug one, so precompile compiles it
  to native code too.
- **Parlot** is the one unfavourable row. It is a single pair, run on 2 warm lanes against 3 (lane count is sized
  by memory) on a loaded box.

## Verdicts

| Target | Flips judged | On was right | Off was right | What happened |
|---|---|---:|---:|---|
| YamlDotNet | 7 Survived→Killed | 0 | 7 | All 7 really survive. Each was killed by `NullableTypeConverterTests` with "Property 'x' not found", a flaky kill present in both arms (51–62 per off run, 69–111 per on run). |
| Markdig | 3 Survived→Killed | 2 | 1 | One was a first-touch mutant that the off run left in a warm lane. |
| Handlebars | 1 each way | 2 | 0 | |
| Scriban | 1 Killed→Survived | 0 | 1 | |
| Parlot (20 of 48) | 12 K→S, 8 S→K | 13 | 7 | 11 of the 12 Killed→Survived really survive: off killed them by crashing the worker (156 hard kills off, 77 on). 6 of the 8 Survived→Killed were false kills on the on side. |
| **Total** | 33 | **17** | **16** | |

Accuracy is a wash: the two arms fail in different ways.

- **Off** loses to Debug stack depth. Instrumentation makes Debug frames larger, so a deep-recursion test can
  overflow under mutato alone.
  - On Parlot, the off run hard-killed mutants that a plain Debug test run lets survive.
  - On Fluid, the off run's coverage pass died with a stack overflow 5 runs out of 5 (in `IncludeStatement` →
    nested `IfStatement`, at `EnsureSufficientExecutionStack`). It did so on the Nov 27 build too, with history on,
    on the clone that was green in the Nov 27 sweep. The cause of that difference is not known. With optimize on,
    Fluid ran green.
- **On** shows more run-to-run variance on suites with an existing leaked-state kill (YamlDotNet's same-arm
  flips: 7 off against 57 on).

## What changes for a user

- **The build.** The projects under mutation compile with `/optimize+`. The configuration's defines (`DEBUG`, so
  `Debug.Assert` still runs) and the test projects are unchanged. F# targets build as configured.
- **A suite that is only green optimized now goes green in Debug.** For example, a zero-allocation `ValueTask`
  assertion: optimized async state machines are structs (`tests/Engine.Tests/ReleaseOnlyGreenTests.cs`).
- **A test that needs unoptimized code goes red** (an object kept alive to the end of its method, an exact
  stack depth). The red-baseline hint now names `--no-optimize`.
- **History.** Verdicts are kept per setting: an optimized target's history setup ends in `;optimize`, so
  verdicts decided unoptimized are not reused, and `--no-optimize` keeps reading the histories written before
  this change.
