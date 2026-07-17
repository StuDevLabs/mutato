# Mutator survey — operator sets across mature mutation tools (cross-ecosystem)

Resolves [#57](https://github.com/slang25/mutato/issues/57) (research), a frontier child of the
curated-mutator-roadmap map [#55](https://github.com/slang25/mutato/issues/55).
Date: 2026-07-17.

## Question

What mutation operators do mature mutation-testing tools in **other** ecosystems ship —
which are default-on, which are opt-in/experimental, and which are **deliberately excluded**
(and why) — and what does that imply for mutato's C#/.NET operator roadmap? This survey reads
each tool's **primary** operator catalog (official docs and/or the operator-definition source
files), never secondary write-ups.

## TL;DR

- **There is a stable "default core" every tool agrees on:** arithmetic-operator replacement
  (AOR), relational replacement **with** boundary shift (ROR), conditional/equality negation,
  logical-connector swap, and boolean-literal flip. **mutato already ships all of these** —
  its Equality / Logical / Arithmetic / Comparison / Boolean / Unary categories are the
  cross-tool consensus set, and its relational operator (boundary **plus** negation) is
  exactly Stryker's principled pair (`src/Mutato.CscWrapper/Support.cs:596-599`).
- **The biggest capability mutato is missing is the whole "returns" family.** PIT makes
  `EMPTY_RETURNS / FALSE_RETURNS / TRUE_RETURNS / NULL_RETURNS / PRIMITIVE_RETURNS`
  **default-on** and treats them as its highest-signal replacement for the old `RETURN_VALS`;
  Infection ships an equivalent Return-Value family. mutato has **no return-value mutator at
  all**. This is the strongest single candidate.
- **Removal/deletion mutators are ubiquitous but split into two tiers.** mutato already does
  the safe tier (void-call statement removal → `BlockRemoval`). The aggressive tier —
  Major's `STD` statement deletion, PIT `NON_VOID_METHOD_CALLS`, Infection
  `MethodCallRemoval` — is either opt-in (PIT) or a research default (Major), precisely
  because it is equivalent-/CE-prone. Good candidate, but must be gated.
- **"Force the whole condition to true/false"** (PIT `REMOVE_CONDITIONALS`, Stryker's
  `*ToTrue`/`*ToFalse` conditional mutators, universalmutator's `if(...) => if(1==1)`) is a
  distinct operator mutato lacks — it negates/​shifts operators but never collapses a
  predicate to a constant. Medium-high value, some equivalents.
- **Two C#-specific-novel families are *suggested* by the surveyed tools without a direct
  analog:** null-handling mutators (`??`, `?.` — cf. Stryker `NullCoalescingToAnd`, Infection
  `Coalesce`/`NullSafeMethodCall`) and exception-handler mutators (cf. cosmic-ray
  `ExceptionReplacer`, Infection `CatchBlockRemoval`/`Throw_`).
- **mutato's two headline rejections are vindicated by how the curated tools behave.**
  `ConfigureAwait(true/false)` and `Count`→`LongCount` are both *type-/behaviour-equivalent
  factories*; the curated AST tools (PIT/Stryker/Infection/mutmut) all encode
  type-preservation and skip-meaningless rules, while the **regex** tool (universalmutator)
  is the cautionary counter-example — it swaps operators blind and *would* emit both. mutato
  sits with the curated camp, by design.

## mutato's baseline (what it already ships)

Read from `src/Mutato.CscWrapper/Support.cs` — the type-aware `SchemataRewriter`. ~13 emitted
categories:

| mutato category | rule | gate | source |
| --- | --- | --- | --- |
| **Equality** | `==`↔`!=` | any type (safe at source) | `Support.cs:566-569` |
| **Logical** | `&&`↔`||`, `&`↔`|` | un-gated (one type domain) | `Support.cs:570-577` |
| **Arithmetic** | `+ - * / %` swaps (`%`→`*` only) | **numeric operands, semantic-model-gated** | `Support.cs:588-594` |
| **Comparison** | boundary shift **+** negation (`<`→`<=` and `<`→`>=`) | numeric | `Support.cs:596-599` |
| **Unary** | `!x`→`x` (not removal) | not a declaration | `Support.cs:368-382` |
| **Boolean** | `true`↔`false` literal flip | **skips `ConfigureAwait(...)` arg** | `Support.cs:136-152` |
| **String** | `"x"`→`""` (or `""`→marker) | mutable context | `Support.cs:155-169` |
| **Literal** | numeric `n`→`n±1` | **opt-in `--numeric-literals`** | `Support.cs:172-184` |
| **Linq** | method sibling swaps (First/Last/Single, Min/Max, OrderBy±, Any/All, Skip/Take …) | overload-verified; **no `Count`→`LongCount`** | `Support.cs:652-677` |
| **Assignment** | compound `+=`↔`-=`, `*=`↔`/=`, `%=`→`*=`, `&=`↔`|=` | numeric-gated for arithmetic | `Support.cs:444-453,621-631` |
| **Update** | `x++`↔`x--` (statement position) | statement only | `Support.cs:456-471` |
| **BlockRemoval** | drop a **void-returning** call statement | not when it declares a var | `Support.cs:476-481` |
| **DataTable** | collapse a large static literal table to 1-entry HOM (A3) | static-data / read-only-collection context | `Support.cs:200-304` |

Two "law gates" run underneath all of them: **G1 type-validity** (never emit a mutant that
won't compile — arithmetic/relational ask the semantic model for numeric operands; LINQ swaps
verify an overload exists) and **G2 observability** (skip constant contexts, expression trees,
`IQueryable` query syntax, `ConfigureAwait` args). Regex is a *scored, deferred* candidate, not
out of scope.

---

## PIT / Pitest (Java) — the reference default-vs-optional split

Primary source: the canonical mutator catalog at
[pitest.org/quickstart/mutators](https://pitest.org/quickstart/mutators/). PIT is the tool that
most explicitly distinguishes **default-on** from **optional** from **experimental**, and names
groups (`OLD_DEFAULTS`, `DEFAULTS`, `STRONGER`, `ALL`).

**Default (`DEFAULTS`)**: `CONDITIONALS_BOUNDARY` (relational→boundary), `INCREMENTS`
(swap local `++`/`--`), `INVERT_NEGS` (remove numeric negation `-x`→`x`), `MATH` (binary
arithmetic replacement), `NEGATE_CONDITIONALS` (invert equality/comparison),
`VOID_METHOD_CALLS` (remove void calls), and the **returns family**: `EMPTY_RETURNS`,
`FALSE_RETURNS`, `TRUE_RETURNS`, `NULL_RETURNS`, `PRIMITIVE_RETURNS`.

**Optional (off by default)**: `RETURN_VALS` (the *legacy* return mutator — the docs note it is
**"superseded by the new returns mutator set"**, i.e. deliberately retired in favour of the five
split return mutators); `CONSTRUCTOR_CALLS` (ctor→`null`); `INLINE_CONSTS` (mutate inline
constant literals); `NON_VOID_METHOD_CALLS` (remove non-void calls, substitute a default value);
`REMOVE_CONDITIONALS` (force a conditional to always/never fire); `REMOVE_INCREMENTS`.

**Experimental**: `EXPERIMENTAL_ARGUMENT_PROPAGATION` (replace a call with a matching-type
argument), `EXPERIMENTAL_MEMBER_VARIABLE` (remove member assignments), `EXPERIMENTAL_NAKED_RECEIVER`,
`EXPERIMENTAL_SWITCH`, and the research-operator set `EXPERIMENTAL_ABS` (ABS/negation),
`EXPERIMENTAL_AOR` (comprehensive AOR), `EXPERIMENTAL_AOD` (arithmetic-operator **deletion** —
reduce `a op b` to an operand), `EXPERIMENTAL_CRCR` (constant replacement: `c`→`1,-1,0,+1,-c`),
`EXPERIMENTAL_OBBN` (bitwise AND/OR), `EXPERIMENTAL_ROR`, `EXPERIMENTAL_UOI` (unary-operator
**insertion**).

**High-value / novel for C#**: the **returns family** (mutato has nothing here) and
`AOD`/`NON_VOID_METHOD_CALLS` (call-result substitution). **Conscious exclusion signal**:
`RETURN_VALS` is disabled because it was *subsumed* by higher-signal successors — a precedent
that "one aggressive operator can be replaced by several narrow, higher-signal ones" (mirrors
mutato's own narrow-operator philosophy). The bulk of the deletion/insertion aggression
(`REMOVE_CONDITIONALS`, `AOD`, `UOI`, `NON_VOID_METHOD_CALLS`) is kept **opt-in/experimental**
— PIT's implicit stance is that these carry more equivalent mutants than the default core.

---

## Stryker (JS/TS, and via the shared table Stryker.NET & Stryker4s/Scala)

Primary source: the shared
[mutation-testing-elements supported-mutators table](https://stryker-mutator.io/docs/mutation-testing-elements/supported-mutators/),
whose columns cover **StrykerJS, Stryker.NET, Stryker4s**. mutato explicitly follows Stryker's
relational-operator *principle* (boundary + negation) and its string-literal marker
("Stryker was here!"). Stryker's set is fully default-on (no opt-in tiers) but **excludes by
column** where a mutator doesn't apply to a language.

- **Arithmetic**: `AdditionNegation`, `SubtractionNegation`, `MultiplicationNegation`,
  `DivisionNegation`, `RemainderToMultiplication` (all .NET✅).
- **Equality/relational**: `LessThanBoundary`, `LessThanNegation`, `GreaterThanBoundary`,
  `GreaterThanNegation`, `EqualityNegation` (.NET✅); `StrictEqualityNegation` (`===`→`!==`) is
  **JS-only (.NET❌)** — no `===` in C#.
- **Logical**: `AndNegation`, `OrNegation`, `NullCoalescingToAnd` (`a ?? b`→`a && b`) — all .NET✅.
- **Boolean**: `TrueNegation`, `FalseNegation`, `NotRemoval` (`!(x)`→`x`) — .NET✅.
- **String**: `FilledStringToEmpty`, `EmptyStringToFilled` (→`"Stryker was here!"`),
  `FilledInterpolatedStringToEmpty` — .NET✅.
- **Array**: `ArrayConstructorItemsRemoval`, `ArrayLiteralItemsRemoval` (empty the array) — .NET✅.
- **Block**: `BlockRemoval` (empty a statement block) — .NET✅.
- **Conditional expression forcing**: `LessThanToFalse`, `GreaterThanToFalse/True`, etc. — force
  a loop/branch predicate to a constant — .NET✅.
- **Unary**: `PlusNegation` (`+a`→`-a`), `MinusNegation` — .NET✅.
- **Update**: `PostfixIncrementNegation`, `PrefixIncrementNegation` (`a++`→`a--`) — .NET✅.
- **Assignment (.NET-relevant)**: `AdditionAssignmentNegation` (`+=`→`-=`),
  `MultiplicationAssignmentNegation` (`*=`→`/=`), `BitwiseAndAssignmentNegation` (`&=`→`|=`) — .NET✅.
- **Regex**: boundary/character-class/quantifier mutations (`^abc`→`abc`, `[abc]`→`[^abc]`,
  `a+`→`a`) — .NET✅.
- **Optional chaining**: `OptionalMemberToRequired` (`foo?.bar`→`foo.bar`),
  `OptionalCallToRequired` — **JS-only (.NET❌)** in the shared table.

**High-value / novel for C#**: `NullCoalescingToAnd` and the conditional-**forcing** mutators
(mutato negates operators but never forces the whole predicate). `NotRemoval` and the assignment
mutators mutato already has. **Conscious exclusion signal**: Stryker's exclusions are
*language-scoped*, not signal-scoped — `StrictEquality` and optional-chaining are simply
`.NET❌` because the syntax doesn't exist. Notably the shared table lists `?.`→`.` as JS-only
even though **C# *has* `?.`** — a gap mutato could fill natively (see candidates).

---

## mutmut (Python) — a small, curated fixed set

Primary source: the operator definitions in
[`src/mutmut/mutation/mutators.py`](https://github.com/boxed/mutmut/blob/main/src/mutmut/mutation/mutators.py)
(`mutation_operators` list + the `_operator_mapping`/`_keyword_mapping` dicts). mutmut has no
default/optional tiers — one fixed set — and is a good "signal-over-noise" peer because it
*curates*.

- **`operator_number`**: numeric constant `n`→`n+1` (and `1j` for imaginary).
- **`operator_string`**: `s`→`"XX"+s+"XX"`, plus lower/upper-case flips — but it **skips
  triple-quoted strings** ("we assume … docs … mutation is meaningless").
- **`operator_name`**: `True`↔`False`, and `deepcopy`→`copy`.
- **`operator_swap_op`** (`_operator_mapping`): full arithmetic (`+`↔`-`, `*`↔`/`, `//`→`/`,
  `%`→`/`, `**`→`*`), bitwise (`&`↔`|`, `^`→`&`, `<<`↔`>>`), **augmented** forms
  (`+=`↔`-=`, `*=`↔`/=`, `&=`↔`|=`, …), relational **boundary** (`<`↔`<=`, `>`↔`>=`),
  equality (`==`↔`!=`), and connectors (`and`↔`or`).
- **`operator_keywords`** (`_keyword_mapping`): `is`↔`is not`, `in`↔`not in`, `break`→`return`,
  `continue`→`break`.
- **`operator_remove_unary_ops`**: drop `not`/`~` (unary removal).
- **`operator_augmented_assignment`**: `a += b`→`a = b` (augmented→plain — drops the accumulate).
- **`operator_assignment`**: `a = b`→`a = None`, and `a = None`→`a = ""`.
- **`operator_lambda`**: `lambda: …`→`lambda: None` (and `lambda: None`→`lambda: 0`).
- **`operator_dict_arguments`** / **`operator_arg_removal`**: corrupt a `dict(k=v)` keyword;
  drop / `None`-out each call argument.
- **`operator_symmetric_string_methods_swap`**: `.lower()`↔`.upper()`, `.lstrip()`↔`.rstrip()`,
  `.find()`↔`.rfind()`, `.ljust()`↔`.rjust()`, `.removeprefix()`↔`.removesuffix()`,
  `.partition()`↔`.rpartition()` (+ `.split()`↔`.rsplit()`).
- **`operator_match`**: drop a `case` arm from a `match`.

**High-value / novel for C#**: the **symmetric string-method swap** family (direct C# analogs:
`ToUpper`↔`ToLower`, `TrimStart`↔`TrimEnd`, `StartsWith`↔`EndsWith`, `IndexOf`↔`LastIndexOf`) —
this is mutato's LINQ-swap idea extended to `System.String`, and it's low-equivalent because the
methods are genuinely opposite. Also **argument removal/None-ing** and **augmented→plain
assignment** (`x += y`→`x = y`, a *different* mutation from mutato's `+=`→`-=`). **Conscious
exclusion signal**: mutmut *skips triple-quoted strings as meaningless* — the same
"don't mutate what can't carry behaviour" reasoning behind mutato's `ConfigureAwait` skip.

---

## cosmic-ray (Python) — operator-per-class, discoverable set

Primary source: the docs page
[Mutation Operators](https://cosmic-ray.readthedocs.io/en/latest/how-tos/operators.html)
plus the operator package
[`src/cosmic_ray/operators/`](https://github.com/sixty-north/cosmic-ray/tree/master/src/cosmic_ray/operators)
(one file per operator). Enumerated from the source directory:

- `binary_operator_replacement` (arithmetic + bitwise binary ops).
- `comparison_operator_replacement` (relational/equality).
- `number_replacer` (numeric constants).
- `boolean_replacer`: `True`↔`False`, `and`↔`or`, and **`AddNot`** (insert a `not` — unary
  *insertion*, not just removal).
- `unary_operator_replacement` (incl. `Not`, and a **`Nothing`** target = unary **removal**).
- `break_continue` (`break`↔`continue`).
- `exception_replacer` — **modifies exception handlers** (swaps the caught exception type).
- `zero_iteration_for_loop` — rewrite a `for` loop to iterate zero times.
- `remove_decorator` — strip a decorator.
- `variable_replacer` / `variable_inserter` — swap/insert variable references.
- `no_op` — baseline/no-change operator (for tooling calibration).

**High-value / novel for C#**: **`exception_replacer`** (a C#-novel exception-handler mutator —
change which exception a `catch` binds), **`AddNot`** (condition-negation by insertion, cheaper
than operator-by-operator), and **`zero_iteration_for_loop`** (analogous to Stryker's
conditional-forcing on a loop). `remove_decorator` maps to a C# **attribute-removal** mutator.

---

## Mull (C++/LLVM) — IR-level, groups + `cxx_default`

Primary source:
[Mull Supported Mutations](https://mull.readthedocs.io/en/latest/SupportedMutations.html). Mull
mutates LLVM IR, so it is naming/type-blind at a lower level, but its operator *families* line
up with the source-level tools. ~41 operators grouped as `cxx_arithmetic`, `cxx_bitwise`,
`cxx_comparison`, `cxx_calls`, etc., with a default group `cxx_default`.

- Arithmetic: `cxx_add_to_sub`, `cxx_sub_to_add`, `cxx_mul_to_div`, `cxx_div_to_mul`,
  `cxx_rem_to_div`, and **`cxx_minus_to_noop`** (`-x`→`x`, negation removal).
- Comparison: `cxx_eq_to_ne`, `cxx_ne_to_eq`, `cxx_le_to_gt`, `cxx_lt_to_ge`, `cxx_ge_to_lt`,
  `cxx_gt_to_le`; plus **boundary** operators `cxx_le_to_lt`, `cxx_lt_to_le`, `cxx_ge_to_gt`,
  `cxx_gt_to_ge`.
- Increment/decrement swaps; bitwise `&`↔`|`, shifts, NOT; ~10 **compound-assignment** variants.
- Calls: **"remove a call to a void-returning function"** and **"replace a call with `42`"**
  (constant substitution for a non-void call — Mull's analog of PIT `NON_VOID_METHOD_CALLS`).
- `experimental` group: negation / logical mutations (`negate_mutator`, `cxx_remove_negation`)
  — **not** in the default set.

**High-value / novel for C#**: confirms **void-call removal** (mutato has it) and
**call-result substitution** (`→42`) as a widely-shipped pair; validates mutato's boundary+swap
comparison design at the IR level. **Conscious exclusion signal**: negation/logical mutations are
kept in `experimental`, not `cxx_default` — an IR-level echo of PIT keeping ABS/UOI experimental.

---

## Infection (PHP) — the largest, most finely categorised set

Primary source: [infection.github.io/guide/mutators](https://infection.github.io/guide/mutators.html).
Infection has the broadest catalog and the most explicit categories; most are on by default,
with a few in named profiles.

Categories (with representative mutators): **Arithmetic** (`Plus`, `Minus`, `Multiplication`,
`Division`, `Modulus`, `Exponentiation`, bitwise, and `*Equal` assignment forms); **Conditional
Boundary** (`GreaterThan`→`GreaterThanOrEqualTo`, …); **Negated Conditionals** (`Equal`,
`NotEqual`, `Identical`, `NotIdentical`, relational negations); **Equal/Identical**
(`EqualIdentical`, `NotEqualNotIdentical`) — **disabled by default, enabled via the `@equal`/
`@identical` profiles**; **Boolean** (`TrueValue`, `FalseValue`, `LogicalAnd`/`LogicalOr`/
`LogicalNot`, and sub-expression negations like `LogicalAndSingleSubExprNegation`); **Cast**
(`CastArray`, `CastBool`, `CastFloat`, `CastInt`, `CastObject`, `CastString`); **Function
Signature** (`PublicVisibility`, `ProtectedVisibility`); **Increments** (`Increment`,
`Decrement`); **Return Values** (`TrueValue`, `FalseValue`, `IntegerNegation`, `OneZeroFloat`,
`FloatNegation`, `This`, `FunctionCall`, `NewObject`, `YieldValue`, `ArrayOneItem`); **Removal**
(`ArrayItemRemoval`, `FunctionCallRemoval`, `MethodCallRemoval`, `CatchBlockRemoval`,
`MatchArmRemoval`, `CloneRemoval`, `ConcatOperandRemoval`, `ReturnRemoval`, `SharedCaseRemoval`);
**Loop** (`Break_`, `Continue_`, `Foreach_`, `For_`, `While_`, `DoWhile`); **Operator**
(`Coalesce`, `Concat`, `NullSafeMethodCall`, `NullSafePropertyCall`, `Spread*`, `Ternary`,
`IfNegation`, `ElseIfNegation`); **Exceptions** (`Throw_`, `Finally_`, `UnwrapFinally`);
**Type/Number/Regex** (`OneZeroFloat`, `IncrementInteger`; `PregQuote`, `PregMatchMatches`,
`PregMatchRemoveCaret`/`Dollar`/`Flags`); **Unwrap** (40+ `Unwrap*` mutators that replace
`f(x)` with `x` — e.g. `UnwrapArrayMap`, `UnwrapTrim`, `UnwrapStrReplace`); **Sorting**
(`Spaceship`).

**High-value / novel for C#**: the **Return Values** family (again — cross-tool consensus that
mutato lacks it), the **Removal** family split at the *right* granularity
(`MethodCallRemoval`/`ReturnRemoval`/`CatchBlockRemoval` — narrower and safer than a blanket
statement-delete), **Cast** mutators (C# has explicit casts + `checked`/`unchecked`), the
**null-handling** operators (`Coalesce`, `NullSafeMethodCall`/`NullSafePropertyCall` = `?.`→`.`),
and **`Unwrap*`** (the general "replace `f(x)` with its argument" — mutato only does this for
LINQ). **Conscious exclusion signal**: `EqualIdentical`/`NotEqualNotIdentical` are **off by
default behind profiles** because in PHP `==` vs `===` mutation is usually equivalent /
context-dependent — a direct precedent for gating a mutation class behind opt-in when its
equivalent-rate is high (mutato does the same with `--numeric-literals`).

---

## universalmutator (regex, multi-language) — the "blind swap" counter-example

Primary source: the static rule files in
[`universalmutator/static/`](https://github.com/agroce/universalmutator/tree/master/universalmutator/static)
(`universal.rules`, `c_like.rules`, `java.rules`). universalmutator is regex-based and
language-agnostic — interesting precisely because it swaps **without a type/semantic model**, so
it produces swaps the curated tools refuse.

- `universal.rules`: arithmetic cross-product (`+`→`- * / %`, and back), and a **dense relational
  cross-product** — e.g. `!= ==> ==, <=, >=, >, <` and `== ==> !=, <=, >=, >, <`. Note it will
  happily turn `==` into `<=` on *any* operands (no numeric gate).
- `c_like.rules`: **statement commenting-out** (`\S+ ==> /*\S+*/` — a removal/deletion mutator),
  condition negation (`if (X) ==> if (!X)`) and **condition forcing** (`if (X) ==> if (0==1)` /
  `if (1==1)`), `while (X) ==> while (!X)`, **`else ==>`** (else-branch removal), and short-
  circuit forcing (`|| … ==> || (0==1)`, `&& … ==> && (1==1)`).
- `java.rules`: `synchronized ==>` (remove), and connector-collapse (`&& … ==> && true`,
  `|| … ==> || false`).

**High-value / novel for C#**: the **condition-forcing** and **else-removal** rules (validates
the Stryker/PIT forcing candidate). **Conscious exclusion signal (inverted)**: universalmutator's
`== ==> <=/>=/>/<` is *exactly* the swap mutato's semantic gate refuses on non-numeric operands
(CE) — and universalmutator's own workflow assumes a **post-hoc compile/redundancy filter** to
discard the resulting invalid/equivalent mutants. mutato pushes that filter to *emission time*
(G1/G2). This tool is the concrete example of the noise mutato's gates exist to avoid.

---

## Major (Java, research tool) — the classic operator abbreviations

Primary source: the
[Major Mutation Framework manual](https://mutation-testing.org/doc/major.pdf) (v1.3.4). Major is
the canonical research operator set and the source of the standard abbreviations:

- **AOR** Arithmetic Operator Replacement (`+`→`-`, …).
- **LOR** Logical (bitwise) Operator Replacement (`^`→`|`, …).
- **COR** Conditional Operator Replacement (`||`→`&&`, …).
- **ROR** Relational Operator Replacement (`==`→`>=`, …) — the full relational cross-product.
- **SOR** Shift Operator Replacement (`>>`→`<<`, …).
- **ORU** Operator Replacement Unary (`-a`→`~a`).
- **LVR** Literal Value Replacement (replace a literal with 0 / a positive / a negative value).
- **STD** Statement Deletion (delete a whole statement — the aggressive removal operator).

**High-value / novel for C#**: **STD** (whole-statement deletion — the most general removal
mutator, a research default but equivalent-/CE-prone) and **LVR** (a *structured* literal
replacement — `n`→`0` and sign flips, more principled than mutato's `n±1`). **Conscious exclusion
signal**: Major is a *research* tool and enables STD by default; the *production* tools (PIT,
Mull) demote general statement/call deletion to opt-in — the clearest illustration of the
production-vs-research line on removal aggression.

---

## Cross-tool operator matrix

Rows = operator families; cells: **D** ships default-on · **O** ships opt-in/experimental ·
**X** consciously excluded (reason in notes) · **–** n/a to that language · blank = not shipped.
mutato column reflects `src/Mutato.CscWrapper/Support.cs`.

| Operator family | PIT | Stryker(.NET) | mutmut | cosmic-ray | Mull | Infection | univ.mut. | Major | **mutato** |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Arithmetic binary (AOR) | D | D | D | D | D | D | D | D | **D** (numeric-gated) |
| Arithmetic deletion (AOD/operand) | O | | | | | (Unwrap) | | | |
| Relational + boundary (ROR) | D | D | D | D | D | D | D | D | **D** |
| Conditional/equality negation | D | D | D | D | O | D | D | D | **D** (Equality/Comparison) |
| Force condition → const true/false | O | D | | (0-iter loop) | | | D | | |
| Logical connector `&&`↔`||` (COR) | D | D | D | D | O | D | D | D | **D** |
| Bitwise `&`↔`|`/xor/shift (LOR/SOR) | O | D (`&=`) | D | D | D | D | | D | **D** (`&`/`|` + `&=`/`|=`) |
| Boolean literal flip | D | D | D | D | | D | D | | **D** |
| Unary `!`/negation removal | D (`INVERT_NEGS`) | D (`NotRemoval`) | D | D | D (`minus_to_noop`) | D | D | | **D** (`!x`→`x`) |
| Unary insertion (UOI / AddNot / ABS) | O | | | D (`AddNot`) | | (sub-expr neg) | | | |
| Increment/decrement swap | D | D | D | | D | D | | | **D** (Update) |
| Increment/decrement removal | O | | | | | | | | |
| Compound-assignment swap | | D | D | | D | D | | | **D** (Assignment) |
| Augmented → plain assignment | O (member) | | D | | | | | | |
| Numeric literal mutation | O (`INLINE_CONSTS`) | | D | D | | D | | D (`LVR`) | **O** (`--numeric-literals`) |
| Constant replacement (CRCR → 0/±1) | O | | | | | D (`OneZero`) | | D (`LVR`) | |
| String literal → empty/marker | | D | D (case flip) | | | | | | **D** |
| String-method swap (upper↔lower …) | | | D | | | | | | **(LINQ-only analog)** |
| Array/collection emptying | | D | | | | D (`ArrayItemRemoval`) | | | **D** (DataTable, static-only) |
| **Return-value mutators** | **D** | | | | | **D** | | | **— (gap)** |
| Void-call removal | D | (Block) | | | D | D (`MethodCallRemoval`) | D (comment-out) | D (STD) | **D** (BlockRemoval) |
| Non-void call → default/const | O | | (arg-None) | | D (`→42`) | D | | | |
| Statement deletion (STD) | O | D (Block) | | | | D (`ReturnRemoval` …) | D | D | **partial** (void call only) |
| Exception-handler mutators | | | | D (`ExceptionReplacer`) | | D (`CatchBlockRemoval`/`Throw_`) | | | |
| Cast / conversion mutators | | | | | | D (`Cast*`) | | | |
| Null-handling (`??`, `?.`) | | D (`??`→`&&`) | | | | D (`Coalesce`/`NullSafe*`) | | | |
| Regex mutators | | D | | | | D | | | **(scored/deferred)** |
| break/continue / loop mutators | | | D | D | | D (Loop) | | | |
| Decorator/attribute removal | | | | D | | | | | |
| Argument removal / propagation | O (`ARGUMENT_PROPAGATION`) | | D | | | D (`Unwrap`) | | | |
| Data-table collapse (large static) | | | | | | | | | **D** (mutato-only, A3) |

Two mutato rows are worth calling out: **DataTable** collapse appears to be **mutato-only** among
surveyed tools (the closest peers are Stryker's `ArrayLiteralItemsRemoval` and Infection's
`ArrayItemRemoval`, which empty *any* array element-by-element rather than collapsing a *large
static reference table* to one HOM); and mutato's **numeric-operand semantic gating** on
arithmetic/relational is a property the regex tools (universalmutator) structurally cannot have.

---

## Candidates for mutato (operators it lacks that plausibly carry value-per-mutant)

Ordered roughly by value-per-mutant for C#. Each is framed for the #60 scoring synthesis.

1. **Return-value mutators** — *the strongest candidate.* Replace `return expr;` with a
   type-appropriate default: `return default;`/`null` (reference/nullable), `0` (numeric),
   `false`/`true` (bool), `""` (string), empty collection. **Ships in:** PIT (5 default-on return
   mutators), Infection (Return Values family). **Why high-value for C#:** targets the exact
   "method computes the right value but a test only checks it ran" gap; C#'s `default`/`null`
   and nullable-reference types make the replacement uniformly type-valid (G1-friendly).
   **Noise risk:** low–medium — equivalent when the method already returns that value; `null`
   returns may throw downstream (still a *kill*, not an equivalent). Split narrow like PIT
   (`EMPTY_/FALSE_/TRUE_/NULL_/PRIMITIVE_RETURNS`) rather than one blunt operator.

2. **Null-handling mutators (`??`, `?.`)** — *C#-specific-novel.* `a ?? b`→`a` and →`b`;
   `x?.M()`→`x.M()` (force the non-null path). **Suggested by:** Stryker `NullCoalescingToAnd`,
   Infection `Coalesce`/`NullSafeMethodCall`/`NullSafePropertyCall` — but the shared Stryker
   table marks `?.` mutation **JS-only**, so C# `?.` is an *unfilled* niche. **Why high-value:**
   null-guarding is where C# bugs concentrate; `?.`→`.` directly asks "is the null case tested?"
   **Noise risk:** medium — `?.`→`.` can throw NRE (a kill); `??`→`a` is equivalent when the LHS
   is provably non-null.

3. **Force-condition-to-constant (predicate collapse)** — replace an `if`/`while`/`? :` predicate
   with `true`/`false` (distinct from mutato's operator-level negation). **Ships in:** PIT
   `REMOVE_CONDITIONALS` (opt-in), Stryker `*ToTrue`/`*ToFalse` (default), universalmutator
   `if(...)=>if(1==1)`/`if(0==1)`. **Why high-value:** one mutant per branch tests "is this guard
   exercised in both directions?" — subsumes many operator swaps. **Noise risk:** medium —
   equivalent when a branch is unreachable or dominated; keep it one-per-predicate.

4. **Exception-handler mutators** — *C#-specific-novel.* Remove a `catch` block (let it
   propagate), swap the caught type to a broader/narrower one, or delete a `throw`. **Ships in:**
   cosmic-ray `ExceptionReplacer`, Infection `CatchBlockRemoval`/`Throw_`/`Finally_`. **Why
   high-value:** exception-swallow (`catch { }`) is a classic untested C# defect; a mutator that
   removes the catch asks "does any test assert the failure surfaces?" **Noise risk:** medium —
   removing a catch can change control flow broadly; gate to `catch` blocks with a body.

5. **String-method swap** — extend mutato's LINQ-swap machinery to `System.String`/`char`:
   `ToUpper`↔`ToLower`, `TrimStart`↔`TrimEnd`, `StartsWith`↔`EndsWith`, `IndexOf`↔`LastIndexOf`,
   `PadLeft`↔`PadRight`. **Ships in:** mutmut (`lower`↔`upper`, `lstrip`↔`rstrip`, `find`↔`rfind`,
   …). **Why high-value:** genuinely-opposite methods → low equivalent rate; reuses the existing
   overload-verified swap infra (`SiblingExists`). **Noise risk:** low.

6. **Non-void call-result substitution / statement deletion (STD)** — broaden removal beyond
   void calls: replace a non-void call's result with a default (PIT `NON_VOID_METHOD_CALLS`, Mull
   `→42`) and/or delete assignment/expression statements (Major `STD`, Infection `MethodCallRemoval`).
   **Why high-value:** the most general "is this line load-bearing?" probe. **Noise risk:**
   **high** — the reason PIT/Mull keep it opt-in and only Major (research) defaults it; CE- and
   equivalent-prone. If shipped, **gate hard and default-off**, per the production-tool consensus.

7. **Cast / conversion mutators** — *C#-specific-novel.* Remove an explicit cast, swap
   `checked`↔`unchecked`, or swap a numeric cast target (`(int)`↔`(long)`). **Suggested by:**
   Infection `Cast*`. **Why high-value:** overflow/precision bugs live here. **Noise risk:**
   medium — many casts are semantically required (removal → CE, caught by G1) or truly equivalent.

8. **Structured literal replacement (LVR / CRCR)** — beyond `n±1`, add `n`→`0`, `n`→`-n`, and
   for booleans/constants the CRCR set. **Ships in:** Major `LVR`, PIT `EXPERIMENTAL_CRCR`,
   Infection. **Why high-value:** `→0` and sign-flip catch different faults than `±1` (off-by-a-
   lot vs off-by-one). **Noise risk:** shares `--numeric-literals`' equivalent profile; fold in
   as extra targets under the same opt-in gate.

9. **Unary insertion / negation-removal on numerics** — insert a `-`/`~`/`!` (PIT `UOI`,
   cosmic-ray `AddNot`, Major `ORU`) or remove numeric negation `-x`→`x` (PIT `INVERT_NEGS`, Mull
   `minus_to_noop`). mutato removes logical `!` but not numeric `-`. **Noise risk:** medium;
   insertion variants are the classic equivalent-mutant hotspots — keep them experimental if at
   all.

10. **break/continue & loop mutators** — swap `break`↔`continue`; force a loop to zero iterations
    (cosmic-ray `zero_iteration_for_loop`, Infection Loop family, mutmut). **Why high-value:**
    cheap, targeted loop-termination tests. **Noise risk:** low–medium.

**Deliberately NOT recommended** (learned from the survey): a blind relational cross-product
(`==`→`<=/>=/…` on any type, universalmutator-style) — mutato's numeric gate exists specifically
to avoid it; and general array/collection element-emptying beyond the DataTable-collapse case
(Stryker/Infection do it, but it's the noisy per-element pattern mutato's A3 already replaced).

---

## Cross-referencing mutato's existing rejections

The map's premise is that a rubric can *encode* mutato's signal-over-noise rejections. The survey
confirms both rejections sit on the correct side of the curated-vs-blind line:

| mutato rejection | what it is | how the surveyed tools treat the same signal | rubric encoding |
| --- | --- | --- | --- |
| **`ConfigureAwait(true/false)` flip** (`Support.cs:137-146`) | a boolean-literal flip with **no observable behaviour** in a test host (no captured `SynchronizationContext`) → equivalent-mutant factory (53/96 survivors on EnumerableAsyncProcessor) | No tool has a `ConfigureAwait` operator (C#-specific), but the **principle** — *don't mutate what can't carry observable behaviour* — is exactly mutmut skipping **triple-quoted strings** ("mutation is meaningless") and PIT retiring `RETURN_VALS`. The **blind** tool (universalmutator) has no such guard. | G2 (observability): an operator is excluded/context-suppressed when the mutant is provably behaviour-equivalent in the test environment. |
| **`Count`→`LongCount` swap** (`Support.cs:664-666`) | changes the **result type** (`int`→`long`); through a `var` local it either breaks compilation (unattributable → whole-file revert) or compiles to an equivalent | Curated AST tools all preserve type: PIT/Stryker/mutmut/Infection only swap within a type domain (their `First↔Last`, `lower↔upper` analogs never change the static type). The **regex** tool (universalmutator) *would* emit it — it has no type model, and relies on a post-hoc filter to drop the equivalent/invalid result. | G1 (type-validity) + a **type-preservation** sub-rule: reject a method/operator swap whose replacement changes the expression's static type. |

The takeaway for #60: mutato's rejections are not ad-hoc — they are the two law gates (G1 type,
G2 observability) applied to specific C# idioms, and every curated tool in the survey applies the
same two gates in its own vocabulary. The rubric should score a candidate operator on
(a) value-per-mutant (fault classes caught) and (b) its G1/G2 exposure (CE-rate, equivalent-rate),
and default-off or reject anything whose equivalent-rate matches the classes above — which is
precisely how PIT (`RETURN_VALS`, `REMOVE_CONDITIONALS`), Mull (`experimental` negation), and
Infection (`@equal`/`@identical` profiles) already tier *their* catalogs.

---

## Sources

- PIT / Pitest mutator catalog (default vs optional vs experimental groups):
  https://pitest.org/quickstart/mutators/
- Stryker shared "mutation-testing-elements" supported-mutators table (StrykerJS / Stryker.NET /
  Stryker4s): https://stryker-mutator.io/docs/mutation-testing-elements/supported-mutators/
- mutmut operator definitions (source):
  https://github.com/boxed/mutmut/blob/main/src/mutmut/mutation/mutators.py
- cosmic-ray Mutation Operators (docs):
  https://cosmic-ray.readthedocs.io/en/latest/how-tos/operators.html
- cosmic-ray operator package (source, one file per operator):
  https://github.com/sixty-north/cosmic-ray/tree/master/src/cosmic_ray/operators
- Mull Supported Mutations (IR-level, `cxx_*` groups):
  https://mull.readthedocs.io/en/latest/SupportedMutations.html
- Infection (PHP) mutators guide (categorised catalog + profile-gated mutators):
  https://infection.github.io/guide/mutators.html
- universalmutator regex rule files (language-agnostic swaps):
  https://github.com/agroce/universalmutator/tree/master/universalmutator/static
- Major Mutation Framework manual v1.3.4 (AOR/LOR/COR/ROR/SOR/ORU/LVR/STD):
  https://mutation-testing.org/doc/major.pdf
- mutato operator source (this repo): `src/Mutato.CscWrapper/Support.cs`
