# Pre-emission viability gating — per-operator classification & speculative-binding ROI

Resolves [#97](https://github.com/slang25/mutato/issues/97) (research), child of the
mutant-emission-hygiene map [#95](https://github.com/slang25/mutato/issues/95). Builds on
[#96](https://github.com/slang25/mutato/issues/96) / `docs/wayfinder/CE-NOISE-AUDIT.md`.
Date: 2026-07-15.

## Question

Which of mutato's operators emit **purely on syntax** (relying on the compile backstop to
catch invalid mutants after the fact), and could a **cheap semantic check at rewrite time**
reject doomed mutants *before* the build? Classify every operator; estimate the ROI of a
speculative-binding pre-filter given #96's measured CE rate.

## TL;DR

- **mutato is already mostly semantically gated.** Of its ~10 mutation operators, exactly
  **one** emits purely on syntax without a viability check: **compound-assignment swap**
  (`+=`→`-=`). Every other operator is either **type-universal-safe** (its replacement is
  valid for any operand the syntax admits) or **actively semantic-model-gated** at rewrite
  time (`GetTypeInfo` / `GetSymbolInfo` / `IsNumeric` / arity check).
- **The constant-context class is a syntactic guard with one hole, not a missing gate.**
  `InConstantContext` already blocks case labels, constant patterns, attributes, enum
  members, default parameters, and `const` fields/locals. #96's CS0150 was **not** a
  `case` label — verified it was the **`goto case <literal>`** form, which
  `InConstantContext` doesn't enumerate. (Correction to #96, which called it "case label".)
- **A general speculative-binding pre-filter has negative ROI.** It is O(mutants) semantic
  work to prevent a 0–8% CE tail that the backstop already absorbs in O(iterations)
  (1–2 full binds, amortised over the whole batch), and it **can't** catch the actual CE
  classes anyway — const-context (CS0150), not-all-paths (CS0161), and fall-through
  (CS0163) are context/flow errors, not expression-binding failures.
- **Recommendation:** don't build the pre-filter. Close the two concrete holes with the
  cheap, targeted techniques mutato already uses elsewhere: (A) type-gate `CompoundSwap`
  operands (mirror `BinaryCandidates`' `IsNumeric` check); (B) add the `goto case` form to
  `InConstantContext`. Keep the backstop as the catch-all for the long tail.

## Per-operator classification

Every operator funnels through **`ExprMutable`** = `_typeMatches(...)` (the `--filter`
type scope) **∧ `!InConstantContext` ∧ `!InExpressionTree`**. That is the shared
context gate; the "rewrite-time check" column below is the operator's *own* viability
logic on top of it.

| # | operator | category | own rewrite-time viability check | CE-viable? | class |
| --- | --- | --- | --- | --- | --- |
| 1a | binary relational / arithmetic | Comparison / Arithmetic | **`IsNumeric(lt) && IsNumeric(rt)`** via `_model.GetTypeInfo` (`BinaryCandidates`); `DeclaresVariable` guard | no | **semantically type-gated** |
| 1b | binary equality / logical | Equality / Logical | none needed — `==`/`!=`/`&&`/`\|\|`/`&`/`\|` are valid for the operand types by construction | no | type-universal-safe |
| 2 | boolean literal flip | Boolean | `ConfigureAwait`-equivalent skip; `bool`↔`bool` is always valid | no | type-universal-safe |
| 3 | string literal → `""` | String | `""` is always a valid string; context via `InConstantContext` | no | type-universal, context-gated |
| 4 | numeric literal → n±1 (opt-in) | Literal | n±1 always valid `int`; context via `InConstantContext` | **only via the `goto case` hole** | context-gated, **1 hole** |
| 5 | unary `!x` → `x` | Unary | `!` binds only on `bool`, so the operand is `bool`; `DeclaresVariable` guard | no | type-universal-safe |
| 6 | LINQ sibling swap | Linq | **`GetSymbolInfo` == `System.Linq.Enumerable`** + **`SiblingExists(name, exact arity)`**; deliberately excludes `Count`→`LongCount` (return-type change) | negligible (generic-constraint tail) | **semantically gated** |
| 7 | static data-table collapse | DataTable | **`IsDataContext`** (`GetEnclosingSymbol` static field/prop, or read-only-collection `GetTypeInfo`); trims initializer to element 0 — type-preserving | no | **semantically gated** |
| 8 | **compound-assignment swap** | Assignment | **kind-only** (`CompoundSwap`); **no operand type check** | **YES — CS0019** on string / delegate / any non-arithmetic operand | **syntax-only, ungated** ← gap |
| 9 | increment/decrement swap | Update | kind-only (`UnarySwap`) | negligible (a custom type defining only `operator ++`) | type-universal in practice |
| 10 | statement removal | BlockRemoval | **`GetSymbolInfo(...).ReturnsVoid`** + `!DeclaresVariable`; emitted as a *guard*, never a deletion | no (can't cause CS0161) | **semantically gated** |

The standalone rewriters in `Support.cs` — `GuardRewriter`, `TimeProviderWrapper` (removed
in #716), `LoopWrapper`, `RuntimeVisibilityRewriter` — are **not** mutation operators (they emit no
catalog entry; they are cooperative time-guard / visibility instrumentation) and are out of
scope here.

### The two — and only two — real CE sources

1. **Compound-assignment swap (operator 8), default-on.** `s += "x"` → `s -= "x"` is CS0019
   because `string` has no `operator -`. This is the *only* operator that emits on syntax
   with no viability check. It is also the entire ~8% default CE rate #96 measured.
2. **`goto case <literal>` (operator 4, opt-in `--numeric-literals`).** Verified against the
   real csc build: `ConstContext.cs(23,17): CS0150` was the `goto case 5` at source line 22
   — **not** the `case 5:` label at line 19, which `InConstantContext` correctly guards
   (`CaseSwitchLabelSyntax`). The `goto case` form is a `GotoStatementSyntax` whose
   expression the ancestor-walk never matches, so it slips through. The CS0150 then cascades
   into method-wide CS0161/CS0163 and drops innocent same-method mutants (#96's collateral).

## Could a speculative-binding pre-filter help?

The ticket proposes `SemanticModel.GetSpeculativeSymbolInfo(pos, expr,
SpeculativeBindingOption.BindAsExpression)` (discriminator: `Symbol is null &&
CandidateReason != None`), and `TryGetSpeculativeSemanticModel` for statements.

**What it can catch:** expression-binding failures — operator/overload resolution and symbol
lookup. It *would* catch the compound-swap CS0019 (the swapped `-=` fails operator
resolution on `string`).

**What it cannot catch — which is most of the CE surface:**

| CE class | why speculative expression-binding misses it |
| --- | --- |
| CS0150 "constant expected" (`goto case`, and any const slot) | not a binding failure of the ternary — it *binds fine*; the error is that the **enclosing context** requires a compile-time constant. Only visible in the real syntactic slot. |
| CS0161 not-all-paths-return | a **control-flow** property of the whole method, not of the replacement expression. |
| CS0163 switch fall-through | a **switch-structure** error, surfaces at a sibling label. |

These are exactly what mutato already handles the *right* way: the **syntactic**
`InConstantContext` walk (for the const class) and the **whole-file backstop bind** (for the
flow/structure class). Speculative *expression* binding is the wrong instrument for them.

**The trap the ticket names is already avoided.** mutato never validates a rewritten
fragment by re-parsing it in isolation (`ParseText(node.ToFullString())` — where `a - b`
parses as a top-level error and rejects everything). The backstop re-parses the **whole
serialized file** and binds it in the **real compilation** (`Backstop.cs` L85-91) — i.e.
"diagnostics on the attached node in its real context", which is what the ticket endorses.

### ROI

| approach | cost | catches | verdict |
| --- | --- | --- | --- |
| current backstop | **O(iterations)** full binds — 1 mandatory + ~1 per prune pass (#96: binds=2), amortised over the *entire* batch; also catches text-level breakage & subtracts environmental errors | **all** CE classes | keep — irreplaceable safety net |
| general speculative pre-filter | **O(mutants)** speculative binds at emission | only expression-binding failures (a *subset*); misses const/flow/structure | **negative ROI** — more semantic work, smaller coverage, can't retire the backstop |
| targeted gate (A + B below) | **O(1)** per candidate — one `GetTypeInfo`/`IsNumeric` and one extra `switch` arm; techniques already in the code | the two *measured* CE sources (→ ~0% default CE) | **do this** |

At mutato's measured CE rate (0–8% default; 13% only under the opt-in `--numeric-literals`),
per-mutant speculation spends O(mutants) to prevent a tail the backstop already clears in
1–2 binds — and it cannot retire the backstop, so it is pure added cost. The backstop's
amortised, whole-batch design is the correct architecture for a low CE rate; the answer is
to shrink the rate at its two sources, not to bolt a second semantic pass in front of it.

## Recommendation (for the downstream execution map)

**Do not build a speculative-binding pre-filter.** Close the two holes with the cheap
techniques mutato already uses, and keep the backstop as the catch-all:

- **(A) Type-gate compound-assignment swap** (operator 8). Before emitting, require both
  operands numeric — reuse `IsNumeric(_model.GetTypeInfo(...))`, exactly as
  `BinaryCandidates` already does for arithmetic/relational. (A stricter/looser variant:
  check the swapped compound operator resolves via `GetSpeculativeSymbolInfo` on the
  assignment — but the `IsNumeric` mirror is simpler and matches existing style.) Eliminates
  the entire default CE rate.
- **(B) Extend `InConstantContext`** with the `goto case <literal>` form (a
  `GotoStatementSyntax` carrying `CaseKeyword`). One `switch` arm. Eliminates the
  `--numeric-literals` CS0150 + its collateral.
- **Keep the backstop** for the residual long tail no gate is worth hand-proving: LINQ
  sibling swaps with incompatible generic constraints, a custom type defining only
  `operator ++`, target-typed edges. These are rare and cheap for the amortised backstop to
  absorb.

Both fixes are **pre-emission** (the mutant is never emitted), which is strictly cheaper and
safer than emit-then-revert — and, unlike a general pre-filter, they add ~O(1) per candidate
using machinery already in `SchemataRewriter`.

## Dispositions

| finding | disposition |
| --- | --- |
| Operators 1a, 6, 7, 10 semantically gated at rewrite time; 1b, 2, 3, 5, 9 type-universal-safe | **already-handled** — cited above |
| Operator 8 (compound swap) syntax-only, ungated → CS0019 | **confirmed gap** (from #96) — fix (A), a localized type-gate |
| `InConstantContext` misses `goto case <literal>` → CS0150 (opt-in) | **confirmed gap**, refines #96's "constant-slot" finding — fix (B), a one-line syntactic guard |
| General speculative-binding pre-filter | **won't-do** — negative ROI; misses the dominant CE classes; can't retire the backstop |
