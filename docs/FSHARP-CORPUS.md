# The F# corpus — what each target contains, and what that costs the roadmap

Written for [wayfinder #192](https://github.com/StuDevLabs/mutato/issues/192), 2026-08-06.
Companion to [`ROADMAP-MUTATORS-FSHARP.md`](ROADMAP-MUTATORS-FSHARP.md), whose every row was
ranked and dispositioned on **Giraffe alone**.

> ✅ **Re-baselined 2026-08-21 on the fixed engine ([#260](https://github.com/StuDevLabs/mutato/issues/260)).**
> The scored columns below now carry post-[PR #311](https://github.com/StuDevLabs/mutato/pull/311)
> readings, each target run twice. **Giraffe 80.2–80.8% → 67.5%** (448 of 449 verdicts identical
> across two runs, zero timeout-kills). **Fantomas.Core 74.7% → 80.9%** — and that move is the
> *corpus*, not the drift: this target was always drift-clean, and #237 grew its mutant set 873 →
> 2,104. **Fantomas.FCS's `LexFilter.fs`** is re-read in §2. **FsToolkit.ErrorHandling is the one
> target that could not be re-run** — it does not start a worker on today's engine
> ([#340](https://github.com/StuDevLabs/mutato/issues/340)); its 60.4% is drift-clean by
> measurement (the bind trace shows one resolved raise per worker and no recurring miss, so
> #298's mechanism never had anything to accumulate) but has not been re-scored.
>
> **Counts, drops, reverts and density were never affected** and stand throughout. The other
> error direction — first-touch module initializers *under*-scoring every default-settings run —
> is unfixed and off by default (`--recheck`); it is why Giraffe's *true* number is 71.3% rather
> than 67.5%. Full exposure rule: [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md).

Three targets are measured end-to-end, one is scanned for frequency and scored a file at a time,
and two more are instrumented but not scored:

| | run | write-up |
|---|---|---|
| **Giraffe** | 2026-08-03 → 2026-08-05 (tranches 1–3) | [`REALWORLD-GIRAFFE.md`](REALWORLD-GIRAFFE.md) |
| **Fantomas.Core** | 2026-08-06 | [`REALWORLD-FANTOMAS.md`](REALWORLD-FANTOMAS.md) |
| **FsToolkit.ErrorHandling** | 2026-08-06 | [`REALWORLD-FSTOOLKIT.md`](REALWORLD-FSTOOLKIT.md) |
| FSharp.SystemTextJson | instrumented 2026-08-09, **not scored** — 657 collected / 13 dropped / **644 kept**, zero reverts | §1.1, [#274](https://github.com/StuDevLabs/mutato/issues/274) |
| FSharp.Stats | instruments since [#287](https://github.com/StuDevLabs/mutato/issues/287) (2026-08-22), **not scored** — 7,998 collected / 1,505 dropped / **6,493 kept** in 8 m 26 s, one file reverted whole; blocked from a scored run by [#340](https://github.com/StuDevLabs/mutato/issues/340) | §5, [#274](https://github.com/StuDevLabs/mutato/issues/274) |
| Fantomas.FCS | frequency scan (55,145 lines); instruments since [#244](https://github.com/StuDevLabs/mutato/issues/244); **one file scored** — `LexFilter.fs`, 1,264 mutants / 68.3% on 2026-08-09, 1,136 / 74.7% since [#277](https://github.com/StuDevLabs/mutato/issues/277) (2026-08-11), **1,167 / 71.8–72.1% re-baselined 2026-08-21** — the library as a whole is still unscored | drop data in [#214](https://github.com/StuDevLabs/mutato/issues/214), scoped scores in [#243](https://github.com/StuDevLabs/mutato/issues/243) and [#277](https://github.com/StuDevLabs/mutato/issues/277), re-baseline in [#260](https://github.com/StuDevLabs/mutato/issues/260) |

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
| **after [#281](https://github.com/StuDevLabs/mutato/issues/281)** (2026-08-11, `--baseline-only`, one tree) — collected / dropped / kept ᵈ | 572 / 27 / **545** | 2,116 / 12 / **2,104** | 119 / 5 / **114** |
| covered score, as recorded | 80.2–80.8% ᵇ | 74.7% | 60.4% |
| kills by timeout, as recorded | 39% | 9% | 10% |
| cold-routed mutants, as recorded | 0 | 287 (33%) | 25 (22%) |
| wall, as recorded | ~23 s | 488 s | 72.5 s |
| **covered score, re-baselined** ᵉ | **67.5%** | **80.9%** | not re-run ᵍ |
| **kills by timeout, re-baselined** | **0%** | 1.4% | — |
| **cold-routed mutants, re-baselined** | **0** | 360 (17%) | — |
| **wall, re-baselined** | **17 s** | 912 s ᶠ | — |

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

  **The range was the bug, and it closes.** It was read here as a hardware limit; it was
  [#298](https://github.com/StuDevLabs/mutato/issues/298). On the fixed engine two runs of the
  same code agree on **448 of 449 verdicts**, so the number *is* resolvable finer than 1.5
  points — it resolves to one mutant. The footnote's conclusion still holds for the reason it
  gives: counts were never the affected quantity.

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
instrumentation columns moved at the time — ~~the score, the timeout share, the cold-routed share
and the wall are NOT re-run~~, which
[#260](https://github.com/StuDevLabs/mutato/issues/260) has since done: see the re-baselined rows
and footnote ᵉ. The collected figure differs from the
ᵃ row's 2,147 because that reading predates #198 and #239; the kept figure is measured.

ᵈ **Re-instrumented 2026-08-11 on one tree** for
[#281](https://github.com/StuDevLabs/mutato/issues/281) — row 8's `voption` spelling,
`--baseline-only`, A/B against the same commit without it. **Drops are byte-identical on every
target**, which is the acceptance that matters: the row is type-total, so a drop attributable to
it would be a defect rather than a cost. Every new mutant is `Option` bar two `ModuleFn` on
FSharp.SystemTextJson (`ValueOption.isSome`/`isNone`, row 10's shared table). Giraffe's catalog
compares byte-identical, as its **zero** `ValueSome` predicts. Only the instrumentation columns
move; nothing here is scored.

ᵉ **Re-baselined 2026-08-21** for [#260](https://github.com/StuDevLabs/mutato/issues/260), on the
fixed engine, each target scored **twice**. Giraffe: 545 mutants, 449 covered, 303/304 killed —
**448 of 449 verdicts identical** between the two runs, every one `kind=res`. Fantomas.Core:
2,104 mutants, 1,930 covered, **9 of 2,104 verdicts flip** between the two runs (0.43%, and six
of the nine are in `Defines.fs`). The two targets moved for **different reasons and in opposite
directions** — Giraffe lost the drift, Fantomas.Core gained #237's recovered files — which is
the single most useful thing to take from this row: a re-baseline is not a uniform correction.

ᶠ **The two wall figures are not comparable and neither is a benchmark.** Giraffe's 17 s is a
whole engine's improvement over the recorded ~23 s, most of it the warm phase going 286 s → 3.4 s
once the drift stopped accumulating. Fantomas.Core's 912 s against the recorded 488 s is a 2.4×
larger mutant set scored at `--workers 5` on a machine carrying other work, not a regression: its
cold phase alone is 597 s of the 912 s. Both runs were taken on a contended machine on purpose —
the point was verdict stability, and the A/B pair is what establishes it.

ᵍ **FsToolkit.ErrorHandling could not be re-run** — every warm worker dies in Expecto discovery
on today's engine ([#340](https://github.com/StuDevLabs/mutato/issues/340), a regression in
#311's own resolver). Under `MUTATO_INJECT_NAIVE_RESOLVER=1` (the pre-#311 resolver the #302 CI
guard keeps around) the target scores **54.2%** on the same 48-mutant covered denominator as the
recorded 60.4%. That reading is *not* published in this table, because it is measured on a
resolver that is not shipped. What it does settle is the exposure question the caveats document
left open for this target: the bind trace shows **one resolved raise per worker and no recurring
miss**, so #298's mechanism never had anything to accumulate here and the recorded 60.4% is
drift-clean. Whatever the 6.2 points are, they are not the drift.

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

**~~Giraffe's timeout tail is a Giraffe artefact.~~ — it was a BUG, and it is gone.** This entry
read the 39%-of-kills-are-timeouts figure (against 9–10% on both new targets) as a fast suite's
budget sitting on the floor. [#298](https://github.com/StuDevLabs/mutato/issues/298) found the
actual cause — a failing `FSharp.Core` bind re-failing on every reflection touch, pinning an
exception each time — and on the fixed engine **Giraffe scores zero mutants by timeout**, not a
reduced share. The half of the entry that survives is its conclusion, which was right for the
wrong reason: the roadmap's tranche tables *were* carrying that noise and the other two targets
were not. Re-baselined per-row numbers are in
[`ROADMAP-MUTATORS-FSHARP.md`](ROADMAP-MUTATORS-FSHARP.md).

### 1.1 Instrument-only readings (2026-08-09/10, [#274](https://github.com/StuDevLabs/mutato/issues/274))

Two targets [#241](https://github.com/StuDevLabs/mutato/issues/241) instrumented on 2026-08-07
for a different question, re-measured on today's engine. **Neither is scored** — per §3's
standing rule, a `--baseline-only` reading is trustworthy and a percentage is not until
[#259](https://github.com/StuDevLabs/mutato/issues/259) lands — so they are kept out of the
table above rather than mixed into it.

| | FSharp.SystemTextJson | FSharp.Stats |
|---|---:|---:|
| library lines / files | 2,762 / 10 | 30,202 / 112 |
| test framework · baseline | xunit · 389 tests, 459 ms | VSTest · 1,236 tests, 1 s |
| **files producing ≥1 mutant** | **10 of 10** | — |
| candidates collected, 2026-08-07 → today | 657 → 657 → **690** ᵈ | 7,999 → **7,999** |
| dropped | **531 (81%)** → **13 (1.9%)** | 663 (8.3%) → **does not converge** |
| whole-file reverts | **4** → **0** | 0 → — |
| mutants kept | 126 → 644 → **677** ᵈ | 7,336 → — |
| probe passes | 2 → **1** | 2 → — |
| **density, kept** | **1 / 4.1** ᵈ | — |
| instrumentation wall | **15.2 s** | **> 12 h, killed** |

**FSharp.SystemTextJson is the second witness for
[#204](https://github.com/StuDevLabs/mutato/issues/204), and #237's convergence generalises.**
It collects **the same 657 candidates on both dates**, so the whole delta is recovery: four
whole-file reverts to zero, 81% dropped to 2.0%, and 126 mutants to 644. Every residual loss is
an attributable backstop arm. At **1 mutant per 4.3 lines** it is the densest target in the
corpus. The typed tier reads 657 / 12 / **645**, +1 — the one recovered arm being the standing
`+`-on-string-variables shape, and the tier screens neither of the two drop families below.

Its 13 drops are two families the corpus has never held, plus the standing one:

| cause | drops |
|---|---:|
| the `failf` printf wrapper's **raise-typed** result (`'a` via `raise`) collapsing a schema arm against `JsonException` | **9** |
| `Skip → Take` fired on a `Utf8JsonReader` — the BCL table is keyed on the method NAME alone ([#282](https://github.com/StuDevLabs/mutato/issues/282)) | **3** |
| `+` on string *variables* — the shape every target has, and the only one the typed tier recovers | 1 |

**FSharp.Stats collects the same 7,999 candidates and then does not converge — see §5.** Its
instrumentation columns are deliberately blank rather than carried forward from 2026-08-07:
nothing downstream of collection can be stated today, and an unchanged candidate count is not an
unchanged spliced text.

## 2. Frequency scan

Text occurrences across each target's compiled `.fs` sources. **These are ceilings, not site
counts** — the map's own standing law, learned three times over (roadmap §9): a grep of a
superset scaled by a guessed fraction has missed by an order of magnitude in every tranche. Read
these to answer *"can this corpus contain the row at all?"*, never *"how many mutants will the
row emit?"*.

| pattern | row | Giraffe | Fantomas.Core | Fantomas.FCS | FsToolkit.EH | F#.STJ ᵉ | F#.Stats ᵉ |
|---|---|---:|---:|---:|---:|---:|---:|
| lines | | 4,500 | 15,079 | 55,145 | 10,455 | 2,762 | **30,202** |
| `let inline` | *(skipped by design)* | 5 | 11 | 51 | **390** | 1 | **227** |
| `Math.*` | 17 | **0** | **5** | 0 | 0 | 0 | **205** |
| `DateTime`/`TimeSpan` `.From*`/`.Add*` | 17 | 2 | 0 | 0 | 0 | **0** | **0** |
| string methods | 15 | 9 | 20 | 33 | **0** | 1 | 1 |
| `.Replace(` | 16 | 14 | 3 | 23 | **0** | 0 | 0 |
| `>>` `<<` `>=>` `<=<` | 12 | 65 | 22 | 61 | 343 | 1 | 29 |
| `List`/`Array`/`Seq`/`Option`/`Result` sibling names | 10 | 14 | 108 | 145 | 4 | 27 | 638 |
| `\|>` stages | 11 | 169 | 795 | 663 | 320 | 65 | 1,681 |
| `when` | 9 | 41 | 104 | 315 | 46 | 16 | 174 |
| `Some ` | 8 | 97 | 223 | 452 | 125 | **8** | 112 |
| **`ValueSome`** | 8, **shipped** ᶠ | **0** | **41** | **65** | **82** | **62** | **0** |
| char literals | 3 | 48 | 30 | 302 | **0** | 0 | 16 |
| `Option.defaultValue` / `defaultArg` | gated | 14 | 7 | 93 | 2 | 0 | 38 |
| `String.IsNullOrEmpty` | 18 (gated) | 3 | 1 | 19 | 0 | 0 | 0 |
| **`[<Measure>]`** | not-yet | **0** | **0** | **1** | **0** | **0** | **0** |
| CE builder members | not-yet | **0** | **0** | 9 | **105** | 0 | 0 |
| printf-family calls | M5 carve-out | 33 | 14 | 160 | 23 | 4 | 158 |
| **printf wrapper declarations** | [#214](https://github.com/StuDevLabs/mutato/issues/214) | 0 | 0 | **2** | 0 | **1** | 0 |
| **printf wrappers used** (name applied to a specifier-carrying literal) | [#243](https://github.com/StuDevLabs/mutato/issues/243) | **0** | **0** | **1** (`dprintf`) | **0** | **1** (`failf`) | **0** |
| `if <cond> then <print>` statements | [#243](https://github.com/StuDevLabs/mutato/issues/243) | **0** | **0** | **100** | **0** | **0** | **0** |
| **`if <cond> then <raise>`** (`failwith*`/`invalidArg`/`invalidOp`/`nullArg`) | [#277](https://github.com/StuDevLabs/mutato/issues/277)'s boundary | 0 | 0 | 1 | 0 | **6** ᵍ | **57** |
| trailing unparenthesised `if…then…else` operand | [#229](https://github.com/StuDevLabs/mutato/issues/229) | **0** | **3** | **2** | 0 | — | — |
| record declarations | *(no row — G1-rejected)* | 3 | 11 | 97 | 0 | 2 | **55** |
| active-pattern **definitions** | not-yet | **0** | **45** | 38 | 0 | 0 | 0 |
| `[<Struct>]` | *(no row)* | 0 | 2 | 8 | 0 | 0 | 0 |
| float-op tokens (`sqrt`/`abs`/`log`/`pown`/…) | 17 | 0 | 1 | 6 | 0 | 0 | **1,017** |

ᵉ The two right-hand columns and the five bottom rows were taken 2026-08-09 with the script in
§4; the 2026-08-06 columns were taken with its predecessor and a few patterns differ slightly in
what they match (`>>`-family, sibling names, printf-family). These are ceilings whose only job is
*"can this corpus contain the row at all?"*, so the difference does not matter at that
resolution — but do not read a small cross-column delta on those rows as a real one.

ᶠ Row 8 matched the identifier `Some` and nothing else, so every one of these 250 occurrences
was invisible to it. Four of six targets carry `ValueOption`; Giraffe, which every row was ranked
on, carries none. **Shipped 2026-08-11 by [#281](https://github.com/StuDevLabs/mutato/issues/281)**:
`ValueSome e` → `ValueNone`, under row 8's own category and disposition. Measured `--baseline-only`
on one tree, drops unmoved on every target — FSharp.SystemTextJson **657 → 690 collected, 644 →
677 kept (+31 `Option`, +2 `ModuleFn`)**, Fantomas.Core **2,076 → 2,116, 2,064 → 2,104 (+40)**,
FsToolkit **115 → 119, 110 → 114 (+4)**, Giraffe's catalog **byte-identical**. Read the column as
the ceiling it is: it counts occurrences, and a pattern (28 of FSharp.SystemTextJson's 62) or a
piped construction (`x |> ValueSome`, `ValueSome <| x`) is not a site.

ᵍ Zero **BCL-named** — all six are its `failf` wrapper, which *raises*. See below.

### What the scan settles

- **The roadmap was blind to `ValueOption`, and Giraffe is why — now fixed, and priced at +75
  mutants across three targets.** Row 8 keyed on the identifier `Some`; `ValueSome` appears
  **250 times across four of six targets** and the roadmap did not mention `ValueOption` once.
  FSharp.SystemTextJson was the sharp case — `voption`-first at **62 `ValueSome` against 8
  `Some`**, and its catalog held **3** `Option` mutants in 644; it now holds **34**. The law is
  row 8's exactly (`ValueSome : 'a -> 'a voption`, `ValueNone : 'a voption`, so the replacement
  is type-identical to the slice it replaces), and the only reason it was never ranked is that
  **the target every row was ranked on holds zero of them** — roadmap §9's standing lesson in a
  new costume, and the first row this corpus has *added* rather than re-priced.
  [#281](https://github.com/StuDevLabs/mutato/issues/281) shipped it with two free riders, both
  table entries: `ValueOption` shares row 10's sibling table, and the gated `--option-defaults`
  row takes `ValueOption.defaultValue`/`defaultValueArg`. **What it did not buy is a corpus-wide
  yield**, and the shortfall is this document's own standing finding rather than a row defect:
  FsToolkit carries 82 occurrences and gains **4**, because 14 of `ValueOption.fs`'s 18 `let`
  bindings are `let inline` and `inline` bodies are skipped by design — density is a property of
  the target's style. FSharp.Stats is left unmeasured on purpose: it holds **zero** `ValueSome`
  and does not instrument on today's engine (§5), so Giraffe's byte-identical catalog carries the
  no-movement half alone.
- **A printf wrapper is not necessarily a diagnostic — FSharp.SystemTextJson's `failf` raises.**
  `Helpers.fs:12`, `let failf format = Printf.kprintf (JsonException >> raise) format`, 22 live
  call sites in error paths a 389-test suite exercises, and **not gated off** — which is
  [#243](https://github.com/StuDevLabs/mutato/issues/243)'s named reopening condition arriving.
  It does **not** reopen the literal half, and that is the good news:
  [#214](https://github.com/StuDevLabs/mutato/issues/214)'s shape-keyed carve-out fires on
  `failf` correctly, on a wrapper it has no name for — **zero `String` mutants on any of the 22
  format literals**, in the wild, on a target it was never measured against. What it does expose
  is a counter-example to [#277](https://github.com/StuDevLabs/mutato/issues/277)'s
  discovery-by-shape: `dprintf` and `failf` are *identical* to the rule and *opposite* in effect,
  and #277's boundary is guarded by a name list that a **discovered** name is by construction not
  on. **6** `failf` sites sit in `if … then` statement position here; FSharp.Stats supplies the
  BCL-named other half at **57**. Measured cost today is zero — row 14 emits no surviving
  `BlockRemoval` on a `failf` statement — so this is a latent hole with a corpus witness for the
  shape, not a loss.
- **Row 17 is validated, and the re-baseline confirms it.** Its `Math.*` half fired on
  Fantomas.Core — 4 mutants, 4 killed, 100%, and **5 of 5 on the 2026-08-21 re-run**
  — after producing nothing on Giraffe. The row was never weak; Giraffe simply does not do
  arithmetic. Its `DateTime`/`TimeSpan` half remains unvalidated: 2 occurrences in the entire
  corpus, both in Giraffe, both no-coverage.
- **The units-of-measure row cannot be dispositioned from this corpus at all.** One `[<Measure>]`
  in 85,000 lines — and **still one, in ~118,000**, after the two 2026-08-09 targets added zero
  between them, one of them a statistics library. Any target that would move it off `not-yet` is
  one we do not have; the honest disposition is to keep it there and stop treating "measure
  frequency" as an open question this corpus can close. §3 now names it as such.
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
  ([#243](https://github.com/StuDevLabs/mutato/issues/243); FIXED by
  [#277](https://github.com/StuDevLabs/mutato/issues/277)).** Fantomas.FCS is the only target
  that uses a printf wrapper at all, and the only one holding the `if <cond> then <print>`
  shape — 100 statements against 0 in the other three, none of them BCL-named anywhere in the
  corpus. Scored scoped (`--files "**/LexFilter.fs"`, 1,264 mutants, 68.3%), the 133 mutants on
  a `dprintf` line came out **101 `BlockRemoval`** and **32 `String`**, and the `BlockRemoval`
  set is row 14's N floor failing to see a diagnostic call behind a conditional. #277 removes
  them: **1,267 → 1,136 kept, exactly 101 `BlockRemoval` + 30 `String` gone and nothing added**
  (the other two of the 32 are `%s` *values* on a `dprintf` line, not format arguments — the
  registry staying positional), with the other four targets' catalogs **byte-identical**.
  **The reopening condition is a target whose wrapper is not gated off**, which would make the
  literal half cost something too; no target we hold can produce one, and it is a screening
  question on [#274](https://github.com/StuDevLabs/mutato/issues/274).
- **…and the same file is this corpus's best *fabricated-kill* repro, which is what its
  percentages are now good for.** The 84 covered `BlockRemoval` mutants above are equivalent
  *under this suite* — the site is the whole `if`, which executes on every token, and its guard
  is false for every test (`LexFilter(…, debug)` is constructed once, at `Parse.fs:404`, with
  `false`) — so every kill among them is fabricated. That count read **10** on 2026-08-09 and
  **19** on 2026-08-11. Two scored runs of the same file two days apart also flip **59 of the
  1,136 mutants they share, 43 `Killed`→`Survived` against 16 the other way**, which is the
  whole difference between #277's predicted −74 survivors and its measured −38 (−65 from the
  screen, +27 from the fabricated kills; the ledger closes exactly). Needs no timing argument to
  rule out a real kill, which is why it belongs to
  [#260](https://github.com/StuDevLabs/mutato/issues/260) rather than to either ticket that
  measured it.

  **Reclassified 2026-08-17 — this is not [#218](https://github.com/StuDevLabs/mutato/issues/218)'s
  rerun drift, which both paragraphs above used to call it.** These runs score Fantomas.FCS
  through Fantomas.Core's NUnit3 suite, and that pairing fails the
  [exposure rule](KILL-PERCENTAGE-CAVEATS.md) on leg 2 — NUnit3's adapter does not rebuild a
  `DiaSession` per `RunTests` — and was then measured flat over 30 reruns, one of the 24 series
  in [`WARM-HOST-DRIFT-PER-HOST.md`](WARM-HOST-DRIFT-PER-HOST.md). So the kills are still
  fabricated (the equivalence argument is untouched by any of this, and the 17/30 no-coverage
  cells are still the reproducible ones), but by **something else**, and #311 did not fix it.
  Two candidates, neither measured on this target: the first-touch class
  ([#170](https://github.com/StuDevLabs/mutato/issues/170)), which fabricates kills in exactly
  this shape, and [#320](https://github.com/StuDevLabs/mutato/issues/320) — cold-lane budgets
  sized uncontended — which this *suite* looks exposed to: 72% of the wall on the same NUnit
  suite is cold routing ([`REALWORLD-FANTOMAS.md`](REALWORLD-FANTOMAS.md) finding 3), and the
  lane split for these scoped runs was never recorded. Deciding which is #260's, and it needs a
  re-run rather than a re-reading.

  **Re-run 2026-08-21 ([#260](https://github.com/StuDevLabs/mutato/issues/260)), twice, and the
  instability is 5× smaller but not gone.** `--files "**/LexFilter.fs" --workers 5`: **1,167
  mutants, 918 covered, 71.8% and 72.1%** across the pair, against the recorded 1,136 / 74.7%.
  **13 of 1,167 verdicts flip, 1.1%** — against the 59 of 1,136 (5.2%) this bullet was written
  about — and there are **zero coop-timeouts** in either pass where the earlier pair had 221 and
  75. Most of that is [PR #330](https://github.com/StuDevLabs/mutato/pull/330)'s per-test
  dispatch term plus requeue-once, landed for #326 after this bullet was written.

  What survives points at [#170](https://github.com/StuDevLabs/mutato/issues/170) rather than at
  #320. The 13 flips run **8 `Survived`→`Killed` against 5 the other way**, and a
  budget-under-contention mechanism can only fabricate kills in one direction; a bidirectional
  set is the first-touch signature, where the mutant that gets there first freezes the cache for
  everything behind it. #320 is also closed on its own evidence — contention was not the root.
  This is not a proof: 13 flips is a small set, the 84 equivalent-by-construction mutants that
  made the earlier reading airtight were removed by #277, and nobody has cold-replayed this file
  the way [`WARM-HOST-DRIFT.md`](WARM-HOST-DRIFT.md) replayed Giraffe. It is the best available
  reading, and this file is still the least stable thing in the corpus — Fantomas.Core's whole
  2,104-mutant catalog flips 9, 0.43%, on the same suite.

  **One new fact came out of the pair, and it is not about verdicts.** The warm/cold split is
  **not deterministic**: pass A routed 636 warm / 282 cold, pass B **597 / 321**, same commit,
  same target, same flags. A 14% swing in which mutants get scored by which lane, between two
  runs of identical code, is its own question — see the map's fog on cold routing.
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

## 3. What still is not covered — and what a target would have to decide

Rewritten for [#274](https://github.com/StuDevLabs/mutato/issues/274), 2026-08-09, against that
ticket's own rule: **a gap with no decision attached is not worth a target.** Walking the
2026-08-06 list against six targets closes four of the seven, and the headline is that **not one
`not-yet` row in the roadmap's §7 is waiting on a corpus target** — every remaining blocker
there is machinery. The corpus's residual value is **engine risk**, not row dispositions.

### Closed, and the reasons differ

- **Active patterns — CLOSED, by a target the corpus already held.** Fantomas.Core declares
  **45** active patterns, forty of them in `ASTTransformer.fs` (33) and `CodePrinter.fs` (7).
  Those are precisely the two files whole-file-reverted until
  [#237](https://github.com/StuDevLabs/mutato/issues/237); they now ship **647 of 651** and
  **489 of 492** mutants. So the roadmap's *"near-absent in the current F# corpus sample …
  revisit when a parser-shaped target lands"* was true when written and stopped being true the
  day the recovery converged. **The gap was a recovery artefact, not a corpus one**, and the
  row's residual blocker is machinery alone.
- **Units of measure — UNANSWERABLE, and named here so it stops being re-derived.** Zero
  `[<Measure>]` in FSharp.SystemTextJson and FSharp.Stats, against one in the previous 85,000
  lines: six targets, ~118,000 lines, **one occurrence**. The `not-yet` row keeps its frequency
  floor on the evidence available, and "measure frequency" is not an open question this corpus —
  or any target we can screen cheaply — can close.
- **Records / structural equality — DECLINED, no target owed.** The only roadmap row it touches
  is the copy-update field drop, which is **G1-rejected**, and a rejection is never resurrected
  by a new target. FSharp.Stats carries 55 record declarations anyway, and
  FSharp.SystemTextJson — filed by [#241](https://github.com/StuDevLabs/mutato/issues/241) as
  "the record-heavy gap-filler" — declares **two**: it *serialises* records, and the records are
  in its tests.
- **Numerics — the frequency question is ANSWERED** (FSharp.Stats: 205 `Math.*` and 1,017
  float-op tokens against five `Math.*` in the whole prior corpus, plus #241's 16 row-13
  argument transpositions) — **but the target is blocked by the engine; see §5.**

The one *disposition* still waiting on the corpus is `--collection-literals`' promotion
([#191](https://github.com/StuDevLabs/mutato/issues/191): *"promote on measured evidence"*, and
its zero survivors are one corpus). That needs a **score**, so it is blocked by
[#259](https://github.com/StuDevLabs/mutato/issues/259) — not by a missing target.

### Still open, ranked by what a run would decide

1. **A genuinely slow suite** — decides
   [#260](https://github.com/StuDevLabs/mutato/issues/260)'s re-baseline. Every score this corpus
   holds was taken on a suite whose per-test budget sits on the floor. **Blocked by
   [#259](https://github.com/StuDevLabs/mutato/issues/259)**, and the screen to apply when
   picking one is a measured `dotnet test` wall and per-test median, not a library's reputation.
2. **Type providers** — decides an **engine risk on a shipped screen**: whether
   [#244](https://github.com/StuDevLabs/mutato/issues/244)'s line-directive test holds for a
   provider-generated compilation unit. Candidate: FSharp.Data. The only remaining gap with a
   named mechanism behind it.
3. **`[<Struct>]` / ref-struct-heavy F#** — half-answered, and cheaper than the list assumed.
   FSharp.SystemTextJson threads `byref<Utf8JsonReader>` through most of its API and instrumented
   clean, so schema duplication around a ref struct is not the hazard. What it exposed instead is
   a receiver-name collision in the BCL swap table, which is an engine ticket rather than a
   corpus gap.

Neither new target carries a `#line` directive, so the open question of whether a generated
file's mutants are worth a coordinate mapping (#244's unbuilt half) is **not** sharpened by
either — its stated trigger is a target whose generated region is a real share of its behaviour.

### The standing screens for a new target

Cheap, and each one is a defect the corpus has already paid for once:

| screen | why | source |
|---|---|---|
| plain Debug build + `dotnet test` green on macOS **first** | standing map rule | — |
| full clone, never `--depth 1` | Nerdbank.GitVersioning's `GetCommitHeight` throws on a shallow clone and fails the build | #274 |
| SDK pin ≥ 8 in `global.json` | `--getProperty` does not exist below it, and the crash has no diagnostic. Confirmed working at 8.0.100 on FSharp.Stats | [#252](https://github.com/StuDevLabs/mutato/issues/252) |
| does the test project compile against the **instrumented** library? | a degraded generic signature in the mutated dll is an entry cost, not a target property | [#251](https://github.com/StuDevLabs/mutato/issues/251) |
| does it wrap printf, and is the wrapper **gated off**? | decides whether the wrapper manufactures survivors — and whether it *raises*, see §2 | [#243](https://github.com/StuDevLabs/mutato/issues/243) |
| does any source carry a `#line` directive? | generated code is screened out, and the count is what the screen costs | [#244](https://github.com/StuDevLabs/mutato/issues/244) |
| how many `let inline` / SRTP bindings? | sizes the population **skipped by design** — and *not* the §5 blow-up, which [#285](https://github.com/StuDevLabs/mutato/issues/285) traced to a file declaring **zero** of either | #274, corrected by #285 |
| ~~is it SRTP-heavy?~~ ~~**is any single file very dense?**~~ **how many BYTES does a file render to?** | §5's file collects 1 mutant per 0.86 lines, but density is not the quantity either: 1,423 of its 1,442 sites carry ONE arm, and it renders 88× because its sites NEST 12 deep and each level doubles. The engine now measures this itself and narrows to it (§5.2), so this is a screen for reading a run, not for adopting a target | [#285](https://github.com/StuDevLabs/mutato/issues/285), [#287](https://github.com/StuDevLabs/mutato/issues/287) |

**And `--baseline-only` until #259 lands.** An instrumentation reading produces counts, drops,
reverts and engine risk, all of which are trustworthy; a scored run costs hours and produces a
percentage the warm-host drift makes unsafe to read. Every reading here taken after 2026-08-07
is `--baseline-only` for that reason.

### The 2026-08-06 list, kept for provenance

*Named so the next corpus ticket starts from a gap list rather than a target list — which it
did, and the walk above is the result.*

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
a target. **It is now checked in** — `experiments/E38_FsharpCorpusScan/scan.py`, added by
[#274](https://github.com/StuDevLabs/mutato/issues/274), which had to rewrite it because §4 had
been asserting the existence of a script nobody could run:

```bash
python3 experiments/E38_FsharpCorpusScan/scan.py FSharp.Stats ~/conductor/workspaces/FSharp.Stats/src/FSharp.Stats
```

Point it at the directory the project actually **compiles**. Fantomas.FCS builds the F# compiler
from `fantomas/.deps/<commit>/`, not from `src/Fantomas.FCS` — scanning the project directory
alone under-counts it by 27,000 lines and misses both `dprintf` declarations.

Two rows in the table are **not** produced by the script, and its docstring says why: a
single-line regex gets both wrong. **Active-pattern definitions** need
`grep -rohE "let +\(\|[A-Za-z]"`, because `let (|Foo|Bar|)` carries `|` inside the banana clips.
And the `if <cond> then <call>` rows only see the **same-line** form; F# wraps these constantly,
and FSharp.SystemTextJson's six `failf` sites are all on the following line — which is why that
row's `0` for the print shape and its **6** for the raise shape were counted separately.

## 5. The engine risk this corpus found: FSharp.Stats did not instrument

Written for [#274](https://github.com/StuDevLabs/mutato/issues/274), 2026-08-09/10. Full ticket:
**[#285](https://github.com/StuDevLabs/mutato/issues/285)**. Recorded here rather than only on the ticket because it is the clearest statement
this corpus has produced of *why a new target is still worth running* — two targets, zero row
dispositions moved, and this.

**`fsc-mutato` does not terminate on FSharp.Stats under any switch combination we have**, on a library whose
plain `dotnet build` is **20 s** and whose suite is 1,236 tests in 1 s.

| run | outcome |
|---|---|
| default engine | **killed at 2 h 19 min** — 100% CPU throughout, 2.2 GB RSS still climbing, **no output at all** |
| `MUTATO_FSHARP_NO_FRONTRUN=1` | several probe passes completed (~5–10 min each; last re-splice at 67 min), then **one `fsc` compile ran 9 h 58 min**; killed at **12 h 07 min** |
| `MUTATO_FSHARP_NO_FRONTRUN=1` **+** `MUTATO_FSHARP_NO_BISECT=1` | **killed by a 45-minute watchdog**, still no output — the closest analogue to the 2026-08-07 engine, and it rescues nothing |

**The candidate count is unchanged.** 7,999 across 101 files — the same figure
[#241](https://github.com/StuDevLabs/mutato/issues/241) recorded on 2026-08-07, when the target
then dropped 663, kept 7,336 and converged in **2 probe passes**. Note that an unchanged
candidate count is *not* an unchanged spliced text: #214, #229, #263 and #198 all moved what an
arm looks like between those two dates, so whether the recovery loop regressed or what it is
handed simply got harder to compile is open, and #285 names separating them as its first step.

### It is F#'s trait-constraint solver, not our loop

`dotnet-stack` on both hangs gives the **same stack in two different processes** — ours, and the
SDK's own compiler:

```
# default engine — inside #240's in-process front-run (RewriteCore.fs:3141)
fsc-mutato!RewriteCore+checkLive@3141.Invoke(HashSet`1<int32>)
  FSharp.Core!QueueAsyncAndWaitForResultSynchronously(…)          ← main thread, waiting
FCS!ConstraintSolver.SolveMemberConstraint / AddUnsolvedMemberConstraint
FCS!ConstraintSolver.SolveRelevantMemberConstraintsForTypar
FCS!TypedTreeOps.typeAEquivAux / TypedTreeBasics.stripTyparEqnsAux

# NO_FRONTRUN=1 — inside the real out-of-process fsc
FCS!ConstraintSolver.AddMemberConstraint
FCS!TypedTreeOps.traitsAEquivAux                                  ← trait-constraint equivalence
FCS!TypedTreeOps.typeAEquivAux / TypedTreeBasics.stripTyparEqnsAux
```

FSharp.Stats declares **227 `let inline` bindings in 30,202 lines**, and the Sel-chain splice
**duplicates the site's whole slice per arm** — so an N-replacement site inside SRTP-constrained
code hands the solver N+1 copies of the constraint set, and `AddMemberConstraint` scans the
existing unsolved set for an equivalent constraint on every addition. The map has met this
interaction once before on its **correctness** face:
[#191](https://github.com/StuDevLabs/mutato/issues/191) found that duplicating `tryGetParser`'s
match *broke* the SRTP inference its arms depend on. This is the same interaction's **cost**
face.

### 5.1 Resolved 2026-08-10 ([#285](https://github.com/StuDevLabs/mutato/issues/285)): one file, and both gates now have a watchdog

Everything above stands as the symptom. The cause is narrower than any of it assumed, and it
was found by scoping the splice with `--files` and halving:

| spliced scope | files with mutants | front-run | backstop | wall |
|---|---:|---:|---:|---:|
| compile-list 1–56 | 54 | 19.1 s | 12.8 s | 47 s |
| **everything except `Fitting/NonLinearRegression.fs`** | **99** | **52.1 s** (11 checks, 1 bisect) | **15.5 s** | **87 s** — 6,523 collected, **6,494 kept** |
| `Fitting/NonLinearRegression.fs` **alone** | 1 | *never returns* | — | killed at 180 s |

**82% of this library's mutants are available in 87 seconds.** The whole failure is one file
of 111 — 1,270 lines carrying **1,476 candidates, 1 per 0.86 lines**, by a distance the
densest file in the corpus. That is now [#287](https://github.com/StuDevLabs/mutato/issues/287).

Three of the four bullets this section used to carry were wrong or wrongly aimed:

- ~~**A `let inline` count sizes the blow-up risk.**~~ **It does not.** The guilty file
  declares **zero `let inline` and zero `^T`**; it *opens* `FsMath`, and the trait constraints
  arrive with the operators. FsToolkit's 390 `let inline` in 10,455 lines instrument in
  seconds, and 110 of FSharp.Stats' 111 files splice at the rates above. The screen that
  survives is **single-file candidate density**, not a library-wide `inline` count (§3).
- ~~**A pass-denominated budget is not safe across targets.**~~ True, and not what bit here:
  the recovery budget was never reached, because the **first** check never returned. What was
  missing was a bound on ONE check, not a better count of them.
- **[#272](https://github.com/StuDevLabs/mutato/pull/272)'s cost model correction stands, with
  its scope corrected**: splicing multiplies rather than repeats the work *on this shape*. A
  whole-project check of this library with 99 of 111 files spliced is **~4.7 s**, ordinary for
  a target twice Fantomas.Core's size. The ≥1,600× is one file's, not the library's.
- **Not a correctness problem** — unchanged, and now enforced rather than argued: both gates
  are bounded (`MUTATO_FSHARP_CHECK_BOUND_MS`, default 120 s;
  `MUTATO_FSHARP_PROBE_BOUND_MS`, default 15 min) and **neither bound can convict an arm** —
  an expired check stands the front-run down to the probe, an expired probe bails the run to
  pass-through. FSharp.Stats now bails in **1,069 s (17 m 49 s), exit code 1**, with a
  diagnostic naming the phase, the elapsed time and the switch, against 12 h 07 m of silence.
  The four healthy targets are byte-identical to the pre-#285 engine, catalogs and recovery
  sidecars alike (Giraffe 545 / 19 s, FSharp.SystemTextJson 644 / 16 s, Fantomas.Core
  2,064 / 45 s, FsToolkit 110 / 33 s).

One finding outlives the ticket and constrains #287: **FCS's cancellation stops the caller,
not the work.** Two minutes after the token fired, one thread was still 98.9% busy inside
`ConstraintSolver.AddMemberConstraint`, and a bisect over the guilty file's arms accumulated
five such threads and 3.2 GB without converging in 20 minutes. An in-process check is bounded
but **not abandonable**; only an out-of-process compile is really killable. Full write-up:
`docs/FSHARP-TYPED-TIER-COST.md` §5.10.

### 5.2 Shipped 2026-08-22 ([#287](https://github.com/StuDevLabs/mutato/issues/287)): the probe's expiry narrows to files instead of bailing

**FSharp.Stats instruments at default settings: 6,493 mutants across 99 files in 8 m 26 s,
exit 0** — against 1,069 s and zero. One mutant off §5.1's hand-scoped `--files` reading of
the same 99 files, which is the point: the engine now finds unaided what a human found by
halving a file list.

§5.1 said a non-answer gave "nothing to blame and nothing to narrow". Nothing to *blame* is
right and always will be. But a killed compile IS a measurement, and it is the one kind this
engine can repeat safely, so the probe's expiry now runs a **file-granular bisect over
killable out-of-process passes** and reverts what it pins. The prior is each file's **rendered
byte count** — and only the prior, because a threshold would be a number deciding which
mutants exist, which is what [#241](https://github.com/StuDevLabs/mutato/issues/241) objected
to. On this target the prior was right on the first pass: **2 narrowing passes, not ~14.**

Two corrections to §5's mechanism story, both from measuring the file rather than reasoning
about it:

- ~~**An N-replacement site hands the solver N+1 copies.**~~ **1,423 of the file's 1,442 sites
  carry exactly ONE arm.** The blow-up is **containment**: a site nested *d* deep is copied
  2^*d* times, and this file nests **12 deep**. 74 KB of source renders as **6.5 MB (88×)**.
- ~~**Single-file candidate density is the screen.**~~ It points the right way and measures
  the wrong thing. The library's median file renders at **2.00×**; `SpecialFunctions/Erf.fs`
  renders at **54.7×** and compiles fine, because that is 293 KB. **Absolute rendered bytes**
  is what separates: 6.5 MB has no neighbour within 22×.

The recovery is fully attributable in the sidecar ([#238](https://github.com/StuDevLabs/mutato/issues/238)):
3 parse-gate, 28 backstop, and **1,474 to one named whole-file revert carrying its rendered
size**. And the front-run is run a **second** time once the fat file is gone — worth **+521
mutants and six whole-file reverts** (5,972 / 93 files without it), because a front-run that
stands down discards every drop it made. At most two front-run passes, so at most two
abandoned solvers: the leak §5.1 measured is bounded rather than log₂-deep.

**What is still lost is that one file's 1,474 mutants**, and the per-row histogram says how
they could come back: **84% of them are single binary-operator substitutions**, which is
exactly the population single-token operator substitution serves. Unbuilt — full write-up in
`docs/FSHARP-TYPED-TIER-COST.md` §5.11.

**Still unscored.** A scored run needs a worker, and this target is Expecto —
[#340](https://github.com/StuDevLabs/mutato/issues/340) stops one starting, the same defect
that blocks FsToolkit's re-baseline.
