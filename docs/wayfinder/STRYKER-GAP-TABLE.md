# Stryker.NET ↔ mutato mutator gap table

Resolves [#58](https://github.com/slang25/mutato/issues/58) (research), a frontier child of the
curated-mutator-roadmap map [#55](https://github.com/slang25/mutato/issues/55). Companion to the
cross-ecosystem survey [`MUTATOR-SURVEY-ECOSYSTEMS.md`](./MUTATOR-SURVEY-ECOSYSTEMS.md) (#57).
Date: 2026-07-17.

## Question

The loose claim "we don't support as many mutators as Stryker" — made precise. Exactly which
Stryker.NET mutators does mutato already **cover**, **partially cover**, entirely **lack**, or
**deliberately reject**? Every Stryker.NET mutator group appears in the table below, with the
concrete transformation, mutato's status, and line-anchored evidence from
`src/Mutato.CscWrapper/Support.cs`.

## Sources of truth

- **Stryker.NET (primary):** the .NET-specific mutators page
  [stryker-mutator.io/docs/stryker-net/mutations/](https://stryker-mutator.io/docs/stryker-net/mutations/),
  fetched live 2026-07-17. This page is **materially richer** than the shared
  `mutation-testing-elements` supported-mutators table the #57 survey read — it adds whole groups
  (Math methods, String methods, Checked, `is`/`is not`, `yield`/`goto`/`throw` removal, collection
  expressions, `??=`, shift/xor bitwise) that the shared table omits or marks JS-only. Where the two
  Stryker sources disagree, this table follows the .NET-specific page and flags the discrepancy
  (see "Discrepancies vs the #57 survey" at the end).
- **mutato (primary):** `src/Mutato.CscWrapper/Support.cs` — the type-aware `SchemataRewriter`
  (expression + statement mutations) and its operator tables.

## Headline

Counting Stryker.NET's **18 mutator groups**:

- **✅ 4 fully covered** — Arithmetic, Equality/Relational, Boolean, Update.
- **🟡 8 partially covered** — Logical, Assignment, Initializer, Removal (statement/block), Linq,
  String literals, Bitwise, Collection expressions.
- **❌ 6 entirely absent** — Unary (numeric `-`/`+`/`~`), Checked, String methods, Math methods,
  Null-coalescing (`??`), Conditional forcing (`ToTrue`/`ToFalse`). *(Conditional forcing is
  partial since #453: bare-bool ternaries default-on, the rest opt-in.)*

**Updated 2026-10-30:** the pattern rows of groups 2 and 3 (`is`/`is not`, `and`/`or`) ship
default-on (#416), and pattern string constants ship opt-in (#454). The `return` row of group 7
now records the return-value family shipped by #412/#427. Group 15's `Ceiling`/`Floor` row ships
opt-in behind `--math-methods` (#419). Group 14's shifts and group 5's `^=`/shift-assignments ship
default-on as `Bitwise`, and group 8 ships opt-in (#417). **Updated 2026-11-16:** group 9 (Update)
mutates every position, with the `for` incrementor opt-in (#527). The group counts above are left
as measured on 2026-07-17. **Updated 2026-12-15:** group 2's relational quartet reaches every
operand type whose swapped operator binds (#1000); relational-pattern bounds ship opt-in behind
`--pattern-bounds` (#1017).

Separately, mutato carries **2 principled within-group carve-outs** (not whole-group gaps):
`ConfigureAwait(true/false)` flip suppression and the refusal of type-changing method swaps
(`Count`→`LongCount`). These are covered in the "deliberately rejected" subsection and are
vindicated by the same G1/G2 gates every curated tool applies.

Status legend: **✅** covered · **🟡** partial · **❌** absent · **🚫** deliberately rejected.

## Main table

| # | Stryker.NET group / transformation | mutato status | mutato category or gap | Notes / evidence |
| --- | --- | --- | --- | --- |
| **1** | **Arithmetic** `+`→`-`, `-`→`+`, `*`→`/`, `/`→`*`, `%`→`*` | ✅ | Arithmetic | Identical transformations. mutato **numeric-operand-gated** via the semantic model (`+` on `string`/delegates is not mutated → avoids CE). `Support.cs:595-599`, gate `585-591`. |
| **2** | **Equality/Relational** `<`→`<=` (boundary) | ✅ | Comparison | `Support.cs:601`. |
| 2 | `<`→`>=` (negation) | ✅ | Comparison | Identical. Stryker's `LessThanNegation` is `a >= b` (the logical complement), same as mutato's. **Corrected 2026-08-06 (#198):** this row previously claimed "Stryker uses `<`→`>`" and filed mutato as a divergent target — that was wrong, and `MUTATOR-SURVEY-ECOSYSTEMS.md` had it right all along. Source: the [supported-mutators table](https://stryker-mutator.io/docs/mutation-testing-elements/supported-mutators/), `LessThanBoundary` → `a <= b`, `LessThanNegation` → `a >= b`. `Support.cs:601-604`, and `RewriteCore.fs` `opSwap` for the F# side, which #198 narrowed to the same pair. |
| 2 | `>`→`>=`, `>`→`<=`; `<=`→`<`, `<=`→`>`; `>=`→`>`, `>=`→`<` | ✅ | Comparison | Full boundary+negation quartet, numeric-gated. `Support.cs:601-604`. |
| 2 | the same quartet on `DateTime`/`DateTimeOffset`/`TimeSpan`, enums, lifted (nullable) operands, user-defined operators | ✅ | Comparison | **Shipped default-on 2026-12-15 (#1000)**, [`WIDE-COMPARISONS.md`](./WIDE-COMPARISONS.md). Until then the numeric gate below held Comparison too, and these got no boundary mutant. G1 for a relational swap asks only that the replacement operator binds and keeps `bool`: built-in operators come in full sets, a user type may declare `<`/`>` without `<=`/`>=`. Dynamic is left alone. `Binary.cs` `WideComparisonBinds`. |
| 2 | relational-pattern bound `is >= C`→`is > C`, `< C`→`<= C` (Stryker's relational-pattern mutator) | 🟡 | Comparison (opt-in) | `--pattern-bounds` (#1017), [`WIDE-COMPARISONS.md`](./WIDE-COMPARISONS.md). Opt-in on composition: it survives at the binary boundary shift's rate (49% vs 47% on Humanizer), but 19 of 49 survivors were equivalent or showed only with other locale data and 22 were char and Unicode range edges. The boundary shift only, in is-expressions, property patterns, switch arms and case labels; the `not` flip already negates a whole pattern. Each shift is bound on its own (an emptied pattern or a subsumed arm is refused), and in a switch a shift whose constant an earlier arm already takes is refused as equivalent. `Patterns.cs` `ShiftedBound`. |
| 2 | `==`→`!=`, `!=`→`==` | ✅ | Equality | Any type, safe at source. `Support.cs:571-574`. |
| 2 | `is`→`is not`, `is not`→`is` | ✅ | Pattern | **Shipped default-on 2026-10-30 (#416)**, including the `o is T` type test. Refused where the is-expression declares a variable or is a returned bool (Return negates it). `Patterns.cs`, [`PATTERN-OPERATORS.md`](./PATTERN-OPERATORS.md). |
| **3** | **Logical** `&&`→`||`, `||`→`&&` | ✅ | Logical | `Support.cs:575-578`. |
| 3 | `^`→`==` (bool xor to equality) | ❌ | — | Not emitted. |
| 3 | `and`→`or`, `or`→`and` (C# pattern combinators) | ✅ | Pattern | **Shipped default-on 2026-10-30 (#416)** in is-expressions, switch arms and case patterns. Diverges on `or`→`and` between constants, which mutato refuses (it never matches). Switch copies that don't compile are refused at the seam. |
| **4** | **Boolean** `true`→`false`, `false`→`true` | ✅ | Boolean | Skips the `ConfigureAwait(...)` argument (see rejections). `Support.cs:136-152`. |
| 4 | negate condition `if (c)`→`if (!(c))`, `while (c)`→`while (!(c))` (Stryker's `NegateConditionMutator`, category `Boolean`) | 🟡 | ForcedConditional, and the shipped operators of each condition kind | Not a separate operator. A comparison, `!x`, pattern or `&&`/`\|\|` condition already gets Equality/Comparison, Unary, Pattern or Logical mutants. A **bare-bool** condition gets `ForcedConditional`'s forced-true and forced-false pair, which between them ask negation's question (is each branch observed?): default-on in a ternary and an `if`/`else`; the else-less `if` is opt-in behind `--bare-if-conditions` (#1026), loops behind `--force-conditionals` (forced false only). [`FORCE-CONDITIONALS.md`](FORCE-CONDITIONALS.md). |
| 4 | `!person.IsAdult()`→`person.IsAdult()` (NotRemoval) | ✅ | Unary | mutato files `!x`→`x` under its **Unary** category. `Support.cs:373-386`. |
| **5** | **Assignment** `+=`→`-=`, `-=`→`+=`, `*=`→`/=`, `/=`→`*=`, `%=`→`*=` | ✅ | Assignment | Numeric-operand-gated (swapped op must compile). `Support.cs:449-457,626-636`; gate `615-624`. |
| 5 | `&=`→`|=`, `|=`→`&=` | ✅ | Assignment | Un-gated (one type domain). `Support.cs:633-634`. |
| 5 | `&=`→`^=`, `|=`→`^=`, `^=`→`|=`, `^=`→`&=` (xor-assignment) | 🟡 | Bitwise | **Shipped default-on 2026-10-30 (#417)** for `^=`→`&=` / `|=` on integral operands. `&=`/`|=` gain no `^=` ([`UNARY-BITWISE.md`](./UNARY-BITWISE.md)). |
| 5 | `<<=`→`>>=`, `>>=`→`<<=` (shift-assignment) | ✅ | Bitwise | **Shipped default-on 2026-10-30 (#417)**, plus `>>>=`→`<<=`. |
| 5 | `??=`→`=` (null-coalescing assignment) | 🟡 | NullHandling (opt-in) | `--null-handling` (#413), [`NULL-HANDLING.md`](NULL-HANDLING.md). Opt-in on N: 9 of 15 covered survived, most of them memoised or optional-dependency defaults. |
| **6** | **Initializer** array/collection init `{ 1, 2 }`→`{ }` | 🟡 | DataTable (divergent) | mutato does **not** empty arbitrary initializers. It collapses **large static literal tables** (≥8 entries, static-data / read-only-collection context) to a **1-entry HOM**, not to empty, and only for reference-table contexts. `Support.cs:200-304`. General small-initializer emptying is absent. |
| **7** | **Removal — Block** empty a statement block/body | 🟡 | BlockRemoval (divergent) | mutato removes an **individual void-returning call statement** (guarded so the surviving `else` can't dangle), not whole block bodies. `Support.cs:481-486`, builder `534-542`. |
| 7 | `M();` (void method call) removed | ✅ | BlockRemoval | The one removal mutato ships. Not when the call declares a variable (`M(out var x)`). `Support.cs:481-486`. |
| 7 | `return;` / `return value;` removed | 🟡 | Return (divergent) | No return-statement removal. Return **values** ship default-on since 2026-10-19 (#412, #427): `return e` → `!(e)` / `0` / `""` / `null` by declared type ([`RETURN-VALUES.md`](./RETURN-VALUES.md)). This is the PIT-style value mutation, not Stryker's statement removal. |
| 7 | `break;`, `continue;`, `goto;` removed | ❌ | — | No loop/jump-statement removal. |
| 7 | `throw;` / `throw ex;` removed | ❌ | — | No throw removal. |
| 7 | `yield return value;` / `yield break;` removed | ❌ | — | No yield removal. |
| 7 | non-void method call removed | 🟡 | CallRemoval (opt-in) | `--call-removal` (#418): a statement-position call whose result is discarded is removed, with no value substitution needed. Opt-in on composition: 11 of 30 corpus survivors genuine ([`CALL-REMOVAL.md`](CALL-REMOVAL.md)). Reproduces Stryker's three Html2Markdown survivors. |
| **8** | **Unary** `-variable`→`+variable`, `+variable`→`-variable` | 🟡 | Unary (opt-in) | `--numeric-unary` (#417). Opt-in on composition: on five corpus targets every sign flip was a `±1` literal and its survivors `-1` sentinels ([`UNARY-BITWISE.md`](./UNARY-BITWISE.md)). |
| 8 | `~variable`→`variable` (bitwise-complement removal) | 🟡 | Unary (opt-in) | Behind the same `--numeric-unary` flag. |
| **9** | **Update** `x++`→`x--`, `x--`→`x++`, `++x`→`--x`, `--x`→`++x` | ✅ | Update | Every position since #527 (was statement only). Inside an expression and in a `for` initializer or void body, default-on; mutato also offers the fix swap `x++`↔`++x` where the value is read, which Stryker does not. In a `for` incrementor, opt-in (`--for-increments`): its kills are index faults and loop-budget trips. The "narrow sub-gap" was counted: 515 expression sites and 1,519 `for` incrementors over the #354 corpus against 850 statement sites ([`EXPRESSION-INCREMENTS.md`](./EXPRESSION-INCREMENTS.md)). On Dekaf's protocol scope mutato now makes all 32 of the Stryker mutants it missed. |
| **10** | **Checked** `checked(2 + 4)`→`2 + 4` | ❌ | — | No `checked`/`unchecked` mutation. |
| **11** | **Linq** `First()`↔`FirstOrDefault()`, `Single()`↔`SingleOrDefault()`, `Last()`→`First()` | ✅ | Linq | Overload-verified against `System.Linq.Enumerable`. `Support.cs:657-682`, `389-435`. |
| 11 | `All()`↔`Any()`, `Min()`↔`Max()`, `Skip()`↔`Take()`, `SkipWhile()`↔`TakeWhile()`, `OrderBy()`↔`OrderByDescending()`, `ThenBy()`↔`ThenByDescending()`, `Sum()`→`Max()/Min()`, `Average()`→`Sum()` | ✅ | Linq | `Support.cs:657-682`. |
| 11 | `Concat()`↔`Except()`, `Intersect()`↔`Union()` | ✅ | Linq | `SiblingSwap.LinqExtended` (#414, default-on), each swap bound before it is offered. `IntersectBy()`↔`UnionBy()` is still absent. |
| 11 | `MaxBy()`↔`MinBy()`, `Order()`↔`OrderDescending()`, `SkipLast()`↔`TakeLast()` | ❌ | — | Not in table (mutato has `Min/Max`, `OrderBy/OrderByDescending` but not the `*By`/`*Last`/keyless `Order` siblings). |
| 11 | `AsEnumerable()`↔`Reverse()`, `Append()`↔`Prepend()`, `Distinct` removal | ❌ | — | Not shipped. |
| 11 | `Count()`→`Sum()` | ❌ | — | Stryker swaps `Count`→`Sum`; mutato ships **no `Count` swap at all** (and explicitly rejects `Count`→`LongCount`, see rejections). |
| **12** | **String literals** `"foo"`→`""`, `""`→`"Stryker was here!"` | ✅ | String | Same marker string as Stryker. `Support.cs:155-174`. |
| 12 | Verbatim `@"foo"`→`@""` | ✅ | String | Verbatim strings are `StringLiteralExpression` — covered by the same visitor. `Support.cs:155`. |
| 12 | String constants inside patterns (`is "ul" or "ol"`, `{ Name: "b" }`, switch arms) →`""` | 🟡 | PatternConstant (opt-in) | Stryker mutates these as ordinary string literals. mutato ships them behind `--pattern-constants` (#454): V is clear (7 of 7 Html2Markdown Stryker-only survivors), but N fails on name-dispatch lists. [`PATTERN-OPERATORS.md`](./PATTERN-OPERATORS.md). |
| 12 | Interpolated `$"foo {bar}"`→`$""` | ❌ | — | mutato only visits `StringLiteralExpression`, not `InterpolatedStringExpression`. Genuine absence. |
| 12 | `string.Empty`→`"Stryker was here!"` | ✅ | String | **Shipped default-on 2026-11-16 (#528)**: the field gets the marker `""` gets (`"Mutato mutato mutato!"`), with the same carve-outs. It was never decided before: the String visitor only matched literals. Measured at 18.6% survival of covered against the shipped set's 17.7%, and it reproduces Stryker's five Dekaf mutants. [`STRING-EMPTY.md`](./STRING-EMPTY.md). |
| 12 | `string.IsNullOrEmpty(x)` / `string.IsNullOrWhiteSpace(x)` → predicate rewrites | ❌ | — | No string-API predicate mutation. |
| **13** | **String methods** `EndsWith()`↔`StartsWith()`, `IndexOf()`↔`LastIndexOf()`, `ToLower()`↔`ToUpper()`, `ToLowerInvariant()`↔`ToUpperInvariant()`, `TrimEnd()`↔`TrimStart()`, `PadLeft()`↔`PadRight()`, `Substring()`→`""`, `Trim()`→`""`, `ElementAt()`/`ElementAtOrDefault()`→`'\0'` | ❌ | — | **Whole group absent.** mutato's sibling-swap machinery (`SiblingExists`, `Support.cs:688-691`) targets `System.Linq.Enumerable` only; extending it to `System.String` is a clean, low-equivalent candidate (#57 candidate 5). |
| **14** | **Bitwise** `&`→`|`, `|`→`&` | ✅ | Logical | mutato files bitwise `&`/`|` under Logical. `Support.cs:579-582`. |
| 14 | `<<`↔`>>` (shift) | ✅ | Bitwise | **Shipped default-on 2026-10-30 (#417)** on integral operands, plus `>>>`→`<<`. |
| 14 | `a^b`→`~(a^b)` (xor complement) | 🟡 | Bitwise (divergent) | mutato swaps `^`→`&` / `|` and `&`→`^` instead of complementing (#417). |
| **15** | **Math methods** `Ceiling()`↔`Floor()`, `Cos()`↔`Sin()`↔`Tan()` (+ hyperbolic/arc), `Exp()`↔`Log()`, `Log()`↔`Pow()`, `MaxMagnitude()`↔`MinMagnitude()`, `BitDecrement()`↔`BitIncrement()`, `ReciprocalEstimate()`↔`ReciprocalSqrtEstimate()` | 🟡 | Math (opt-in) | `Ceiling`↔`Floor` ships **opt-in** behind `--math-methods` (#419, 2026-10-30), on `System.Math` and `System.MathF`, beside `Min`↔`Max` and `Round`↔`Truncate`, which Stryker does not have. Trig, `Exp`/`Log`/`Pow`, `*Magnitude`, `Bit*` and `*Estimate` stay absent (roadmap: frequency floor). Off by default on N: survival of covered runs above the shipped set's, see [`MATH-DATETIME-SWAPS.md`](./MATH-DATETIME-SWAPS.md). |
| **16** | **Null-coalescing** `a ?? b`→`b ?? a`, `a ?? b`→`a`, `a ?? b`→`b` | 🟡 | `NullHandling` (opt-in) | `a ?? b`→`a` and →`b` behind `--null-handling` (#413), with `x?.M()`→`x.M()` and `??=`→`=`; `b ?? a` is not offered. Opt-in on N: pooled survival of covered 48.6% against the shipped 16.3% on four full suites, two survivors in three equivalent by convention (optional-dependency defaults, null-tolerant receivers, `?? throw` guards, message text) even with the NRT-flow carve-out. [`NULL-HANDLING.md`](NULL-HANDLING.md). |
| **17** | **Conditional (forcing)** `x ? a : b`→`true ? a : b`, `x ? a : b`→`false ? a : b`; relational `*ToTrue`/`*ToFalse` | 🟡 | `ForcedConditional` | **Partial since #453 (2026-10-30).** Default-on for a ternary whose condition is a bare bool (`ctx.IsInList ? a : b`), the sub-shape no other mutato operator touches, and since #1026 (2026-12-15) for an `if`/`else` over a bare bool; the else-less `if` over a bare bool is opt-in behind its own `--bare-if-conditions`. Every other condition (`if` over a comparison / negation / pattern / `&&`, loops forced false, ternaries over the same) is opt-in behind `--force-conditionals`, measured per sub-shape in [`FORCE-CONDITIONALS.md`](FORCE-CONDITIONALS.md). Loops forced true are not offered. |
| **18** | **Collection expressions** `[1, 2, 3]`→`[]`, `[]`→`[default]` | 🟡 | DataTable (divergent) | Large static collection expressions (≥8 data entries) collapse to a **1-entry HOM**, not empty; `[]`→`[default]` not emitted. `Support.cs:255-267`. General `[…]`→`[]` emptying absent. |

### mutato mutations with no Stryker.NET counterpart

For completeness (these are not gaps — they are mutato-only operators):

| mutato category | rule | evidence |
| --- | --- | --- |
| **DataTable** | collapse a large static literal reference table (≥8 entries) to a 1-entry higher-order mutant (A3); per-element mutants deferred behind `--data-detail` as a score-excluded "data coverage" bucket | `Support.cs:200-304`, `docs/DATA-TABLE-MUTANTS.md` |
| **Literal** | numeric `n`→`n±1` (opt-in `--numeric-literals`) — Stryker.NET has no default numeric-literal operator on this page | `Support.cs:177-189` |

## Deliberately rejected — principled, not gaps

These are mutato **carve-outs within groups it otherwise covers**, each tied to a law gate. They
are considered rejections of provably-low-signal mutants, not missing features — and every curated
tool in the #57 survey applies the same two gates in its own vocabulary.

| mutato rejection | what it is | gate | evidence |
| --- | --- | --- | --- |
| **`Count`→`LongCount`** (and any type-changing method swap) | Stryker's Linq group and mutmut/PIT analogs all preserve the static type; `Count`→`LongCount` changes `int`→`long`, which through a `var` local either breaks compilation elsewhere (positionally unattributable → whole-file revert) or compiles to an equivalent. mutato ships **no `Count` Linq swap** for this reason. | **G1 (type-validity)** + type-preservation sub-rule: reject a swap whose replacement changes the expression's static type. | `Support.cs:669-671` (comment) |
| **`ConfigureAwait(true/false)` flip** | The boolean literal argument to `.ConfigureAwait(…)` — flipping `continueOnCapturedContext` has no observable behaviour in a test host (no captured `SynchronizationContext`), so it is an equivalent-mutant factory (53 of 96 survivors on EnumerableAsyncProcessor). The `true`/`false` flip is emitted everywhere *except* this argument. | **G2 (observability)**: suppress a mutant provably behaviour-equivalent in the test environment. | `Support.cs:138-143,701-703` |

Note: mutato's numeric-operand gate on Arithmetic and Assignment (`Support.cs:585-591,615-624`)
is a **G1** application too — it is *how* mutato covers those Stryker groups without emitting the
CE-prone swaps a type-blind tool (universalmutator) would. It is not a rejection of a Stryker
operator; it is the mechanism that keeps coverage valid. Relational operators left that gate on
2026-12-15 (#1000): their swap keeps the expression's `bool` type, so G1 asks only that the
replacement operator binds, which the semantic model answers per site.

## Genuine absences worth ranking for #60

Stryker.NET mutators mutato truly lacks (candidates for the roadmap synthesis #60). **Not ranked
here — enumerated with a one-line value note each; #60 scores them.**

- **String methods** (group 13) — `StartsWith`↔`EndsWith`, `ToUpper`↔`ToLower`, `TrimStart`↔`TrimEnd`,
  `IndexOf`↔`LastIndexOf`, `PadLeft`↔`PadRight`, `Substring`/`Trim`→`""`. Genuinely-opposite methods →
  low equivalent rate; reuses the existing overload-verified `SiblingExists` swap infra.
- **Null-coalescing `??`** (group 16) — `a ?? b`→`a`, →`b`, →`b ?? a`. Null-guarding is where C# bugs
  concentrate; forces the "is the fallback path tested?" question. C#-relevant niche the shared
  Stryker table marks JS-only. *(Since #413: `a ?? b`→`a`/`b` opt-in behind `--null-handling`; see
  [`NULL-HANDLING.md`](NULL-HANDLING.md).)*
- **Conditional forcing / predicate collapse** (group 17) — `if`/`?:`/loop predicate → `true`/`false`.
  Distinct from mutato's operator negation; one mutant per branch asks "is this guard exercised both
  ways?" *(Since #453: bare-bool ternaries default-on, the rest opt-in; since #1026 bare-bool `if`/`else` too; see
  [`FORCE-CONDITIONALS.md`](FORCE-CONDITIONALS.md).)*
- **Math methods** (group 15) — `Ceiling`↔`Floor`, `Sin`↔`Cos`↔`Tan`, `Min/MaxMagnitude`, etc.
  Numeric-algorithm fault class; overload-verified swap, low equivalent rate.
- **Checked** (group 10) — `checked(…)`→`…`. Directly probes overflow-handling test coverage;
  C#-specific.
- ~~**Numeric unary** (group 8)~~ — shipped opt-in 2026-10-30 behind `--numeric-unary` (#417).
- ~~**Bitwise shift + xor** (group 14)~~ — shipped default-on 2026-10-30 (#417), as swaps rather
  than `^`→`~(^)`.
- **Interpolated & `string.IsNull*` string mutations** (group 12) — extend string mutation from
  bare literals to `$"…"` and the `IsNullOrEmpty`/`IsNullOrWhiteSpace` predicate rewrites.
  *(`string.Empty` shipped default-on 2026-11-16, #528; see
  [`STRING-EMPTY.md`](STRING-EMPTY.md).)*
- **Extended Linq set** (group 11) — `Concat`↔`Except`, `Intersect`↔`Union`, `IntersectBy`↔`UnionBy`,
  `MaxBy`↔`MinBy`, `Order`↔`OrderDescending`, `SkipLast`↔`TakeLast`, `AsEnumerable`↔`Reverse`,
  `Append`↔`Prepend`. Same infra, more sibling pairs.
- ~~**`is`/`is not` pattern operator** (group 2) and **pattern combinators `and`/`or`** (group 3)~~ —
  shipped default-on 2026-10-30 (#416).
- **`??=`, `^=`, `<<=`/`>>=` assignment** (group 5) — complete the assignment family beyond the
  arithmetic + `&=`/`|=` subset mutato ships.
- **Statement/jump removal beyond void calls** (group 7) — `return`/`break`/`continue`/`throw`/`yield`
  removal (non-void call removal now ships opt-in, `--call-removal`, #418). The #57 survey flags removal as the ubiquitous-but-gated family;
  the aggressive tier is CE-/equivalent-prone (production tools keep it opt-in).
- **General collection/initializer emptying** (groups 6, 18) — `{…}`→`{}` and `[…]`→`[]` for small
  (non-DataTable) initializers, plus `[]`→`[default]`.

## Discrepancies vs the #57 survey

The #57 survey (`MUTATOR-SURVEY-ECOSYSTEMS.md`) read Stryker via the shared
`mutation-testing-elements` supported-mutators table. The live **Stryker.NET-specific** page is
richer, and three survey claims need correction:

1. **String methods — survey undercounted.** The survey listed the symmetric string-method swap
   family (`ToUpper`↔`ToLower`, `StartsWith`↔`EndsWith`, …) as **mutmut-only** and credited mutato
   a "LINQ-only analog". In fact **Stryker.NET ships a full String Methods group** (group 13 above).
   This is a *Stryker mutator mutato lacks*, not a Python-only idea.
2. **Math methods — survey omitted the group entirely.** The shared table has no Math row; the
   Stryker.NET page ships a large `Math`/`MathF` swap family (group 15). New genuine absence.
3. **Null-coalescing transform — survey's transform is wrong for .NET.** The survey cited Stryker
   `NullCoalescingToAnd` (`a ?? b`→`a && b`, the StrykerJS behaviour). The live Stryker.NET page
   shows `a ?? b`→`b ?? a`, `→a`, `→b` — **not** `→ a && b`. Same group, different transformations.
4. **Linq — survey undercounted.** The shared-table LINQ list omitted `Concat`/`Except`,
   `Intersect`/`Union`, `*By`/`*Last` siblings, `Order`/`OrderDescending`, `AsEnumerable`/`Reverse`,
   `Append`/`Prepend`, and `Count`→`Sum`, all present on the .NET page (group 11).
5. **Consistent:** Optional chaining (`?.`→`.`) is confirmed **not supported** in Stryker.NET (both
   sources agree) — so it remains an unfilled C# niche, exactly as the survey framed it. The survey's
   ConfigureAwait and `Count`→`LongCount` rejection analysis also holds unchanged.

Net effect on the survey's cross-tool matrix: Stryker's `.NET` column should gain **D** (default-on)
for String-method swap and Math-method swap, and its null-handling cell reads `a ?? b`→`b ?? a/a/b`
rather than `??`→`&&`.
