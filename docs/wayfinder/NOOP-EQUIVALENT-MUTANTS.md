# No-op / equivalent-mutant suppression — false-survivor honesty

Resolves [#98](https://github.com/slang25/mutato/issues/98) (research), child of the
mutant-emission-hygiene map [#95](https://github.com/slang25/mutato/issues/95). Sits
alongside [#96](https://github.com/slang25/mutato/issues/96) /
`docs/wayfinder/CE-NOISE-AUDIT.md` and [#97](https://github.com/slang25/mutato/issues/97) /
`docs/wayfinder/PRE-EMISSION-GATING.md`. Date: 2026-07-16.

## Question

Does mutato ever emit a mutant whose replacement is **structurally identical to the
original** (an unkillable no-op false survivor), or **provably behaviour-equivalent**? And
when it *does* recognise an equivalent, does it surface a distinct status, or does it
silently vanish / count as survived (report-honesty tie-in with R5)?

## TL;DR

- **A general `AreEquivalent(original, replacement)` "filter #0" would fire zero times on
  the current operator set.** mutato is a **replacement-oriented** engine: every operator
  swaps an existing operator / literal / method-name for a *distinct* one, and the
  candidate sets are constructed to **exclude the original** (`==`→`!=` never re-emits `==`;
  LINQ targets exclude the source name; `n`→`n±1` never equals `n`). The one rewrite that
  *could* land on the original — a string literal → `""` when the string is **already
  empty** — is the one place already **explicitly guarded** (it emits `"Stryker was here!"`
  instead). Nothing else can produce a structural no-op.
- **The ticket's headline provable-equivalent classes — identity arithmetic (`x + 0`,
  `x * 1`), `x && true`, double negation, `u < 0` — mutato structurally cannot emit.**
  Those are the signature of an **operand-injection** engine (one that *adds* a `+ 0` or a
  `&& true`). mutato never introduces operands; it only swaps operators/literals in place.
  Avoided by **architecture**, not by a filter.
- **mutato already suppresses its two known equivalent-mutant *factories* at emission** —
  targeted, not general: (a) `ConfigureAwait(bool)` flip (drove 53 of 96 survivors on
  EnumerableAsyncProcessor), and (b) the numeric-literal `n±1` operator, gated **opt-in**
  precisely because it is "noisy, many equivalents." Plus the empty-string no-op guard.
  These are three existing "filter #0"-shaped suppressions — each cheap and specific.
- **The equivalents mutato *does* emit are data/context-dependent, not structurally
  provable** (boundary `<`↔`<=` on an unreachable bound, `First`↔`FirstOrDefault` on a
  never-empty sequence, `x++`↔`x--` on a counter no test asserts, void-call removal of a
  pure call). Proving any of them equivalent needs flow/purity analysis — **not a cheap
  pre-filter** — so they are accepted as the standard small survivor tax, and they read as
  genuine signal in the run logs (ParsecSharp, SuperLinq).
- **Report-honesty:** the status vocabulary is `Pending, Killed, Survived, NoCoverage,
  Timeout, CompileError` — **there is no `Equivalent` status** and no manual "ignore this
  survivor" affordance. mutato's honesty model is **suppress-at-emission** (a recognised
  equivalent is *never emitted*, so it never enters the score denominator), not
  *classify-as-equivalent*. A residual equivalent it *cannot* cheaply recognise **counts as
  `Survived`** and deflates the score — the deliberate, pessimistic-but-honest default (the
  reported score is a lower bound).

**Net: zero new engine fixes.** This is a "the design already handles it" audit — the
hypothesised structural filter would be dead code on today's operators.

## Method

Read every operator's replacement construction in `src/Mutato.CscWrapper/Support.cs`
(`SchemataRewriter`), the score/status model in `src/Mutato/Mutant.cs`,
`src/Mutato/MutantPresenter.cs`, and `src/Mutato/ReportSchema.cs`, and cross-checked
the survivor profiles in the `docs/REALWORLD-*.md` corpus. No probe fixture was needed:
the finding is that the emitters *cannot* produce the class, which is established by
construction rather than by measuring a rate.

## (a) No-op — can any operator land back on the original?

Walking every emitter (operator numbering matches
`docs/wayfinder/PRE-EMISSION-GATING.md`):

| # | operator | replacement construction | can equal original? |
| --- | --- | --- | --- |
| 1 | binary swap (`BinaryCandidates`) | candidate list **omits** the source kind (`==`→`{!=}`, `+`→`{-}`, `<`→`{<=, >=}`) | no — different `SyntaxKind` |
| 2 | boolean flip | `true`↔`false` | no — opposite token |
| 3 | string → `""` | `s.Length == 0 ? "Stryker was here!" : ""` | **guarded** — empty→empty is the *only* structural no-op any operator could emit, and it is explicitly redirected |
| 4 | numeric `n`→`n±1` (opt-in) | `Literal(v+1)`, `Literal(v-1)` | no — `v±1 ≠ v` |
| 5 | unary `!x`→`x` | drops the `!` node | no — removal changes the tree |
| 6 | LINQ sibling swap | `LinqSwaps[name]` targets **exclude** `name`; `SiblingExists` verified | no — different identifier |
| 7 | data-table collapse | trims a ≥ 9-element table to 1 element (`> DataTableMinElements`) | no — count strictly shrinks |
| 8 | compound swap | `CompoundSwap(k)` maps to a **different** assignment kind (`+=`→`-=`) | no — different operator |
| 9 | increment/decrement swap | `UnarySwap(k)` maps `++`↔`--` | no — opposite token |
| 10 | statement removal | replaced by a guard that *skips* the statement (`""` = removed) | no — removal, not identity |

**Only operator 3 (string literal) has a structural-identity risk, and it is the one
operator that already carries a no-op guard** (`Support.cs:162-163`). So a general
`SyntaxFactory.AreEquivalent(original, replacement)` gate as "filter #0" would evaluate to
`false` (i.e. drop nothing) for every mutant mutato currently emits. It protects against a
failure mode the replacement-oriented design does not have.

## (b) Provably-equivalent classes

The ticket's catalogue, adjudicated against what mutato can emit:

| class | ticket example | can mutato emit it? | disposition |
| --- | --- | --- | --- |
| identity arithmetic | `x + 0`, `x * 1` | **no** — needs operand injection; mutato swaps the *operator*, never adds a `0`/`1` operand | N/A (architecture) |
| identity logical | `x && true`, `x \| 0` | **no** — same reason | N/A (architecture) |
| double negation | `!!x` → `x` | **no** — operator 5 *removes* a `!`; it never *adds* one, and `!x`→`x` always changes behaviour | N/A (architecture) |
| always-false unsigned | `u < 0` | **only by swapping *into* it**; relational candidates are boundary/negation swaps on numeric operands that stay mostly killable near zero | won't-fix (not a clean class; data-dependent) |
| boundary equivalents | `<`↔`<=` where the bound is unreachable | **yes**, data/context-dependent | won't-fix (accepted tax) |
| LINQ default/single | `First`↔`FirstOrDefault` on a never-empty seq; `First`↔`Single` on a single-element seq | **yes**, data-dependent | won't-fix (accepted tax) |
| compound identity | `x += y`→`x -= y` where `y == 0` | **yes**, data-dependent | won't-fix (accepted tax) |
| weak-oracle update | `_version++`→`_version--` on a counter no test asserts | **yes** (real: SuperLinq's `UpdatablePriorityQueue`) | won't-fix (accepted tax) |
| pure void-call removal | dropping a side-effect-free `void` call (logging, `Debug.Assert`, `GC.KeepAlive`) | **yes** — operator 10 has no purity analysis | won't-fix (needs purity analysis) |

The clean, structurally-provable equivalents (top four rows) mutato **cannot emit**. The
equivalents it **can** emit (bottom five) are all **data- or flow-dependent** — proving them
equivalent requires whole-method flow / purity analysis, which is exactly the O(mutants)
semantic cost #97 rejected for the CE pre-filter, with the same conclusion here: **not worth
a cheap pre-filter, because there is no *cheap* check that decides them.** They present as
genuine mutation signal in the corpus:

- **ParsecSharp**: "Survivors are all genuine, high-value boundary gaps — no
  equivalent-mutant noise" (`<=`→`<`, `-`→`+` boundary survivors).
- **SuperLinq**: the `UpdatablePriorityQueue` survivor cluster — "equivalent `>=`/`>` sift
  comparisons, weak-oracle `_version++`→`_version--` … and `<`→`<=` off-by-ones. Normal for
  a data-structure/LINQ library."

### Existing targeted equivalent suppressions (the real "filter #0")

mutato already does equivalence suppression where a *whole operator×context* is a known
factory — the right granularity, since it's a compile-free syntactic test:

1. **`ConfigureAwait(bool)` flip** (`Support.cs:138-146`): `ConfigureAwait(false)`→`true`
   has no observable effect in a test host (no captured `SynchronizationContext`). Left
   unguarded it dominated async survivor lists — **53 of 96 survivors on
   EnumerableAsyncProcessor**. Suppressed at emission.
2. **Numeric-literal `n±1`** (`Support.cs:177`): gated **opt-in** (`--numeric-literals`)
   with the comment "noisy, many equivalents" — the equivalence tax is priced into a flag
   rather than paid by default.
3. **Empty-string no-op** (`Support.cs:162-163`): the sole structural-identity case,
   redirected to a marker.

## (c) Report-honesty (R5 tie-in)

Status vocabulary (`src/Mutato/Mutant.cs:5`):
`Pending, Killed, Survived, NoCoverage, Timeout, CompileError`. **No `Equivalent`.**

Score (`src/Mutato/MutantPresenter.cs:60-64`): `denom = killed + surv`,
`score = killed / denom`. `NoCoverage` and `CompileError` are **excluded from the
denominator**; `Survived` is **included**.

So the three dispositions land honestly, by different mechanisms:

- **Recognised equivalent → never emitted** (ConfigureAwait, empty-string, numeric-off): no
  mutant exists → not in `killed+surv` → **cannot deflate**. This is the honest choice —
  a never-emitted mutant is neither a false survivor nor a phantom kill.
- **CE mutant → reverted by the backstop → `CompileError`**: excluded from the denominator,
  so the backstop tax (#96) does **not** deflate the score.
- **Residual equivalent it can't cheaply recognise → `Survived`**: counted in the
  denominator, **deflates the score**, indistinguishable from a real survivor. This is the
  deliberate pessimism — the reported percentage is a **lower bound**; mutato never inflates
  a score by silently discounting a survivor it merely *suspects* is equivalent.

There is **no manual "mark equivalent / ignore this survivor" affordance** (no analogue of
Stryker's `// Stryker disable`). That is a **report-UX feature**, not an engine-correctness
defect — it belongs to a future UX/config effort, not this hygiene map's execution set
(see Out-of-scope note below).

## Dispositions

| # | finding | disposition | downstream |
| --- | --- | --- | --- |
| 1 | Structural no-op emission (replacement `AreEquivalent` original) | **won't-fix (no emitter)** — the candidate sets exclude the original by construction; the sole risk (empty-string) is already guarded. A general filter #0 would drop nothing. | Optional: a one-line assertion in `RewriteParityTests` as a **regression tripwire** *if* an operand-injection operator is ever added via #55. |
| 2 | Identity arithmetic/logical, double-negation, always-false-unsigned provable classes | **already-handled (N/A, architecture)** — replacement-oriented engine cannot emit operand-injection equivalents. | — |
| 3 | ConfigureAwait flip / numeric-literal opt-in / empty-string | **already-handled** — three existing targeted emission suppressions (`Support.cs:138-146, 177, 167-168`). | — |
| 4 | Data/flow-dependent equivalents (boundary ROR, LINQ default/single, compound-0, weak-oracle update, pure void-call removal) | **won't-fix (accepted survivor tax)** — no *cheap* check decides them (needs flow/purity analysis, the O(mutants) cost #97 rejected); they read as genuine signal in the corpus. | — |
| 5 | No `Equivalent` status; no manual "ignore survivor" affordance | **confirmed (honesty is correct); feature routed out** — the honest score is a lower bound; a manual ignore-list is a report-UX feature, not an engine fix. | **Out of scope for this map** — route to a future UX/config effort, cross-linked from #55's profiles note. |

## Confirmed gaps for the downstream execution map

**None.** No engine change is warranted by this audit:

- The structural no-op filter the ticket hypothesised (#0) would fire zero times on the
  current operators — mutato's replacement-oriented design makes it dead code.
- The clean provable-equivalent classes are un-emittable by architecture.
- The residual equivalents are un-decidable cheaply and present as genuine signal; mutato
  already prices the one noisy operator (numeric literals) as opt-in and suppresses the one
  async factory (ConfigureAwait) at emission.
- The one honest-to-name absence — a distinct `Equivalent` status / manual ignore affordance
  — is a report-UX feature, not a correctness gap, and is ruled **out of scope** for this
  hygiene map.

This is the intended outcome of an audit ticket: it confirms an already-sound area with
cited evidence and adds nothing to the execution backlog, letting that backlog stay focused
on #96/#97's two real gaps (type-gate compound-swap; `goto case` in `InConstantContext`).
