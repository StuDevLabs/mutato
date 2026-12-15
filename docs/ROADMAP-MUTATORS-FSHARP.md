# Mutato Mutator Roadmap — F#

The F# counterpart to [`ROADMAP-MUTATORS.md`](ROADMAP-MUTATORS.md): the curated, ranked
operator set for the `fsc-mutato` front-end, every candidate walked through the same
[scoring rubric](MUTATOR-RUBRIC.md) (G1/G2 gates → `not-yet` triggers → V/N/C floors) and
given a disposition with a cited reason.

> ✅ **Re-baselined 2026-08-21 on the fixed engine ([#260](https://github.com/StuDevLabs/mutato/issues/260)).**
> Every per-row percentage below is now a post-[PR #311](https://github.com/StuDevLabs/mutato/pull/311)
> reading, taken twice (448 of 449 Giraffe verdicts identical between runs, zero timeout-kills in
> either). The drift-era figures they replace are kept inline as `(recorded N%)` wherever the
> number moved, because *which* rows moved is the finding: **eight of nineteen rows are unchanged
> to the decimal, and the rest moved between −7 and −33 points.** The drift was allocated by
> dispatch order, not by row, so "every number was a bit high" was never the right correction.
>
> **Counts were never affected** — site counts, mutant counts, drop rates and whole-file reverts
> all stand as written, and every disposition resting on one is untouched. The dispositions that
> did move are §6's, and they are called out there. The remaining error direction — first-touch
> module initializers *under*-scoring the same target — is unfixed and off by default (`--recheck`);
> see [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md).

Provenance: the **Giraffe real-world run, 2026-08-03** (`giraffe-fsharp/Giraffe` @ `385eeed`,
4,478 lines of F#, 427-test xunit.v2 suite) — the first substantial F# library mutato has
run end-to-end after the [F# MVP](FSHARP-SUPPORT-PLAN.md) shipped. `EndpointRouting.fs`
(428 lines) is the doc's worked specimen throughout: it is representative
F# — recursive list pattern-matching, DU construction, `List.map`/`List.iter` pipelines,
function composition, printf-format strings — and the shipped operator set found **four
mutants in it**.

Execution is tracked on wayfinder map [#182](https://github.com/StuDevLabs/mutato/issues/182)
— M2–M5 as [#183](https://github.com/StuDevLabs/mutato/issues/183)–[#186](https://github.com/StuDevLabs/mutato/issues/186),
the tranches as [#187](https://github.com/StuDevLabs/mutato/issues/187)–[#190](https://github.com/StuDevLabs/mutato/issues/190),
gated operators [#191](https://github.com/StuDevLabs/mutato/issues/191), corpus breadth
[#192](https://github.com/StuDevLabs/mutato/issues/192). Unlike the C# roadmap's map, that one
carries execution.

> **This doc ranks and disposes**; the map carries the work.
> Same rule as the C# roadmap: dispositions come from the rubric's bars, never from
> tool-matching. Stryker.NET's F# support has been experimental-and-parked for years, so
> there is no parity target to chase here — the bar is *value-per-mutant on real F#*.

---

## 1. The evidence — why this roadmap exists

Giraffe, whole library, shipped operator set:

| | |
|---|---|
| source | 4,478 lines F#, 22 files |
| mutants | **79**, across 11 of 22 files (the first run emitted 87 — 8 were phantoms, see M1) |
| operators | Comparison 26 · Logical 22 · Arithmetic 22 · Equality 17 — **binary infix operators only** |
| score | 80.3% (53 killed / 13 survived / 13 no-coverage) |
| density | **1 mutant per 57 lines** |

Compare Shouldly (C#, `docs/REALWORLD-SHOULDLY.md`): 12,337 lines of library source →
1,844 mutants ≈ **1 per 6.7 lines**. The F# front-end is running at roughly **1/8th the
mutant density** of the C# one on comparable library code.

That is not an F#-is-smaller effect. It is a direct consequence of the MVP's scope *as it
stood at that run*: an operator table of 13 infix operator names (`opSwap` in
`RewriteCore.fs`), one replacement per site, and a layout screen that dropped any
multi-line candidate containing `->`, `let`, `match`, `fun`, `[`, `{`.

> The two structural limits above are gone as of M2 and M3, and only the first paid.
> M2 retired one-replacement-per-site (79 sites → 127 mutants). M3 retired the layout
> screen and moved the count by **zero**: Giraffe holds 2 multi-line operator sites in the
> whole library, and the old screen already passed both. What remains of the gap is the
> *operator table*, essentially all of it — see the M2 and M3 sections below. Read the
> numbers in this section as the MVP baseline the roadmap was written against, not as
> today's behaviour.

### The worked specimen: `EndpointRouting.fs`

428 lines. Four distinct mutants today:

| line | mutant | verdict |
|---|---|---|
| 47 | `c = '/'` → `c <> '/'` | Killed |
| 56 | `convert (i + 1) newTail` → `i - 1` | Survived |
| 62 | `convert (i + 1) []` → `i - 1` | Survived |
| 66 | `convert (i + 1) tail` → `i - 1` | Survived |

Three of the four are the same `i + 1` in the same recursive function. Meanwhile the file
contains, untouched:

- **32 string literals** (17 plain, 15 printf formats) — route templates `"{%s:bool}"`,
  `"{%s:length(1)}"`, verb strings `"GET"`/`"POST"`/…, the guid regex constraint;
- **21 char literals** in the `'b'|'c'|'s'|'i'|'d'|'f'|'O'|'u'` format-char dispatch tables
  — two of them, in `getConstraint` and `tryGetParser`, encode the entire route-format
  contract;
- **13 `Some …` constructions** — `tryGetParser`'s whole body is `Some(int >> box)`-shaped;
  every one of them is a "does a test pin this format char?" question;
- **16 `List.map` / 3 `List.iter` / `List.tryFindIndex` / `List.splitAt`** pipeline stages;
- **17 `>>` compositions and 4 `>=>` Kleisli compositions**, several of them endomorphic
  (`ConfigureEndpoint = IEndpointConventionBuilder -> IEndpointConventionBuilder`,
  `HttpHandler >=> HttpHandler`) — `applyBefore` and `applyAfter` differ *only* by the
  operand order of `>=>`, and nothing in the current set can express that mutation;
- **~12 DU constructions** with repeated same-typed fields
  (`SimpleEndpoint(v, p, h, ce)`, `NestedEndpoint(t, lst, ce)`);
- **two string concatenations** (`placeholderTemplate + template`) that the engine
  deliberately skips (`isStringish`, `RewriteCore.fs:119`) because `-` is not defined on
  strings — but whose *operand swap* is both type-valid and route-breaking.

Projected under this roadmap: **~75–85 mutants in this one file**, against 4 today.

### The structural argument

The shipped set is a C#-shaped set. In C#, a large share of behaviour is carried by
statements, assignments and arithmetic, so binary-operator mutation is genuinely
load-bearing. In idiomatic F#, behaviour is carried by:

1. **pattern matching** — which arm fires, and what its guard says;
2. **constructors** — `Some`/`None`, `Ok`/`Error`, DU cases and their field order;
3. **pipelines of higher-order functions** — which combinator, in which order;
4. **composition** — `>>`, `>=>`, and the order of operands;
5. **literals** — the data tables that F# code is unusually fond of expressing directly.

`i + 1` is the tail of that distribution, not the head. A roadmap that does F# justice has
to mutate the head.

---

## 2. Machinery first (M1–M5)

Five pieces of engine work gate the tranches. M1 is a correctness fix, M2–M3 are the
capacity unlocks, M4 priced type information, M5 is the shared suppression registry — and
**M6 ([#211](https://github.com/StuDevLabs/mutato/issues/211)) buys the type information
M4 measured**, after the warm re-measurement reversed M4's decline.

### M1 — duplicate-candidate fix — **SHIPPED 2026-08-03**

8 of the 79 sites in the Giraffe run were collected **twice**, producing 87 mutants from 79
sites. In every duplicated pair the lower id **always survives**:

```
ModelParser.fs:67    id 51 Survived · id 52 Killed      (identical span, identical replacement)
Auth.fs:78           id 77 Survived · id 79 Killed
Routing.fs:349       id 83 Survived · id 84 Killed
EndpointRouting.fs:47 id 126 Survived · id 127 Killed
… 4 more
```

**Root cause.** `SynExpr.Lambda` carries `parsedData`, which per FCS's own docs "keeps
original parsed patterns and expression" — the pre-desugaring copy of the lambda body. The
reflection-based walk (`collectExprsAndBindings`, `RewriteCore.fs:181`) enumerates every
field of every node, so **every expression inside a `fun … ->` body is visited twice**. All
8 duplicated sites are inside lambdas; no site outside a lambda duplicated.

**Why the outer one is unkillable.** Two candidates with an identical span nest
(`nest`, `RewriteCore.fs:308`), so the second becomes a *child* of the first. `render`
applies the parent's operator swap only in the *gaps* between children — and the child
covers the parent's entire span, including its operator token. Activating the parent
therefore emits the original code: a guaranteed-survivor phantom that nothing can kill.

**Impact on the reported number.** All 8 phantoms landed in the survivor column. Giraffe's
honest score is **53 / 66 = 80.3%**, not 71.6% — 8 of the 21 "survivors" in the first report
were engine artifacts, not test gaps.

**Fix (shipped).** `collectExprsAndBindings` special-cases `SynExpr.Lambda` and walks `body`
only; candidate ids are assigned after a `List.distinctBy (Start, End, OpStart)` as a
belt-and-braces guard against any future AST case that re-reaches an expression through a
second field. Two `tests/FscRewriter.Tests` fixtures (catalog shape + per-mutant liveness
inside lambdas), revert-verified. Post-fix Giraffe re-run: 79 mutants, 0 duplicate spans,
80.3%.

### M2 — multi-mutant per site (Sel-chain dispatch) — **SHIPPED 2026-08-03**

`opSwap` was a `dict` of **one** replacement per operator (`&&`→`||`, `<`→`>=`, …) and the
schema a two-way `if Sel id = id then <mutated> else <orig>`. The C# engine emits the full
replacement set per site via a `Sel()` dispatch chain; until F# did the same, every tranche
below was capped at one mutant per site and the operators whose value comes from *which*
replacement (comparison boundaries: `<` → `<=`, `>`, `>=`) could not be expressed at all.

**Shape (shipped).** An `elif` chain, one arm per replacement — the F# spelling of the C#
ternary chain, not the `match … with | 1 -> …` this doc first sketched:

```fsharp
(if Mutato.MutantContext.Sel 12 = 12 then a <= b
 elif Mutato.MutantContext.Sel 13 = 13 then a > b
 else a < b)
```

The sketch's single `groupId` is what the `elif` buys out of: **coverage is keyed by mutant
id**, so siblings sharing one id would all read as uncovered and the orchestrator would
never schedule them. A distinct id per arm keeps the coverage contract exactly as it was —
at baseline (`ActiveId = 0`) no arm matches, so every id in the chain is still evaluated and
recorded on every pass through the site.

**Measured on Giraffe** (`385eeed`, same command as the provenance run): **79 sites → 127
mutants**, 24 relational sites × 3 arms (narrowed to 2 by #198, below) + 55
single-replacement sites. **Zero backstop
drops** — and that is a language law, not luck: F#'s `<`/`<=`/`>`/`>=` all resolve through
the same `comparison` constraint (there is no per-operator member lookup for them, unlike
`+`), so if the original site compiles every sibling does. The relational set costs nothing
at the backstop. Score moved **80.3% → 69.0%**: 10 of the 24 sites have a *surviving
boundary shift* under a killed original — genuine unpinned boundaries, previously invisible
because the one replacement the MVP emitted was the negation.

**And one of the three arms turned out to carry no information.** For `a < b`: the boundary
shift `<=` differs only at `a = b`, the direction flip `>` differs only at `a <> b`, and the
negation `>=` differs *everywhere* — so with all three emitted the negation's kill-set is the
*union* of its siblings' and one arm is redundant by construction. On Giraffe's 24 relational
sites the negation's verdict was predicted by its two siblings **24/24 times, zero
contradictions**. The three-way set shipped as-is pending
[#198](https://github.com/StuDevLabs/mutato/issues/198), which retired an arm — **the
direction flip**. See [the disposition below](#198--the-third-relational-arm-retired).

The projected **~190** assumed rows 4–5 of tranche 1 as well (the third relational sibling
was already counted here; the boolean-connective operand forcing was not, and is #187's).

### #198 — the third relational arm, retired — **SHIPPED**

M2's redundancy is real but it does **not** name the negation as the arm to drop, and the
ticket's premise that it did rested on a false reading of the C# side. `Support.cs:601-604`
emits `{boundary shift, negation}` and no direction flip; there, a test kills the shift only
by diverging at `a = b`, where the negation evaluates identically — so **in C# the negation
dominates the shift**, not the reverse. Stryker is the same pair (`LessThanBoundary` → `a <=
b`, `LessThanNegation` → `a >= b`). The redundancy is therefore F#-made: it arrived when M2
added a third arm to a pair two other implementations already agree on.

**The retired arm is the direction flip.** F# now emits `{shift, negation}`, byte-identical
to the C# engine and to Stryker. The surviving pair is a coarse probe gating a fine one — the
negation asks whether the site's result is observed at all, the shift whether the edge is
exercised — and the coarse question has to answer before the fine one means anything.

**Measured on Giraffe** (`385eeed`), the three-arm set broken out per arm across all 24
relational sites — every site classified, none ambiguous:

| arm | killed | survived | no-coverage | sole survivor at |
|---|---:|---:|---:|---:|
| boundary shift | 10 | 7 | 7 | **4 sites** |
| direction flip | 13 | 4 | 7 | **1 site** |
| negation | 14 | 3 | 7 | **0 sites** |

The negation is never a sole survivor and is predicted by its siblings 24/24 — it can be kept
only because dropping it would leave the shift alone. **The price of keeping it instead of the
flip is exactly one site**, `Streaming.fs:48`: `rawRangeHeader.Count > 1` has its shift and
its negation both killed while the flip `< 1` survives, so under the shipped pair that site
now reads fully killed and Giraffe's untested multi-range header goes unreported. That was
priced before the call, not discovered after it.

Corpus effect: **573 → 549 mutants** (1 / 7.8 → 1 / 8.2 lines). The covered score does **not**
move measurably — a like-for-like pair on one machine read 80.2% → 80.4%, against 1.5 points
of run-to-run spread between two runs of *identical* code on that same machine (80.2% and
78.7%, the load-sensitive timeout tail of
[#218](https://github.com/StuDevLabs/mutato/issues/218)). Retiring a redundant arm is a
count change, not a score change.

**Re-baseline note ([#260](https://github.com/StuDevLabs/mutato/issues/260)).** That conclusion
was stated as "no measurable movement" precisely because the spread it was measured against was
the drift, and it is vindicated: counts were never the affected quantity. **The per-arm table
above is not**. Its three columns are drift-era verdicts, and they are not re-derivable — the
arm they were used to retire no longer emits, so a fixed-engine run cannot produce the
comparison. The surviving pair reads `Comparison` 34 covered / **52.9%** today against an
implied 24 of 34 (70.6%) then. The disposition does not rest on it: the retirement was argued
from C#/Stryker parity and from the union-of-kill-sets structure, with the 24/24 as
corroboration rather than as the case.

**Not gated.** A `--relational-flip` knob was considered and declined: a gate earns its keep
by buying back a set someone needs, and nothing needs the flip — it is neither C#'s nor
Stryker's nor the cross-tool consensus set's. Retiring it lowers density on purpose, which is
the second finding (after [#192](https://github.com/StuDevLabs/mutato/issues/192)) that
mutants-per-line is a symptom rather than a target.

### M3 — layout-preserving splice (retire `collapseSafe`) — **SHIPPED**

The pre-M3 multi-line strategy collapsed the branch copies onto one line, which is only
token-safe when the slice contains no comment, no bracket, no `->`, no `let`/`match`/`fun`.

**Shipped: re-indent instead of collapse.** When copying a multi-line slice into a branch,
line 1 gets the schema opener and every continuation line of the copy gets the *same
constant indent delta*. Relative columns inside the copy are preserved exactly, and the
absolute shift is rightward — always offside-safe, and the copy sits inside `( … )` where
F# relaxes the offside rule anyway. One delta per copy, not one recomputed per line or
after each nested schema: a `match` whose second arm outdents relative to its first is a
parse error, and only a constant keeps siblings aligned. The FCS parse gate stays as the
cheap verifier; the fsc backstop stays as the final judge.

The screen shrank to the two shapes a rightward indent genuinely cannot serve, both found
by one `FSharpLexer.Tokenize` pass per source:

- **multi-line string literals** — padding lands *inside the value*, and it lands there in
  the dormant `else` arm as much as in the mutated ones, so it is a silent baseline
  behaviour change rather than a compile error the backstop could catch. (Comment trivia
  is excluded: padding a comment is a no-op, which is the whole reason M3 can keep
  commented slices. All-whitespace tokens are excluded too — the lexer emits a
  continuation line's indent run as a token that *starts on the previous line*, so
  screening on "multi-line token" alone rejects every multi-line candidate there is.)
- **line-leading `#` directives** — line-anchored, and duplicated into every arm besides.

**The rightward-safety claim has one hole, and it is not a screen shape ([#263](https://github.com/StuDevLabs/mutato/issues/263)).**
"Relative columns inside the copy are preserved exactly" is a statement about a *verbatim*
copy. The delta is `baseCol − <the SITE's start column>`, so it knows where the site moved
to and nothing about what a replacement puts in front of the site's own text — and a
replacement that **prepends** characters pushes its first line that much further right than
the pad its continuation lines get. Every offside context the first line opens then sits to
the right of the continuations it owns, which is a parse error rather than a warning. Row 9's
negation is the corpus's only such replacement (`not (` — five characters), and it is exactly
what the last parse diagnostic in the F# corpus was: `(1103,106) … offside of context started
at (1102:111)` on `CodePrinter.fs`'s multi-line `when` guard, **five columns apart**.

Fixed in `wrapSlice`, which pays the prefix back on every continuation line, so the copy is a
rigid translation again and the one-constant-delta rule is untouched. The asymmetry is worth
stating because it is what makes the fix a one-liner: **prepending is the only unsafe
direction.** A replacement that is a SUB-slice (`not e` → `e`, `Option.defaultValue d x` → `x`)
starts its first line to the *left* of the site, so its continuations come out further right
than a rigid translation would put them — and the offside rule never objects to a token that
is too far right, which is the same asymmetry that lets M3 re-indent at all.

**Measured yield: zero, and that is the finding.** Giraffe re-run after M3 produced a
mutant set *byte-identical* to M2's — 127 mutants, 0 parse-gate drops, 0 backstop drops.
Running with the screen disabled entirely produced the same 127. Giraffe's whole library
contains **2** multi-line binary-operator sites (both in `Preconditional.fs`, both already
collapse-safe), so `collapseSafe` was capping *nothing* — the "biggest cap on F# coverage
after M2" framing was wrong for the operator set we actually have. Binary infix operators
sit inside one line almost always; it is the operators that *don't yet exist* whose sites
are inherently multi-line — tranche 1's match guards, tranche 2's pipeline-stage removal
and composition-operand swap. M3 is a **precondition** for those rows, not a yield in its
own right, and the tranche ordering should not expect a bump from it.

Regression cover: `tests/FscRewriter.Tests/LayoutTests.cs` — a multi-line lambda body,
match arm, `|>` chain, list literal and both interior comment shapes (line and block) in
one snippet, **33** mutants over 21 sites, each asserted catalogued, compiling, inert at
baseline and live when selected, with zero gate drops; plus a **seventh shape** in its own
snippet for #263, a multi-line `when` guard whose inner `match` opens the offside context
the negation's prefix used to shift out from under (revert-verified: without `wrapSlice` the
gate narrows to exactly that arm and drops it, reproducing the corpus diagnostic five
columns apart). `RewriteTests.Multi_line_strings_and_directives_are_screened_not_broken` pins
what the narrowed screen still rejects.

**Optional optimization — operator-token substitution.** For *strict* binary operators
(arithmetic, comparison, equality) the schema does not need to duplicate the expression at
all. F# determines an operator's precedence and associativity from its **leading
character(s)**, so a generated operator that starts with the same character parses
identically to the original:

```fsharp
// injected, one per candidate site — id encoded in the symbol tail
let inline ( +@$ ) x y = if Mutato.MutantContext.Sel 12 = 12 then x - y else x + y
```

`a + b` → `a +@$ b` is a **single-token edit**: zero line-structure change, zero offside
risk, no code-size doubling. Two caveats: (a) `&&`/`||` must keep the duplicating schema —
a function call evaluates both operands eagerly, and Giraffe's
`isNotNull user && isNotNull user.Identity && user.Identity.IsAuthenticated` (`Auth.fs:78`)
would NRE under an eager rewrite; (b) SRTP resolution on generic operands needs the
per-site `inline` form. Ship M3's re-indent first (general), treat token substitution as a
follow-up for the hot operator families.

> **2026-08-10 — "no code-size doubling" turned out to be the small half of it.**
> [#285](https://github.com/StuDevLabs/mutato/issues/285) found the first target where the
> duplicating schema's cost is not size but **compile time, unbounded**: FSharp.Stats'
> `Fitting/NonLinearRegression.fs` (1,476 candidates in 1,270 lines, 1 per 0.86, the densest
> file in the corpus) hands F#'s trait-constraint solver N+1 copies of a constraint set it
> `open`s rather than declares, and the whole-project check never returns — against ~4.7 s
> for the same project with the other 110 files spliced. So this optimization is no longer
> only an optimization; on that shape it is the cause fix, and it is ranked as such on
> [#287](https://github.com/StuDevLabs/mutato/issues/287). Caveat (b) is now the load-bearing
> one rather than a footnote — the operands there are exactly the SRTP-generic case — and
> caveat (c) is new: it does nothing for the whole-span rows (8, 9, 11, 14…), whose sites are
> replaced wholesale by construction, so what it can buy on any target is bounded by that
> target's operator-token share.

### M4 — typed-AST tier — declined, adopted, **and shipped OFF BY DEFAULT (M6, #211)**

> **Final status: built, opt-in via `MUTATO_FSHARP_TYPES=1`, not enabled.** Measured across
> the F# corpus it changes **no output and no probe-pass count** — Giraffe keeps the same
> 218 mutants either way, Fantomas.Core is byte-identical (1,061/265/796) for 3.6s — and on
> Fantomas.FCS, the one target whose loop ever failed to converge, a typed operator screen
> would have prevented **13 of 5,205 candidates (0.25%)** for a 9.4s check. That failure was
> the named-argument defect (#208), fixed syntactically by #209: with it applied,
> Fantomas.FCS yields 4,771/5,205 in two passes. **Rows 12–13 therefore stay on the untyped
> AST under the pinned-result-type guard.** The tier is kept only for row 7, the one row
> with no syntactic proxy. Full reasoning: `docs/FSHARP-TYPED-TIER-COST.md` §5.3.
>
> The reasoning that got it built follows, and is still worth reading — it lost to the
> numbers, not to an argument.

> **Outcome: the tier IS being built.** The 2026-08-03 measurement stands; what it priced
> was wrong. It measured a **cold one-shot** against a **phantom zero baseline** (the
> backstop already spends ≥1 whole out-of-process `fsc` compile per instrumentation,
> `RewriteCore.fs:812`), and its headline ratio — "7–11× parse-only" — used a bare
> `ParseFile` loop as the denominator rather than the collection phase the engine runs.
>
> Measured warm (E37 `warm` mode, one `FSharpChecker`, production mutant sources): the
> typed check is **0.5–1.6× the untyped collect we already pay** — on Fantomas.Core it is
> **less than half** it, because that collect costs 7.7s against a bare parse of 424ms. A
> re-check after a re-splice is **2–30× cheaper** than the `fsc` probe compile it replaces,
> an untouched re-check is 1–2ms, and **FCS blames where fsc blames on 41 of 41 errors**
> (identical file, line, column, code). Net: **+2.0–2.4s per instrumentation**, ≈+1s if
> precise emission cuts the probe loop from two passes to one. Full write-up, §4–5:
> **[`docs/FSHARP-TYPED-TIER-COST.md`](FSHARP-TYPED-TIER-COST.md)**.
>
> What tipped it was not the price but what the price buys. The declining argument — "the
> backstop supplies this guarantee already" — was measured on three composition swaps in one
> file. One day later tranche-1's String row gave the first real drop-rate reading: **21%,
> four whole-file reverts**, 45 of them from a *syntactic* mis-collection and 8 from
> `isStringish` not knowing a variable's type. **On F# the unit of failure is the whole
> file**, so the value of not emitting a bad candidate scales with the file, not the
> operator — and a second front-end with a weaker capability tier forks the roadmap
> permanently, since every future row has to be re-litigated as "can this be done
> syntactically?".
>
> Rows 12–13 therefore go back to **types**: the syntactic pinned-result-type guard becomes
> an exact one. (`inline` binding bodies stay skipped wholesale by the collector,
> `RewriteCore.fs:206`, for the unrelated injected-runtime reason.)
>
> **Constraints that survive the reversal, all from the original measurement:**
> `ParseAndCheckProject` + `GetAllUsesOfAllSymbols()` is the shape to buy a check in
> (per-file costs 22–45% more); a **"lean" checker is a trap** that silently returns zero
> symbol uses; the check is whole-project and sequential so `--files`/`--since` scoping buys
> nothing; only the target project pays; 111–476MB per checker process.

The original framing follows, since it names what the tier buys.

The MVP parses only (`ParseFile`). Several of the highest-value F# operators need types:

- **same-type argument/operand swap** — the `>=>` and `>>` operand swap, DU field swap and
  tuple-element swap are type-valid *only* when the two slots share a type;
- **unit-expression detection** — the F# analogue of BlockRemoval needs to know an
  expression is `unit`-typed before replacing it with `()`;
- **`Some x → None`** needs to know the expression is an `option` construction and not a
  user function named `Some`;
- **BCL method swaps** (`.StartsWith↔.EndsWith`) want overload verification.

Cost: a full type-check pass per file, on top of the parse. Mitigation: F# already has the
**compile-error backstop against the real fsc**, which the C# engine's semantic model makes
unnecessary — meaning name-only heuristics are *affordable* in F# in a way they are not in
C#. Recommendation: ship the tranches that a syntactic proxy can carry (below, each row says
which), and gate the genuinely type-dependent ones on M4 as `not-yet`.

### M5 — carve-out registry (shared with the C# side, plus one F#-specific entry) — **SHIPPED 2026-08-04**

The C# roadmap commissions an extensible registry of never-asserted argument contexts
(exception-ctor args, `ILogger`/`Log*` args, `Trace`/`Debug.Write*`). F# reuses it —
`failwithf`/`failwith`/`invalidArg` message arguments are the same class
(`failwithf "%c is not a supported route format character." c`, `EndpointRouting.fs:36`).

**F#-specific and non-negotiable: printf format strings are G1-rejected from the String
operator.** `sprintf "{%s:int}" name` → `sprintf "" name` is a *type error*, not a mutant:
the format string is a `PrintfFormat<…>` whose type encodes the argument arity. 15 of
`EndpointRouting.fs`'s 32 string literals are format strings; 48 of Giraffe's 182. Without
this carve-out the String operator would send a quarter of its candidates into the backstop
and risk whole-file reverts. Detect syntactically: a `SynConst.String` in argument position
of `sprintf`/`printf`/`failwithf`/`kprintf`/…. Catching a format *bound* to a `PrintfFormat`
value first would need the typed tier (M4, declined — §2); a literal reached only through
such a binding is left to the backstop, not carved.

**Shipped as `carvedSpans` in `RewriteCore.fs`, together with tranche-1 row 1** — the two
went out in one change on purpose: a carve-out with no consumer cannot be measured, and M3
had just spent a whole ticket proving that machinery shipped ahead of its operators yields
nothing you can read. The registry is **positional**, not per-call: `printfFormatArg` maps
each printf-family name to the index of its format argument (0 for
`printf`/`printfn`/`sprintf`/`eprintf`/`eprintfn`/`failwithf`, 1 for
`fprintf`/`fprintfn`/`bprintf`/`kprintf`/`ksprintf`, 2 for `kfprintf`/`kbprintf`), so
`sprintf "%s" "plain"` still mutates `"plain"`. `diagnosticMessageFns` carves **every**
string argument of `failwith`/`failwithf`/`invalidArg`/`invalidOp`/`nullArg`, of the seven
`ILogger.Log*` names, of `Debug.Assert`, and of any applied name ending in `Exception` —
F# spells construction as application, so the C# `new *Exception(…)` rule becomes a suffix
test.

**A name list cannot express this law — the shape can ([#214](https://github.com/StuDevLabs/mutato/issues/214)).**
The registry above knows the BCL's thirteen printf functions, and that is the most any name
list can know: **every substantial F# codebase wraps printf**, and each wrapper escapes the
list carrying the type law with it. Fantomas.FCS spends **71 of its 90 attributable drops**
on one such wrapper — `dprintf`, the F# compiler's own debug print, 71 format literals in
`LexFilter.fs` alone — every one an `FS0001: The 'if' expression needs to have type …` on
an arm the schema could never have compiled. So the rule is now the **literal's shape**:
`hasPrintfSpecifier` carves any string argument whose text carries a conversion (`%`, flags
`[-+0 #]*`, width, `.`precision, then one of `bscdiuxXoBeEfFgGMOAat`), name-independently.
The name list stays, because it is still what makes the carve-out **positional** — a
wrapper's non-format arguments are ordinary text and keep their mutants.

`%%` is the escape for a literal percent, carries no argument, and is deliberately **not**
matched: emptying an all-`%%` literal is type-preserving, so it is a mutant, not an error.
Tuned to err **wide**, per the registry's standing asymmetry — an over-screened literal
costs one mutant, an under-screened one costs a drop and risks the whole file — and the
price is measured rather than assumed: **Giraffe 549 → 545**, all four the *same* shape,
`"%2F"`/`"%2f"` percent-encoding constants in `str.Replace("%2F", "/")` read as `%2F` the
float conversion. Those four were the cheapest mutants in the corpus in any case —
`String.Replace` throws `ArgumentException` on an empty `oldValue`, so each was killed by
any test merely *reaching* the line. Score unmoved at 80.8%.

The **second** consumer is not fixed by this either, and
[#243](https://github.com/StuDevLabs/mutato/issues/243) measured it — finding that this
paragraph, as originally written, was wrong on both counts. It attributed the *specifier-free
literal* to `isDiagnosticStatement`, which is `carvedSpans`' miss rather than that function's,
and put the population at 30. Scored on Fantomas.FCS (`--files "**/LexFilter.fs"`, 1,264
mutants), the 133 mutants on a `dprintf` line split the opposite way to the framing:

| | mutants | Survived | NoCoverage | Killed |
|---|---:|---:|---:|---:|
| `BlockRemoval` — `if debug then dprintf …` → `()` | 101 | **74** | 17 | 10 ᵃ |
| `String` — the specifier-free literal → `""` | 32 | 0 | **32** | 0 |

ᵃ Provably-equivalent mutants reported killed — fabricated, since no timing argument is needed
to rule out a real kill. **Read this as fabricated-by-something, not as
[#218](https://github.com/StuDevLabs/mutato/issues/218):** this file scores through
Fantomas.Core's NUnit3 suite, which the [exposure rule](KILL-PERCENTAGE-CAVEATS.md) clears of
the rerun drift and which measured flat over 30 reruns. Reclassified in
[`FSHARP-CORPUS.md`](FSHARP-CORPUS.md) §2.

**The specifier-free literals cost nothing**: they sit inside a `then` branch that never runs,
so all of them are no-coverage. **The cost is the statement**, and it is
`isDiagnosticStatement`'s own — see row 14's N floor below.

**[#277](https://github.com/StuDevLabs/mutato/issues/277) shipped both halves on 2026-08-11,
and re-measuring the table above corrects two of its cells and retires a third.** Same file,
same flag, today's engine, both sides of the change on one tree:

| | mutants | Survived | NoCoverage | Killed |
|---|---:|---:|---:|---:|
| `BlockRemoval` — `if debug then dprintf …` → `()` | 101 | **65** | 17 | 19 ᵃ |
| `String` — the wrapper's format argument → `""` | **30** | 0 | **30** | 0 |

ᵃ Same mechanism as before, larger: see below.

- **The `String` population is 30, not 32.** The other two are `"ODECLEND"` / `"OBLOCKEND"`
  on a `dprintf` LINE and are not format arguments at all — they are the `%s` *values*, inside
  an `if … then … else` in the argument list. They still mutate, which is the registry staying
  positional, and the count in the earlier table was a line-grep rather than an argument one.
- **The guard is a constructor parameter, not a `let`.** `LexFilter(…, debug)` does
  `let debug = debug || forceDebug` with `forceDebug = false`, and Fantomas's only
  construction (`Parse.fs:404`) passes `false`. So the branch never runs *for every test in
  this suite* — which is all the argument needs, and is weaker than the `let debug = false`
  this document recorded.
- **The Survived/Killed split is fabricated and does not reproduce.** All 84 covered
  `BlockRemoval` mutants here are equivalent under this suite: the site is the whole `if`, which
  executes on every token, and removing it changes nothing observable because the guard is
  false. Every kill among them is therefore fabricated, and the count moved **10 → 19** between
  #243's sitting and this one on the same 84 mutants. Read the 17 no-coverage as the
  reproducible cell and the other two as an instability reading. **This document used to charge
  those kills to [#218](https://github.com/StuDevLabs/mutato/issues/218)'s warm-host drift;
  that is withdrawn** — the pairing is cleared on leg 2 of the
  [exposure rule](KILL-PERCENTAGE-CAVEATS.md) and measured flat over 30 reruns, so #311 did not
  fix this. Candidates and the re-run that would settle it:
  [`FSHARP-CORPUS.md`](FSHARP-CORPUS.md) §2.

**One registry, two spellings.** The C# half is `Mutato.CscWrapper/CarveOuts.cs` (#409,
consulted by String and BlockRemoval) and the name lists are kept in
step by hand, cross-referenced in both files. Sharing them physically would mean a third
deployed assembly next to both wrappers, carrying twenty strings — the *law* is what the
front-ends share; the syntax APIs have nothing else in common.

Measured on Giraffe: **zero of the 58 backstop/parse-gate drops is attributable to a format
literal**, and the six String mutants whose literal contains a `%` are all genuine
URL-encoding data (`"%2F"`, `"%2f"`, `"%"` in `decodeSlashes` and `FormatExpressions`).

---

## 3. Default-on — Tranche 1 (highest value, ship first) — **SHIPPED 2026-08-05**

Everything here is carried by the untyped AST plus M1–M3 and M5.

Measured on Giraffe (whole library, `--tf net9.0`), rows 2–9 landing on top of #208:
**435 collected / 8 dropped / 427 kept**, from 252. Drop rate **1.8%**, **zero whole-file
reverts** — and all 8 drops are the pre-existing `+`-on-string-*variables* shape M6a's typed
tier screens (`MUTATO_FSHARP_TYPES=1`), so the seven new rows contributed **no drops at all**.
Density **1 mutant per 10.5 lines**, from 1 per 17.8. Score 75.6% → 74.9% — both drift-era
figures; the whole library on the fixed engine reads **67.5%**, and the tranche's own
conclusion survives the correction: the new rows are neither easier nor harder for this suite
than the ones already there.

| # | operator | transform | rubric walk | Giraffe sites |
|---|---|---|---|---|
| 1 | **String literal** — **SHIPPED with M5, 2026-08-04** | `"x"` → `""` (skip `""`) | G1 ✅ **with the printf carve-out (M5)** · G2 ✅ · V ✅ · N ✅ via the shared message-string carve-out | projected 134 plain (182 − 48 formats); 149 collected, 91 kept at tranche time. Today's whole-library reading: **89 covered — 53 killed / 36 survived, 59.6%** (recorded 77% on 79 covered) |
| 2 | **Boolean literal** — **SHIPPED** | `true ↔ false` | G1 ✅ · G2 ✅ · V ✅ · N ✅ · C ✅ (single-token, no layout risk) | projected 122; **36 measured** — 25 covered, **15 killed / 10 survived, 60.0%** (recorded 76%) |
| 3 | **Char literal** — **SHIPPED** | `'a'` → `'\000'` (one replacement — a char has no principled second) | G1 ✅ · G2 ✅ · V ✅ (F# format-char and parser-dispatch tables are *char*-keyed — `EndpointRouting.fs`'s two dispatch tables are pure char logic) · N ✅ | projected 21 in `EndpointRouting.fs` alone; **24 measured library-wide, only 1 of them in `EndpointRouting.fs`** (its dispatch tables are match *patterns*, not expressions) — 12 killed / 12 survived, **50%** — **unchanged by the re-baseline, to the mutant** — and **all 12 survivors sit in `FormatExpressions.fs`** (see below) |
| 4 | **Comparison / equality boundary set** — **SHIPPED with M2** | `<` → `<=`,`>`,`>=`; `=` → `<>`; and the reverse directions | inherits the shipped operator's walk | 24 sites × 2 extra = **+48 measured** |
| 5 | **Boolean-connective completion** — **SHIPPED** | `&&` → `\|\|` (M2); force each operand to the connective's NEUTRAL element — `true` under `&&`, `false` under `\|\|`. Forcing the COLLAPSING element instead turns the whole condition constant and belongs to `--force-conditionals` (§6), not here | G1 ✅ · G2 ✅ · V ✅ · N ✅ | projected 19 sites × ~2; **50 measured** — 44 covered, **22 killed / 22 survived, 50.0%** (recorded 71%). The `&&`↔`\|\|` swap M2 ships beside it (`Logical`) reads 22 covered / **86.4%** |
| 6 | **`not` removal** — **SHIPPED** | `not e` → `e` | G1 ✅ (both `bool`) · G2 ✅ · V ✅ · N ✅ · C ✅ | projected 32; **4 measured** — 4 killed, **100%**. The 32 counted `not` in prose too |
| 7 | **String-concat operand swap** — **SHIPPED** | `a + b` → `b + a` where either operand is stringish; skipped when the two operand texts are equal (a swap to itself is unkillable) | G1 ✅ (`+` on strings is total and symmetric in type) · G2 ✅ · V ✅ (order *is* the semantics for template building) · N ✅ · C ✅ (**closes the deliberate `isStringish` skip** — the engine used to drop these) | projected 17; **9 measured** — 4 killed / 3 survived / 2 no-cover, **57%**. Untyped, the row fires only where a literal or char operand gives the syntactic tell; the other 8 sites remain the backstop drops M6a's typed tier screens |
| 8 | **`Option` construction flip** — **SHIPPED** | `Some e` → `None`, **and `ValueSome e` → `ValueNone`** ([#281](https://github.com/StuDevLabs/mutato/issues/281)) | G1 ✅ (`'a option` either way; `'a voption` either way) · G2 ✅ · V ✅ (each one asks "is this branch's happy path pinned?") · N ✅ · C 🟡 (syntactic proxy for `Option.Some`, safe under the backstop; M6 makes it exact) | projected ~40; **36 measured** — 22 killed / 3 survived / 11 no-cover, **88%**, one of the two best-discriminating rows in the tranche. The `voption` spelling adds **+31 on FSharp.SystemTextJson, +40 on Fantomas.Core, +4 on FsToolkit, 0 on Giraffe**, zero drops anywhere |
| 9 | **Match-guard family** — **SHIPPED** | `when g` → `when true` (removal, spelled as an expression) and `when not (g)` | G1 ✅ · G2 ✅ · V ✅ (a guard is a hand-written predicate — the definition of a thing a suite should pin) · N ✅ | 8 sites × 2 = **16 measured** — 15 killed / 1 survived, **94%** |

**Rows 3, 6, 7, 8 and 9 came back byte-identical** on the 2026-08-21 re-baseline — Char 50.0%,
`not` removal 100%, string-concat swap 57.1%, `Option` flip 88.0%, match guard 93.8%, same
covered denominators, same kills. The relational set the table's row 4 covers reads
`Comparison` 34 / **52.9%** and `Equality` 21 / **85.7%**; it never carried a figure here.

**Tranche-1 machinery:** ~~M1~~, ~~M2~~, ~~M3~~, ~~M5~~ — all shipped.

### What the tranche taught

**Guard removal is an expression edit, not a text deletion.** The Sel-chain wraps an
*expression*; a `when` clause is not one, so deleting `when g` cannot be spelled as a
schema at all. Forcing the guard to `true` is behaviourally identical, and strictly better:
the guard's text stays in the dormant arm, so it can never make a later arm look
unreachable the way a textual deletion would (which is what row 9's original `--warn:0`
caveat was there to absorb — the caveat is now moot).

**Four of these rows replace the site's WHOLE slice** (`not e` → `e`, `Some e` → `None`, a
forced operand, a forced guard) rather than an operator token inside it, and that shape has
a phantom trap in it. `render` splices a replacement into the *gaps between a site's nested
children*, so a whole-slice replacement at a site that contains any child candidate lands in
no gap at all: every gap emits original source and the arm renders **identical to the
original** — catalogued, dispatched, unkillable. This is M1's failure reached from the other
side. `render` now takes a whole-span arm as the replacement text alone, dropping the
children from that arm (they keep their schemata in the `else` arm, which is the only place
the original text they mutate still exists). `Tranche1Tests.notted` — `not (a && b)` — nests
row 6 around row 5 around an operator site specifically to hold this down.

**One phantom screen, not seven.** A replacement textually equal to what it replaces is
filtered once, in `mk`, rather than each row re-deriving its own `""` → `""` / `when true` →
`true` / `'\000'` special case.

**The Char row's 50% is a suite gap, not operator noise.** All 12 survivors are in
`FormatExpressions.fs`, Giraffe's route-format parser, which is also where 17 of the row's 24
mutants land — the char-keyed format logic the row was ranked on, reached through a different
file than predicted. The row found the thing it was predicted to find and the suite does not
pin it. That is a finding to hand to the library, not grounds to demote the row.

**~~Giraffe's verdicts carry ±several points of noise.~~ — that was the drift, and it is gone.**
This paragraph used to read: *half of Giraffe's kills are timeouts (77 of 155 before this
tranche, 113 of 265 after) — a pre-existing hang tail… the untouched Comparison and String rows
moved 76.5% → 68.6% and 69.9% → 76.3% between two runs on identical mutants, purely from lane
composition. Read the per-row numbers above as ±5.* Every part of that is
[#298](https://github.com/StuDevLabs/mutato/issues/298)'s bug described from the outside. On the
fixed engine Giraffe scores **zero mutants by timeout** — all 449 verdict-log rows read
`kind=res` — and two back-to-back runs agree on **448 of 449**, the single flip being a `String`
mutant at `ShortGuid.fs:35:59` that is `res` both ways. The ±5 no longer applies, and the
"prefer a second corpus over a second decimal place" advice survives on its own merits rather
than as noise management.

---

## 4. Default-on — Tranche 2 (the F# headline: pipelines and combinators)

Rows 10, 11 and 14 — the untyped three — are **SHIPPED 2026-08-05**. Measured on Giraffe
(whole library, `--tf net9.0`): **524 collected / 9 dropped / 515 kept**, from 427. Drop rate
**1.7%**, **zero whole-file reverts**, and all 9 drops are the same pre-existing
`+`-on-string-*variables* shape tranche 1 left behind, so the three new rows contributed
**none**. Density **1 mutant per 8.7 lines**, from 1 per 10.5. Covered score 74.9% → 80.8% —
both drift-era readings.

**Re-baselined 2026-08-21, and one sentence of this tranche's acceptance does not survive.** It
used to read *"all three rows kill above the corpus average, which is the honest read of the
lift"*. Against the honest corpus average of **67.5%**, row 10 (85.7%) and row 14 (72.1%) clear
it and **row 11 does not — 33.3%, one kill in three**. The claim was made on a three-mutant row
and could not have been safe either way; what the re-baseline adds is that it happens to be
wrong. Nothing about row 11's disposition turns on it (its rubric walk is a type argument, and
its own cell already reads the survivor as arguably equivalent), but the tranche cannot be said
to have lifted the score uniformly.

Rows 12 and 13 — the two operand-swap rows — are **SHIPPED 2026-08-05**, and **untyped**,
because M6a landed the typed tier *opt-in and off by default*. Measured on Giraffe:
**574 collected / 27 dropped / 547 kept**, from 515. Drop rate **4.7%**, **zero whole-file
reverts**, two probe passes. Density **1 mutant per 8.2 lines**. All 18 new drops are row
12's and every one is an FS0001 on the mutated line. Row 13 ships on a **far narrower**
admission test than it was scoped for — see "What the tranche taught" below, which is where
the interesting result of this half is.

| # | operator | transform | rubric walk | Giraffe sites |
|---|---|---|---|---|
| 10 | **Module-function sibling swap** — **SHIPPED** | one table applied across `List`/`Array`/`Seq` (and `Option`/`Result` where it fits): `exists↔forall`, `head↔last`, `tryHead↔tryLast`, `find↔findBack`, `findIndex↔findIndexBack`, `tryFind↔tryFindBack`, `tryFindIndex↔tryFindIndexBack`, `sort↔sortDescending`, `sortBy↔sortByDescending`, `max↔min`, `maxBy↔minBy`, `take↔skip`, `takeWhile↔skipWhile`, `reduce↔reduceBack`; plus `Option.isSome↔isNone` and `Result.isOk↔isError`, and **`ValueOption` shares the `Option` half** ([#281](https://github.com/StuDevLabs/mutato/issues/281)) — FSharp.Core gives the struct module the same four names at the same shapes. **`fold↔foldBack` and `filter↔except` are NOT in the table** — see below | G1 ✅ (identical signatures within each pair; module-qualified so the swap is textual) · G2 ✅ · V ✅ · N ✅ (genuinely opposite semantics) · C ✅ — **the direct analogue of the shipped C# Linq-swap table** | projected 115 module-qualified calls, ~45 in swappable pairs; **14 measured** — **12 killed / 2 survived, 85.7%** (recorded 93%), still one of the best-discriminating rows in the tranche and the smallest |
| 11 | **Pipeline-stage removal** — **SHIPPED** | drop an **exactly endomorphic** stage from a `\|>` chain: `xs \|> List.rev \|> f` → `xs \|> f`; same for `sort`, `sortDescending`, `sortBy`, `sortByDescending`, `sortWith`, `distinct`, `distinctBy`, `filter p`, `where p`, `truncate n`, `take n`, `skip n`, `takeWhile p`, `skipWhile p`. `List.*`/`Array.*` only — see below | G1 ✅ (the stage's input IS the collection it returns, so the schema's two arms agree) · G2 ✅ · V ✅ · N ✅-🟡 (order- and extra-element-insensitive consumers give equivalents — the C# `Linq unwrap` row's known residual) · C ✅ (deleting a pipeline segment is a same-line text edit — **no offside risk at all**) | projected 169 `\|>` stages, ~25 removable; **3 measured** — **1 killed / 2 survived, 33.3%** (recorded 2 killed / 1 survived), and 4 more sites lost to the `Seq` exclusion. Fantomas.Core reads 16 covered / **75.0%**, which is the number to cite for this row |
| 12 | **Composition-operand swap** — **SHIPPED** | `f >> g` → `g >> f`; `f >=> g` → `g >=> f`; also `<<` and `<=<`. Matched on the operator **token**, not the mangled name, because half the row is user-defined (Kleisli). Emitted wherever the **result type is pinned** by something other than the swap — never in result position of an unannotated binding | G1 🟡 syntactic (the guard is a shape, not a type); the fsc backstop is the real gate and it holds — every drop an FS0001 on the mutated line, **no masking, no revert** · G2 ✅ · V ✅✅ (this is `applyBefore` vs `applyAfter` in `EndpointRouting.fs:316–328`) · N ✅ | 58 sites; **22 screened by the guard**, 36 collected, **18 dropped by the backstop (50%)**, **18 kept** — 1 killed / 3 survived / **14 no-coverage**. See below: Giraffe's suite does not reach the composition sites the row was ranked on |
| 13 | **Same-type argument swap** — **SHIPPED, restricted** | swap two adjacent arguments of a tupled call — .NET method, constructor, `new T(…)`, or a union case. The site is the **whole call**, never the argument list. Admitted only where the two arguments are **literals of the same `SynConst` case** | G1 ✅ on what it admits (same-class literals are same-typed by construction) · G2 ✅ · V ✅ · N ✅ measured (not the 🟡 predicted) | 149 adjacent pairs in admissible position; **135 screened by the literal rule**, 14 collected, **0 dropped**, 14 kept — **12 killed / 2 survived, 85.7%** (recorded 93%), tied with row 10 as the tranche's best discriminator |
| 14 | **Unit-expression removal** — **SHIPPED** | replace an expression in `SynExpr.Sequential` head position with `()`, spelled **`do (if … else ignore (…))`** — see below | G1 ✅ (head runs for side effects; the `ignore` wrap makes the schema type-check for a non-unit head too — FS0020, not an error) · G2 ✅ · V ✅ (the F# BlockRemoval) · N ✅ via the M5 registry (logging/`printfn` heads carved out) · C 🟡 | projected "measure"; **71 measured** — 61 covered, **44 killed / 17 survived, 72.1%** (recorded 82%), and **the row that carries the tranche**: 71 of its 88 mutants. Fantomas.Core agrees at **80.4%** on 109 |

**Row 12 came back byte-identical** on the re-baseline — 4 covered, 1 killed, 25.0%, and the
same 14 no-coverage. Its cell's reading stands: Giraffe's suite does not reach the composition
sites the row was ranked on, and that is a coverage fact rather than a verdict one.

**Tranche-2 machinery:** all five rows ship on the **untyped** AST. Rows 12–13 were re-based
on M6, the typed tier ([#211](https://github.com/StuDevLabs/mutato/issues/211)) — but M6a
landed that tier **opt-in and off by default** (`MUTATO_FSHARP_TYPES=1`), on the principle at
the head of `RewriteCore.fs`: the judge IS the emitter, and a wrong typed verdict from a
pinned FCS about code a different fsc will compile is silent where a backstop mistake is not.
So the pinned-result-type guard ships as the syntactic *shape* of the rule, and row 13 ships
restricted to what a syntactic test can prove. ~~**M6c is now the row-13 ceiling, not a
refinement of it**: an exact same-type test is the difference between 14 mutants and ~150.~~
**Measured 2026-08-06 and false — the exact test is worth ONE mutant.** See
[§ M6c: what the exact same-type test is actually worth](#m6c-what-the-exact-same-type-test-is-actually-worth).

### What the tranche taught

**A composition swap mis-types the SITE; an argument swap mis-types what the site PRODUCES —
and F# blames the consumer.** This is the finding of rows 12–13, and it is the boundary of
M4's "a type-invalid swap is blamed on the mutated line" (measured 6/6 — on composition
swaps, and it holds there: all 18 of row 12's drops are an FS0001 on the mutated line, no
masking, no revert). Row 13 was scoped to emit blind on the strength of that finding, and
blind it does not hold. Measured on Giraffe, unrestricted: **709 collected / 236 dropped
(33%) / four probe passes / two WHOLE-FILE REVERTS** — 473 kept, a net **loss** against the
515 the tranche started from. Both reverts are the producer/consumer shape:

- `portMap.Add(p, h next)` (`Routing.fs:55`) fixes the type arguments of a
  `Dictionary<_, _>` declared on the line above it. Swapped, the error lands on the
  `TryGetValue` six lines **below**.
- `KeyValuePair(kvp.Key, StringValues …)` (`EndpointRouting.fs:292`) fixes the element type
  of a `Seq.map`. Swapped, the error lands on the `|> Dictionary<string, StringValues>` that
  consumes the sequence.

Neither position is inside any mutant's span, so the backstop's only move is to revert the
file — and both are among Giraffe's richest. Hence the restriction to same-class literal
pairs, which is the largest set a *syntactic* test can prove same-typed: 14 mutants against
149 candidate pairs, and the 135 it declines are what M6c is worth in this row.

### M6c: what the exact same-type test is actually worth

*(measured 2026-08-06 on Giraffe, [#211](https://github.com/StuDevLabs/mutato/issues/211))*

**One mutant.** The exact test shipped as `sameTypeByIndex` — a canonical type key per symbol
use, compared between the two arguments — and it takes Giraffe's typed corpus from 558 to
**559**. The line above, and the M6 ticket that rested on it, priced it at ~150.

The 149 candidate pairs, tallied by what each one actually is:

| pair shape | count | admitted |
|---|---:|---:|
| both same-class literals | 14 | 14 (the syntactic rule) |
| both a value use, resolved, **same** type | 1 | **1 (the exact test)** |
| both a value use, resolved, **different** types | 30 | 0 — correctly |
| at least one side unresolvable by the index | 60 | 0 |
| one or both an application / list / `null` | 44 | 0 |

The reason is the thing the projection assumed away: **an adjacent argument pair is usually
two different types, and swapping two different types is a compile error, not a mutant.**
Of the pairs the index resolves on both sides, the ratio of same-typed to differently-typed
is 1 : 30 — `stream`/`eTag`, `path`/`StringComparison.OrdinalIgnoreCase`,
`requestDelegate`/`metadata`. Declining them is the test working, not the test failing.

The ceiling is measured too, not argued. Emitting row 13 **blind** — every admission test
removed, the compiler scoring every pair — reproduces T2b's reading exactly (**711 collected
/ 238 dropped / 473 kept, 4 probe passes**, whole-file reverts of `Routing.fs` and
`EndpointRouting.fs`) and keeps **17** Argument mutants on the 18 surviving files, against
this rule's 15. So a *perfect* oracle is worth about five more mutants than what ships, on a
corpus of 559.

**This is the roadmap's superset-estimation error for the sixth time, and the first time it
was priced into a milestone rather than into a row.** §9's rule — *grep the thing the row
actually matches, never a superset of it* — has a corollary this reading adds: a screen's
declined population is not a reservoir of mutants waiting for a better screen. It is mostly
the screen being right.

#### Re-priced against the recovery ([#237](https://github.com/StuDevLabs/mutato/issues/237), 2026-08-09) — the restriction stands and its reason changes

[#237](https://github.com/StuDevLabs/mutato/issues/237)'s acceptance asked for this row to be
re-priced once whole-file reverts stopped being the cost of a bad candidate, because the blind
reading above was two-thirds *collateral*. Blind emission on the same tree, both ways:

| Giraffe, row 13 blind, `--baseline-only` | collected | dropped | kept | probe passes | reverts |
|---|---:|---:|---:|---:|---:|
| old recovery (the reading above) | 707 | 239 | 468 | 4 | `Routing.fs`, `EndpointRouting.fs` |
| with the recovery | 707 | **163** | **544** | **1** | **none** |
| shipped (screened) | 572 | 27 | **545** | 1 | none |

**The row still loses, by one mutant, and it now loses for the right reason.** 707 − 572 = 135
extra candidates and 163 − 27 = 136 extra drops: essentially *every* blind pair is a compile
error, which is the 1 : 30 ratio in the table above restated as a measurement. What the
recovery removed is the argument that made this look close — the two whole files, the three
extra probe passes, the 42-mutant net loss. What is left is the screen simply being correct.

So the restriction is not a risk trade any more, and nothing about it is waiting on a future
mechanism. **Row 13 is closed at same-class literals plus `sameTypeByIndex` plus the callee's
signature.** The bisect's own contribution here is worth stating separately, because it is the
only real-target instance of it firing: one culprit at `EndpointRouting.fs(293,24)` —
`KeyValuePair(kvp.Key, …)` fixing a `Seq.map`'s element type, blamed on the `|> Dictionary<…>`
consuming it — narrowed to **1 of 48 live arms in 10 passes / 1,057ms**, which is what buys
back 76 of the 76.

**What M6c *is* worth is the other half of its scope: the exact pinned-result-type test.**
Removing the syntactic guard outright takes Giraffe 559 → **578** — Composition 17 → 39, the
guard's entire screened population, plus 5 Argument and 2 Unwrap — and costs one whole-file
revert (`Middleware.fs`, FS0001 on a regeneralised `HttpFunc`). So the guard is genuinely
over-screening by ~24 mutants, and an exact test that keeps the 22 compiling sites while
still screening the one poisonous one is worth roughly that. That, not row 13, is the piece
of M6c with a measured case.

**The pinned-result-type guard is worth 22 of row 12's 58 sites, and it is not optional.**
The failure it prevents is the one shape the whole backstop cannot see: a swap in result
position of an unannotated binding type-checks and silently **regeneralises** the binding —
`let compose f g = f >> g` goes from `('a -> 'b) -> ('b -> 'c) -> ('a -> 'c)` to
`('a -> 'a) -> ('a -> 'a) -> ('a -> 'a)` — so the compiler blames the first call site that
used it polymorphically, which may be in another file, where the answer is not a revert but
a **whole-project bail to pass-through**. Measured with the guard removed on the fixture
snippet: FS0001 two lines below the swap, whole file reverted, every other mutant in it lost.
The guard costs 38% of the row's sites to buy that; the typed tier would cost none of them.
Result position is not just the RHS root: a chain's inner link (`f >> g` inside `(f >> g) >>
h`) and a computation-expression's `return`/`yield` (`async { return f >> g }`) reach the
binding's signature through the same door, so the guard walks composition operands and CE
bodies too — screening only the outermost App re-admitted the exact failure it exists to
prevent (`Tranche2bTests` pins both as absences).

**A whole-span replacement is one ARM of an `if`, so it must be type-IDENTICAL to the slice
it replaces — not merely acceptable to whatever consumes the site.** This is the law behind
row 11's `List`/`Array`-only restriction, and it is stronger than the "the chain still
type-checks" reasoning the row was ranked on. `Seq.filter p` takes `#seq` and returns `seq`,
so F# coerces an `int[]` into the *original* call happily — and then the schema's two arms
come out `int array` against `int seq` and the site does not compile (FS0001, measured on
Giraffe). Position in the chain has nothing to do with it: the first attempt gated `Seq`
stages on being mid-chain, on the theory that the coercion would be reinserted at the
application, and it failed on exactly a mid-chain stage. Whether the pipeline's source is
already a `seq` is not decidable without types, which is what makes `Seq` stages a **typed-tier
row** (M6) rather than an untyped one. ~~Four Giraffe sites are waiting on it.~~ — shipped by
[#239](https://github.com/StuDevLabs/mutato/issues/239); see below for why those four sites
produce nothing and why that is the screen working.

### The exact pinned guard ([#239](https://github.com/StuDevLabs/mutato/issues/239)) — +22, and one property fix underneath it

**The exact question is about the OPERATOR, not the operands.** A swap can only move an
unannotated binding's inferred signature if it moves the *site's* type; if the composition
operator's two operand positions are the same **concrete** type, the application's type is
fixed whichever operand goes where and nothing can move. That is a fact about the operator's
own type, and asking it there is what makes it answerable: `setStatusCode 200 >=> x` has an
*application* on its left, and an application is not a symbol use, so no per-expression type
exists for it — the same boundary `sameTypeByIndex` draws, hit from the other side. Giraffe's
`>=>` is `HttpHandler -> HttpHandler -> HttpHandler` and admits; `>>` reads
`('a -> 'b) -> ('b -> 'c) -> ('a -> 'c)` at every use, because `FSharpSymbolUse` carries no
instantiation, and stays declined. That is the fail-closed direction and it costs a `>>` whose
operands happen to share a type — one mutant, never a file.

| Giraffe | collected | dropped | **kept** | Composition |
|---|---:|---:|---:|---:|
| untyped (the default) | 572 | 27 | **545** | 17 |
| typed, syntactic guard | 573 | 18 | **555** | 17 |
| typed, exact guard | 595 | **18** | **577** | **39** |

**+22 with zero whole-file reverts and no movement in the drop count** — M6c's guard-off
reading (17 → 39) reproduced *without* its `Middleware.fs` revert. All 22 are one family,
`let ok x = setStatusCode 200 >=> x`, and the one candidate of the 23 whose emission costs a file —
`Middleware.fs`'s `let func = Some >> Task.FromResult` — is still screened. The prediction and
the measurement agree exactly, which is the first time in this milestone that has happened.

**What the +22 are worth is mostly a coverage report, and that is row 12's standing result on
this library rather than a new one.** Scored: **4 killed, 18 no-coverage** — the four are
exactly the status codes the suite exercises (200, 400, 404, 406), and the mutant is a real
question there, since `x >=> setStatusCode 200` sets the code *after* the body handler has
already begun the response. The other eighteen say Giraffe's `RequestErrors`/`ServerErrors`
surface is never composed in a test. Row 12's first reading was 14 of 18 no-coverage for the
same reason. (Kill *percentages* from this run are not quoted: 259 of 404 kills are timeouts,
which is [#259](https://github.com/StuDevLabs/mutato/issues/259)'s drift — counts and coverage
are unaffected, per [#218](https://github.com/StuDevLabs/mutato/issues/218).)

**Underneath it, the sixth silent no-op, and the index had been blind to most idiomatic F#.**
`stripAbbreviations` walked `t.TypeDefinition.AbbreviatedType` — the *declaration's*
right-hand side, which carries the declaration's own generic **parameters** rather than the
use's arguments. `HttpContext option` stripped to `Option<'T>`, `canonicalType` declined
`'T`, and every type with a generic abbreviation anywhere inside it fell out of the index:
`HttpStatusCodeHandlers.fs` held **6** entries for 105 lines, four of them `string`
parameters, while the whole `HttpHandler` corpus read as unresolved. The fix is the
compiler's own `FSharpType.StripAbbreviations()`, and **on its own it changes no output at
all** (555 kept either side) — a precondition rather than a yield, which is precisely why
nothing had caught it. Sixth in the family documented at
[`FSHARP-TYPED-TIER-COST.md` §5.2](FSHARP-TYPED-TIER-COST.md), and the only one where the
wrong answer came from an FCS property that has a correct sibling.

**Row 11's `Seq` half admits nothing on Giraffe, and the reason is that the screen is
right.** `TypeIndex.Sequences` answers *is the pipe's source already a `seq`?* Of the four
sites: two are `data |> Seq.filter …` where `data: IDictionary<string, StringValues>`, so
removing the stage really would change the type and the row must decline them; the other two
have an application on the left and are declined for want of a per-expression type. The row's
projection of "7 if `Seq` were admitted" was a count of *sites*, not of admissible ones —
§9's superset error once more, this time inside a typed row. Both directions are fixtured in
`TypedGuardTests` rather than argued from the corpus.

**Row 14's site IS a statement, which no other row's is — and a computation expression has
opinions about statements that plain code does not.** Two of them, both silent until the
compile, both found on Giraffe and both now fixtured:

- A bare parenthesised expression as a CE statement is **FS0792**, "this construct is
  ambiguous as part of a computation expression". Every other row nests its schema inside a
  larger expression and never meets the rule. The fix is one prefix — the row emits
  `do (if …)` — and `do (…)` is legal in all four positions a sequential head can occupy
  (plain body, match arm, `seq`/`task` CE, loop body), so it is unconditional rather than
  CE-detected. 12 of Giraffe's files hit this.
- A **non-unit** head is legal in sequential position — it is only an **FS0020** warning, not
  an error (`sb.Append x` returns the builder, `set.Add k` a bool). The mutated arm is `()`
  (`unit`) while the original arm keeps the head's own type, so a bare `if … then () else
  <head>` fails to unify (**FS0001**) — a whole-file revert on F#. The fix wraps the original
  arm: `do (if … then () else ignore (<head>))`, which collapses it to `unit` without
  touching its side effects.
- `do!` / `let!` / `yield` / `return!` are **not expressions at all** (**FS0750**), so no
  wrapper makes them legal — and `if c then do! x` shows the screen has to test what a head
  CONTAINS, not just what it is: `a; do! b` sometimes parses as a nested `Sequential`, so
  the CE construct arrives *inside* the head's span. The screen matches on the union CASE
  NAME (`*Bang`, `YieldOrReturn*`) rather than a hand-written list of `SynExpr` cases, because
  FCS adds these over time and a case this file has never heard of must screen itself out
  rather than reach the user's build as a compile error.

**Row 14's N floor now looks through a conditional, and the wrapper behind it is discovered
per file — [#277](https://github.com/StuDevLabs/mutato/issues/277), SHIPPED 2026-08-11.**
`isDiagnosticStatement` ran `appCall` on the sequential's head, so a diagnostic call behind a
**conditional** — `if debug then dprintf …` — presented as a `SynExpr.IfThenElse`, `appCall`
returned `None`, and no name was ever consulted: not a wrapper's, and not one of the BCL
thirteen the list already holds. The floor screened `dprintf x` and did not screen
`if c then dprintf x`.

What ships is two rules that are worth nothing apart, which is why they ship together:

- **Discovery, per file and by USE.** A curried application whose **bare** string argument
  carries a conversion specifier names its callee a printf wrapper *in this file*, off the
  same shape `hasPrintfSpecifier` already computes. Curried and bare are both load-bearing:
  `str.Replace("%2F", "/")` flattens into something indistinguishable from a two-argument
  format call, and `s.Contains("%d")` wears its `Paren`. #214 declined exactly this narrowing
  for the literal carve, where under-screening costs a whole FILE; discovery's two failure
  directions each cost single mutants, so the trade that decided it there does not reach here.
  Discovery is by use rather than by declaration because `dprintf` is declared in `ildiag.fs`
  and used in `LexFilter.fs` — a declaration-side test is a cross-file pass, and under
  `--files` scoping the declaring file may not even be parsed.
- **The look-through**, entered only from an **else-less** `if` — the shape that makes a
  statement a guarded diagnostic rather than a branch — and recursive through `match`, nested
  `if`, `()` and sequences, because `LexFilter.fs` writes one of its hundred-and-one as
  `if debug then (match addBlockEnd with AddBlockEnd -> dprintf "…" | _ -> ())`.

**The boundary is a veto, and it is fail-CLOSED.** A never-returning wrapper types as `'a`,
so it fits every unit position a printer does and no use-site shape separates them there —
but `'a` also fits every VALUE position, and a printer cannot. A discovered name is therefore
admitted only if **every maximal application of it in the file discards its result**; one use
as a value is proof it is not a printer. That is what holds FSharp.SystemTextJson's `failf`
(`Printf.kprintf (JsonException >> raise)`, shape-identical to `dprintf` and opposite in
effect) out of the set, on the strength of its `| ValueNone -> failf "…"` arms. A name the
registry already knows is never discoverable at all, whatever its call sites look like —
otherwise `failwithf` discovers itself off its own format literal and walks back in through
the side door. **`if c then failwith "…"` is control flow and removing it is a real mutant**:
FSharp.Stats holds 57 such statements, argument-validation guards in a statistics library.

The direction of that asymmetry is the **inverse** of the literal carve-out's, and
deliberately so: an under-discovered wrapper costs manufactured survivors, which the score
shows, while an over-discovered one costs a real mutant, which nothing shows.

**What may be screened at all is a whitelist of five, not the registry minus the raisers
([#290](https://github.com/StuDevLabs/mutato/issues/290)).** `printfFormatArg` answers *where
the format argument is* — a type law — and says nothing about what the call does, so deriving
the screen from it admitted seven names that do something a test can see:
`kprintf`/`ksprintf`/`kfprintf`/`kbprintf` hand the formatted string to a **continuation**
(`if c then Printf.kprintf (fun s -> raise (Exception s)) "bad %d" n` is a guard, not a
print), and `fprintf`/`fprintfn`/`bprintf` write into a writer or buffer the **caller** owns.
That last one is in the corpus rather than hypothetical: `Fantomas.FCS`'s `Parse.fs` builds
the parse error a user reads with `if not foundInContext then Printf.bprintf os "…"`. The
screen is now `printf`/`printfn`/`eprintf`/`eprintfn` — this process's own console — plus
`sprintf`, which writes nowhere at all, and it bounds **both** statement forms: the bare one
read the wide registry from the day it shipped, which is the older half of the same defect.

The whitelist alone would not have held it, because **discovery is the same side door**:
every BCL printf function carries a format literal, so `Printf.bprintf sb "%s" p` discovers
`bprintf` as a wrapper of itself, and the veto has nothing to say about a `unit` writer whose
every use discards. A name the registry already knows is therefore admitted on the
whitelist's terms or not at all — discovery is for names it has never heard of, which is
`failwithf`'s rule generalised to the case it was a special case of.

**Priced at zero.** All five catalogs are **byte-identical** to the pre-#290 run — Giraffe,
Fantomas.Core, FsToolkit, FSharp.SystemTextJson and Fantomas.FCS's `LexFilter.fs` at 1,136 of
1,146 — recovery sidecars included, because the corpus's one wrapper is `dprintf`, which is
discovered rather than named, and not one of the seven appears in a screened position on any
target we hold. Two fixtures, both failing on the commit before.

**The stated limit**, fixtured as an absence: a raising wrapper used *only* in discarding
position in a file is indistinguishable from a printer and will be screened. No target in the
corpus contains one — on FSharp.SystemTextJson the two files where `failf` is used that way
put it in a single-statement `for`/member body, which is not a sequential head, so row 14
never sees the site.

Measured on Fantomas.FCS, `--files "**/LexFilter.fs"`, same tree, both sides:
**1,267 → 1,136 kept of 1,146** — exactly **101 `BlockRemoval` + 30 `String` removed and
nothing added**, no-coverage down by exactly the 17 + 30 that were no-coverage. Giraffe,
Fantomas.Core, FsToolkit and FSharp.SystemTextJson catalogs **byte-identical**, recovery
sidecars included. Corpus exposure is that one wrapper: 100 such statements in Fantomas.FCS,
**0** in Giraffe, Fantomas.Core and FsToolkit, and not one instance corpus-wide uses a
BCL-named printf — so the row's shipped kill rate was never in question, only its stated floor.
(The rate itself is **72.1%** on the re-baseline, not the 82% recorded here, and 80.4% on
Fantomas.Core. The point stands as made: this carve-out does not move it.)

**The verdict half of #243's number does not reproduce, and cannot**: see the registry
section above.

**Two of the roadmap's own fourteen sibling pairs fail G1**, and both were ranked from name
symmetry rather than from signatures: `fold ↔ foldBack` takes its folder's arguments the
other way round (`('s -> 'a -> 's) -> 's -> …` against `('a -> 's -> 's) -> …`), and
`filter ↔ except` takes the items to remove rather than a predicate. A pair that only
sometimes type-checks is the worst kind for F#, where one bad candidate costs every other
mutant in its file. Neither shipped; both have a fixture asserting their absence.

---

## 5. Default-on — Tranche 3 (BCL surface, shared with the C# tables)

F# code calls the same BCL that C# does, so the C# roadmap's tranche-1/tranche-3 tables
apply verbatim once the fsc front-end can see a method call. The backstop is the safety net
in place of the semantic model.

Rows 15–17 are **SHIPPED 2026-08-05**. Measured on Giraffe (whole library, `--tf net9.0`):
**600 collected / 27 dropped / 573 kept**, from 546. Drop rate **4.5%**, **zero whole-file
reverts**, two probe passes — and the 27 drops are byte-for-byte the 27 the tranche started
with, so **the three new rows contributed none**. Density **1 mutant per 7.8 lines**, from
1 per 8.2. The rows kill at **83%** (20 killed / 4 survived / 3 no-coverage) against a
corpus average of 81.1%. Row 18 is opt-in and moves to [#191](https://github.com/StuDevLabs/mutato/issues/191)
with the other gated rows — see below.

**Re-baselined 2026-08-21, and this is the tranche the correction *helps*.** The three rows come
back **20 killed / 4 survived / 3 no-coverage — the same mutants, the same verdicts, 83.3%** —
while the corpus average they were measured against falls from 81.1% to **67.5%**. So the margin
that justified the tranche goes from +1.9 points to **+15.8**, and it is the one tranche whose
rows were dispositioned against a number that was inflated *around* them rather than *in* them.

| # | operator | transform | rubric walk | Giraffe sites |
|---|---|---|---|---|
| 15 | **String-method swap** — **SHIPPED** | `StartsWith↔EndsWith`, `ToUpper↔ToLower` (+`Invariant`), `TrimStart↔TrimEnd`, `IndexOf↔LastIndexOf`, `PadLeft↔PadRight` | G1 ✅ by **closure under overload** (every pair is mirrored across the declaring type's whole overload set, and returns what its sibling returns) · G2 ✅ · V ✅ · N ✅ · C ✅ | 12 sites, 12 mutants — **10 killed / 1 survived / 1 no-cover, 91%**, the tranche's best |
| 16 | **`.Replace(a, b)` operand swap / no-op** — **SHIPPED** | `s.Replace("%2F", "/")` → `s.Replace("/", "%2F")` → `s` | G1 ✅ (the operand swap is row 13 admitted on the CALLEE's signature; the no-op is type-identical because `String`/`StringBuilder.Replace` return their receiver's type) · G2 ✅ · V ✅ · N ✅ | 13 calls; the swap half was **already shipping** under row 13's literal rule, so the row adds its no-op: 12 mutants, **10 killed / 2 survived, 83%** |
| 17 | **`Math.*` pairs, `DateTime`/`TimeSpan` unit swaps** — **SHIPPED** | `Math.Min↔Max`, `Floor↔Ceiling`; `AddDays↔AddHours`, `AddMinutes↔AddSeconds`, `AddYears↔AddMonths`, `TimeSpan.From*` unit swaps | G1 ✅ within each closed family (float-taking adders never pair with int-taking ones) · G2 ✅ · V ✅ · N ✅ | **0 `Math` sites**, 2 `TimeSpan.FromSeconds` — both **no-coverage**. The row is a frequency bet on a corpus that does not hold it ([#192](https://github.com/StuDevLabs/mutato/issues/192)) |
| — | **`LinqSwaps`, instance spelling** — **SHIPPED** | the C# front-end's own table (`First↔Last`, `Any↔All`, `Min↔Max`, `OrderBy↔OrderByDescending`, `Skip↔Take`, …) read as `.Method(…)` calls | inherits the C# walk | 3 sites, 1 mutant. Idiomatic F# reaches for `Seq.*` (row 10) instead — but this is the one table the tranche genuinely REUSES rather than originates |
| 18 | **`String.IsNullOrEmpty↔IsNullOrWhiteSpace`** — **SHIPPED opt-in 2026-08-05** | opt-in, as C# (N floor) | 5 projected sites, **4 measured, 4 killed** under `--blank-predicates` (§6) | **Moved to [#191](https://github.com/StuDevLabs/mutato/issues/191)**: fsc-mutato has no operator-flag plumbing at all, and #191 is the ticket that must build it for `--collection-literals` / `--pattern-constants` / `--force-conditionals`. Building one-off plumbing for a single row would be that ticket's work done twice |

### What the tranche taught

**"Reuse the C# BCL swap tables" was a false premise, and it is worth stating plainly.** The
C# front-end has exactly ONE BCL table — `LinqSwaps` in `Mutato.CscWrapper/Support.cs`. Rows
2, 11 and 12 of the C# roadmap (string methods, `Math.*`, `DateTime`/`TimeSpan`) are ranked
and unimplemented, so this tranche **originates** those tables rather than reusing them, and
the ticket's acceptance ("a pair added once should light up in both front-ends") cannot be
met from this side: the C# half does not exist, and building it is [#55](https://github.com/StuDevLabs/mutato/issues/55)'s
downstream work. The resolution is M5's, one level up: **one law, two spellings** — the
tables carry a comment saying so, and when the C# side grows them, change one and change the
other. The one table that DID transfer is `LinqSwaps`, and it produced a single mutant.

**Untyped, G1 comes from closure under overload — and it held perfectly.** The C# side proves
a swap valid by asking the semantic model for a matching overload (`SiblingExists`). This
front-end has no model, so every pair in the table has to be *closed*: mirrored across the
declaring type's whole overload set, returning what its sibling returns. That is checkable by
hand, once, at table-authoring time — and on Giraffe it produced **zero drops from 27 new
candidates**, the same result M2's relational set and row 10's collection siblings got from
the same property. Two pairs failed the check and are recorded as absences rather than
shipped:

- **`Math.Round ↔ Math.Truncate`** — `Round` has 1-, 2- and 3-argument overloads, `Truncate`
  only the 1-argument form. Not closed under arity, so the swap compiles at some sites and
  not at others — the worst kind of pair on F#, where the failure unit is the whole file.
  Same gate that kept `fold ↔ foldBack` out of row 10.
- **`Any() → All()`** — `Enumerable.All` always takes a predicate. Closed only above zero
  arguments, so the emitter screens the `()` form. This is the exact defect the C# table hit
  on Brighter and fixed with an exact arity match; untyped, the `()` argument is the only
  arity fact in reach.

**The site is the APPLICATION, never the member access — and a method group is where that
bites.** Row 10 replaces a bare `List.exists` because an F# module function IS a value. A
.NET method is not one until it is applied: a schema dispatching between two method groups
(`(if … then Math.Ceiling else Math.Floor) x`) is **FS0041, "a unique overload could not be
determined"**. Measured — the first `Math.Floor` emission rode row 10's branch and was
dropped by the backstop for exactly that.

**FCS folds `s.StartsWith` into a `LongIdent`, not a `DotGet`, and a branch that knows only
about `DotGet` collects nothing.** A dotted chain of plain identifiers — `s.StartsWith`,
`Math.Min`, `h.Inner.Replace` — arrives as ONE `SynExpr.LongIdent`; `SynExpr.DotGet` appears
only when the receiver is an expression rather than a name (`f().Trim()`, `(a + b).Replace(…)`).
The first implementation matched `DotGet` alone, compiled, passed review by eye, and produced
**zero mutants on every fixture** — the same silent-no-op failure mode M6a's two traps have,
and the reason `Tranche3Tests` asserts on catalogued mutants rather than on absence of drops.

The two spellings also differ in what the receiver IS: for `h.Inner.Replace(a, b)` the
receiver *expression* is `h` while the receiver *text* is `h.Inner`, so row 16's no-op arm is
built from a constructed range rather than from `objExpr.Range`. Built the obvious way it
would drop the `.Inner` — a mutant that compiles and means something the source never said,
which is the one failure mode no gate catches.

**Row 16's operand swap turned out to be already shipping.** Every one of Giraffe's 13
`.Replace(` calls passes two same-class literals, so row 13 was already collecting the swap;
emitting it again from row 16 would have been two catalogued mutants with one meaning. The
row therefore lands as an *admission rule* on row 13 — a callee whose signature proves its
adjacent parameters same-typed (`sameTypeArgMethods`) — plus its own no-op. The admission
rule adds nothing on Giraffe (0 sites with non-literal arguments) and is the shape that
generalises; the no-op is the whole of the row's measured value.

---

## 6. Opt-in / gated (a Stage-2 floor fails — reason named) — **SHIPPED 2026-08-05**

Shipped as [#191](https://github.com/StuDevLabs/mutato/issues/191). Five rows, five flags,
one mechanism: fsc-mutato had **no operator-flag plumbing at all** before this, which is why
tranche 3 handed row 18 here rather than building one-off plumbing for a single row.

**The mechanism.** A CLI boolean per row — the spelling `--numeric-literals` and
`--data-detail` already use, so no new UX concept — collapsing at the wrapper boundary into
ONE env entry, `MUTATO_GATED`, a CSV of flag names. `RewriteCore.Run` takes it as one
parameter and each row tests its own name at collection time. The sixth gated row costs a
table entry, not a plumbing pass through six files. It is deliberately **not** a
mutation-levels system (out of scope per [#182](https://github.com/StuDevLabs/mutato/issues/182)):
there are no tiers, only per-operator dispositions. The gate defaults CLOSED — an unset
`MUTATO_GATED` means every gated row is off, the inverse of `--filter`'s "unset means
everything", because a gated row that turned itself on when the plumbing failed is the one
failure mode the whole mechanism exists to prevent.

| operator | transform | failed floor | category | reason |
|---|---|---|---|---|
| **Collection-literal element removal** | `[ GET; HEAD ]` → `[ GET ]`; `[ x ]` → `[]` | **N** | `CollectionLiteral` | Same walk as the C# "small-initializer emptying" row. F# tilts the value up (`GET_HEAD = applyHttpVerbsToEndpoints [ GET; HEAD ]`, `EndpointRouting.fs:247`, is a *behavioural* list), but not enough to clear the floor a-priori. Flag: `--collection-literals`. Promote on measured evidence. |
| **Match-arm pattern-constant mutation** | `\| 'b' -> …` → `\| '\000' -> …` | **N** | `PatternConstant` | High value on dispatch tables (`getConstraint`, `tryGetParser`), but on large constant tables it is the F# shape of the data-table problem — needs the A3 collapse HOM before it can be default-on. Flag: `--pattern-constants`. Char and string only — see the two exclusions below. |
| **Conditional forcing** | `if c then` → `if true`/`if false` | **V** | `ForcedConditional` | Unchanged from the C# walk: coverage-shaped, not assertion-shaped, and it doubles mutants per predicate. Flag: `--force-conditionals`. The match-arm half of the C# row is row 9's guard forcing, already default-on. |
| **`Option.defaultValue d x` → `d`** | neutralize the fallback | **N** | `OptionDefault` | Observable only where the `Some` path is exercised *and* asserted; 13 sites in Giraffe, most in defaulting code whose default is the common case. Flag: `--option-defaults`, and it carries `defaultArg x d` → `d` as the same law's other spelling — plus the two `voption` spellings, `ValueOption.defaultValue` and `defaultValueArg` ([#281](https://github.com/StuDevLabs/mutato/issues/281)). Type-total: both functions return their default's own type, so the arm is type-IDENTICAL to the site. |
| **`String.IsNullOrEmpty ↔ IsNullOrWhiteSpace`** (row 18) | predicate sibling swap | **N** | `StringMethod` | Handed over from tranche 3. Same floor as C#: observable only on whitespace-only input, which suites rarely pin. Flag: `--blank-predicates`. Rides tranche 3's static-swap path unchanged — a second table the emitter consults only under the flag, rather than a disposition column on the default one. |
| **Numeric literal** | `n → n±1` | **N** | — | Unchanged. Already the shipped `--numeric-literals` semantic, and the reason numeric *pattern* constants are out of `--pattern-constants`: collecting them there would gate one row behind two flags. |

### Measured on Giraffe, 2026-08-05

Two runs, same machine, same commit. Gates off reproduces tranche 3 exactly — **573 mutants,
81.7% covered** — which is the acceptance bar that matters most here: a gated row must be
invisible when its flag is off. (That bar is met again on the fixed engine: 545 mutants gates
off, and every default-on row's covered denominator identical with the gates on.)

| | mutants | collected / dropped | covered score | density |
|---|---:|---:|---:|---:|
| gates off (default-on set) | 573 | 600 / 27 | 81.7% | 1 per 7.8 lines |
| all five gates on | **752** | 802 / 50 | **86.1%** | 1 per 5.95 lines |

| row | flag | mutants | killed / survived / no-cover | drops |
|---|---|---:|---|---:|
| Conditional forcing | `--force-conditionals` | **148** | 120 / 12 / 16 — **90.9% covered** | 0 |
| Collection-literal element removal | `--collection-literals` | 22 | 18 / **0** / 4 — **100% covered** | 0 |
| Match-arm pattern constant | `--pattern-constants` | 11 | 7 / 4 — 63.6% | **15 of its own, + 8 not its own** |
| `String.IsNullOrEmpty ↔ …WhiteSpace` | `--blank-predicates` | 4 | 4 / 0 — 100% | 0 |
| `Option.defaultValue` / `defaultArg` | `--option-defaults` | 2 | 1 / 1 | 0 |

### Re-baselined 2026-08-21 ([#260](https://github.com/StuDevLabs/mutato/issues/260)) — **this is where the drift changed a disposition**

Same five flags, same commit, fixed engine. **Every gated row's covered denominator is
byte-identical to the run above**; the 28-mutant difference in the totals is
[#198](https://github.com/StuDevLabs/mutato/issues/198)'s retired relational arm (24) and
[#214](https://github.com/StuDevLabs/mutato/issues/214)'s shape-keyed printf carve-out (4), both
count-only. Nothing here is a different set of mutants — only the verdicts moved.

| | mutants | collected / dropped | covered score |
|---|---:|---:|---:|
| gates off (default-on set) | 545 | 572 / 27 | **67.5%** |
| all five gates on | **724** | 774 / 50 | **68.0%** |

| row | flag | covered | killed / survived | honest | recorded |
|---|---|---:|---|---:|---:|
| Conditional forcing | `--force-conditionals` | 132 | 95 / 37 | **72.0%** | 90.9% |
| Collection-literal element removal | `--collection-literals` | 18 | 13 / **5** | **72.2%** | 100% |
| Match-arm pattern constant | `--pattern-constants` | 11 | 7 / 4 | **63.6%** | 63.6% |
| `String.IsNullOrEmpty ↔ …WhiteSpace` | `--blank-predicates` | 4 | **0** / 4 | **0%** | 100% |
| `Option.defaultValue` / `defaultArg` | `--option-defaults` | 2 | 1 / 1 | **50%** | 50% |

**`--blank-predicates` inverts completely.** All four mutants survive — `Core.fs:258`,
`ModelParser.fs:126`, `RequestLimitation.fs:87`, `Routing.fs:388`. The row's **N** floor said
this would happen (*"observable only on whitespace-only input, which suites rarely pin"*), the
drift-era run appeared to contradict it at 4/4 killed, and the honest reading is the floor
being right. First time a rubric floor on this map has been confirmed by a measurement that
previously looked like a refutation.

**`--collection-literals` loses the only promotion argument it had, at its own flagship site.**
The paragraph below reads its zero survivors on 18 covered mutants as *"the one genuine argument
against a floor here, since **N** is a survivor-noise floor"*. There are **five** survivors —
three in `Negotiation.fs` and, pointedly, **both arms of `EndpointRouting.fs:247`**, the
`[ GET; HEAD ]` site this row's own table cites as the reason F# tilts the value up. `[ GET ]`
and `[ HEAD ]` both survive. The argument is gone, and with it the reason this row was the
likeliest of the five to be promoted on
[#192](https://github.com/StuDevLabs/mutato/issues/192)'s corpus — a promotion now needs
evidence from somewhere, not just an absence of noise on Giraffe.

**`--force-conditionals` stops confirming anything.** 72.0% against a corpus average of 67.5%
is +4.5 points where the drift-era pair read +9.2. The **V** floor call stands — a
coverage-shaped row still belongs behind a flag — but the mechanism the number was cited for
(*"killed by any test that reaches the branch"*) predicts something near 100%, and 72% does not
show it. The row is gated on its a-priori walk now, with no measurement backing it either way.

**Four of the five rows are drop-free**, and the whole 23-drop increase is
`--pattern-constants`, isolated by a third run with only that flag on (626 collected / 50
dropped / 576 kept, against the default-on 600 / 27 / 573).

**A gated row can cost OTHER rows' mutants, and this is the first one that does.** Eight of
those 23 drops are not pattern constants at all — they are pre-existing `Some e` → `None`
mutants inside `tryGetParser` (`EndpointRouting.fs:86`), the dispatch function this row was
ranked on. Duplicating its `match` breaks the inference its arms depend on (the arms are
`Some(int >> box)`, `Some(float >> box)`, … — SRTP conversion functions whose input type the
original match pins by unification across arms), so both the row's own eight candidates there
and the eight `Option` mutants beside them fail the probe. Attributably: an FS0001 on the
mutated line each time, **zero whole-file reverts**, so the cost is bounded at the
declaration. `getConstraint` (`EndpointRouting.fs:27`), whose arms are concrete `string *
string`, duplicates cleanly and carries the row's eight surviving mutants.

The pinned-result-type guard does **not** separate the two: both functions' matches sit in
result position of an unannotated `let`, so `isPinned` would screen out the row's only working
site along with its broken one. An exact answer needs types — one more consumer for
[M6c (#211)](https://github.com/StuDevLabs/mutato/issues/211), and the same shape as row 13's.

**What the numbers are and are not evidence for.** ~~`--force-conditionals` killing at 90.9% is
not a promotion argument, it is a confirmation of its **V** floor: a coverage-shaped mutant is
killed by any test that reaches the branch, so a high kill rate is what "coverage-shaped, not
assertion-shaped" predicts. `--collection-literals` producing **zero survivors on 18 covered
mutants** is the one genuine argument against a floor here, since **N** is a survivor-noise
floor~~ — **both readings were drift artefacts and both are retired above.** The rest of the
paragraph stands, and stands harder: it is one corpus, and
[#192](https://github.com/StuDevLabs/mutato/issues/192) already holds that Giraffe cannot
distinguish "the row is weak" from "this library does not do that". Promotion waits for that
corpus. Nothing promotes on this run — and after the re-baseline, nothing on this run ever
argued for a promotion in the first place.

The 752-mutant density (1 per 5.95 lines) does **not** move §9's account: the destination is a
default-on figure, and opt-in rows are not in it. It does show what the ranked-but-gated set is
worth if a suite wants it.

### What the tranche taught

**A schema is an EXPRESSION, so no row whose site is a pattern can be spelled at all.** The
splice is `(if Mutato.MutantContext.Sel n = n then A else B)`, and no F# pattern position
admits one. `--pattern-constants` therefore takes the **whole `match` as its site** and puts
the constant in the sub-range each replacement targets — the same shape the binary-operator
row uses for its token inside an application. That is not a workaround, it is the only
spelling available, and it forecloses the whole family: DU-case pattern substitution, pattern
type-test swaps, anything else keyed on a pattern would need the same whole-match duplication
and pay the same cost. It is also the second half of this row's floor — an N-constant match
emits N+1 copies of itself, which is why the cap below matters more here than for the
collection row.

**Two candidates over one span nest, and the parent's replacement then lands in nothing.**
Found by this row and fixed for every row: `nest` sorts two candidates sharing a span into a
parent and a child, and `render` splices a sub-range replacement into the gaps *between* a
site's children — so a parent whose child covers its entire slice has no gap left and its arm
renders **identical to the original**. Catalogued, dispatched, unkillable: M1's phantom
reached from a third direction (M1 found it in duplicate lambda bodies, T1 in whole-span
rows). The answer is the one M2 already reached for replacements — **a site owns a
replacement SET, and a replacement is a range plus a text** — so `OpStart`/`OpEnd` moved from
`Cand` onto `Mut`. No shipped row could reach the collision (it needs a sub-range parent
sharing a span with a whole-span child), but every future one could. The deduplication key
followed the same move: it is `(Start, End, Category, every replacement's range and text)`,
not the head replacement's start, because a site whose replacements differ from each other —
`--pattern-constants` is the first — could otherwise agree with another candidate on its
first replacement and have its remaining ones discarded as a duplicate they are not.

**The `display` argument was never a choice.** Threading the Symbol column's left-hand side
through every row turned out to be redundant: all fourteen call sites passed the source text
at their own replacement range. It is derived in `mkAt` now, which is also what makes one
candidate's N pattern constants each report their own constant instead of the whole match.

**The data-table boundary is `DataTableMinElements = 8`, carried across from the C# front-end
verbatim** (`Mutato.CscWrapper/Support.cs`), so both front-ends draw the line in the same
place. Above it both collection literals and pattern constants are **declined out loud** in
the rewrite log — a silent cap reads as "covered everything" when it did not.

**A large literal's per-element mutants are bounded by what fsc can emit, not only by noise.**
With debug info on (Debug and Release builds alike), F# 10+ stores the whole evaluation stack in
fresh locals before each schema's `if`. A list literal compiles to nested `Cons(head, tail)`
calls, so a table of n entries with a schema per entry costs about 3n² locals in one method: a
160-pair table declares 76,801, past the CLR's limit of 65,535 (InvalidProgramException in the
static initializer). Well before that limit, the frame alone can overflow a thread's stack. An
array literal costs a constant few per schema. Collection therefore estimates each literal's
spilled locals and keeps a file's literals under 8,192 (`SpillBudget`), declining the costliest
literal's mutants first. Each declined literal is logged and counted in the recovery record's
`Excluded` rows (`large-literal`). Collapsing such a table into one mutant, as the C# front-end
does, would put mutants back on it.

**Bool pattern constants are excluded, and it is a law rather than a threshold.** A bool
pattern has exactly two constants, so negating one always produces a duplicate or unreachable
arm — FS0026, a warning most of the time and a build break under `--warnaserror`. Nothing is
lost: that mutation is row 2's wherever the bool is an expression.

**A comprehension and a literal are the same AST node.** `[ a; b ]` and `[ for x in xs -> x ]`
are both an `ArrayOrListComputed` wrapping one expression, so the collection row cannot key on
the node — it flattens the `Sequential` chain and screens the parts by union-case NAME, the
`ceConstructSpans` rule (a case list that has to compile against every FCS version cannot be
spelled as patterns). The screen is an **allow-list**, and the direction is deliberate: an
unrecognised case screens the whole literal out, costing that literal's mutants, whereas the
open direction would count a CE construct FCS adds later as an element and remove it — an
uncompilable mutant, and the unit of failure for those is the whole FILE. The list is
classified against FCS 43.12 and pinned by `Every_element_shape_a_literal_can_hold_still_collects`.

---

## 7. Not-yet (would pass the gates; blocker named)

| candidate | trigger | what flips it |
|---|---|---|
| ~~**Composition-operand swap · same-type argument swap** (rows 12–13)~~ | ~~needs-machinery~~ | **SHIPPED untyped 2026-08-05** (§4). Promoted 2026-08-03, re-based on types 2026-08-04, then shipped without them because M6a landed the tier opt-in. Row 12 is whole; **row 13's identifier case shipped 2026-08-06** under the typed tier (`sameTypeByIndex`, M6c) and is **worth one mutant on Giraffe**, ceiling 17 against the shipped 15 — the 135 declined pairs were mostly declined correctly, being pairs of *different* types. Both halves of the row are now closed. |
| **`Ok x → Error …` / Result flip** | needs-machinery | `Error` needs a value of the error type — requires type materialization (the same blocker as the C# collection-typed-return row). `Some → None` (row 8) has no such problem and ships in tranche 1. |
| **Match-arm reordering / arm-body swap** | needs-machinery | Requires exhaustiveness- and shadowing-aware analysis to avoid emitting arms the compiler rejects or silently never reaches. |
| **Computation-expression mutation** (`let!`→`let`, `return!`→`return`, `do!` removal) | needs-machinery | Not type-valid as a text swap (`let!` unwraps `M<'a>`→`'a`). A guarded form that rewrites the bind site could pass; no machinery today. 36 `task {}`/`async {}` sites in Giraffe say the frequency is there. |
| **Active-pattern result mutation** | ~~frequency +~~ **needs-machinery** | ~~Near-absent in the current F# corpus sample (Giraffe: 0). Revisit when a parser-shaped target lands.~~ **The frequency half is met, and was met by a target the corpus already held** ([#274](https://github.com/StuDevLabs/mutato/issues/274)): Fantomas.Core declares **45**, forty of them in `ASTTransformer.fs` and `CodePrinter.fs` — precisely the two files whole-file-reverted until [#237](https://github.com/StuDevLabs/mutato/issues/237), and now shipping 647/651 and 489/492 mutants. The gap was a **recovery** artefact read as a corpus one. Only machinery is left. |
| **`inline` function bodies** | needs-machinery | Deliberately skipped today (`RewriteCore.fs:219`) — inlined into consumer assemblies where the internal injected runtime is unreachable. Flips if the runtime is made public-but-hidden, or if inline bodies get a separate non-schema mutation strategy. |
| **Recursive-call structural mutation** (drop the recursive step) | needs-machinery | Termination analysis; a non-terminating mutant burns a full timeout slot each. |
| **Units-of-measure swaps** | frequency floor | Absent from the corpus so far. |

---

## 8. Rejected (a law gate fails — closed questions)

| candidate | gate | reason |
|---|---|---|
| **printf/sprintf format-string emptying** | **G1** | The format string's *type* encodes argument arity — emptying it is a type error, not a mutant. Ships as the M5 carve-out instead. |
| **`None → Some x`** | **G1** | Needs a value of the element type out of thin air. The reverse direction (row 8) is total. |
| **DU-case substitution** (`SimpleEndpoint(…)` → `MultiEndpoint(…)`) | **G1** | Different arities and field types across cases; the swap is a CE factory. Same-type *field* swap within one case (row 13) is the type-valid subset. |
| **`\|>` → `<\|` / pipeline direction flips** | **G2** | No observable behaviour change — same call, different sugar. ConfigureAwait-class. |
| **`id` insertion / `ignore` removal** | **G2** | Definitionally equivalent. |
| **`>>` → `>=>` and vice versa** | **G1** | Different types (`'a -> 'b` vs `'a -> M<'b>`). |
| **Immutable-record copy-update field drop** (`{ x with f = v }` → `x`) | **G1** | Drops a field the surrounding code's type may require to differ; and where it type-checks, it duplicates row 13's coverage at higher noise. |

---

## 9. Projection

Applying tranches 1–3 to Giraffe's library source, from the site counts measured above:

| stage | Giraffe mutants | density |
|---|---|---|
| shipped MVP, post-M1 | 79 | 1 / 57 lines |
| + M2 (full replacement sets) — **measured** | **127** | 1 / 35 |
| + M1/M2 as projected (rows 4–5 of tranche 1 folded in) | ~190 | 1 / 24 |
| + M5 / tranche-1 row 1 (String literal) — **measured** | **218** | 1 / 20.5 |
| + #208 (the named-argument screen, four files un-reverted) — **measured** | **252** | 1 / 17.8 |
| + tranche 1 rows 2–9 — **measured** (projected ~520) | **427** | **1 / 10.5** |
| + tranche 2 rows 10/11/14 — **measured** (projected ~590) | **515** | **1 / 8.7** |
| + tranche 2 rows 12–13 — **measured untyped** (projected ~640 typed) | **547** | **1 / 8.2** |
| + tranche 3 (BCL tables) — **measured** (projected ~670) | **573** | **1 / 7.8** |
| − #198 (the dominated relational arm, retired on purpose) — **measured** | **549** | 1 / 8.2 |
| − #214 (the printf carve-out keyed on shape) — **measured** | **545** | 1 / 8.2 |
| + #239's exact pinned guard, **typed tier on** — **measured** | **577** | **1 / 7.8** |

That was to land F# at the same mutant density mutato already achieves on C# (Shouldly: 1 per
6.7 lines) — the target, and a reasonable falsification test for the projection. **It does
not: the roadmap runs out of rows at 1 per 7.8.** See the tranche-3 result below.

> One bookkeeping note: re-running the tranche-2 commit on the same machine on 2026-08-05
> reproduces **546**, not the 547 recorded for it — one `Composition` candidate's worth. The
> tranche-3 delta is measured against that re-run, so it is a clean **+27, zero new drops**.

**Tranche 1's falsification result: 427 against ~520, 82% of projection — and the error is
entirely in the site counts, not the yields.** Rows 8 and 9 landed within a few percent of
their estimates (36 vs ~40, 16 vs 16). Rows 2, 3 and 6 did not, and all three miss the same
way: their "Giraffe sites" numbers came from counting *text occurrences* rather than
occurrences **in expression position, outside `inline` and `[<Literal>]` bindings**. Row 6 is
the extreme — 32 projected, **4** actual. Of Giraffe's 32 word-boundary `not`s, the large
majority are prose, in XML doc comments and message literals (`"… is not a supported route
format character."`); of the genuine ones, `isNotNull`'s is inside an `inline` binding (which
the walk skips by design, since inlined bodies land in consumer assemblies where the injected
runtime is unreachable) and `(Set.isEmpty >> not)` is a composition operand, not an
application. Rows 2 and 3 lose the same way to `| true ->` and `| 'b' ->` arms — `SynPat`,
not `SynExpr`: half of Giraffe's 144 boolean literals and half its 48 char literals sit in
pattern position. `EndpointRouting.fs`'s format-char dispatch tables — the very thing row 3
was ranked on — are the sharpest case: they are written as `| 'b' -> …` match arms, so the
file that projected 21 char sites yields **one**. The
lesson generalises to tranches 2–3: **a grep is an upper bound on a syntactic site count,
sometimes by 8×.** Take the remaining projections as ceilings.

**Tranche 2's falsification result: 515 against ~590, 87% of projection — and again the whole
error is in the site counts, in a NEW way.** Row 14, the one row whose projection said only
"measure", is the tranche: 71 of its 88 mutants. The two rows that carried a number both came
in an order of magnitude short, and neither miss is the tranche-1 shape (text occurrences vs
expression positions) — both are **a grep of a superset scaled by a guessed fraction**:

- Row 10 projected "115 module-qualified calls, ~45 in swappable pairs" and produced **14**.
  Grepping the swap table's own names, rather than all module-qualified calls, finds exactly
  14 in the library. The other ~100 calls are `map`, `iter`, `fold`, `ofSeq`, `bind` — names
  with no sibling, and *structurally* so: a pair needs two functions with one signature and
  opposite semantics, which is rare.
- Row 11 projected "169 `|>` stages, ~25 removable" and produced **3** (7 if `Seq` were
  decidable). The same structural reason, sharper: **almost every pipeline stage in idiomatic
  F# is a transform, not an endomorphism** — `|> List.map`, `|> Seq.map`, `|> List.iter`,
  `|> Seq.toList`. Removability is the rare case, not the common one.

So the rule to carry into tranche 3 is narrower than "a grep is a ceiling": **grep the thing
the row actually matches, never a superset of it.** Rows 8, 9 and 14 — the three estimated
from an AST shape rather than from a name — are the three that landed.

**Rows 12–13's falsification result: 547 against ~640, and the miss is a DIFFERENT thing
again — the capability tier, not the site count.** The ~640 was projected for the rows *on
types*; shipped untyped they add 32 against ~125. The site counts were not the problem: row
12's "17 `>>` + 4 `>=>`, ~10 endomorphic" was an undercount of the sites (58 found) and about
right on the yield (18 kept). What ate the projection is the two screens a syntactic emitter
has to run — the pinned guard (22 sites) and row 13's same-class-literal rule (135 pairs) —
and both are exactly what M6c dissolves. This is the first row where **"needs-machinery" was
the honest disposition and shipping without it costs 80% of the row**, rather than the usual
F# result of a grep over-counting.

**Tranche 3's falsification result: 573 against ~670, 86% — and the miss is a FOURTH thing,
the one that closes the projection out. The rows are not short of their sites; the roadmap is
short of rows.** Every earlier miss was an estimation error — text occurrences counted as
expression positions (tranche 1), a grepped superset scaled by a guessed fraction (tranche 2),
a row priced at its typed ceiling and shipped untyped (rows 12–13). None of those applies
here. Rows 15 and 16 landed within a mutant or two of what the source contains, and the
tranche's whole shortfall is two rows that found **nothing to mutate**:

- Row 17 projected `Math.*` pairs and `DateTime`/`TimeSpan` unit swaps against
  "`DateTimeExtensions.fs`". Giraffe's library has **no `Math.*` call at all** and two
  `TimeSpan.FromSeconds`, both in no-coverage code. The row is a frequency bet the corpus
  does not hold — the third row in three tranches to be ranked on a file the suite (or the
  library) does not exercise.
- The `.Method(` grep that bounded the tranche at 264 sites was the same superset error
  tranche 2 named, one more time: 264 is every instance call in the library, and the tables
  name **28** of them.

So the honest closing figure for the roadmap as written is **1 mutant per 7.8 lines against
the 1-per-6.7 target — 86% of the way, with no rows left in the plan.** The remaining ~100
mutants have to come from somewhere the roadmap has not ranked, and the tranche surfaced two
concrete candidates, neither of which this doc has walked through the rubric:

- **Endomorphic instance-method unwrapping generalised past `Replace`** — `s.Trim()`,
  `s.ToLowerInvariant()`, `s.Normalize()` are all `string -> string`, so the row-16 no-op
  arm is type-identical for each. Giraffe: 5 further sites, and they ask a question the
  swap does not ("is the case-insensitivity asserted at all?").
- ~~**Row 13 on types (M6c)** — 135 of 149 candidate pairs are still declined by the
  same-class-literal rule, and that is by far the largest single block of unshipped mutants
  the corpus has measured.~~ — **measured and closed**: 134 of those 135 are pairs of
  *different types*, so the exact test is worth **one** mutant
  ([#211](https://github.com/StuDevLabs/mutato/issues/211)). The block that was real is the
  pinned guard's, and it shipped at +22 ([#239](https://github.com/StuDevLabs/mutato/issues/239)).

Both are execution work for the next map, not a tranche-3 concern.

One caveat on the score. 192 of the 346 kills were **by timeout**, up from 101 of 262 under
tranche 1 ([#218](https://github.com/StuDevLabs/mutato/issues/218)), and the share moved
39% → 55% as row 14 arrived. Deleting a statement inside a `task { }` is a plausible way to
make a handler genuinely hang, so this is not obviously an artefact — but until #218 settles
it, read the covered score as ±5 and the timeout tail as the thing to look at first.

For the worked specimen, `EndpointRouting.fs`: **4 → 48** (projected ~80).

**Row 12 produced the mutants the roadmap was written around, and Giraffe's suite cannot
score them.** `applyBefore` and `applyAfter` (`EndpointRouting.fs:318–326`) differ only by
`>=>` operand order — the example that opened §1 — and both now carry a mutant. **14 of the
row's 18 land in no-coverage**, all in `EndpointRouting.fs` and `HttpStatusCodeHandlers.fs`:
no test in the 427 reaches the endpoint-configuration composition paths at all. That is the
same finding as tranche 1's Char row from the other side — the row found what it was ranked
to find and the suite does not exercise it — and it is the sharpest argument yet for #192, a
second F# corpus. Read row 12's 25% as "4 covered mutants", not as a yield.

---

## 10. Sequencing and validation

**Order of work.** ~~M1~~ → ~~M2~~ → ~~M3~~ → ~~M4~~ (measured, declined, then reversed as
M6 — §2) → ~~M5~~ (shipped with tranche-1 row 1) → ~~tranche 1~~ (all shipped) →
~~tranche 2 rows 10/11/14~~ (shipped untyped) → ~~tranche 2 rows 12–13~~ (shipped untyped,
restricted — M6c raises their ceiling) → ~~tranche 3 rows 15–17~~ (shipped untyped; row 18
moved to [#191](https://github.com/StuDevLabs/mutato/issues/191) with the other gated rows).
**Every default-on row in this roadmap is now shipped.** ~~What remains is the typed side —
row 11's `Seq` half and row 13's identifier case, both M6c~~ — the typed side is closed too:
row 13's identifier case shipped with M6a/M6c ([#211](https://github.com/StuDevLabs/mutato/issues/211)),
and row 11's `Seq` half plus the exact pinned guard shipped with
[#239](https://github.com/StuDevLabs/mutato/issues/239). What remains is rows this doc has not
yet ranked (§9), and whether the typed tier defaults on
([#241](https://github.com/StuDevLabs/mutato/issues/241)).

**Regression harness.** Every row needs a `tests/FscRewriter.Tests` snippet fixture with
per-mutant activation, following the C# ring. Three F#-specific fixture classes are
mandatory rather than nice-to-have, and all three now exist:

1. **layout** — multi-line lambda body, multi-line match arm, `|>` chain across lines, list
   literal across lines (the M3 acceptance suite, `LayoutTests.cs`);
2. **printf** — every `sprintf`/`failwithf`/`kprintf` shape, asserting zero String mutants
   on the format argument (the M5 carve-out, `CarveOutTests.cs`);
3. **duplicate-candidate** — the M1 lambda fixture (`ActivationTests.cs`).

   A fourth joined them with tranche 1: **whole-span rows** (`Tranche1Tests.cs`), which pins
   the two failure modes only that shape has — a whole-slice replacement rendered around a
   nested child (a phantom, M1's bug from the other side) and two whole-span rows landing on
   one span (`not a` as a `&&` operand; `when not flag`), which position-keyed deduplication
   silently collapsed into one.

   A fifth joined them with rows 12–13: **type escape** (`Tranche2bTests.cs`) — the swap
   whose mis-typing is blamed somewhere other than the mutated line. Two shapes, one per row:
   a composition in result position of an unannotated binding (blamed at a call site, in
   another file) and a blind argument swap that fixes an inferred type argument (blamed at
   the consumer). Both are asserted as *absences*, and both fixtures fail loudly if a guard
   is removed, because the file they sit in gets reverted and takes its other rows with it.

   A sixth joined them with tranche 3: **BCL call shape** (`Tranche3Tests.cs`). Its subject is
   not a mutation law but the AST: a `.Method(…)` call has TWO spellings that look identical
   in source (`LongIdent` for a dotted chain of names, `DotGet` for an expression receiver),
   and the receiver TEXT is not the receiver EXPRESSION when the chain is longer than one
   identifier. Both mistakes are silent — the first emits nothing at all, the second emits a
   mutant that compiles and means something the source never said — so the fixtures assert on
   catalogued mutants and on the exact replacement TEXT, never on the absence of drops. The
   two closure failures (`Any()` and `Math.Round`) are pinned as absences beside them.

**Corpus.** Giraffe is the F# reference target and should be re-run after each tranche
(`docs/REALWORLD-GIRAFFE.md`). It is a good specimen but a narrow one: web-framework code,
heavy on DUs and handler composition, light on numerics, records, and computation
expressions — **and [#274](https://github.com/StuDevLabs/mutato/issues/274) measured what that
narrowness costs the ranking.** Every row in this document was ranked on Giraffe, and Giraffe
holds **zero `ValueSome`**, so row 8 shipped keyed on the identifier `Some` alone while four of
the corpus's six targets carry `ValueOption` — 250 occurrences the row could not see. Read a
frequency floor taken on one target as a statement about that target.

**[#281](https://github.com/StuDevLabs/mutato/issues/281) closed that hole and priced what the
narrowness had cost: +75 mutants across three targets, zero on the target the row was ranked
on.** `ValueSome e` → `ValueNone` is row 8's own law one spelling further on — the two share a
category, a disposition and a fixture class, and the change is a two-entry table keyed to the
empty case of the site's *own* option type, since `option` and `voption` do not unify. What
the measurement adds to §9's account of the ranking is a **fourth spelling of the same error**:
this was not a row estimated badly, it was a row **nobody had written down**, and the reason is
the reason §9 gives for every other miss — the whole set was ranked against one library. Two
riders came free, both table entries rather than code: `ValueOption` shares row 10's sibling
table (FSharp.Core gives the struct module the same four names at the same shapes — 2 mutants
on FSharp.SystemTextJson), and the gated `--option-defaults` row takes
`ValueOption.defaultValue` and `defaultValueArg` beside `Option.defaultValue` and `defaultArg`.

Two boundaries fell out of the corpus reading and are fixtured rather than assumed. **The site
is a juxtaposed application, so a piped construction is not one** — `x |> ValueSome` and
`ValueSome <| x` are operator applications and the row does not fire on them (one site each in
FSharp.SystemTextJson; the same has always been true of `Some` and is unchanged by this row).
And **the pattern position is unspliceable by construction**, [#191](https://github.com/StuDevLabs/mutato/issues/191)'s
law — a schema is an expression — so `| ValueSome v ->` is pinned as a fixtured absence exactly
as `| Some v ->` is, and 28 of FSharp.SystemTextJson's 62 occurrences are patterns.

The broadening list is now maintained in [`FSHARP-CORPUS.md`](FSHARP-CORPUS.md) §3, as a **ranked
shortlist with a decision attached to each gap** rather than a list of libraries. Its headline
bears on this section directly: **no `not-yet` row in §7 is waiting on a corpus target any
more** — every remaining blocker there is machinery, the active-pattern row's frequency half
having been met by Fantomas.Core the day [#237](https://github.com/StuDevLabs/mutato/issues/237)
stopped reverting the two files that hold 40 of its 45 active patterns.

**The honest caveat.** Every count in section 9 is a *syntactic site count* scaled by an
a-priori estimate of how many sites each operator yields a valid mutant for. Tranche 1's
real acceptance test is the drop-rate and the survivor-noise ratio on a Giraffe re-run, not
the projection.

**First drop-rate reading, from the String row (2026-08-04).** 276 candidates collected,
**58 dropped (21%)** — the M2 relational family's zero-drop guarantee does not generalise,
exactly as expected. What the 58 are is the useful part, and only 8 of them are the
operator's own fault:

| cause | drops | new? |
|---|---|---|
| **`=` in named-argument / property-setter position** collected as `op_Equality` — `XmlWriterSettings(Indent = true, …)`, `ctx.BindFormAsync<'T>(?cultureInfo = cultureInfo)` | **45**, across 4 whole-file reverts (`HttpContextExtensions.fs` 32, `Xml.fs` 8, `ResponseCaching.fs` 4, `Json.fs` 1) | the *defect* is pre-existing; the **cost** is new, because those files had no other candidates before |
| `Middleware.fs` reverted by a compile error in another file — the unattributable-error path | 5 | new cost, known shape ([#204](https://github.com/StuDevLabs/mutato/issues/204)) |
| `+` → `-` where both operands are string-typed **variables** — `isStringish` only sees literal operands | 8 | pre-existing, unchanged; **row 7 supersedes it** by emitting an operand swap at these sites instead |

The lesson generalises past the String row: on F#, a literal operator's drop rate is
dominated not by its own type law but by **which other candidates share the file**, because
the unit of failure is the whole-file revert. Every tranche-1 row raises the value of
fixing the named-argument bug before it ships.

**Second reading, after the named-argument screen ([#208](https://github.com/StuDevLabs/mutato/issues/208), 2026-08-04).**
The screen removes the 16 bad `=` candidates at collection time, and with them both
collateral rows: **260 collected, 8 dropped (3.1%), zero whole-file reverts**, Giraffe
**218 → 252 mutants** (1 per 17.8 lines). The 8 survivors of the taxonomy are exactly the
`+`-on-string-variables row, i.e. all that is left is the operator's own type law — the
21% was never the String row's rate. Two things fall out of the shape of the fix:

- **`=` is three different things and the untyped AST spells them identically.** An
  equality test, a named argument, and an object-initialiser property setter all arrive as
  `App(op_Equality, …)`. `?ident = e` is separable outright (the LHS `LongIdent` carries
  `isOptional`); the rest is not, because `Type(Prop = v)` and `f (a = b)` differ only in
  what the head *means*. The screen keys on a method-ish head (dotted name, `DotGet`
  receiver, `Atomic` juxtaposed application, or a `New` node) or a PascalCase LHS
  identifier, and errs wide on purpose: over-screening costs one mutant, under-screening
  costs a file. On Giraffe it cost nothing — every file that already produced mutants
  produced exactly the same ones.
- **`new T(…)` is a separate AST node**, not an `App`, and both of Giraffe's surviving
  setter sites were written that way. A screen keyed only on application shapes passes the
  first round of fixtures and still reverts two real files.

The `Middleware.fs` row vanished with them: its "error blamed on another file" was
downstream of a named-argument revert, not an independent shape. [#204](https://github.com/StuDevLabs/mutato/issues/204)
is unaffected as a *question* — the recovery is still all-or-nothing — but this corpus no
longer has a live instance of it.
