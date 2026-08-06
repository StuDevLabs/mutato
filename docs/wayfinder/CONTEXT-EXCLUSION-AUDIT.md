# Context-exclusion audit: identifier/update/unary operators in invalid slots + operator×config matrix coverage

Wayfinder [#95](https://github.com/slang25/mutato/issues/95) research ticket
[#99](https://github.com/slang25/mutato/issues/99). Sibling to
[CE-NOISE-AUDIT](CE-NOISE-AUDIT.md) (#96) and [PRE-EMISSION-GATING](PRE-EMISSION-GATING.md)
(#97) — this one takes the **invalid-context** and **test-matrix** angle those two only
brushed.

## TL;DR

- **Name-syntax slots are structurally unreachable — no gap, no guard needed.** mutato has
  **no identifier-rename operator**. Only two operators rewrite an identifier *token* — the
  LINQ method-name swap (`First()`→`Last()`) and the `++`/`--` update swap — and both are
  pinned to evaluated **expression positions** by a semantic-model bind or by
  expression-statement syntax. A `namespace Foo.Bar` / `using A.B` / qualified type name /
  `nameof(...)` / `typeof(...)` is `NameSyntax`/`TypeSyntax`, is never visited by any
  operator, cannot bind to a `System.Linq.Enumerable` method, and cannot hold a `++`. The
  peer-engine "rename fired in a namespace" bug **cannot occur here** — it's designed out,
  not guarded out.
- **Constant-only slots are gated except the two holes #96/#97 already own.** `InConstantContext`
  covers attribute + attribute-arg, `case` label, enum member, constant pattern, `const`
  field, local `const`, default parameter. The only unguarded const slot is **`goto case
  <literal>`** (opt-in `--numeric-literals`, CS0150) — already a confirmed gap in #97, fix
  (B). The compound-swap CS0019 (#96 fix A) is a *type* miss, not a const-slot miss. **#99
  adds no new engine gap in this class**; it confirms and cross-references.
- **One genuinely new inspection-level finding: query-syntax over `IQueryable` escapes the
  expression-tree gate.** `InExpressionTree` keys on a *lambda syntax node*; a `from…where…
  select` clause over an `IQueryable` source compiles to an expression tree with **no visible
  lambda**, so a binary/unary mutation in the clause injects a `Sel(...)` call into a
  provider-translated tree → runtime `NotSupportedException` (not a compile error → the
  backstop misses it → counts as "killed" for the wrong reason or crashes the provider).
  Narrow (IEnumerable query syntax is fine), unverified empirically — flagged as a candidate
  for the execution map.
- **Matrix coverage is the confirmed gap #99 owns.** No automated `[Fact]` ever runs with
  `--numeric-literals` or `--data-detail`. Only `--filter` is exercised. The `Literal`
  operator — the one most exposed to constant slots and the `goto case` hole — has **zero
  regression coverage**, and the `CeProbe` const-context fixture is a **manual audit asset
  asserted by no test**. A context-exclusion regression in the aggressive corner would pass
  CI green — exactly the peer-engine failure mode. Fix: a sentinel/matrix test (proposed below).

---

## The operator set (what actually exists)

From `src/Mutato.CscWrapper/Support.cs` (`SchemataRewriter`). Ten emitting operators; the
column that matters for this ticket is **"touches an identifier token?"**

| # | Operator | Category | Visits | Touches an identifier? | Position pin |
|---|----------|----------|--------|------------------------|--------------|
| 1 | binary arith/rel/eq/logic/bitwise swap | Arithmetic/Comparison/Equality/Logical | `BinaryExpressionSyntax` | no | expression |
| 2 | bool literal flip | Boolean | `LiteralExpressionSyntax` | no | expression |
| 3 | string literal → `""` | String | `LiteralExpressionSyntax` | no | expression |
| 4 | numeric literal → n±1 (opt-in) | Literal | `LiteralExpressionSyntax` | no | expression |
| 5 | data-table collapse | DataTable | array/object/collection creation | no | expression |
| 6 | unary `!` removal | Unary | `PrefixUnaryExpressionSyntax` | no | expression |
| 7 | **LINQ method-name swap** | Linq | `InvocationExpressionSyntax` | **yes — `First`→`Last`** | **bound to `System.Linq.Enumerable`** |
| 8 | compound-assignment swap | Assignment | `ExpressionStatementSyntax` | no | expression-statement |
| 9 | **`++`/`--` update swap** | Update | `ExpressionStatementSyntax` | operates on an lvalue | **expression-statement only** |
| 10 | void-call statement removal | BlockRemoval | `ExpressionStatementSyntax` | no | expression-statement |

**There is no rename / identifier-substitution operator** (no local/param/field/method-name
mutation à la Stryker's identifier operators or the peer engine the ticket cites). The two
identifier-adjacent operators are #7 and #9.

---

## Part A — Name-syntax slots: unreachable by construction

The ticket's headline worry: can an identifier/update operator mutate an identifier that is
part of a name-syntax slot? Walked slot by slot against every operator:

| Name slot | Syntax kind | Reached by any operator? | Why |
|-----------|-------------|--------------------------|-----|
| `namespace Foo.Bar;` | `QualifiedNameSyntax` | **no** | No operator visits `QualifiedName`/`NameSyntax`. Not an `Expression`, not an `ExpressionStatement`. |
| `using A.B.C;` | `UsingDirectiveSyntax` → `NameSyntax` | **no** | same |
| qualified type name `A.B x;` | `QualifiedNameSyntax` | **no** | same |
| `nameof(x.y)` | argument is a named entity | **no** | The arg names an entity; it holds no binary/literal/`!`/`++` and no *invocation* (`nameof(xs.First())` is illegal), so #1–#9 find nothing. LINQ swap #7 needs an `InvocationExpression` — absent. |
| `typeof(T)` / `sizeof(T)` / `default(T)` | `TypeSyntax` | **no** | a type, not an evaluated expression |
| attribute name `[Foo]` | `NameSyntax` | **no** | name slot; the *arguments* are Part B |

The two identifier-touching operators specifically:

- **LINQ swap (#7)** rewrites `ma.Name` **only** after the semantic model binds the call to a
  method whose `ContainingType.ToDisplayString() == "System.Linq.Enumerable"`
  (`Support.cs:409`). A namespace / type / using / `nameof` identifier can never bind to an
  `Enumerable` extension method, so #7 cannot fire in a name slot. It is a *method-name* swap
  gated on the callee symbol, not a free identifier rename.
- **Update swap (#9)** fires only inside `VisitExpressionStatement` on a
  `Postfix/PrefixUnaryExpressionSyntax` that is the whole statement (`Support.cs:461-475`).
  `++`/`--` require an lvalue; a `NameSyntax` in a declaration slot is not one, and a
  `namespace`/`using`/type-name declaration is not an `ExpressionStatement`. Unreachable.

**Disposition — already-handled (structural). No new gap, no guard warranted.** The failure
class is designed out by the replacement-oriented, semantic-model-bound operator set. This is
the same shape as #98's conclusion for the equivalence axis: the design excludes the class,
so machinery to guard it would fire zero times.

---

## Part B — Constant-only contexts: gated except the two known holes

The literal/binary operators (#1–#4) *can* appear in constant-required slots. Gate is
`ExprMutable → !InConstantContext` (`Support.cs:698-699, 816-848`).

| Const slot | Guarded by `InConstantContext`? | Node matched |
|------------|-------------------------------|--------------|
| `[Attr(5)]` attribute argument | **yes** | `AttributeSyntax` / `AttributeArgumentSyntax` |
| `case 5:` / `case "x":` | **yes** | `CaseSwitchLabelSyntax` |
| `x switch { 1 => … }`, `is 5` | **yes** | `ConstantPatternSyntax` |
| `enum E { A = 5 }` | **yes** | `EnumMemberDeclarationSyntax` |
| `const int C = 5;` (field) | **yes** | `FieldDeclarationSyntax` + `const` |
| `const int c = 5;` (local) | **yes** | `LocalDeclarationStatementSyntax.IsConst` |
| `void M(int p = 5)` default param | **yes** | `ParameterSyntax` with `Default` |
| **`goto case 5;`** | **NO** | `GotoStatementSyntax` — not enumerated; walk hits `BlockSyntax` and returns false |
| `fixed int b[5];` buffer size | no | unsafe/rare; CE-caught by backstop, not worth a guard |
| `stackalloc int[5]`, `new int[5]` size | n/a | array/stackalloc sizes are **not** required constant — mutating is valid, no issue |

The single genuinely-unguarded const slot is **`goto case <literal>`**, reachable only under
opt-in `--numeric-literals` (the numeric operator #4) → CS0150, method-wide cascade. This is
**already confirmed** — #96 finding 2, corrected by #97 finding to be specifically the `goto
case` form (not the `case` label, which *is* guarded), fix (B) = add a `goto case` arm to
`InConstantContext`. The default-run compound-swap CS0019 (#96 fix A) is a *type* gap, not a
const-slot gap.

**Disposition — no new gap; #99 confirms and defers to #97's fix (B).** The const-context
surface is otherwise complete.

---

## Part C — Other invalid contexts: the query-syntax / `IQueryable` expression-tree escape

`InExpressionTree` (`Support.cs:758-786`) suppresses mutation inside a lambda converted to
`Expression<TDelegate>` — but it detects the tree by walking for a `LambdaExpressionSyntax` /
`AnonymousMethodExpressionSyntax` ancestor. **C# query syntax compiles clauses to expression
trees with no lambda syntax node:**

```csharp
// q is IQueryable<T> (EF Core, a LINQ provider, …)
var r = from x in q where x.A == x.B select x;   // -> q.Where(x => x.A == x.B), an Expression tree
```

The `where x.A == x.B` is a `WhereClauseSyntax.Condition` — a bare binary expression, no
`LambdaExpressionSyntax` above it. `InExpressionTree` returns false, so the Equality operator
(#1) emits a `Sel(id)==id ? x.A != x.B : x.A == x.B` ternary **into a tree the provider must
translate**. The provider can't translate `Mutato.MutantContext.Sel(...)` → runtime
`NotSupportedException`, **not** a compile error — so the whole-file backstop (which only
reverts *compile* failures) never sees it, and the mutant records as "killed" for the wrong
reason or crashes the query provider.

Scope: only bites when the query **source is `IQueryable`**. IEnumerable query syntax (the
common case in unit-tested library code) compiles to real delegates and mutates correctly.
Not reproduced empirically here (needs an IQueryable-heavy target — none in the 18
real-world logs; EF-shaped repos are the natural probe).

**Disposition — confirmed gap by inspection, unverified empirically. Candidate for the
downstream execution map**, feeding #97's pre-emission-gating axis: extend `InExpressionTree`
to also return true when the node sits in a query clause (`QueryExpressionSyntax` ancestor)
whose bound source type implements `IQueryable`. Low incidence; recommend a probe fixture
(a `DbSet`-shaped `IQueryable` stub) before committing the guard.

---

## Part D — Operator × config matrix coverage (the gap #99 owns)

### Config knobs that change what is emitted

From `src/Mutato.Cli/CliApp.cs` + `Orchestrator.cs`:

| Knob | Effect on emission | Env to wrapper |
|------|--------------------|----------------|
| `--numeric-literals` | enables operator #4 (numeric `n±1`) | `CSC_MUT_NUMERIC=1` |
| `--data-detail` | per-element data-table mutants instead of the one collapse HOM | `CSC_MUT_DATA_DETAIL` |
| `--filter <type>` | scopes mutation to matching declaring types | — |
| `--files <glob>` | scopes mutation to matching files | — |
| `--include-generated` | mutate `.g.cs` / generated code | — |

There is **no level / profile surface** (out of scope per #95, noted in #55).

### What the harness actually sweeps today

`tests/Engine.Tests` — every `Parity.Check` / `Harness.Mutate` call inventoried:

| Config exercised | By | 
|------------------|----|
| **default profile** (all knobs off) | ~all fixtures (BracelessIfElse, OutVarCall, DataTable, LinqEdges, GeneratedPartials, WarnAsError, EmptyLoopBody, KnownVerdicts, host-fidelity, …) |
| `--filter <type>` | GenericTypeFilter only |
| `--numeric-literals` | **none** |
| `--data-detail` | **none** |
| `--files <glob>` | **none** |
| `--include-generated` | GeneratedCodeExclusion (via config, one fixture) |

Consequences, in priority order:

1. **The `Literal` operator (#4) is never emitted by any `[Fact]`.** It is the operator most
   exposed to constant-required slots (Part B) and the *only* one that reaches the `goto case`
   hole. Its entire context-exclusion behaviour — the `InConstantContext` walk under
   `--numeric-literals` — is untested in CI. A regression that dropped, say, the
   `EnumMemberDeclarationSyntax` arm, or a `goto case` fix (B) that later regressed, would
   ship green. **This is precisely the peer-engine dormant-bug scenario the ticket names.**
2. **The `CeProbe` fixture is a manual audit asset, not a test.** `tests/fixtures/CeProbe`
   (with `ConstContext.cs` covering `case`, `const`, attribute, default-param, `goto case`,
   switch-arm patterns) exists and reproduces the const-slot behaviour — but it is run *by
   hand* (`CE_AUDIT=1 mutato … --baseline-only --plain`, per CE-NOISE-AUDIT.md), asserted by
   no `[Fact]`. The evidence corpus for the const-context class is not regression-locked.
   **RESOLVED (#109, G-99D):** promoted to `CeProbeSentinelTests` — a backstop-off `[Theory]`
   sweeping default / `--numeric-literals` / `--data-detail`, asserting a green baseline (=
   zero CE by construction) plus the G-96a/G-96b gate holes stay closed. Harness now 37/37.
3. **`--data-detail` per-element data mutants are untested.** `DataTableTests` asserts only
   the default *collapse* path; the detail path (`_inDataTable` tagging, "data coverage"
   bucket, score exclusion) has no coverage.

### Proposed sentinel / matrix test

The artifact the ticket asks for. Wire `CeProbe` into `Engine.Tests` and add a config sweep:

```csharp
// A [Theory] over the emission-affecting knobs on the two probe fixtures.
[Theory]
[InlineData(false, false)]  // default
[InlineData(true,  false)]  // --numeric-literals  <-- the currently-untested corner
[InlineData(false, true)]   // --data-detail
public void Const_context_exclusion_holds_across_config(bool numeric, bool dataDetail)
{
    var extra = new List<string>();
    if (numeric)    extra.Add("--numeric-literals");
    if (dataDetail) extra.Add("--data-detail");

    // Invariant A must hold in EVERY corner: baseline green, instrumented == pristine.
    // (Parity.Check already asserts baseline green + observational identity.)
    var (_, report) = Parity.Check("CeProbe",
        "CeProbe/CeProbe.csproj", "CeProbe.Tests/CeProbe.Tests.csproj",
        baselineOnly: false, env: new() { ["CSC_MUT_NO_BACKSTOP"] = "1" }, extra.ToArray());

    // With the backstop DOWN, a context-exclusion regression can't hide in a prune:
    // no emitted mutant may land on a const-required line. Assert by (file,line) against
    // the known const slots in ConstContext.cs (const init, case label, goto case,
    // default param, attribute arg, switch-arm pattern).
    foreach (var m in report!)
        Assert.False(IsKnownConstSlot(m.File, m.StartLine),
            $"{m.Mutato} mutant emitted into a const-required slot: {m.File}:{m.StartLine}");
}
```

Key: run **with `CSC_MUT_NO_BACKSTOP=1`** (as OutVarCall/LinqEdges/DataTable already do) so a
regression surfaces as a *failed assertion / red baseline* here rather than being silently
reverted by the backstop. The `--numeric-literals` row is the one that turns the dormant
corner into a CI tripwire.

**Disposition — confirmed gap → downstream fix task.** Add the CeProbe matrix test (and a
`--data-detail` assertion on DataTable). This is the ticket's requested deliverable and the
single actionable engine-hygiene item #99 produces.

---

## Findings summary (dispositions)

| # | Finding | Disposition |
|---|---------|-------------|
| A | identifier/update/unary operators in name-syntax slots | **already-handled (structural)** — no rename operator; #7/#9 are position/symbol-pinned. No guard warranted. |
| B | literals in constant-required slots | **no new gap** — `InConstantContext` complete except `goto case` (#97 fix B) and compound-swap type miss (#96 fix A); both already owned. |
| C | query-syntax mutation over `IQueryable` escapes `InExpressionTree` | **confirmed gap (by inspection, unverified)** — candidate for execution map; extend `InExpressionTree` to query clauses over `IQueryable`; needs a probe fixture. |
| D | no `--numeric-literals` / `--data-detail` in the regression matrix; CeProbe unasserted | **SHIPPED (#109, G-99D)** — `CeProbeSentinelTests` (backstop-off `[Theory]`, three configs) now locks the `Literal` operator + const-slot exclusion in CI. Harness 37/37. |

Confirmed gaps for the future execution map: **(C)** query/`IQueryable` expression-tree
escape (new, low-incidence, probe-first) and **(D)** the operator×config matrix / CeProbe
sentinel test (new, actionable now). Gaps A and B are dispositioned closed (A structural, B
already owned by #96/#97).
