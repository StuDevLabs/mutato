# Mutato Mutator Roadmap

The curated, ranked mutator set — every candidate from the surveys walked through the
[scoring rubric](MUTATOR-RUBRIC.md) and assigned a disposition with a cited reason.

Provenance: synthesized under wayfinder [#60](https://github.com/StuDevLabs/mutato/issues/60)
(HITL grilling, 2026-07-17), closing map [#55](https://github.com/StuDevLabs/mutato/issues/55).
Inputs: the rubric ([#56](https://github.com/StuDevLabs/mutato/issues/56)/[#102](https://github.com/StuDevLabs/mutato/issues/102),
`docs/MUTATOR-RUBRIC.md`), the cross-ecosystem survey
([#57](https://github.com/StuDevLabs/mutato/issues/57), `docs/wayfinder/MUTATOR-SURVEY-ECOSYSTEMS.md`),
the Stryker.NET gap table ([#58](https://github.com/StuDevLabs/mutato/issues/58),
`docs/wayfinder/STRYKER-GAP-TABLE.md`), and the .NET API-frequency mining
([#59](https://github.com/StuDevLabs/mutato/issues/59), `docs/wayfinder/DOTNET-API-MUTATION-CANDIDATES.md`).

> **Curated, not parity.** Dispositions come from the rubric's bars (G1 type-validity, G2
> observability, `not-yet` triggers, V/N/C floors), never from tool-matching. Where this
> roadmap diverges from Stryker's defaults (conditional forcing) or exceeds them (`?.`,
> NRT-flow carve-outs), the walk says why. **Plan-only:** this doc ranks and disposes;
> implementation is a downstream execution map.

---

## Findings F1–F4 — resolved

The rubric's apply-and-flag pass left four findings for this synthesis. Verdicts:

- **F1 — String literal (`"x"→""`): stays `default-on`, gains the message-string
  carve-out.** The N-floor noise is *concentrated and contextually identifiable* — string
  literals in exception-constructor arguments and logging calls are never asserted
  (the corpus's dominant String-survivor class: Humanizer/Shouldly exception messages,
  lunr-core stop-word noise). Per the ConfigureAwait precedent, a concentrated noise source
  is carved out, not used to demote the operator. The carve-out is an **extensible registry
  of known never-asserted argument contexts** (exception ctors; `ILogger`/`Log*` extension
  args; `Trace`/`Debug.Write*`; grows as the corpus surfaces more). **The registry shipped
  2026-10-03** ([#409](https://github.com/StuDevLabs/mutato/issues/409),
  `Mutato.CscWrapper/CarveOuts.cs`, evidence in
  [`docs/wayfinder/CARVE-OUT-REGISTRY.md`](wayfinder/CARVE-OUT-REGISTRY.md)): String skips the
  literal arguments of every carved call, and `Trace`/`Debug` are matched by their resolved
  containing type, so a user look-alike is still mutated.
- **F2 — BlockRemoval: stays `default-on`, gains the diagnostics carve-out.** Removal of
  pure-diagnostic void calls — logging (`ILogger`/`Log*`), `Trace`/`Debug.Write*`,
  `GC.SuppressFinalize` — is an equivalent factory (nothing observable to assert). Carved
  out via the **same registry as F1** (one piece of machinery), **shipped 2026-10-03** (#409):
  on four targets the only catalog change was 245 removed mutants (239 `BlockRemoval`, 6 log
  message `String`s), every one a log, `Debug.Write` or `GC.SuppressFinalize` call, and all
  13 that had coverage had survived. A carved call whose operands do work keeps its removal.
  **Asserts and `ThrowIf*` guards are carved whole (reversed 2026-10-30).** F2 first kept
  their removals as genuine test gaps. They are declared invariants, and a suite is not
  required to test that one holds: a removal is unkillable on a green baseline, a flipped
  condition is killed by coverage alone, and asserts do not ship in Release. No mutant is
  emitted inside `Debug.Assert`/`Fail`, `Trace.Assert`/`Fail` or a BCL `ThrowIf*` call
  (`Carve.Invariant`; measured on fennecs, [`REALWORLD-FENNECS.md`](REALWORLD-FENNECS.md);
  reasoning in [`wayfinder/CARVE-OUT-REGISTRY.md`](wayfinder/CARVE-OUT-REGISTRY.md)).
  Hand-written `if … throw` guards are unchanged.
- **F3 — Arithmetic `%→*` asymmetry: intentional, now documented.** `%` has no semantic
  opposite; `%→*` is the standard mapping (Stryker.NET's table is identically asymmetric).
  The reverse `*→%` would introduce `DivideByZeroException` crash-noise and small-operand
  equivalents. No change.
- **F4 — DataTable: informational.** The A3 collapse is the worked template for
  `not-yet`/needs-machinery graduation. No change.

---

## The ranked roadmap

### Default-on — Tranche 1 (highest value, ship first)

| # | operator | transform | rubric walk | notes |
|---|---|---|---|---|
| 1 | **Return-value family** — **SHIPPED default-on 2026-10-19** | bool: `return e`→`return !(e)`; numeric: →`return 0` (typed to the declared type; skip a constant `0`); string: →`return ""` (skip `""`); nullable ref: →`return null` (only where the declared type admits null) | G1 ✅ (type-valid by construction; target-typed conversions refused) · G2 ✅ · V ✅ (kills only when the caller asserts the return) · N ✅ **measured** · C ✅ (`SchemataRewriter.ReturnValue`, one expression schema) | Measured ([#412](https://github.com/StuDevLabs/mutato/issues/412), [`docs/wayfinder/RETURN-VALUES.md`](wayfinder/RETURN-VALUES.md)) on LunrCore, Shouldly, Cake.Core and OpenTelemetry.Api (full suites), plus FusionCache (DI scope) held out. Per-file counts of every shipped category are identical with the operator off and on, on all five. Pooled over the full suites, survival of covered is **6.8%** (61 of 892) against the same runs' shipped **20.2%**, lower on every target. Of the 61 survivors, 26 are genuine gaps, 20 are fluent methods returning their own receiver (killed 51 times, survived 19 on Cake.Core: a real contract, low value), 11 depend on the machine the suite runs on, and 4 are equivalents. Covers block returns, expression bodies, member-assigned lambdas, and the awaited value of `async Task<T>`/`ValueTask<T>`. Refused: already-default values, mutants a shipped operator already offers (bool literal, `!x`, `==`/`!=`, numeric comparisons, string literals), `ref` returns, iterators, a non-async `Task`, null where the type does not admit it, target-typed conversions (`FormattableString`, narrowed constants), lambdas not assigned to a member, and `GetHashCode` overrides (equivalent). The corpus surfaced three compile hazards that are now refused or fixed: a directive inside the value, a value that assigns an `out` parameter, and an `#endif` after a mutated expression body (a latent guard-pass bug). Category `Return`. No flag. Collection-empty (`Array.Empty<T>()`/`[]`) stays `not-yet` (row below). |
| 2 | **String-method swap** — **SHIPPED default-on 2026-10-03** | `StartsWith↔EndsWith`, `ToUpper↔ToLower` (+`Invariant`), `TrimStart↔TrimEnd`, `PadLeft↔PadRight`, `IndexOf↔LastIndexOf` | G1 ✅ (identical signatures, overload-verified) · G2 ✅ · V ✅ · N ✅ **measured** · C ✅ (the generalised sibling swap, `SiblingSwap.cs`) | Measured ([#410](https://github.com/StuDevLabs/mutato/issues/410), [`docs/wayfinder/STRING-METHOD-SWAP.md`](wayfinder/STRING-METHOD-SWAP.md)) on LunrCore, Shouldly and Cake.Core, all full-suite. Humanizer could not be built under mutato (CS0518 in its three analyzer variants; an engine bug, recorded in the doc), so Cake.Core stood in. Per-file counts of every shipped category are identical with the operator off and on. Over two runs, survival of covered is **27.1% / 25.4%** pooled (16 and 15 of 59) against the same runs' shipped **19.2% / 19.1%**, or 1.2–1.5 standard errors. Two runs were needed because verdicts flip between runs of the same mutants (8–84 per target, as `KILL-PERCENTAGE-CAVEATS.md` records). **11 of the 18 new mutants that survived in either run are genuine gaps** (UNC and drive-root paths, glob negation, anonymous-type naming, leading-dot normalisation). The rest are single-occurrence searches (a backtick in a CLR type name, three times), case-normalised keys, one served-input agreement and one log line. One equivalence class was refused at source because the corpus surfaced it: whole-string `IndexOf(…) != -1` / `>= 0` / `is -1` existence tests, where both methods agree, were 5 of the first 10 survivors. Also refused: user look-alikes, string extensions, `MemoryExtensions`, unpaired overloads (`IndexOf(char, StringComparison)` on net10), `?.` chains and discarded results (including void lambda bodies). Category `StringMethod`, matching F# row 15 entry for entry (cross-referenced both ways). No flag. |
| 3 | **Interpolated-string flip** | `$"…{x}…"`→`$""` | inherits String's walk + **F1 carve-out** | Closes the `InterpolatedStringExpression` gap (#58 group 12). |
| — | **Carve-out registry** (machinery) — **SHIPPED 2026-10-03** | the F1+F2 shared registry of never-asserted contexts | — | The one new mechanism tranche 1 requires. [#409](https://github.com/StuDevLabs/mutato/issues/409), `CarveOuts.cs`, consulted by String and BlockRemoval: exception ctors, `ILogger` `Log*`, `Trace.*`, `Debug.Write*`, `GC.SuppressFinalize`; `Debug.Assert`/`Trace.Assert`/`*.Fail` and `ThrowIf*` guards get no mutant at all (`Invariant`, reversing F2's keep-list on 2026-10-30). Not flag-gated (it removes mutants); checked in control-catalog mode on LunrCore, Shouldly, FusionCache and OpenTelemetry.Api ([`docs/wayfinder/CARVE-OUT-REGISTRY.md`](wayfinder/CARVE-OUT-REGISTRY.md)). Cross-referenced with the F# M5 registry both ways. |

### Default-on — Tranche 2

| # | operator | transform | rubric walk | notes |
|---|---|---|---|---|
| 4 | **Null-handling family** | `a ?? b`→`a`, →`b`; `x?.M()`→`x.M()`; `??=`→`=` | G1 ✅ · G2 ✅* · V ✅ (is the null path tested?) · N ✅ **via the NRT-flow carve-out** · C 🟡 (flow-state queries) | ***The C#-novel differentiator:** skip emission where Roslyn's nullable flow analysis proves the operand non-null (the provable equivalents — ConfigureAwait-shaped, suppressed at source). Residual survivors are genuine untested-null-path gaps, consistent with F2. `?.` is unshipped by every mainstream .NET tool (Stryker marks it JS-only).* |
| 5 | **Extended Linq siblings** | `MaxBy↔MinBy`, `Order↔OrderDescending`, `SkipLast↔TakeLast`, `Append↔Prepend`, `Union↔Intersect`, `Concat↔Except`, `Count→Sum` | identical to shipped Linq walk; overload-verified | Same `LinqSwaps` table, more rows (#58 group 11). Set-op equivalence (`Union↔Intersect` on nested sets) is degenerate-data only. |
| 6 | **Linq unwrap** | `xs.Where(p)`→`xs`, `xs.Distinct()`→`xs`, `xs.Reverse()`→`xs` | G1 ✅ (same `IEnumerable<T>`, safe subset only) · N ✅-🟡 | Infection's `Unwrap*` family (#57 candidate 6, #59 shortlist 2). |
| 7 | **Pattern operators** — **SHIPPED default-on 2026-10-30** | `is↔is not` (incl. the `o is T` type test); pattern `and↔or` in is-expressions, switch arms and case patterns | direct analogs of shipped Equality/Logical · G1 ✅ (each switch-arm mutant bound alone and refused at the seam if it adds an error: CS8510/CS8120/CS0152/CS0161/CS8518) · N ✅ **measured** | Measured ([#416](https://github.com/StuDevLabs/mutato/issues/416), [`docs/wayfinder/PATTERN-OPERATORS.md`](wayfinder/PATTERN-OPERATORS.md)) on Html2Markdown, Shouldly and Cake.Core, with LunrCore held out (full suites). Per-file counts of every shipped category are identical with the operator off and on. Pooled survival of covered is **9.4%** (12 of 127) against the same runs' shipped **17.2%**, lower on every target. Survivors: 5 are Shouldly's numeric-tower dispatch (near-equivalent), the rest genuine single gaps. Refused: an is-expression that declares a variable, a combinator flip whose node declares one (CS8780), `or→and` between constants (never matches; one always-false mutant per chain link), a returned bool is-expression (Return already negates it), directives in the site. A switch is the site and each mutant carries a copy, capped at 8 mutants per switch. Category `Pattern`. No flag. Closes #58 groups 2–3. |
| 8 | **Numeric unary** | `-x↔+x`, `~x→x` | analog of shipped `!x→x` | Completes Unary (#58 group 8). |
| 9 | **Non-void call removal (statement position)** — **SHIPPED opt-in 2026-10-30** (re-disposed by measurement; floor **N**, composition) | `F();` removed where the result is discarded | G1 ✅ (value discarded → type-irrelevant; `out var`/outer-`out` refused) · inherits **F2 carve-out** · N ❌ **measured** | Extension of BlockRemoval; closes the "void calls only" gap without value substitution. Measured ([#418](https://github.com/StuDevLabs/mutato/issues/418), [`docs/wayfinder/CALL-REMOVAL.md`](wayfinder/CALL-REMOVAL.md)) on Html2Markdown, LunrCore, Shouldly and Cake.Core, plus OpenTelemetry.Api held out, all full suites. Per-file counts of every shipped category are identical off and on. Pooled survival of covered is **9.6%** (30 of 311) against the same runs' shipped **17.9%**, so the rate passes, but the composition fails: **11 of 30 survivors are genuine, 19 repeat state another statement already establishes** (a pool cleared on both `Rent` and `Return`, a JSON reader advanced to the token it is on, a stack popped before its context is dropped, `EnsureCapacity`), which no registry context can spell. Html2Markdown's three Stryker-only survivors all reproduce (1 genuine, the `Clear()` pair equivalent). One mutant per statement (a fluent chain is removed once); never on the same statement as BlockRemoval. **What flips it:** composition on more full-suite targets, or a way to recognise a call that repeats established state; not a return-type split. The fluent subset (return type is the receiver's) survives at only **3.2%** over 219 covered, but 4 of its 7 survivors are equivalent too (the `Clear()` pair among them). Category `CallRemoval`. Flag: `--call-removal`, the third gated row csc-mutato honours. |

### Default-on — Tranche 3 (infra generalization: static/bcl method-pair swaps)

| # | operator | transform | notes |
|---|---|---|---|
| 10 | **Bitwise completions** | `<<↔>>`, `^`-family swaps, `^=`/shift-assignments | Corpus has genuinely bit-heavy targets (dotnet-aes-extra). #58 groups 5/14. |
| 11 | **`Math.*` pairs** | `Min↔Max`, `Floor↔Ceiling`, `Round↔Truncate` | Static-pair generalization of the swap infra. Clean opposites, G1-safe. |
| 12 | **`DateTime`/`TimeSpan` unit swaps** | `AddDays↔AddHours`, `FromSeconds↔FromMinutes`, component swaps | Clean flips, G1-safe. The corpus under-samples date-heavy domains (noted honestly per #59); general-idiom frequency carries the case. |

### Opt-in / gated (a Stage-2 floor fails — reason named)

| operator | transform | failed floor | reason |
|---|---|---|---|
| **Conditional forcing** — **C# measured per sub-shape 2026-10-30; the bare-bool ternary SHIPPED default-on** | `if (c)`→`if (true)`/`if (false)`; ternary/loop analogs | **V** (general case); **N** / composition per sub-shape | **Split by sub-shape and measured** ([#453](https://github.com/StuDevLabs/mutato/issues/453), [`docs/wayfinder/FORCE-CONDITIONALS.md`](wayfinder/FORCE-CONDITIONALS.md), four full-suite targets, no file reverted). The blanket verdict holds for the row as a whole, which adds 37% to the mutant count and survives at **19.7%** against the same runs' shipped **17.4%**. It does **not** hold for the one sub-shape no shipped operator touches. **A ternary whose condition is a bare bool** (`ctx.IsInList ? a : b`) survives at **19.5%** (25/128), at the shipped rate on Shouldly and Cake.Core. 23 of 25 survivors have no shipped survivor at the site, about half are plain test gaps (incl. Html2Markdown's Stryker-only `IsInList` pair), and a fifth each are machine-dependent and message text: the return-value family's make-up. It costs +2.2% mutants. **Default-on**, under `ForcedConditional`. **Everything else stays opt-in behind `--force-conditionals`**, now honoured by csc-mutato as well as fsc-mutato (`GatedOperators.HonouredBy`): non-bare ternaries (26.7%, N), else-less `if` (~20%, N, with repeats of one gap, cancellation polls, and idempotent bodies), `if`/`else` (14.6%, but composition fails: mostly message text and vendored code), and loops forced false (8.7%, V: coverage-shaped kills, 8 of 11 survivors already flagged). Loops forced **true** are not offered: only the loop guard ends them. The #357 carve-out stands: force-FALSE on an else-less jump-bodied `if` IS guard removal, ships as `--guard-removal`, and this row never emits it. |
| **`IsNullOrEmpty↔IsNullOrWhiteSpace`** | predicate sibling swap | **N** | Observable only on whitespace-only inputs, which suites rarely pin → survivor-leaning. |
| **Small-initializer emptying** | `{…}`→`{}`, `[…]`→`[]`, `[]`→`[default]` for sub-DataTable-threshold initializers | **N** | Empty-collection handling is rarely asserted; the DataTable experience says collection-content mutants are noise-prone until machinery proves otherwise. Large tables remain covered by the A3 collapse (default-on). |
| *(existing)* **Numeric literal `n→n±1`** | `--numeric-literals` | **N** | Unchanged from rubric walk (magic constants/buffer sizes flood survivors). |
| **Guard-clause removal** — **SHIPPED opt-in 2026-08-30** | delete an else-less `if` whose whole body is a jump: `if (x is null) throw …;` / `if (!Enabled) return;` | **N** | **Moved here from `rejected`** ([#357](https://github.com/StuDevLabs/mutato/issues/357), [`docs/wayfinder/GUARD-CLAUSE-REMOVAL.md`](wayfinder/GUARD-CLAUSE-REMOVAL.md)). The old rejection is struck on BOTH counts — its premise was false (`BlockRemoval` needs a void *invocation*, `Support.cs:481`, so it never sees a nested `throw`; #354 counts that idiom outnumbering the covered one **2.9×**) and *redundancy is not a gate at all* (see the rubric note below). **V clears, measured**: #354's "76.5% already reachable" is a REACH number — a flipped guard fires on VALID input so any happy-path test kills it (coverage-shaped), while a REMOVED guard is killable only by a test that asserts the rejection (assertion-shaped). Disjoint populations. On OpenMcdf and Shouldly, **20/22 and 39/79 removal survivors were flagged by no shipped mutant at the same site**, and ~a quarter are the only survivor in their method. **N is the floor it fails**: survival of covered runs **16.8%** and **35.9%** against the same runs' shipped sets at 7.1% and 19.7% — noisier than `BlockRemoval` (F2, the weakest-N `default-on` row) on both, and 4× on Shouldly. Two equivalence classes named and neither is syntactic: **fast-path/dispatch guards** (both paths agree by design) and **a null guard in front of a BCL call that re-throws the same type**. Flow-validity does NOT gate it, unlike the general jump-removal row below: the schema keeps the statement and makes it conditional, so CS0161 cannot fire — compiled, not argued, in `tests/Rewriter.Tests/GuardRemovalTests.cs`. Two carve-outs keep G1: no `else` (dropping both arms deletes every return) and **no variable-declaring condition** (`if (v is not string t) return;` scopes `t` to the ENCLOSING block, so the schema's wrapper block turns every later use into an unattributable CS0103 and the backstop reverts the whole file — the same reason `BlockRemoval` refuses `M(out var x);`). Flag: `--guard-removal`, **the first gated row csc-mutato honours** (`GatedOperators.HonouredBy`). |
| **Assignment removal** — **SHIPPED opt-in 2026-09-03** | delete a simple assignment statement: `_x = x;`, `this.Prop = value;`, `items[i] = v;` | **N** (close call) | The largest blind shape in real C# ([#354](https://github.com/StuDevLabs/mutato/issues/354): **12.38 sites/kLOC**, 38 of 38 targets, more blind sites than the other three shapes combined) now has an operator ([#361](https://github.com/StuDevLabs/mutato/issues/361), [`docs/wayfinder/ASSIGNMENT-REMOVAL.md`](wayfinder/ASSIGNMENT-REMOVAL.md)). **G1 is answered by Roslyn's definite-assignment analysis, not by scoping**: a local or parameter is removable exactly when `AnalyzeDataFlow(stmt).DefinitelyAssignedOnEntry` already holds it, so CS0165 cannot fire and the operator reaches 78–89% of every assignment statement; and a value-type field is refused unless its RECEIVER is definitely assigned too (`Pair p; p.A = 1;` is what assigns `p`, so a conditional write is CS0170/CS0177); refusals for nested writes, `out` args, `stackalloc`/ref-like targets, struct-ctor fields and un-assigned struct receivers compiled in `AssignmentRemovalTests`, and per-file shipped counts byte-identical with the flag on and off across three targets (no revert). **V clears, measured**: 74–86% of covered removal sites have no shipped mutant in the statement at all, **26/27** (Shouldly) and **5/9** (OpenMcdf) survivors have no shipped survivor at the site, and ctor parameter-to-field writes are killed at 83–100% on full suites — the audited-sample prediction held. **N is the close call, and the rate is NOT the reason**: survival of covered is **18.4%** against the shipped set's 15.8% on Shouldly and **2.8%** against 9.2% on OpenMcdf (pooled 7.6% vs 13.2%) — at or under the shipped set, unlike guard removal's 2×. The *composition* is: 14 of Shouldly's 27 survivors are one idiom — a parameter re-normalised (`actualExpression = actualExpression.NormalizeDelegateExpression();`) whose only reader is a failure message — F1's family in a slot the carve-out registry cannot spell; plus dirty-flag / `Dispose`-nulling bookkeeping and write-only data carriers (a vendored `JetBrainsAnnotations.cs`). Roughly a third of Shouldly's and half of OpenMcdf's survivors are genuine gaps (`AggregateException` unwraps, `Tolerance.mode`, `Fat[RangeLockSectorId]`), so under the rubric's conservatism a middling-N row lands here. **The options-object worry is a property of the scope, not the shape**: under FusionCache's 47-test DI scope `ctor property` writes survive at 88% (48 of the 92 are literal defaults nobody reads), on full suites the same label survives at 9% and 0% — and `FusionCacheOptions.cs` goes from 21 mutants in lines 72–108 to 59 across 64–387. **What flips it to `default-on`**: survivor composition on ≥5 full-suite targets reading predominantly genuine, or a spelling for the message-shaping class the registry can hold; not a lower rate. Flag: `--assignment-removal`, the second gated row csc-mutato honours. |
| **C# pattern constants** — **SHIPPED opt-in 2026-10-30** | a string/char literal inside a pattern → `""` / `'\0'`: `is "ul" or "ol"`, `{ LocalName: "b" }`, switch arms, `case "x":` | **N** | The C# half of F#'s `--pattern-constants` row: same flag, category (`PatternConstant`), literal law (string/char only; bool, numeric and named constants out) and site rule (the whole switch, capped at 8). Measured ([#454](https://github.com/StuDevLabs/mutato/issues/454), [`docs/wayfinder/PATTERN-OPERATORS.md`](wayfinder/PATTERN-OPERATORS.md)) on the same four targets, per-file shipped counts unchanged. **V clears**: it reaches **7 of 7** of Html2Markdown's Stryker-only pattern survivors, all genuine. **N fails**: survival of covered is **43.9%** (25 of 57) against the shipped 17.2%, and on Shouldly the survivors gather in name-dispatch lists: one untested type-name list blanked seven times, and message-generator routing (F1's family). Dropping an `or` alternative was measured as the alternative shape and lost: on shared sites it behaves the same as the blank, and its own sites (type/enum alternatives) were mostly fast-path equivalents. **What flips it**: a collapse HOM for a k-constant `or` chain (the A3 answer), or a carve-out for message-generator routing, then re-measure. Flag: `--pattern-constants`, honoured by both front-ends. |
| *(existing)* **DataTable per-element detail** | `--data-detail` | **N, C** | Unchanged; score-excluded data-coverage bucket. |

### Not-yet (would pass the gates; blocker named)

| candidate | trigger | what flips it |
|---|---|---|
| **Jump/`return`/`throw`/`yield` removal** | needs-machinery | Flow-validity analysis (removal must not create CS0161 "not all code paths return" / unreachable-code CEs) — the CE-prone tier every surveyed tool gates. |
| **Collection-typed return emptying** | needs-machinery | Type-materialization for arbitrary collection returns (accessible empty construction); joins the return-value family when proven. |
| **Initializer-member removal** (`A = A,` in `new T { … }` → dropped) | frequency + needs-machinery | **0.79 inert initializer members per kLOC** at the median target, 0.5 per 100 emitted mutants, absent in 10 of 38 ([#354](https://github.com/StuDevLabs/mutato/issues/354), `docs/wayfinder/ASSIGNMENT-SHAPED-CORPUS.md`). Frequency shelves the **corpus-wide default-on** form only: the shape is the most *concentrated* of the four measured, so what flips it is **not** "the corpus changes" but a **file-shaped trigger** on the A3 template (F4) — 0.33% of files carry ≥40 sites and they are exactly the clone/adapter/builder files (Dekaf `AdminClient.cs` 535, `FusionCacheOptions.cs` 42). Re-measure the **concentration tail**, not the median — and first close a counter gap: `experiments/E38_SiteHistogram` matches `ObjectInitializerExpression` only, so `with { … }` members are **not counted at all**, and records/`with` cannot be argued either way until that kind check is added. No overlap with the shipped A3 collapse: `IsDataTable` requires every entry to be an `IsDataEntry` indexer LHS, which a property initializer never is. |
| **Enum-constant swap** (`X = SomeEnum.Member` → another member) | frequency | **0.09 enum-constant assignments per kLOC** at the median target on the lower bound, **0.52** on a bound deliberately built to over-count; absent in 16 of 38 targets on the lower bound and 6 of 38 on the upper; median **0.0** sites per 100 emitted mutants ([#354](https://github.com/StuDevLabs/mutato/issues/354), `docs/wayfinder/ASSIGNMENT-SHAPED-CORPUS.md`; recorded by [#358](https://github.com/StuDevLabs/mutato/issues/358)). Both bounds sit under 1 per kLOC, so the interval does not change the verdict — this is the clearest frequency shelving of the four shapes #353 opened on. `FusionCacheOptions.cs`, the file that raised it, ranks **#7 of 8,538** on this shape (top 0.08%): a log-level configuration object, not a representative. **What flips it:** the shape's natural home is options-pattern / `IOptions<T>` configuration and ASP.NET *application* code, which a library corpus under-samples; re-measure with `experiments/E38_SiteHistogram` (`--dump S3`) over a sample weighted toward application and options code, and the row moves if the *lower* bound clears ~1 per kLOC at the median. Note the counter is syntax-only: the lower bound counts enums declared in the parsed source plus a curated list of 78 external ones, so an application-code sample may need the curated list extended before its number is trusted. **The transform is still undesigned**, and frequency shelving does not resolve it: next-member vs `default(T)` vs a fixed target (`LogLevel.Warning → Error`), and whether `[Flags]` enums are carved out, are open on this row — a `not-yet` on frequency that also carries an undesigned transform is recorded as such rather than implying only the corpus stands in the way. |
| **Expression-position `++x↔x++`** | frequency + needs-care | Rare in expression position; value-semantics change needs its own analysis. Statement-position Update ships today. |
| **`Substring(i±1)` / `Replace` no-op** | frequency | Marginal over shipped boundary/comparison and opt-in numeric-literal operators on the same index arithmetic. |
| **Trig/exotic `Math` swaps** (`Sin↔Cos↔Tan`, `BitDecrement↔BitIncrement`, …) | frequency floor | Near-absent outside numeric-kernel code; `Math.Min/Max/Floor/Ceiling` (tranche 3) covers the common surface. |
| **Regex mutation** | needs-machinery + cost | Scored, not dropped (per the map's scope rule): high C (pattern-aware rewriting), unmeasured N. Revisit if a regex-heavy corpus target demands it. |
| **`WhenAll↔WhenAny` guarded rewrite** | needs-machinery | The naive swap is G1-rejected (below); a guarded form that rewrites the await site could pass — no current machinery. |

### Rejected (a law gate fails — closed questions)

| candidate | gate | reason |
|---|---|---|
| **`DateTime.Now↔UtcNow`** | **G2** | ConfigureAwait-class: equivalent under any test host that doesn't pin timezone/clock, nondeterministic where it doesn't — an equivalent-mutant factory by construction. |
| **`.Result` ↔ `GetAwaiter().GetResult()` / `Task.FromResult` rewrites** | **G2** | No observable behavioral flip — same value, different sync mechanics. |
| **`WhenAll↔WhenAny` (naive)** | **G1** | Return type changes (`Task<T[]>` vs `Task<Task<T>>`) — breaks callers. |
| *(existing)* **`Count→LongCount`** | **G1 ∧ G2** | Unchanged (rubric's worked case). |
| *(existing)* **`ConfigureAwait(bool)` flip** | **G2** | Unchanged (ships as a carve-out inside Boolean). |

---

## Machinery this roadmap commissions (downstream execution work)

1. **The carve-out registry** (tranche 1): one extensible list of *never-asserted argument
   contexts* — exception-ctor args, logging-call args, `Trace`/`Debug.Write*`,
   `GC.SuppressFinalize` — consulted by String, interpolated-string, and BlockRemoval.
   Grows by corpus evidence, never by guess.
2. **NRT-flow carve-out** (tranche 2): suppress null-handling mutants where Roslyn's
   nullable flow analysis proves the operand non-null at the mutation site. csc-mutato
   already holds the semantic model; this is a query, not a new pass.
3. **Static-pair swap generalization** (tranche 3): extend the overload-verified sibling
   swap from `System.Linq.Enumerable` instance chains to static method pairs
   (`Math.*`, `DateTime`/`TimeSpan` factories) and `System.String` instance methods
   (tranche 1 uses the instance form). **Built** with row 2 ([#410](https://github.com/StuDevLabs/mutato/issues/410)):
   `Mutato.CscWrapper/SiblingSwap.cs` takes one table per family (containing type, call
   kind, category). Instance and static rows must match the resolved overload's exact
   parameter list and return type. Rows 11 and 12 are new tables, not new code.

No prototype spikes were commissioned: every uncertainty the surveys flagged resolved
either by machinery (carve-outs, flow analysis) or by an a-priori walk the rubric could
score confidently. The empirical check for each tranche is the standing real-world corpus
re-run after implementation.

## Reading the set against Stryker

After tranche 3, every Stryker.NET group is either covered, consciously opt-in with a
named floor, `not-yet` with a named blocker, or rejected with a named law — and mutato
additionally ships `?.` mutation, NRT-flow suppression, the carve-out registry, and the A3
DataTable collapse, none of which Stryker has. That is the "rich, never a poor subset"
destination reached: not operator-count parity, but zero unexamined gaps.
