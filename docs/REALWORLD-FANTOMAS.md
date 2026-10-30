# Real-world run: Fantomas.Core (F# / NUnit) — **the whole-file revert, priced**

> **Re-measured 2026-10-30 — see [the section at the end](#re-measured-2026-10-30).** Finding 3's
> cold-routing is gone: no mutant is covered outside a test now, against 287 then. The score holds
> at **81.5–81.8%** (80.9% on 2026-08-21). The re-run also exposes a new source of false timeout
> kills.

> ℹ️ **The 74.7% here is drift-clean, and that is a correction to what this document used to
> say.** F# under `--host vstest` looks like the exposed shape, but the third leg of the
> [exposure rule](KILL-PERCENTAGE-CAVEATS.md) is missing — NUnit3's adapter does not rebuild a
> `DiaSession` per `RunTests` — and this exact pairing was then *measured*: 2,840 tests, 30
> reruns, **59 ms flat**, one of the 24 series that localised the drift to Giraffe alone
> ([`WARM-HOST-DRIFT-PER-HOST.md`](WARM-HOST-DRIFT-PER-HOST.md)). Earlier notes below hedge these
> percentages behind [#259](https://github.com/StuDevLabs/mutato/issues/259); that hedge was
> written before the measurement and is withdrawn. What *does* still apply is the other
> direction: this is a default-settings run, so first-touch mutants may be mis-scored either way.

Date: 2026-08-06. Target: **[fsprojects/fantomas](https://github.com/fsprojects/fantomas)**
@ `84a79f7`, project `src/Fantomas.Core` — the F# source formatter. Clone at
`~/conductor/workspaces/fantomas`. Second substantial F# target after
[Giraffe](REALWORLD-GIRAFFE.md), run for [wayfinder #192](https://github.com/StuDevLabs/mutato/issues/192)
(corpus breadth), with the full default-on operator set of tranches 1–3.

**Outcome: no engine trip, no target-specific accommodation — and the worst drop rate ever
measured.** 2,147 candidates collected, **1,264 dropped (58.9%)**, 883 kept, across **three
whole-file reverts**. Giraffe's best reading was 27 drops of 600 (4.5%) and zero reverts.

Headline: **883 mutants, 74.7% covered**, 488.3s wall.

The one-line finding: **the collector already hits the density destination on this target and
the recovery path throws it away.** 2,147 candidates over 15,059 lines is **1 per 7.0** —
against the map's target of 1 per 6.7 — and what ships is 1 per 17.1.

> **Superseded 2026-08-09 by [Finding 7](#finding-7--the-reverts-are-gone-and-the-cause-was-not-what-four-tickets-said-it-was-237).**
> The recovery path no longer throws it away: **2,063 of 2,076 candidates ship, zero
> whole-file reverts, 0.63% dropped**, and the instrumentation is 3s faster than the run
> below. Everything from here to Finding 6 is the reading that produced that fix and is kept
> as it stood; the scored numbers (74.7%, the per-operator and per-file tables) are the
> 873-mutant corpus's. **Re-run 2026-08-21 over the full 2,104 — see
> [Per-operator](#per-operator).**

## Target profile

- **Library** `src/Fantomas.Core/Fantomas.Core.fsproj` — single TFM **`netstandard2.0`**,
  `ProduceReferenceAssembly`, `Tailcalls=true`, `EnableDefaultCompileItems` off with an
  explicit ordered `<Compile Include>` list: 32 entries, **15,059 lines of `.fs`** plus 577
  of `.fsi`. **Eleven signature files** — the first real exercise of the
  [#210](https://github.com/StuDevLabs/mutato/issues/210) `.fsi` pairing fix in the wild, and
  it held.
- **Tests** `src/Fantomas.Core.Tests/Fantomas.Core.Tests.fsproj` — `net10.0`, **NUnit** via
  `NUnit3TestAdapter` (classic VSTest, not MTP-native), `WarningsAsErrors=FS0025`. 2,851 tests.
- `global.json` pins SDK `10.0.100` / `rollForward: latestPatch`; mutato's own repo pins
  10.0.302. A **cross-TFM pair** again — tests `net10.0`, library instrumented
  `netstandard2.0` — resolved without intervention.
- Project-references **Fantomas.FCS**, a 27,297-line vendored F# compiler service. It is
  pass-through (`skip Fantomas.FCS.dll (only=Fantomas.Core.dll)`) and stays incremental.

## The run

Standing screen first: plain Debug build + `dotnet test` → **2,840 passed / 11 skipped /
2,851 total**, 2 s.

```bash
dotnet run --project src/Mutato.Cli -c Debug -- \
  --project ~/conductor/workspaces/fantomas/src/Fantomas.Core/Fantomas.Core.fsproj \
  --tests-project ~/conductor/workspaces/fantomas/src/Fantomas.Core.Tests/Fantomas.Core.Tests.fsproj \
  --plain
```

```
single-pass: building Fantomas.Core.Tests.fsproj (net10.0) + instrumented Fantomas.Core.dll (netstandard2.0) via fsc-mutato
built + instrumented in 27.6s
host: vstest — in-process VSTest adapter (NUnit3.TestAdapter.dll), serial execution
883 mutants (883 source-mapped) — 883 warm, 0 cold(.cctor), 11 workers
baseline green (2840 tests)
287 mutant(s) covered outside any test context (fixture/app-startup) → cold full-suite runs

score     74.7% covered
killed    579 (54 by timeout) · survived 196 · no-cover 108
phases    build 28.7s · coverage 13.4s · warm 94.9s · cold 351.4s · wall 488.3s
hangs     53 hard-killed (no budget baseline from covering tests)
```

Instrumentation, from `MUTATO_LOG`:

```
phase parse+collect 922ms (16 files with candidates)
parse gate dropped 34 multi-line mutant(s) in Context.fs
parse gate dropped 25 multi-line mutant(s) in CodePrinter.fs
parse gate reverted whole file CodePrinter.fs ((113,110) Unexpected keyword 'else' in expression …)
backstop dropped mutant 23  Utils.fs(45,74)      FS0001 ''a list' does not match 'bool'
backstop dropped mutant 17  Utils.fs(103,98)     FS0001 ''a -> 'b' vs 'Async<'a> -> Async<'c>'
backstop dropped mutant 85  SyntaxOak.fs(2079,87) FS0193 'range' vs 'Open'
backstop dropped mutant 682 ASTTransformer.fs(679,119) FS0001 'LinkExpr' vs 'SynExpr'
backstop reverted whole file ASTTransformer.fs (679,172 FS0193 'SynIdent list' vs 'SynExpr list')
backstop dropped mutant 1066 Defines.fs(113,83)  FS0001 'IfDirectiveExpression list' vs '…'
backstop reverted whole file Defines.fs (188,16 FS0001 …)
backstop dropped mutant 2087 Selection.fs(158,71) FS0039 'Expr' has no member 'First'
phase backstop 6236ms
Fantomas.Core.dll: 883/2147 mutants across 13 files (dropped 1264, 2 probe pass(es))
```

## Finding 1 — three whole-file reverts cost 97% of the drops

The drop accounting is unambiguous, because every drop outside a reverted file is logged
individually:

| | candidates | outcome |
|---|---:|---|
| the 13 files that shipped mutants | 921 | 883 kept, 38 dropped (34 Context.fs multi-line + 4 backstop) |
| **CodePrinter.fs · ASTTransformer.fs · Defines.fs** | **1,226** | **0 kept — all three reverted whole** |
| total | 2,147 | 883 kept, **1,264 dropped** |

**1,226 of the 1,264 drops — 97% — are collateral.** Not one of them is a bad candidate; they
are the other mutants that happened to share a file with one.

Those three files are 4,121 + 3,796 + 290 = **8,207 lines, 54.5% of the library**, and they
produce **zero** mutants. Their candidate density, 1,226 over 8,207 lines, is **1 per 6.7** —
exactly the destination the map is chasing. The rows are working. The recovery is not.

This is the fog entry *"whether the whole-file revert is the right blast radius at all"*
answered from the worst side, and it re-arms
[#204](https://github.com/StuDevLabs/mutato/issues/204) with a number: on this target a
declaration-scoped recovery would be worth ~1,200 mutants, more than the entire shipped
Giraffe corpus.

Giraffe could never have shown this. Its largest file is 524 lines; Fantomas.Core's largest is
4,121. **The blast radius of a whole-file revert scales with the file, and Giraffe has no big
files.**

## Finding 2 — the parse gate's dangling `else` (P0, and it is the biggest file)

`CodePrinter.fs`, 4,121 lines, the largest file in the library, is reverted at the **parse
gate** — not the backstop — on:

```
(113,110) Unexpected keyword 'else' in expression.
```

Line 113 of `CodePrinter.fs` is:

```fsharp
let totalNewlines = n + if addNewline then 1 else 0
```

Reduced to six lines, run through `tests/FscRewriter.Tests`' snippet harness, it reproduces
exactly:

```fsharp
namespace Probe

module Dangle =
    let totalNewlines (n: int) (addNewline: bool) =
        let total = n + if addNewline then 1 else 0
        total
```

```
parse gate reverted whole file Snippet.fs ((5,92) Unexpected keyword 'else' in expression …)
mutated.dll: all 1 candidates dropped, pass-through
```

**Root cause.** A schema arm is spelled `if MUTATO(id) then <replacement> else <original>`, and
the arm bodies are spliced **unparenthesised**. When the replacement's own text ends in a bare
`if … then … else …`, F#'s parser gives the trailing `else` to the *inner* conditional and the
schema's own `else` has nothing left to attach to. It is the F# spelling of the dangling-else
defect the C# front-end hit on Brighter — the same bug in the other language.

The fix is a paren, and the cost of not having it on this target is 4,121 lines. It is worth
noting *which* gate caught it: the parse gate is per-file by construction, so this one never
had a chance at a narrower recovery. **Filed separately** — see below.

### Fixed ([#229](https://github.com/StuDevLabs/mutato/issues/229)) — and it did not buy this file back

Every schema arm is now parenthesised, and both sides were measured on this target with
`--baseline-only` (instrumentation counts only, so [#259](https://github.com/StuDevLabs/mutato/issues/259)'s
warm-host drift cannot contaminate the reading):

| | before | after |
|---|---|---|
| collected | 2,076 | 2,076 |
| dropped | 1,237 | **1,203** |
| kept | 839 | **873** |
| parse-gate reverts | `CodePrinter.fs` | **none** |
| backstop reverts | `ASTTransformer.fs`, `Defines.fs` | `ASTTransformer.fs`, `Defines.fs`, **`CodePrinter.fs`** |

(2,076 rather than this run's 2,147 because [#214](https://github.com/StuDevLabs/mutato/issues/214)
widened the printf carve-out in between; both columns above are the same tree, same day.)

**The +34 is entirely `Context.fs`** — 297 mutants → **331**. It never appeared in this
write-up at all, because its dangle never reached a revert: the multi-line pivot in front of
the revert happened to clear the parse, so the file logged a bare *"dropped 34 multi-line
mutant(s)"* with no cause attached and read as a layout loss. Recorded under
[#204](https://github.com/StuDevLabs/mutato/issues/204) as *"`Context.fs` dropped 34 multi-line
mutants and then parsed clean — none was ever implicated"*, and cited there as evidence the
multi-line cut is a bad verdict. It is worse than that: it is a bad verdict that **destroys the
evidence for the real one**. The pivot now logs its diagnostic, like the revert already did.

**`CodePrinter.fs` is still worth zero**, and that is the finding. It clears the parse gate now
and reaches the backstop, which reverts it whole on a type error
(`CodePrinter.fs(1029,237): error FS0001: This expression was expected to have type ''a option'
but here has type 'ChainLink'`). So the file's ~615 candidates move from
[#236](https://github.com/StuDevLabs/mutato/issues/236)'s ledger to
[#237](https://github.com/StuDevLabs/mutato/issues/237)'s — **a file poisoned twice is
recovered by neither cause fix alone**, which is the argument for the bisect rather than
against it.

One residual, newly visible and **pre-existing** (the same offside error appears in a
pre-fix full-diagnostic dump at `(1103,107)`, three columns left of the post-fix `(1103,110)` —
the parens' own shift): the M3 re-indent produces
`(1103,110) this token is offside of context started at position (1102:115)`, and the
multi-line pivot still costs `CodePrinter.fs` 25 mutants clearing it. It is a layout defect,
not a dangle, and it is the ONLY parse diagnostic left in the whole project.

### Narrowed ([#236](https://github.com/StuDevLabs/mutato/issues/236)) — 25 → 1, and the run's counts do not move

The parse gate now bisects over live arms instead of running its two fixed steps, and on this
target the residual above resolves to **one arm**:

```
parse gate dropped 1 of 492 mutant(s) in CodePrinter.fs — 9 pass(es), 386ms
parse gate dropped mutant 1757 at CodePrinter.fs(1088,9) `(match node.Func…  ->  not ((match …))` (multi-line)
```

That is the whole of the parse gate's cost on the whole of Fantomas.Core: **one mutant**, a
row-9 guard negation over a multi-line `when` clause whose `->` sits on its own line below.
Twenty-four of the twenty-five were innocent bystanders of the pivot, exactly as
[#204](https://github.com/StuDevLabs/mutato/issues/204) predicted and
[#263](https://github.com/StuDevLabs/mutato/issues/263) priced.

**And the run's kept count does not move — 873/2,076 either way.** `CodePrinter.fs` is
backstop-reverted whole downstream, so its 491 recovered arms die one gate later; the +24
is real, provable in the log, and worth zero on this corpus. That is M3's shape a second
time (*yield measured at zero, and that is the finding*), and it says the same thing #229
said louder: **everything that was ever on #236's ledger is now on
[#237](https://github.com/StuDevLabs/mutato/issues/237)'s.** The parse gate is finished as a
source of loss — a future trip costs one arm — and the backstop is the only recovery path
that still owes this target anything.

Two numbers fall out that #204 assumed rather than measured. A narrowing pass — re-render
plus an in-process FCS `ParseFile` — costs **~43 ms on a 4,121-line file** (386 ms / 9), not
the "milliseconds" #204 priced it at; it is still ~40× cheaper than the 1.85 s probe compile
the backstop spends per pass, which is what makes the gate's much looser budget affordable.
And the budget itself, `32 · (1 + ⌈log₂ arms⌉)`, is 352 passes on this file — a **~15 s
ceiling**, reachable only by ~16 independent culprits, against the 0.4 s it actually cost.

### Fixed ([#263](https://github.com/StuDevLabs/mutato/issues/263)) — the prefix, not the indent

The narrowing named the arm; the arm named the defect. It is `CodePrinter.fs:1087`:

```fsharp
| Expr.AppSingleParenArg node when
    (match node.FunctionExpr with
     | Expr.IndexWithoutDot _ -> true
     | _ -> false)
    ->
```

Row 9's negation emits `not (` + the guard's slice + `)`, and M3's re-indent pads the copy's
continuation lines by one delta computed from the **site's** start column — which knows
nothing about the five characters the replacement put in front of the site. So the inner
`match` came out five columns right of the `|` arms below it, and those arms went offside of
it. The diagnostic says exactly that and always did: `(1103,106)` against a context at
`(1102:111)`, **five apart**, `"not ("` being five characters. It was never a re-indent shape
and never belonged in `reindentSafe`'s screen — the screen is for slices a *rightward* shift
cannot serve, and this copy was not rigidly shifted at all.

`wrapSlice` pays the prefix back on every continuation line. The direction is the whole
reason it is a one-liner: **prepending is the only unsafe direction**, since a replacement
that is a sub-slice (`not e` → `e`) lands its continuations too far *right*, which the
offside rule never objects to.

Corpus, `--baseline-only`, counts only (as of writing,
[#259](https://github.com/StuDevLabs/mutato/issues/259) made any percentage from a scoring run
untrustworthy — that is now scoped per target, and Giraffe's row is the affected one:
[`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md)):

| target | before | after |
| --- | --- | --- |
| Fantomas.Core | 2,063 kept / 13 dropped | **2,064 / 12** |
| Giraffe | 545 / 27 | 545 / 27 (byte-identical) |
| FsToolkit.ErrorHandling | 110 | 110 (byte-identical) |

`CodePrinter.fs` is 492 collected / **489 kept**, and every remaining loss on every file in
the corpus is now an **attributable backstop arm drop** — there is not one parse-gate row left
in the recovery sidecar. The other two multi-line guard negations in the library
(`CodePrinter.fs:847`, `ASTTransformer.fs:1320`) were already surviving and still do: the
prefix only bites when the copy's first line *opens an offside context* its own continuation
lines have to sit under, which is narrower than "a multi-line guard".

## Finding 3 — 72% of the wall is cold-routing, and NUnit is why

```
287 mutant(s) covered outside any test context (fixture/app-startup) → cold full-suite runs
287 cold full-suite run(s), 11 at a time: ~14.5s each · 66s deadline
cold 351.4s of 488.3s wall
```

**One mutant in three is routed cold**, at ~14.5 s each against a warm lane's ~1.26 s — a
~11.5× per-mutant penalty that consumes 72% of the run. The trigger is coverage attributed
outside any test context: Fantomas's NUnit suite does much of its work in
`OneTimeSetUp`/fixture construction, and the module-level `let` bindings in `FormatConfig.fs`,
`SyntaxOak.fs` and `Utils.fs` are touched during assembly load rather than inside a test.

Giraffe cold-routed **nothing**. This is the first F# target where the cold path is the run.

Related but distinct: **53 mutants hard-killed for having no budget baseline** — the covering
tests reported no timing, so no per-mutant budget could be derived and they were killed at the
ceiling. That is 9% of the kills, and it feeds
[#218](https://github.com/StuDevLabs/mutato/issues/218) (Giraffe's timeout tail) from a second
target: here **54 of 579 kills are timeouts, 9%**, against Giraffe's 39%. A slower, more
substantial suite has a far smaller fabricated-kill exposure — which is evidence that Giraffe's
39% is a budget-floor artefact of its 234 ms suite, not a property of F#.

## Finding 4 — `--files` is silently ignored by the F# front-end

`--files "CodePrinter.fs"` produces the identical `883/2147 mutants across 13 files`. The CLI
sets `MUTATO_FILES` (`BuildTooling.cs:301`, `Orchestrator.cs:535`) and prints
`883 mutants … in CodePrinter.fs`, but `src/Mutato.FscWrapper` never reads it — the F#
collector has no `MUTATO_FILES` case at all. The flag is a no-op that *reports success*.

It matters more than the flag itself: `--files` is the documented way to isolate a file, and it
is exactly what you reach for when one file is poisoning a run. **Filed separately** — see below.

## Finding 5 — row 17 finally has a corpus that contains it

Tranche 3's `Math.*` row was ranked on a frequency bet Giraffe does not hold (**zero** `Math.*`
calls). Fantomas.Core has five, and the row emits **4 mutants, 4 killed, 100%**. The row is
validated on its second target — see [`FSHARP-CORPUS.md`](FSHARP-CORPUS.md).

Two rows go the other way and both are style-driven rather than defective: `Composition` (3
mutants, 1 killed) and `Argument` (3, 1) are near-absent because Fantomas composes with `|>`
(795 stages) rather than `>>` (22 occurrences, against Giraffe's 65 in a quarter the lines).

## Finding 6 — the run now states its own loss ([#238](https://github.com/StuDevLabs/mutato/issues/238))

Every number in Finding 1 had to be reconstructed by hand from `MUTATO_LOG`. The catalog is a
flat array of **surviving** mutants, so a drop, a revert and a project bail all leave the same
trace on disk — none — and `883 mutants … 74.7%` reads as a statement about Fantomas.Core when
it is one about the fraction of it that survived instrumentation.

fsc-mutato now writes a **recovery record** beside the catalog (`<catalog>.recovery`), a
sidecar for the same reason the `.generated` one is: the catalog is a JSON array at the top
level, so a field cannot be added to it without breaking every existing consumer. Per file:
candidates collected, kept, and one row per loss carrying its count, its gate
(`parse-gate` / `backstop` / `budget-exhausted`), whether the file went whole, and the
diagnostic. The build phase prints it, the summary ledger carries a `collected` row directly
under `score`, and the HTML report's trust banner opens with it.

```
  ! instrumentation kept 873 of 2,076 candidates — 1,203 lost to compile-error recovery in 6 file(s):
      ASTTransformer.fs                 0 of    651 kept — 1 by backstop, 650 lost when the backstop reverted the whole file
          ASTTransformer.fs(679,174): error FS0193: Type constraint mismatch…
      CodePrinter.fs                    0 of    492 kept — 1 by parse-gate, 1 by backstop, 490 lost when the backstop reverted the whole file
          CodePrinter.fs(1040,237): error FS0001: This expression was expected to have type…
      Defines.fs                        0 of     56 kept — 1 by backstop, 55 lost when the backstop reverted the whole file
      Utils.fs                         22 of     24 kept — 2 by backstop
      SyntaxOak.fs                     60 of     61 kept — 1 by backstop
      Selection.fs                     60 of     61 kept — 1 by backstop

  score     74.7% covered · room to grow
  collected 873 of 2,076 candidates were instrumented — 1,203 lost to compile-error recovery, 3 file(s) reverted whole
```

**The 1,203 decomposes exactly**: 1,195 revert collateral (650 + 490 + 55) against **8**
attributable arm drops. That is **99.3% collateral**, up from Finding 1's 97% — and the
movement is the right direction, because [#229](https://github.com/StuDevLabs/mutato/issues/229)
gave `Context.fs` its 34 back and [#236](https://github.com/StuDevLabs/mutato/issues/236) took
`CodePrinter.fs`'s parse-gate cost from 25 to 1. Every fix so far has made the residual *purer*
collateral, which is [#237](https://github.com/StuDevLabs/mutato/issues/237)'s case restated
from the ledger rather than from the log.

Two things the record surfaced that no prior reading of this target had.
**Six files lose candidates, not three**: `Utils.fs`, `SyntaxOak.fs` and `Selection.fs` each
lose an arm or two to the backstop, invisible before because they still shipped mutants and
nothing subtracted their kept count from their collected one. And **`CodePrinter.fs` is a
backstop revert**, not a parse-gate one — the prose in Finding 2 said so after #229, the
per-file table below still said otherwise, and the record settles it in a column: the parse
gate costs that file exactly one arm, the backstop costs it the other 490.

The other half of the ticket is the bail. A bail forwards the original argv and writes **no**
catalog, which on the CLI side was byte-identical to a project that genuinely had nothing to
mutate — and surfaced as *"single-pass build produced no mutant catalog — the target's compile
was skipped as up-to-date"*, a message about a completely different failure. A bail now writes
a record saying so, with its verdict and the candidates it abandoned, and the CLI reports that
instead. `Fantomas.FCS` is the standing case ([#244](https://github.com/StuDevLabs/mutato/issues/244)):
8,514 candidates collected and lost to one `.fsy` file's `#line` directives.

## Finding 7 — the reverts are gone, and the cause was not what four tickets said it was ([#237](https://github.com/StuDevLabs/mutato/issues/237))

**873 kept → 2,063 of 2,076 collected. Three whole-file reverts → zero. 58.9% drop rate →
0.63%.** Every number in Findings 1 and 6 is now a historical reading, and the instrumentation
is *faster* than the one it replaces (32.7s → 29.8s, `--baseline-only`, same tree, same day).

```
  ! instrumentation kept 2,063 of 2,076 candidates — 13 lost to compile-error recovery in 6 file(s):
      ASTTransformer.fs               647 of    651 kept — 4 by backstop
      CodePrinter.fs                  488 of    492 kept — 1 by parse-gate, 3 by backstop
      Utils.fs                         22 of     24 kept — 2 by backstop
      SyntaxOak.fs                     60 of     61 kept — 1 by backstop
      Defines.fs                       55 of     56 kept — 1 by backstop
      Selection.fs                     60 of     61 kept — 1 by backstop
```

The same six files, and now they all ship. Note the shape of the residual: 13 arms across six
files, one to four each, which is what an attributable type error costs when nothing collateral
rides on it.

**And the mechanism is not the bisect #237 was written to build.** It is convergence. #240's
blame front-run ran ONE check, walked its diagnostics in order, and stood down all-or-nothing
at the first one it could not pin on a live arm — skipping every later diagnostic in that same
list. This target's handover diagnostic is `ASTTransformer.fs(679,174)`, and it is a
*consequence* of arms twelve diagnostics further down: attribute those, re-splice, re-check,
and it is not there. Two checks total. The bisect fires on neither.

So the four tickets that built toward this — [#204](https://github.com/StuDevLabs/mutato/issues/204)'s
1,195-vs-8 decomposition, [#238](https://github.com/StuDevLabs/mutato/issues/238)'s 99.3%
collateral, #237's *"40 errors of which only 4 were attributable"* — were all measuring the
same artefact, and none of them was wrong about the numbers. They were statements about **one
check**, read as statements about the compiler's ability to attribute. The distinction had no
way to show itself while nothing ever asked the compiler twice.

What the run costs is unchanged in shape and better in size: the front-run's second check adds
~1s and the backstop phase gives back ~1.6s, because a run that no longer reverts also no
longer spends the probe passes that followed each revert.

Two consequences for this document. Finding 1's headline — *the collector already hits the
density destination and the recovery path throws it away* — is now only half true: the
collector hits it (2,076 over 15,059 lines = 1 per 7.3) and **what ships is 1 per 7.3 too**.
And every scored number below (74.7%, the per-operator and per-file tables) was measured on the
873-mutant corpus; scoring this target again was
[#260](https://github.com/StuDevLabs/mutato/issues/260)'s work, **done 2026-08-21** — the old
tables stay as the reading they were and the new ones sit beside them. **The reason to re-score
was the corpus, not the drift** — the mutant set grew 873 → 2,063, while the percentages
themselves are drift-clean on this pairing (measured flat; see the note at the top). The re-run
bears that out: **74.7% → 80.9%**, and the whole move is in the recovered files.

## Per-operator

> **Re-baselined 2026-08-21 ([#260](https://github.com/StuDevLabs/mutato/issues/260)).** The
> table below is the 873-mutant reading and is kept as the record it is; the fixed-engine reading
> over the whole 2,104-mutant corpus follows it. **The two differ because of the corpus, not the
> drift** — this pairing was measured flat, and #237 restored `ASTTransformer.fs`, `CodePrinter.fs`
> and `Defines.fs` from zero.

| operator | mutants | killed | survived | no-cover | covered score |
|---|---:|---:|---:|---:|---:|
| Boolean | 132 | 94 | 23 | 15 | 80.3% |
| Comparison | 132 | 100 | 29 | 3 | 77.5% |
| LogicalOperand | 103 | 61 | 37 | 5 | 62.2% |
| BlockRemoval (row 14) | 73 | 45 | 11 | 17 | 80.4% |
| String | 73 | 23 | 26 | 24 | 46.9% |
| Arithmetic | 58 | 41 | 11 | 6 | 78.8% |
| Equality | 50 | 35 | 6 | 9 | 85.4% |
| ModuleFn (row 10) | 46 | 25 | 14 | 7 | 64.1% |
| Unary (`not` removal) | 45 | 39 | 0 | 6 | **100%** |
| Logical | 44 | 31 | 11 | 2 | 73.8% |
| Option (row 8) | 43 | 22 | 7 | 14 | 75.9% |
| Guard (row 9) | 34 | 31 | 3 | 0 | **91.2%** |
| StringMethod (row 15) | 17 | 11 | 6 | 0 | 64.7% |
| Char | 14 | 7 | 7 | 0 | 50.0% |
| Pipeline (row 11) | 8 | 6 | 2 | 0 | 75.0% |
| Math (row 17) | 4 | 4 | 0 | 0 | **100%** |
| Argument (row 13) | 3 | 1 | 2 | 0 | 33.3% |
| Composition (row 12) | 3 | 1 | 2 | 0 | 33.3% |
| Unwrap (row 16) | 1 | 0 | 1 | 0 | 0% |

Two rows replicate their Giraffe rank almost exactly — **Guard 91% (Giraffe 94%)** and
**`not` removal 100% (Giraffe 100%)** — which is the first cross-target confirmation any row has.
**Char comes in at 50% again**, identical to Giraffe, and on this target the survivors are *not*
concentrated in one unexercised file. Two independent corpora agreeing on 50% is a much stronger
argument for the row's rank than one.

~~`String` at 46.9% is the tranche's weakest and worth reading against Giraffe's 77%: Fantomas's
string literals are largely formatter output fragments compared elsewhere, so emptying one is
often caught by a different assertion than the one that names it.~~ **Retired by the re-baseline
— see below. That reading was about the 42% of the target that survived instrumentation.**

### Re-baselined 2026-08-21, whole corpus ([#260](https://github.com/StuDevLabs/mutato/issues/260))

`--workers 5`, run twice. **2,104 mutants, 1,930 covered, 1,562 killed — 80.9%** (pass B: 1,564 /
367, 81.0%). **Nine of 2,104 verdicts flip between the two runs**, 0.43%, six of them in
`Defines.fs`; the rest are identical. Zero coop-timeouts either pass.

| operator | mutants | killed | survived | no-cover | covered score |
|---|---:|---:|---:|---:|---:|
| String | 517 | 399 | 60 | 58 | 86.9% |
| LogicalOperand | 238 | 154 | 72 | 12 | 68.1% |
| Boolean | 237 | 157 | 53 | 27 | 74.8% |
| Option (row 8) | 173 | 137 | 13 | 23 | 91.3% |
| Comparison | 142 | 106 | 34 | 2 | 75.7% |
| Logical | 119 | 99 | 16 | 4 | 86.1% |
| BlockRemoval (row 14) | 109 | 74 | 18 | 17 | 80.4% |
| Arithmetic | 107 | 81 | 20 | 6 | 80.2% |
| ModuleFn (row 10) | 102 | 58 | 35 | 9 | 62.4% |
| Equality | 101 | 80 | 11 | 10 | 87.9% |
| Guard (row 9) | 100 | 90 | 10 | 0 | 90.0% |
| Unary (`not` removal) | 89 | 80 | 3 | 6 | 96.4% |
| StringMethod (row 15) | 18 | 12 | 6 | 0 | 66.7% |
| Pipeline (row 11) | 16 | 12 | 4 | 0 | 75.0% |
| Char | 15 | 8 | 7 | 0 | 53.3% |
| Argument (row 13) | 8 | 6 | 2 | 0 | 75.0% |
| Composition (row 12) | 7 | 4 | 3 | 0 | 57.1% |
| Math (row 17) | 5 | 5 | 0 | 0 | 100.0% |
| Unwrap (row 16) | 1 | 0 | 1 | 0 | 0.0% |

**`String` goes 46.9% → 86.9% and becomes the target's strongest large row.** The finding that
replaces the retired paragraph above is not about F# string literals at all: 444 of the row's 517
mutants live in the three files #237 recovered, and this suite pins them well. A per-operator
reading taken over a partially-reverted corpus is a reading of whichever files happened to
survive, and this row is how much that can matter.

**Every cross-target agreement this document claimed survives the re-run.** Char 50.0% → **53.3%**
against Giraffe's unchanged 50.0%; Guard 91.2% → **90.0%** against Giraffe's 93.8%; `not` removal
100% → **96.4%** against Giraffe's 100%; row 17's `Math.*` half 4/4 → **5/5**. Three of those four
were argued as the first cross-target confirmations any row had, on one drifted target and one
clean one — they now rest on two clean ones.

Per file, same run:

| file | mutants | killed | survived | no-cover | covered |
|---|---:|---:|---:|---:|---:|
| ASTTransformer.fs | 686 | 571 | 69 | 46 | 89% |
| CodePrinter.fs | 490 | 402 | 76 | 12 | 84% |
| Context.fs | 331 | 252 | 71 | 8 | 78% |
| Trivia.fs | 160 | 118 | 40 | 2 | 75% |
| MultipleDefineCombinations.fs | 72 | 51 | 15 | 6 | 77% |
| SyntaxOak.fs | 60 | 14 | 6 | 40 | 70% |
| Selection.fs | 60 | 26 | 34 | 0 | 43% |
| Defines.fs | 55 | 31 | 16 | 8 | 66% |
| Queue.fs | 48 | 14 | 17 | 17 | 45% |
| FormatConfig.fs | 40 | 22 | 0 | 18 | 100% |
| EventList.fs | 29 | 18 | 6 | 5 | 75% |
| Utils.fs | 22 | 17 | 5 | 0 | 77% |
| RangeHelpers.fs | 16 | 10 | 6 | 0 | 62% |
| CodeFormatterImpl.fs | 16 | 9 | 3 | 4 | 75% |
| CodeFormatter.fs | 13 | 3 | 4 | 6 | 43% |
| Validation.fs | 6 | 4 | 0 | 2 | 100% |

**The two files that were never in the old table are the two best-scored in the library** —
`ASTTransformer.fs` at 89% and `CodePrinter.fs` at 84%, 1,176 mutants between them. `Selection.fs`
at 43% keeps its rank as the weakest real file, and `Context.fs` drops 314 → 331 mutants at
roughly the same 78–79%.

## Per-file

| file | lines | mutants | killed | survived | no-cover | covered |
|---|---:|---:|---:|---:|---:|---:|
| Context.fs | 1,231 | 314 | 241 | 65 | 8 | 79% |
| Trivia.fs | 519 | 173 | 135 | 36 | 2 | 79% |
| MultipleDefineCombinations.fs | 302 | 78 | 55 | 17 | 6 | 76% |
| Selection.fs | 426 | 61 | 28 | 33 | 0 | 46% |
| SyntaxOak.fs | 3,274 | 60 | 14 | 6 | 40 | 70% |
| Queue.fs | 131 | 53 | 21 | 15 | 17 | 58% |
| FormatConfig.fs | 279 | 40 | 22 | 0 | 18 | 100% |
| EventList.fs | 134 | 29 | 18 | 6 | 5 | 75% |
| Utils.fs | 110 | 24 | 18 | 6 | 0 | 75% |
| RangeHelpers.fs | 48 | 16 | 11 | 5 | 0 | 69% |
| CodeFormatterImpl.fs | 127 | 16 | 9 | 3 | 4 | 75% |
| CodeFormatter.fs | 131 | 13 | 3 | 4 | 6 | 43% |
| Validation.fs | 57 | 6 | 4 | 0 | 2 | 100% |
| **CodePrinter.fs** | **4,121** | **0** | — | — | — | backstop revert (see Finding 6) |
| **ASTTransformer.fs** | **3,796** | **0** | — | — | — | backstop revert |
| **Defines.fs** | **290** | **0** | — | — | — | backstop revert |

`SyntaxOak.fs` is the other shape worth naming: 3,274 lines, 60 mutants, **40 of them
no-coverage**. It is a DU/record definition file — data, not behaviour — and the operator set
correctly finds little there. That is a *good* zero, unlike the three reverts.

## Comparison with Giraffe

| | Giraffe | Fantomas.Core |
|---|---:|---:|
| library lines | 4,500 | 15,059 |
| tests / suite time | 427 / 234 ms | 2,851 / 2 s |
| candidates collected | 600 | **2,147** |
| dropped | 27 (4.5%) | **1,264 (58.9%)** |
| whole-file reverts | 0 | **3** |
| mutants kept | 573 | 883 |
| density (kept) | 1 / 7.8 | 1 / 17.1 |
| **density (collected)** | 1 / 7.5 | **1 / 7.0** |
| covered score | 81.7% | 74.7% |
| **covered score, re-baselined 2026-08-21** | **67.5%** | **80.9%** |
| kills by timeout | 39% | 9% |
| **kills by timeout, re-baselined** | **0%** | **1.4%** |
| cold-routed | 0 | 287 (33%) |
| wall | ~23 s | 488 s |

## Reproducing

```bash
# standing screen
cd ~/conductor/workspaces/fantomas
dotnet build src/Fantomas.Core.Tests/Fantomas.Core.Tests.fsproj -c Debug
dotnet test  src/Fantomas.Core.Tests/Fantomas.Core.Tests.fsproj -c Debug --no-build

# the run (add MUTATO_LOG=<file> for the instrumentation diagnostics)
rm -rf ~/conductor/workspaces/fantomas/src/Fantomas.Core/{obj,bin}/mutato
dotnet run --project src/Mutato.Cli -c Debug -- \
  --project ~/conductor/workspaces/fantomas/src/Fantomas.Core/Fantomas.Core.fsproj \
  --tests-project ~/conductor/workspaces/fantomas/src/Fantomas.Core.Tests/Fantomas.Core.Tests.fsproj \
  --plain
```

## Re-measured 2026-10-30

[Finding 3](#finding-3--72-of-the-wall-is-cold-routing-and-nunit-is-why) put the cold-routing down
to `OneTimeSetUp` and module-level `let`s touched at load. That was not the main cause. NUnit
reports test start and end through an asynchronous event pump, so the VSTest host's "current test"
lagged the code that was running. A hit landing between a late END and the next START was credited
to no test (`*`).

[#443](https://github.com/StuDevLabs/mutato/pull/443) sets `CollectDataForEachTestSeparately`.
That switch makes NUnit3TestAdapter deliver events synchronously.

This section re-runs `84a79f7` on current main, a Release build of mutato at `0f839a6`, three
times. A fourth run uses main with only #443's runsettings line removed. Everything here is
`-w 4`, because the box was shared. The 2026-08-21 re-baseline used `--workers 5`. The tables
above are kept as they were.

| engine (`-w 4`) | mutants | killed | survived | no-cov | score | killed by timeout | covered outside a test | cold runs | wall |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 2026-08-21 re-baseline (`-w 5`), as recorded above | 2,104 | 1,562–1,564 | 368–367 | 174 | 80.9–81.0% | 1.4% | — | — | — |
| main without #443 | 2,104 | 1,575 | 356 | 173 | 81.6% | 13 | **401** | **415** | **1,369s** |
| **main, run 1** | **2,104** | **1,574** | **357** | **173** | **81.5%** | **52** | **0** | **13** | **872s** |
| **main, run 2** | **2,104** | **1,580** | **351** | **173** | **81.8%** | **86** | **0** | **14** | **928s** |
| **main, run 3** | **2,104** | **1,575** | **356** | **173** | **81.6%** | **34** | **0** | **15** | **761s** |

Reports: [main, run 3](https://stu-devbox.mongoose-escalator.ts.net/2026-10-30-1456-fantomas-remeasure-main.html) ·
[main without #443](https://stu-devbox.mongoose-escalator.ts.net/2026-10-30-1456-fantomas-remeasure-main-without-443.html)
(tailnet only).

**The corpus is unchanged:** 2,104 mutants, 2,840 green, 12 of 2,116 lost to compile-error recovery.

**#443 removes the cold path.** Without it, 401 mutants are `*`-covered and go cold at about 16s
each, and the run takes 1,369s. With it, none are. The only cold runs are the 13–15 first-touch
mutants that #450's default-on recheck reroutes. Wall drops by a third or more, to 761–928s.

The 401 are not fixture code. They are the mutants **every test reaches**: a median of 1,827
covering tests on main, in `Utils.fs`, `FormatConfig.fs`, `Context.fs` and similar.

**#443 does not move the score.** Main without #443 reads 81.6%, inside main's own 81.5–81.8%. The
two differ on 27 mutants, against 28 flips between main runs 1 and 2. So it is noise-sized.
Covering sets are the same size either way (mean 428 tests).

**Noise is higher than August's.** Main run 1 against run 2 is 28 flips (1.3%), against 9 (0.43%)
on 2026-08-21. Most of the extra is the timeout kills below.

**#442 and #450.** There is no Verify here, so #442 does not apply. #450's recheck finds 45
first-touch mutants and reroutes 13–15 of them cold.

### New finding: false timeout kills on all-covering mutants at the start of the sweep

Kills by timeout went from 13 without #443 to **34–86** with it. These are hard-kills logged as
"no budget baseline from covering tests". With the `MUTATO_VERDICT_LOG` switch on in run 3:

- **They are front-loaded.** 14 of the 36 fall in the first 100 of 1,893 verdicts. In the first
  40s, the four lanes finish only 14 mutants, about 11s each, with hard-kills and respawns
  climbing in step.
- **The early ones are the broad mutants.** `Utils.fs` and `FormatConfig.fs` mutants are covered
  by about 2,800 tests. They end hard-killed with **0 passed, 0 failed**, so no test reported in
  time. Sibling mutants on the same lines finish normally, either 2,798 failed or 2,840 passed.

**Three were checked against the real suite.** Each mutation was applied to a clean checkout and
the suite run with `dotnet test`, three times:

| mutant | site | mutation | main runs 1 / 2 / 3 | real suite | suite time |
|---|---|---|---|---|---|
| #33 | `Utils.fs:24` `visualWidth` | `not hasNonAscii` → `true` | Killed by timeout ×3 | 2,840/2,840 green | 3.1–3.3s |
| #29 | `Utils.fs:25` | `> '\u007F'` → `>= '\u007F'` | Killed by timeout ×3 | 2,840/2,840 green | 2.9–3.4s |
| #31 | `Utils.fs:25` | `'\u007F'` → `'\000'` | Killed by timeout ×3 | 2,840/2,840 green | 3.2–3.4s |
| — | baseline | — | — | 2,840/2,840 green | 3.1–3.2s |

They are equivalent on the ASCII fast path and cost nothing measurable. Main scores all three
**Killed in every run**, so these are **false kills**. Without #443, the same mutants were
`*`-covered, went cold under a 73s deadline, and Survived. A sibling, #30
(`> '\u007F'` → `<= '\u007F'`), shows the same thing from the other side: in run 3 it
coop-timed-out, then on its [#320](https://github.com/StuDevLabs/mutato/issues/320) second
reading passed 2,840/2,840 and was scored Survived.

**The likely mechanism** is that the warm budget is `clamp(4 × predicted, 1.5s, --timeout)`,
which caps at 10s by default. A fresh worker's first pass over the whole suite pays JIT for the
formatting pipeline: about 16s, going by the cold-run estimate. The sequence then runs:

1. An all-covering mutant that does not fail fast is the first work a fresh worker does, so it
   overruns 10s.
2. It is hard-killed, and the worker respawns.
3. The next all-covering mutant in that lane meets a fresh worker again, and the cascade repeats.

#320's second reading covers coop-timeouts only, so a hard-kill is never re-scored.

Before #443 this was hidden, because #124 routed exactly these mutants cold.

**Scale:** a handful of mutants per run, at most about 0.3 percentage points of score. It is in the
engine, not the target. It is reported for follow-up and not fixed here.

### Revised reading of Finding 3

- *"72% of the wall is cold-routing, and NUnit is why"* was right about NUnit, but the mechanism
  was coverage misattribution, not fixture-time execution. #443 removed it: 287 cold-routed then,
  401 on today's corpus without #443, and 0 with it.
- The "53 hard-killed for no budget baseline" observation has a successor: on the current engine,
  a share of the timeout kills on all-covering mutants are false.
