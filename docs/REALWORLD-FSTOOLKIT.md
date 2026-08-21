# Real-world run: FsToolkit.ErrorHandling (F# / Expecto) — **the `inline` cliff**

> ⚠️ **The 60.4% below may be inflated — this run is a rerun-drift *candidate*, not a cleared
> one.** Two of the three legs of the [exposure rule](KILL-PERCENTAGE-CAVEATS.md) hold: it ran
> under `--host vstest` on an F#-typed test assembly. The third — whether
> `expecto.visualstudio.dotnetcore.testadapter` re-enters per `RunTests` the way xunit.v2's
> adapter does — was never measured, and this pairing is not in the 24-series per-host table.
> Treat the percentage as unverified in the inflating direction. **The density finding, the
> mutant counts and the no-coverage share are unaffected** — this document's actual subject is
> the `inline` cliff, which is a count. Fixed engine-side by
> [PR #311](https://github.com/StuDevLabs/mutato/pull/311); a re-run answers it.
>
> **Answered 2026-08-21 ([#260](https://github.com/StuDevLabs/mutato/issues/260)): no, it is not
> inflated — and the re-run could not be taken.** Two separate results, and they need keeping
> apart. The exposure question is settled by a bind trace rather than a score: this pairing raises
> the last-chance resolver **once per worker, for `Expecto`, and it resolves** — no recurring miss,
> so [#298](https://github.com/StuDevLabs/mutato/issues/298)'s mechanism never had anything to
> accumulate here. Leg 2 is absent and the 60.4% is drift-clean. The re-run itself is blocked:
> every warm worker now dies in Expecto discovery
> ([#340](https://github.com/StuDevLabs/mutato/issues/340) — a regression in #311's own resolver,
> which answers a Default-context bind with a private-ALC copy). Under the pre-#311 resolver the
> target scores **54.2%** on the same 48-mutant covered denominator; that is recorded on #340
> rather than published here, because it is measured on a resolver that is not shipped. Whatever
> those 6.2 points are, the drift is not a candidate for them.

Date: 2026-08-06. Target:
**[demystifyfp/FsToolkit.ErrorHandling](https://github.com/demystifyfp/FsToolkit.ErrorHandling)**
@ `37c8b1c` (6.0.0-beta001), project `src/FsToolkit.ErrorHandling`. Clone at
`~/conductor/workspaces/FsToolkit.ErrorHandling`. Third F# target, run for
[wayfinder #192](https://github.com/StuDevLabs/mutato/issues/192) with the full default-on
operator set of tranches 1–3. It was the F# MVP's original E2E fixture; this is the first time
it has been *measured*.

**Outcome: clean — no engine trip, 5 drops, zero whole-file reverts — and the lowest density
ever recorded.** 10,435 lines produced **112 mutants: 1 per 93 lines**, against a destination of
1 per 6.7 and against Giraffe's *pre-roadmap* 1 per 57.

The finding is not an engine defect. It is that **the density target is a property of the
library's style, not of the operator set**: 51% of this library's `let` bindings are
`let inline`, and `inline` bodies are skipped by design.

Headline: **112 mutants, 60.4% covered**, 72.5s wall.

## Target profile

- **Library** `src/FsToolkit.ErrorHandling/FsToolkit.ErrorHandling.fsproj` — multi-targets
  `netstandard2.1;netstandard2.0;net9.0`, 51 compiled `.fs` files, **10,435 lines**, no
  signature files. Fable-targeted, so several files are `Condition`-excluded under
  `FABLE_COMPILER` (inactive here).
- **Tests** `tests/FsToolkit.ErrorHandling.Tests` — `net9.0;net8.0`, `OutputType=Exe`,
  **Expecto** via `expecto.visualstudio.dotnetcore.testadapter`. 1,461 tests.
- `global.json` pins SDK `9.0.100` / `rollForward: latestMinor`.
- **390 `let inline` bindings — 51% of all 768 `let` bindings in the library.**

## The run

Standing screen first: plain Debug build + `dotnet test -f net9.0` → **1,453 passed / 8 skipped
/ 1,461 total**, 1 s.

```bash
dotnet run --project src/Mutato.Cli -c Debug -- \
  --project ~/conductor/workspaces/FsToolkit.ErrorHandling/src/FsToolkit.ErrorHandling/FsToolkit.ErrorHandling.fsproj \
  --tests-project ~/conductor/workspaces/FsToolkit.ErrorHandling/tests/FsToolkit.ErrorHandling.Tests/FsToolkit.ErrorHandling.Tests.fsproj \
  --tf net9.0 --plain
```

```
single-pass: building FsToolkit.ErrorHandling.Tests.fsproj (net9.0) + instrumented FsToolkit.ErrorHandling.dll (net9.0) via fsc-mutato
built + instrumented in 24.6s
host: vstest — in-process VSTest adapter (expecto.visualstudio.dotnetcore.testadapter.dll), serial execution
112 mutants (112 source-mapped) — 112 warm, 0 cold(.cctor), 11 workers
baseline green (1453 tests)
25 mutant(s) covered outside any test context (fixture/app-startup) → cold full-suite runs

score     60.4% covered
killed    29 (3 by timeout) · survived 19 · no-cover 64
phases    build 26.0s · coverage 2.2s · warm 4.6s · cold 39.7s · wall 72.5s
hangs     3 hard-killed (no budget baseline from covering tests)

FsToolkit.ErrorHandling.dll: 112/117 mutants across 11 files (dropped 5, 2 probe pass(es))
```

Five drops, all one shape:

```
backstop dropped mutant 72  List.fs(234,82)   FS0750: This construct may only be used within computation expressions
backstop dropped mutant 71  List.fs(256,78)   FS0750
backstop dropped mutant 102 Array.fs(38,80)   FS0750
backstop dropped mutant 94  Array.fs(126,78)  FS0750
backstop dropped mutant 82  Array.fs(198,78)  FS0750
```

## Finding 1 — the `inline` skip is the density ceiling on a combinator library

**Eleven of 51 files produced anything.** The forty that produced nothing are the library:

| produced mutants | produced nothing |
|---|---|
| the CE *builders* — `TaskOptionCE.fs` 16, `TaskValueOptionCE.fs` 16, `TaskResultOptionCE.fs` 15, `TaskResultCE.fs` 9, `TaskValidationCE.fs` 9, `AsyncOptionCE.fs` 1 | `Result.fs`, `Option.fs`, `ValueOption.fs`, `Validation.fs`, `AsyncResult.fs`, `TaskResult.fs`, `AsyncOption.fs`, `TaskOption.fs`, `ResultOption.fs`, `AsyncValidation.fs`, `TaskValidation.fs`, `ParallelAsyncResult.fs`, … |
| the three non-`inline` collection modules — `Array.fs` 31, `List.fs` 9, `Seq.fs` 4 | every `*Op.fs` operator module |
| `Async.fs` 1, `ResultOption.fs` 1 | |

The pattern is exact: **the files that carry the library's actual behaviour are `let inline`,
and `inline` bodies are skipped.** What is left to mutate is the CE builder plumbing and the
three modules whose functions happen not to be inlined.

The skip is deliberate and correct — an `inline` body is retyped at each call site, so a swap
inside one blames an arbitrary consumer, which is precisely the shape the map recorded as the
backstop's unattributable residual ([#204](https://github.com/StuDevLabs/mutato/issues/204)).
This run prices what the skip costs when a library is written that way: **~90% of it.**

That is a disposition question the roadmap has never had to answer, because Giraffe has 5
`let inline` bindings and Fantomas.Core has 11. It does not belong to any operator row — it is a
capability boundary, and it is the one place where the typed tier
([#211](https://github.com/StuDevLabs/mutato/issues/211)) would buy something no syntactic screen
can.

## Finding 2 — 57% no-coverage under Expecto, on a 1,453-test suite

64 of 112 mutants are `NoCoverage` — on a library whose suite passes 1,453 tests and whose
`Array.fs`/`List.fs` modules are directly, exhaustively tested. Two contributors, and they
should be read separately:

- **36 of the 64 are `BlockRemoval` (row 14) in the CE builders.** A builder `member` like
  `Bind`/`Return`/`Combine` is *inlined into the caller's* state machine by the F# compiler, so
  the coverage probe in the builder body never executes under its own name.
- The rest track the `*CE.fs` files generally — the same mechanism.

This is not the Expecto `"*"`-attribution path (that reports everything covered, not nothing).
It is worth distinguishing from a real test gap before any row is dispositioned on it:
row 14's 80% on Fantomas.Core and 82% on Giraffe are the honest readings; its 7% here is a
measurement artefact of CE inlining, not a suite failure.

## Finding 3 — row 14's CE screen leaks through `inline` collection helpers

All five drops are `FS0750: This construct may only be used within computation expressions`, in
`List.fs` and `Array.fs`. Row 14 (unit-expression removal) spells its schema `do (if … )` and
screens heads that *contain* `do!`/`yield` by union case name — the rule tranche 2 established.
These five sit in `traverseResultM`-style loops where the sequential head is legal in the source
but not once wrapped, and the screen does not see it.

Five drops out of 117 with no revert is a 4.3% rate, in line with Giraffe's 4.5% — so this is a
refinement, not a defect worth its own ticket. Noted here so the shape is on record if it grows.

## Per-operator

| operator | mutants | killed | survived | no-cover |
|---|---:|---:|---:|---:|
| BlockRemoval (row 14) | 42 | 3 | 3 | 36 |
| Boolean | 22 | 9 | 3 | 10 |
| LogicalOperand | 14 | 3 | 3 | 8 |
| Unary | 7 | 2 | 0 | 5 |
| Logical | 7 | 2 | 1 | 4 |
| Option (row 8) | 6 | 4 | 2 | 0 |
| Comparison | 6 | 2 | 4 | 0 |
| ModuleFn (row 10) | 3 | 3 | 0 | 0 |
| Arithmetic | 2 | 0 | 2 | 0 |
| Guard (row 9) | 2 | 1 | 1 | 0 |
| String | 1 | 0 | 0 | 1 |

Every count is too small to disposition anything, which is itself the point: a corpus can fail to
*contain* a row (Giraffe and `Math.*`), and it can also fail to contain **the whole set**.

## Comparison

| | Giraffe | Fantomas.Core | FsToolkit.EH |
|---|---:|---:|---:|
| library lines | 4,500 | 15,059 | 10,435 |
| `let inline` | 5 | 11 | **390** |
| candidates collected | 600 | 2,147 | 117 |
| dropped | 27 (4.5%) | 1,264 (58.9%) | 5 (4.3%) |
| whole-file reverts | 0 | 3 | 0 |
| mutants kept | 573 | 883 | **112** |
| density (kept) | 1 / 7.8 | 1 / 17.1 | **1 / 93** |
| covered score | 81.7% | 74.7% | 60.4% |
| **covered score, re-baselined 2026-08-21** | **67.5%** | **80.9%** | not re-run ([#340](https://github.com/StuDevLabs/mutato/issues/340)) |
| wall | ~23 s | 488 s | 72.5 s |

## Reproducing

```bash
cd ~/conductor/workspaces/FsToolkit.ErrorHandling
dotnet build tests/FsToolkit.ErrorHandling.Tests/FsToolkit.ErrorHandling.Tests.fsproj -c Debug -f net9.0
dotnet test  tests/FsToolkit.ErrorHandling.Tests/FsToolkit.ErrorHandling.Tests.fsproj -c Debug -f net9.0 --no-build

rm -rf ~/conductor/workspaces/FsToolkit.ErrorHandling/src/FsToolkit.ErrorHandling/{obj,bin}/mutato
dotnet run --project src/Mutato.Cli -c Debug -- \
  --project ~/conductor/workspaces/FsToolkit.ErrorHandling/src/FsToolkit.ErrorHandling/FsToolkit.ErrorHandling.fsproj \
  --tests-project ~/conductor/workspaces/FsToolkit.ErrorHandling/tests/FsToolkit.ErrorHandling.Tests/FsToolkit.ErrorHandling.Tests.fsproj \
  --tf net9.0 --plain
```
