# The F# corpus — what each target contains, and what that costs the roadmap

Written for [wayfinder #192](https://github.com/StuDevLabs/mutato/issues/192), 2026-08-06.
Companion to [`ROADMAP-MUTATORS-FSHARP.md`](ROADMAP-MUTATORS-FSHARP.md), whose every row was
ranked and dispositioned on **Giraffe alone**.

> ⚠️ **Every kill percentage below is inflated, and the amount is not knowable per row.**
> [#218](https://github.com/StuDevLabs/mutato/issues/218) measured the warm host getting ~0.15 s
> slower on every rerun ([#259](https://github.com/StuDevLabs/mutato/issues/259)), which fabricates
> timeout-kills once the drift passes a mutant's budget. On Giraffe that is **+17.6 points overall
> (honest 67.5%, recorded 80.4–90.0%), distributed 0 to +43 across rows by dispatch order** — so
> neither the absolute numbers nor comparisons between rows in one run are safe. The slower targets
> are *less* inflated, not clean. **Mutant counts, drops and reverts are unaffected.** Re-baselining
> is [#260](https://github.com/StuDevLabs/mutato/issues/260); mechanism and repro in
> [`WARM-HOST-DRIFT.md`](WARM-HOST-DRIFT.md).

Three targets are now measured end-to-end and a fourth is scanned for frequency only:

| | run | write-up |
|---|---|---|
| **Giraffe** | 2026-08-03 → 2026-08-05 (tranches 1–3) | [`REALWORLD-GIRAFFE.md`](REALWORLD-GIRAFFE.md) |
| **Fantomas.Core** | 2026-08-06 | [`REALWORLD-FANTOMAS.md`](REALWORLD-FANTOMAS.md) |
| **FsToolkit.ErrorHandling** | 2026-08-06 | [`REALWORLD-FSTOOLKIT.md`](REALWORLD-FSTOOLKIT.md) |
| Fantomas.FCS | frequency scan (55,145 lines); instruments since [#244](https://github.com/StuDevLabs/mutato/issues/244); **one file scored** 2026-08-09 (`LexFilter.fs`, 1,264 mutants, 68.3%) — the library as a whole is still unscored | drop data in [#214](https://github.com/StuDevLabs/mutato/issues/214), scoped score in [#243](https://github.com/StuDevLabs/mutato/issues/243) |

## 1. The measured corpus

| | Giraffe | Fantomas.Core | FsToolkit.EH |
|---|---:|---:|---:|
| library lines (`.fs` in the compile list) | 4,500 | 15,059 | 10,435 |
| files | 22 | 30 | 51 |
| **files producing ≥1 mutant** | 22 | **13** | **11** |
| test framework | xunit.v2 | NUnit | Expecto |
| tests / baseline suite time | 427 / 234 ms | 2,851 / 2 s | 1,461 / 1 s |
| candidates collected | 576 | **2,147** ᵃ | 117 ᵃ |
| dropped | 27 (4.7%) | **1,264 (58.9%)** → **12 (0.58%)** ᶜ | 5 (4.3%) |
| whole-file reverts | 0 | **3** → **0** ᶜ | 0 |
| mutants kept | 549 | 883 ᵃ → **2,064** ᶜ | **110** ᶜ |
| **density, kept** | **1 / 8.2** | 1 / 17.1 → **1 / 7.3** ᶜ | **1 / 95** |
| **density, collected** | 1 / 7.8 | **1 / 7.0** | 1 / 89 |
| covered score | 80.2–80.8% ᵇ | 74.7% | 60.4% |
| kills by timeout | 39% | 9% | 10% |
| cold-routed mutants | 0 | 287 (33%) | 25 (22%) |
| wall | ~23 s | 488 s | 72.5 s |

ᵃ **Pre-[#198](https://github.com/StuDevLabs/mutato/issues/198), not re-run.** #198 retired the
direction flip, one of three relational arms, so every target loses one mutant per relational
site. Giraffe's column is re-measured (24 sites, 573 → 549; the collected figure follows from
the kept count and the unchanged 27 drops — the relational set is drop-free by the
`comparison`-constraint law M2 established). Fantomas.Core's 132 Comparison mutants imply 44
sites and FsToolkit's 6 imply 2, so their kept counts should read ≈839 and ≈110 — **implied,
not measured**, and left un-edited rather than fabricated.

ᵇ A **range, because the number is not resolvable finer on the hardware available.** Four runs
of Giraffe in one sitting: two on the three-arm set gave 80.2% and 78.7%, two on the two-arm
set gave 80.4% and 80.8%. The 1.5-point spread between two runs of *identical* code is the
load-sensitive timeout tail below — a stalled runner trips the per-test budget floor and
fabricates a `Killed`. The earlier recorded 81.7% sits inside that band. **Retiring a
redundant arm is a count change, not a score change**, and this table should not imply
otherwise.

ᶜ **Re-instrumented 2026-08-09 on the same tree** after
[#237](https://github.com/StuDevLabs/mutato/issues/237) and
[#263](https://github.com/StuDevLabs/mutato/issues/263), `--baseline-only`: 2,076 collected,
**12 dropped, 2,064 kept, zero whole-file reverts**, 29.8s against the pre-#237 32.7s. #263 is
the last mutant of the twelve-to-thirteen difference and the last **parse-gate** loss in the
corpus — every remaining drop on every target is an attributable backstop arm. Giraffe
reproduces byte-identically across both landings at **545**, its column's 549 predating
[#214](https://github.com/StuDevLabs/mutato/issues/214)'s shape-keyed printf carve-out;
FsToolkit's kept count is **measured** here at **110**, which retires the ᵃ row's implied ≈110
for that column and only that column.
Only the
instrumentation columns move — **the score, the timeout share, the cold-routed share and the
wall below are NOT re-run** and are still the 873-mutant corpus's, which is
[#260](https://github.com/StuDevLabs/mutato/issues/260)'s work behind
[#259](https://github.com/StuDevLabs/mutato/issues/259). The collected figure differs from the
ᵃ row's 2,147 because that reading predates #198 and #239; the kept figure is measured.

Three readings, and each one falsifies something the map had been assuming.

**~~The destination is already met at the collector.~~ — and now at the emitter too.**
Fantomas.Core collects 1 mutant per 7.0 lines against the destination's 1 per 6.7 — the rows
work. What shipped was 1 per 17.1, because three whole-file reverts threw 1,226 candidates
away, which made the remaining gap on this target **not an operator gap at all** but a
recovery-path gap ([#204](https://github.com/StuDevLabs/mutato/issues/204)). #237 closed it:
what ships is now **1 per 7.3**, thirteen arms short of what the collector found. This is the
map's clearest instance of a whole-target reading being a statement about the recovery rather
than about the mutators.

**Density is a property of the library's style, not of the operator set.** FsToolkit runs at 1
per 93 with a clean instrumentation — 5 drops, no reverts, nothing wrong. 51% of its `let`
bindings are `let inline`, and `inline` bodies are skipped by design. A single density number
across "F#" was never a well-formed target.

**Giraffe's timeout tail is a Giraffe artefact.** 39% of its kills are timeouts against 9–10%
on both new targets, which have suites 4–10× slower per run. That is the direct evidence
[#218](https://github.com/StuDevLabs/mutato/issues/218) asked for from the other side: a
per-mutant budget derived from a 234 ms baseline sits on the floor, and a fabricated `Killed`
follows. **The per-row kill percentages in the roadmap's tranche tables are Giraffe numbers and
carry that noise; the two new targets do not.**

## 2. Frequency scan

Text occurrences across each target's compiled `.fs` sources. **These are ceilings, not site
counts** — the map's own standing law, learned three times over (roadmap §9): a grep of a
superset scaled by a guessed fraction has missed by an order of magnitude in every tranche. Read
these to answer *"can this corpus contain the row at all?"*, never *"how many mutants will the
row emit?"*.

| pattern | row | Giraffe | Fantomas.Core | Fantomas.FCS | FsToolkit.EH |
|---|---|---:|---:|---:|---:|
| lines | | 4,500 | 15,079 | 55,145 | 10,455 |
| `let inline` | *(skipped by design)* | 5 | 11 | 51 | **390** |
| `Math.*` | 17 | **0** | **5** | 0 | 0 |
| `DateTime`/`TimeSpan` `.From*`/`.Add*` | 17 | 2 | 0 | 0 | 0 |
| string methods | 15 | 9 | 20 | 33 | **0** |
| `.Replace(` | 16 | 14 | 3 | 23 | **0** |
| `>>` `<<` `>=>` `<=<` | 12 | 65 | 22 | 61 | 343 |
| `List`/`Array`/`Seq`/`Option`/`Result` sibling names | 10 | 14 | 108 | 145 | 4 |
| `\|>` stages | 11 | 169 | 795 | 663 | 320 |
| `when` | 9 | 41 | 104 | 315 | 46 |
| `Some ` | 8 | 97 | 223 | 452 | 125 |
| char literals | 3 | 48 | 30 | 302 | **0** |
| `Option.defaultValue` / `defaultArg` | gated | 14 | 7 | 93 | 2 |
| `String.IsNullOrEmpty` | 18 (gated) | 3 | 1 | 19 | 0 |
| **`[<Measure>]`** | not-yet | **0** | **0** | **1** | **0** |
| CE builder members | not-yet | **0** | **0** | 9 | **105** |
| printf-family calls | M5 carve-out | 33 | 14 | 160 | 23 |
| **printf wrapper declarations** | [#214](https://github.com/StuDevLabs/mutato/issues/214) | 0 | 0 | **2** | 0 |
| **printf wrappers used** (name applied to a specifier-carrying literal) | [#243](https://github.com/StuDevLabs/mutato/issues/243) | **0** | **0** | **1** (`dprintf`) | **0** |
| `if <cond> then <print>` statements | [#243](https://github.com/StuDevLabs/mutato/issues/243) | **0** | **0** | **100** | **0** |
| trailing unparenthesised `if…then…else` operand | [#229](https://github.com/StuDevLabs/mutato/issues/229) | **0** | **3** | **2** | 0 |

### What the scan settles

- **Row 17 is validated.** Its `Math.*` half fired on Fantomas.Core — 4 mutants, 4 killed, 100%
  — after producing nothing on Giraffe. The row was never weak; Giraffe simply does not do
  arithmetic. Its `DateTime`/`TimeSpan` half remains unvalidated: 2 occurrences in the entire
  corpus, both in Giraffe, both no-coverage.
- **The units-of-measure row cannot be dispositioned from this corpus at all.** One `[<Measure>]`
  in 85,000 lines. Any target that would move it off `not-yet` is one we do not have; the honest
  disposition is to keep it there and stop treating "measure frequency" as an open question this
  corpus can close.
- **The CE-mutation row's frequency floor IS met, but only on CE-authoring libraries** — 105
  builder members in FsToolkit against 0 in Giraffe and 0 in Fantomas.Core. It is a row for a
  narrow class of library, which is a disposition in itself.
- **#214's premise is confirmed and bounded — and now fixed.** Two printf wrapper declarations
  in the corpus, both in Fantomas.FCS's vendored compiler sources, and they cost 71 drops
  there. Zero in the other three. A name list survives an ordinary library and fails on a
  compiler. Carving by the *literal's* shape rather than the *callee's* name takes those 71
  candidates out of the backstop's path; the corpus also prices the widening, at **4 mutants
  on Giraffe** (549 → 545), all four `"%2F"`/`"%2f"` percent-encoding constants inside
  `str.Replace(…)` read as the `%2F` float conversion. Score unmoved, 80.8%.
- **A wrapper's cost is the STATEMENT, not the literal — and it is one target's, one file's
  ([#243](https://github.com/StuDevLabs/mutato/issues/243)).** Fantomas.FCS is the only target
  that uses a printf wrapper at all, and the only one holding the `if <cond> then <print>`
  shape — 100 statements against 0 in the other three, none of them BCL-named anywhere in the
  corpus. Scored scoped (`--files "**/LexFilter.fs"`, 1,264 mutants, 678 killed / 315 survived
  / 271 no-coverage, 68.3%), the 133 mutants on a `dprintf` line come out **101 `BlockRemoval`
  → 74 survived / 17 no-coverage / 10 killed**, and **32 `String` → all no-coverage**. The
  specifier-free literals #214 left behind cost *nothing*: they sit inside a `then` branch that
  never runs (`let forceDebug = false` over `let debug = false`). The **74** are row 14's N
  floor failing to see a diagnostic call behind a conditional — 23.5% of that file's survivor
  population, +5.2 points. **The reopening condition is a target whose wrapper is not gated
  off**, which would make the literal half cost something too; no target we hold can produce
  one, and it is a screening question on [#274](https://github.com/StuDevLabs/mutato/issues/274).
  Ten of the 101 are provably equivalent and reported `Killed` — the drift witness that needs no
  argument ([#260](https://github.com/StuDevLabs/mutato/issues/260)).
- **Fantomas.FCS could not be instrumented at all, and now can — [#244](https://github.com/StuDevLabs/mutato/issues/244)
  is FIXED by screening line directives.** Its fsyacc/fslex output lands in
  `src/Fantomas.FCS/generated/`, outside the `/obj/`, `/bin/` path heuristic `isGenerated`
  uses, and those files carry **257–3,683 `#line` directives each** — so one bad candidate in
  an action block was reported at `ilpars.fsy` coordinates, unattributable by construction, and
  bailed the project to pass-through. A source carrying a line directive is now generated code
  and is left unmutated, which is the disposition the ticket recommended and the exclusion the
  C# front-end already runs. Measured on the target, same tree, the switch
  `MUTATO_FSHARP_MUTATE_GENERATED=1` as the A/B:

  | | files with candidates | collected | **kept** | outcome |
  |---|---:|---:|---:|---|
  | screen off (pre-#244) | 43 | 9,634 | **0** | bail — `ilpars.fsy(112,110)` FS0001 |
  | screen on (default) | 37 | 7,559 | **6,165** | ok, baseline green (2,840 tests), 158 s |

  The screen costs the 2,075 candidates in the six generated files and buys the other 6,165,
  which is the whole-project blast radius the ticket priced. Two things the fix measured that
  the ticket did not: **collection is sound in a remapped file** (a site on line 7 under a `# 4`
  directive is collected at line 7, spliced there, catalogued there — the parse tree keeps real
  coordinates and only the compiler's DIAGNOSTICS are remapped), and fsyacc emits **self-naming**
  directives (`# 572 "generated/netstandard2.0/ilpars.fs"`) as well as `.fsy`-naming ones. The
  self-naming half is worse than the bail: the path resolves to a file that IS mutated, so the
  blame front-run reads remapped coordinates against real text and drops whichever arm sits at
  the offset — two innocent arms dropped and the guilty one kept, on a snippet. Mapping
  coordinates back through the directives would keep the generated files' mutants and stays
  open on #244; it has to be right in both blame loops to be worth having.
- **The dangling-`else` defect had zero exposure on Giraffe** and three sites on Fantomas.Core —
  one of which reverts a 4,121-line file. That is why it took a second target to find. **Fixed**
  under [#229](https://github.com/StuDevLabs/mutato/issues/229) by parenthesising every schema
  arm; Giraffe's catalog is byte-identical either way, exactly as this row's `0` predicts, and
  Fantomas.Core goes **839 → 873**. This row's `3` resolves exactly: two sites in
  `CodePrinter.fs` (line 113, and one near 3,740) and one in `Context.fs` — line 410's
  `>> if alsoSetIndent then writerEvent (SetIndent level) else id`. **All of the +34 is that
  third site**, and none of it is the 4,121-line file the defect was found on, which the
  write-up's own table prices.

## 3. What still is not covered

Named so the next corpus ticket starts from a gap list rather than a target list:

- **Numerics.** No target in the corpus does floating-point or matrix work. Row 17's
  arithmetic half rests on five `Math.*` calls.
- **Units of measure.** Effectively absent (1 occurrence).
- **Records and structural equality.** All three targets are DU-heavy; none is record-heavy.
- **Active patterns.** Present in Fantomas.FCS, never measured end-to-end.
- **A slow suite.** The slowest baseline in the corpus is 2 s. `#218`'s budget-floor question is
  answered *directionally* here but no target yet has a suite where per-test budgets are
  comfortably off the floor.
- **`[<Struct>]` / ref-struct-heavy F#**, and **type providers**.

Candidates not yet run, in rough order of what each adds: **Thoth.Json.Net** (decoders, active
patterns, `Result` chaining), **Argu** (reflection-heavy DU processing), **FSharp.Data**
(type providers), **MathNet.Numerics** or similar (the numerics and measure gap in one).

## 4. Reproducing the scan

The frequency table is a single script over the checked-out sources; regenerate it after adding
a target. Note that Fantomas.FCS compiles the F# compiler from `fantomas/.deps/<commit>/`, not
from `src/Fantomas.FCS` — scanning the project directory alone under-counts it by 27,000 lines
and misses both `dprintf` declarations.
