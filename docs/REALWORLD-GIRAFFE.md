# Real-world run: Giraffe (F# / ASP.NET Core / xunit.v2) — **first substantial F# target**

> ⚠️ **Every kill percentage in this document is inflated by an unknown amount.** This is *the*
> target that carried the rerun drift — F# under `--host vstest` with the xunit.v2 adapter is all
> three legs of the exposure rule. On the 449-mutant corpus the drift was worth **+17.6 points
> overall (85.1% recorded against an honest 67.5%), allocated 0 to +42.9 across operator rows by
> dispatch order**, so comparisons *between* rows in one run are no safer than the absolute
> figure. The 80.3% below is a 79-mutant run and was never given the honest treatment; it is not
> correctable by subtracting anything. Fixed engine-side by
> [PR #311](https://github.com/StuDevLabs/mutato/pull/311). **Mutant counts, drops and reverts are
> unaffected** — every finding below resting on those stands. Full rule and the other direction
> (this target is also *under*-scored by 17 first-touch mutants):
> [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md).
>
> **Re-baselined 2026-08-21 ([#260](https://github.com/StuDevLabs/mutato/issues/260)).** The whole
> library on the fixed engine: **545 mutants, 449 covered, 303 killed / 146 survived — 67.5%**,
> 17 s wall, **zero kills by timeout**, and **448 of 449 verdicts identical** across two runs. The
> per-row numbers this run fed into `ROADMAP-MUTATORS-FSHARP.md` are corrected there, row by row.
> The percentages *in this document* are left as written — they are a 79-mutant reading from a
> corpus seven operator tranches ago, and there is nothing to re-run them against.

Date: 2026-08-03. Target: **[giraffe-fsharp/Giraffe](https://github.com/giraffe-fsharp/Giraffe)**
@ `385eeed` — "a native functional ASP.NET Core web framework for F# developers". Clone at
`~/conductor/workspaces/Giraffe`. First run of the shipped
[F# front-end](FSHARP-SUPPORT-PLAN.md) against a real F# library (the MVP shipped against
FsToolkit.ErrorHandling as an E2E fixture).

**Outcome: worked first try — no engine trips, no target-specific accommodations.** One
correctness defect *found in the results* (duplicate candidates inside lambda bodies —
**root-caused and fixed inline**, revert-verified, suite 14/14), and one strategic finding
that became [`ROADMAP-MUTATORS-FSHARP.md`](ROADMAP-MUTATORS-FSHARP.md): the shipped operator
set runs at ~1/8th the mutant density on F# that it achieves on C#.

Post-fix headline: **79 mutants, 66 covered, 13 survivors — 80.3%**, 22.4s wall.

## Target profile

- **Library** `src/Giraffe/Giraffe.fsproj` → `AssemblyName = Giraffe`, multi-targets
  `net6.0;net7.0;net8.0;net9.0`, `FrameworkReference Microsoft.AspNetCore.App`,
  `TreatWarningsAsErrors=true`, three analyzer packages (G-Research, Ionide,
  FSharp.Analyzers.Build), `EnableDefaultCompileItems=false` with an explicit ordered
  `<Compile Include>` list (22 files, 4,478 lines).
- **Tests** `tests/Giraffe.Tests/Giraffe.Tests.fsproj` — multi-targets `net8.0;net9.0;net10.0`,
  **xunit 2.9** + `Microsoft.NET.Test.Sdk` + `xunit.runner.visualstudio` (classic VSTest, not
  MTP-native), `Microsoft.AspNetCore.TestHost`, NSubstitute. 427 tests.
- **No `global.json`** — the child build resolves the installed **11.0.100-preview** SDK,
  while mutato's own repo pins 10.0.302. Both the `DotnetFscCompilerPath` redirect and the
  real-`fsc.dll` resolution held under the preview SDK.

## The run

Standing screen first: plain Debug build + `dotnet test -f net9.0` → **427/427 green**, 211 ms.

```bash
dotnet run --project src/Mutato.Cli -c Debug -- \
  --project ~/conductor/workspaces/Giraffe/src/Giraffe/Giraffe.fsproj \
  --tests-project ~/conductor/workspaces/Giraffe/tests/Giraffe.Tests/Giraffe.Tests.fsproj \
  --tf net9.0 --plain
```

```
single-pass: building Giraffe.Tests.fsproj (net10.0) + instrumented Giraffe.dll (net9.0) via fsc-mutato
host: vstest — in-process VSTest adapter (xunit.runner.visualstudio.testadapter.dll), serial execution
87 mutants (87 source-mapped) — 87 warm, 0 cold(.cctor), 11 workers
baseline green (427 tests)

score     71.6%
killed    53 (1 by timeout) · survived 21 · no-coverage 13
phases    build 15.2s · coverage 1.6s · warm 6.9s · wall 23.8s
```

Notable, all clean: a **cross-TFM pair** (test project built `net10.0`, library instrumented
`net9.0`) resolved without intervention; `--host vstest` auto-selected last as designed and
bound xunit.v2; mutant sources landed in `src/Giraffe/obj/mutato/Debug/net9.0/mutants/`;
`TreatWarningsAsErrors` + three analyzer packages did not brick the instrumented build.

Operator mix: Comparison 26 · Logical 22 · Arithmetic 22 · Equality 17 — the MVP's binary
infix set, which is all there is today.

Per-file, post-fix: `FormatExpressions.fs` 17 · `Helpers.fs` 15 · `Streaming.fs` 14 ·
`ModelParser.fs` 10 · `Preconditional.fs` 10 · `EndpointRouting.fs` 4 · `Negotiation.fs` 3 ·
`Auth.fs`/`Routing.fs` 2 · `Core.fs`/`RequestLimitation.fs` 1. **Eleven of 22 files produced
nothing at all** — including `Csrf.fs`, `Middleware.fs`, `ResponseCaching.fs` and
`HttpContextExtensions.fs` (524 lines), none of which lack behaviour worth pinning.

## Finding 1 — duplicate candidates inside lambda bodies (P0 correctness)

87 mutants came from **79 distinct sites**: 8 sites were collected twice. In every
duplicated pair the lower id **always survives**:

```
ModelParser.fs:67     id 51 Survived · id 52 Killed     ModelParser.fs:176   id 48 Survived · id 49 Killed
Auth.fs:78            id 77 Survived · id 79 Killed     Auth.fs:78           id 78 Survived · id 80 Survived
Routing.fs:349        id 83 Survived · id 84 Killed     Routing.fs:380       id 81 Survived · id 82 Killed
RequestLimitation.fs:130 id 114 Survived · id 115 Killed EndpointRouting.fs:47 id 126 Survived · id 127 Killed
```

**Root cause.** `SynExpr.Lambda` carries `parsedData`, which FCS documents as keeping "original
parsed patterns and expression" — the pre-desugaring copy of the body. `collectExprsAndBindings`
(`src/Mutato.FscWrapper/RewriteCore.fs:181`) is a reflection-based walk over every field of
every node, so **every expression inside a `fun … ->` body is enumerated twice**. All 8
duplicated sites sit inside lambdas; nothing outside a lambda duplicated.

**Why the first copy is unkillable.** Two candidates with an identical span nest (`nest`,
`RewriteCore.fs:308`) — the second becomes a child of the first. `render` applies a node's
operator swap only in the *gaps* between its children, and here the child covers the parent's
whole span including its operator token. Activating the parent therefore emits the original
code: a guaranteed-survivor phantom.

**Impact.** All 8 phantoms land in the survivor column. The honest score for this run is
**53 / 66 = 80.3%**, not 71.6%; 8 of the 21 reported survivors were engine artifacts.

**Fix (applied).** `collectExprsAndBindings` now special-cases `SynExpr.Lambda` and walks
`body` only — the tree fsc actually compiles; nothing else in the case carries expressions.
Belt-and-braces, candidate ids are assigned *after* a `List.distinctBy (Start, End, OpStart)`,
so any future AST case that re-reaches an expression through a second field can't
resurrect the phantom. Two fixtures in `tests/FscRewriter.Tests`:
`Lambda_bodies_yield_one_candidate_per_site` (catalog shape) and
`Every_mutant_inside_a_lambda_is_live` (the observable end — activate each and require
divergence). **Revert-verified:** with the fix backed out both fail, the snippet's 7 sites
catalogue as 14 mutants with exact duplicate spans. Suite 14/14 green.

**Post-fix re-run.** 79 mutants (0 duplicate spans), 66 covered, **53 killed / 13 survived
/ 13 no-coverage = 80.3%** — matching the predicted number exactly. One caveat worth
recording: one kill in `Helpers.fs` is *coop-timeout-dependent* and flips to a survivor
(52 killed, 78.8%) when the runner doesn't stall — the known flake class, unrelated to this
fix and reproduced across three consecutive runs.

## Finding 2 — the operator set is C#-shaped (→ the F# mutator roadmap)

4,478 lines of F# → 79 sites = **1 mutant per 57 lines**. Shouldly (C#) is 12,337 lines of
library source → 1,844 mutants ≈ **1 per 6.7 lines**.

`EndpointRouting.fs` is the specimen: 428 lines, **four** mutants, three of which are the same
`i + 1` in one recursive function. Untouched in the same file: 32 string literals (15 of them
printf formats), 21 char literals driving two route-format dispatch tables, 13 `Some …`
constructions, 16 `List.map`/3 `List.iter`/`List.tryFindIndex`/`List.splitAt` stages, 17 `>>`
and 4 `>=>` compositions (several endomorphic — `applyBefore` and `applyAfter` differ *only*
by `>=>` operand order), ~12 DU constructions with repeated same-typed fields, and two string
concatenations that the engine deliberately skips.

Two structural limiters were named here, both in `RewriteCore.fs`: one replacement per site
(`opSwap`), and `collapseSafe` rejecting any multi-line candidate containing `->`, `let`,
`match`, `fun`, `[`, `{` or a comment. **Both are now gone, and only the first was ever
real.**

- **M2** (2026-08-03): a Sel-chain with one `elif` arm per replacement took the same 79
  sites to **127 mutants** with zero backstop drops, and the score to **69.0%** — 10
  relational sites turn out to have an unpinned boundary. Numbers and the redundancy
  finding that came with them are in the roadmap's M2 section.
- **M3** (2026-08-03): re-indenting branch copies instead of collapsing them retired
  `collapseSafe`, and on this corpus it changed **nothing** — the same 127 mutants, the
  same locations, 0 gate drops, and still 127 with the screen disabled outright. Giraffe's
  library holds exactly **2** multi-line binary-operator sites (`Preconditional.fs:60` and
  `:92`), both of which the old screen already passed. The layout screen was a limiter on
  paper only: today's operators live inside one line. It becomes load-bearing when
  operators whose sites *are* inherently multi-line arrive (match guards, pipeline-stage
  removal, composition-operand swap).

Full analysis, ranked operator set and projection: [`ROADMAP-MUTATORS-FSHARP.md`](ROADMAP-MUTATORS-FSHARP.md).

### Where the roadmap got to (2026-08-05)

Every default-on row in that roadmap is now shipped, and this target is what each was
measured on:

| stage | mutants | density | collected / dropped |
|---|---:|---|---|
| shipped MVP, post-M1 | 79 | 1 / 57 | — |
| + M2 (full replacement sets) | 127 | 1 / 35 | 127 / 0 |
| + M5 + tranche-1 row 1 (String) | 218 | 1 / 20.5 | 276 / 58 |
| + #208 (named-argument screen) | 252 | 1 / 17.8 | 260 / 8 |
| + tranche 1 rows 2–9 | 427 | 1 / 10.5 | 435 / 8 |
| + tranche 2 rows 10/11/14 | 515 | 1 / 8.7 | 524 / 9 |
| + tranche 2 rows 12–13 | 546 | 1 / 8.2 | 573 / 27 |
| + tranche 3 rows 15–17 | 573 | 1 / 7.8 | 600 / 27 |
| − #198 (direction flip retired) | **549** | **1 / 8.2** | 576 / 27 |

**#198 is the first row on this table that goes DOWN, and it is an improvement.** The
direction flip was one of three relational arms whose kill-sets overlap by construction; it
was never a sole survivor except once, and retiring it aligns F# with the C# engine and with
Stryker on `{boundary shift, negation}`. 24 mutants, no score movement above run-to-run
noise. Density falls and the set gets better — which is why the map stopped treating
mutants-per-line as the target.

**The original target was 1 per 6.7 — C# density — and the roadmap ran out of rows at 1 per 7.8.**
Tranche 3's own rows performed: 27 new mutants, **zero new drops**, 83% covered kill rate
against a corpus average of 81.1%. What fell short is row 17, which was ranked on
`Math.*`/`DateTime` frequency this library does not have (**zero `Math.*` calls**, two
`TimeSpan.FromSeconds`, both in uncovered code) — the third row in three tranches to be
ranked on code Giraffe or its suite does not exercise, and the sharpest argument yet for
[#192](https://github.com/StuDevLabs/mutato/issues/192).

Read the covered score as ±5 throughout: two identical tranche-3 runs on the same machine
scored 86.2% and 81.1%, the difference entirely in the timeout tail
([#218](https://github.com/StuDevLabs/mutato/issues/218)).

## Finding 3 — printf format strings are a G1 carve-out, not a mutant source

Recorded here because it is the first F#-specific *law* the corpus has produced. `sprintf`'s
format literal is typed (`PrintfFormat<…>`) and its type encodes argument arity, so the
otherwise-obvious `"x" → ""` String mutation is a **type error**, not a mutant. 48 of Giraffe's
182 string literals are format strings (15 of `EndpointRouting.fs`'s 32). Any future String
operator must carve them out at collection time rather than discover them via the backstop —
otherwise a quarter of its candidates route into whole-file reverts.

## Reproduce

```bash
git clone --depth 1 https://github.com/giraffe-fsharp/Giraffe.git ~/conductor/workspaces/Giraffe
cd ~/conductor/workspaces/Giraffe && dotnet test tests/Giraffe.Tests/Giraffe.Tests.fsproj -c Debug -f net9.0   # 427/427
# then the mutato invocation above
```

Reports from this run: `~/conductor/workspaces/Giraffe/mutation-report.{html,json}`.
