# Static data tables: mutation strategy

> ℹ️ **Reading the kill percentages below:** the lunr-core run these figures come from
> **cannot** carry the rerun drift that inflated some warm-path scores — it predates the
> `vstest` host the bug required (2026-07-14). It was a default-settings run, so it can still
> mis-score first-touch mutants in either direction. Both caveats, the exposure rule and the
> per-document verdict: [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant
> counts are unaffected either way.**

> Status: design + shipping. Motivated by the lunr-core real-world run
> ([`docs/REALWORLD-LUNRCORE.md`](REALWORLD-LUNRCORE.md)), where one static stop-word list
> produced 119 mutants (100 survived) and dragged the headline score from ~82% down to 70.9%.

## The problem

A `static readonly` collection of literals — a stop-word list, a lookup table, a denylist — is
**data, not logic**. lunr-core's `EnglishStopWordFilter` is the canonical case:

```csharp
private static readonly Set<string> _stopWords = new Set<string>(
    new[] { "a", "able", "about", "across", "after", /* …115 more… */ });
```

Today every one of those 119 string literals becomes its own first-order mutant (`"a"` → `""`),
and because they live in a **static field initializer** each is routed to `.cctor` and run as a
**cold subprocess** mutant. Outcome on the real run:

- **119 mutants, 100 survived (84%)**, all cold — ~12 s of the run's cold phase.
- Headline score **70.9%**; excluding this one file it is **~81.8%** — an 11-point swing driven
  by a single data table. (`EnglishStemmer`'s static tables add more of the same.)

### Why the survivors are not test gaps

The 19 entries that *were* killed are exactly the common words a test corpus contains —
*a, about, all, and, but, from, has, have, he, his, in, is, not, than, the, was, when, while,
with*. The 100 survivors are the rarer entries (*across, afterwards, amongst, thereby*…) that no
test document happens to use. So the table's kill-rate measures **what fraction of the list the
test corpus exercises** — a *coverage* signal — not **test adequacy**. Demanding all 119 be killed
would force a test that pins every table row, which is over-specification (a brittle-test
anti-pattern). The tool was effectively pushing users toward worse tests and docking them for not
writing them.

### Why data literals differ from operator mutations

An operator mutation (`<` → `<=`) targets a **decision** — there is local control flow a test can
pin. A data-literal mutation targets a **value with no local decision**; the fault it models is a
data-entry typo, whose natural oracle is a schema / property / golden-file test, not N per-entry
unit assertions. Mutation testing here is asking the suite to do a job a different technique does
better — which is why the noise feels wrong rather than merely abundant.

## Naming the concepts (this is not invented)

- **"Composite / table-level mutant" = higher-order mutant (HOM)** — a mutant that applies several
  first-order changes as one unit (Jia & Harman, 2009). Well-established.
- **The underlying pathology = redundant / subsumed mutants** — a cluster of highly-correlated
  mutants that collectively answer ~one question but each counts as 1 in the denominator
  (minimal / subsuming mutant literature: Ammann, Kurtz, Papadakis).
- **The reframe = a category error** — on a data table the mutation score is silently measuring
  *data coverage*, not *adequacy*. Separating those two is the fix.

## Two orthogonal axes

The confusion dissolves once you see **what to generate** and **how to count** are independent.

### Axis A — what to generate

| | Behavior | Cost | Value |
|---|---|---|---|
| A0 status quo | 1 first-order mutant / element | N cold subprocs | dilutes |
| A1 suppress | emit nothing for detected data tables | 0 | loses "is it used at all?" |
| A2 sample | mutate a representative *k* | k cold | arbitrary, non-deterministic |
| **A3 collapse to 1 HOM** | one "table neutralized" mutant | **1 cold** | catches the real failure mode |
| A4 structural | mutate the access (`.Contains`), not the data | ~1 | tests logic, not data |

### Axis B — how to count

| | Behavior |
|---|---|
| B0 full weight each | status quo — dilutes |
| **B1 separate bucket** | run + report, **excluded from headline score** ("data coverage: k/N") |
| B2 bounded weight | whole table contributes weight 1 to the denominator |
| B3 asymmetric | kills count as bonus, survivors don't dock |

## Decision: A3 default + B1 opt-in

The key insight: **a data table's real signal is one bit plus a coverage fraction, not N adequacy
verdicts.**

### A3 is the default (always on)

Replace the N per-element mutants with **one HOM per table** that neutralizes it — concretely,
*reduce the initializer to its first element* (type-safe across every container shape; a true
"empty" breaks implicit-array type inference). This:

- answers the one question worth a headline verdict — *"does any test depend on this table holding
  more than a token entry?"* i.e. is the filter/table meaningfully exercised at all;
- costs **1 cold subprocess instead of N**;
- cannot mask (gutting a filter monotonically weakens it — no second-order cancellation);
- keeps the table *visible* in the score (unlike A1's silent drop), so a suite that never exercises
  the table still shows one live survivor.

This is exactly where the "composite mutant" idea earns its keep — as a **cost + coarse-signal**
device, not a scoring trick.

### B1 is opt-in (`--data-detail`)

For teams where the table *is* the product (security denylists, tokenizer exception lists), the
per-element detail is genuinely wanted. `--data-detail` **additionally** emits the per-element
mutants, flagged as *data* and **excluded from the mutation score**, reported as a separate
`data coverage: k/N` line. The A3 HOM stays in the score in both modes, so **the flag never moves
the headline** — it only adds detail. Named honestly as coverage, it can't masquerade as adequacy.

### Why not B2 (fractional weight)

A table contributing "weight 1" to the denominator is *theoretically* clean but **not intuitive** —
"why is this mutant worth 0.008 of a mutant?" reads as arithmetic sleight-of-hand in a report.
Calling the bucket **"data coverage"** communicates the same intent in language a user acts on.

### What counts as a "data context"

A large all-literal collection is treated as data when it is either:

1. **A field or auto-property initializer**, static or instance. A static one is the classic reference
   table (its initializer runs in the `.cctor`, so these are the expensive *cold* mutants). An instance
   one runs once per instance, but its entries are the same reference data (#770: sqids'
   settable `HashSet<string> BlockList { get; set; } = [ "0rgasm", … ]` gave 559 of the run's 575
   survivors). A constructor body, a getter body and a lambda inside the initializer are not
   initializers. Covers `new T { … }`, `new[] { … }`,
   the target-typed `new() { … }` idiom, **and the dictionary/indexer form
   `new() { [k] = v, … }`** (an `ObjectInitializerExpression`, distinguished from an
   object-*property* initializer by its `[key] =` / `ImplicitElementAccess` LHS).
2. **Declared immutable by target type** — the collection's target type is a read-only collection
   (`ReadOnlySpan<T>`, `ReadOnlyMemory<T>`, `IReadOnlyList/Collection/Set<T>`, `ImmutableArray<T>`,
   `ImmutableList/HashSet/SortedSet<T>`, `FrozenSet<T>`). This is the author's own promise that the
   sequence is fixed, so it applies **wherever the collection lives** — including a local inside a
   method — and can't be an accumulator/buffer. Confirmed safe: even a `ReadOnlySpan<T>` (ref
   struct) collapses through the schemata ternary and compiles.
3. **The whole body of a table factory** — a value-returning method, local function, or property or
   indexer getter whose only statement is `return <table>;`, or whose expression body is
   `=> <table>`. The member is the table spelled as a call: Markdig's
   `EmojiMapping.GetDefaultEmojiShortcodeToUnicode()` is `return new Dictionary<string, string>(1603)
   { { ":100:", "💯" }, … };`, and its two factories made 3,348 per-entry String mutants, 32% of
   that run's catalog, each killed by the one test that renders that emoji. A lambda is not a
   member (it can run long after, over captured state), a void or `async Task` body keeps only an
   initializer's `Add` side effects, and a table inside a larger returned expression (`=> new[] { … }[i]`) or
   after another statement is a lookup inside logic, so all of those stay per-element.

### What counts as a table "entry"

An entry is *immutable data* (`IsDataEntry`) when it is a literal, `string.Empty`, a unary-signed
literal, a constant expression the compiler folds (`Kind.Read | Kind.Write`, `1 << 4`, an enum member:
AsmArm64's generated register table had 1,375 `MRS | MSR` entries, each its own cold `.cctor` mutant,
#827), an object creation whose constructor arguments and initializer values are themselves data
(`new("string", format: "date")`, `new()`), a tuple of data (`("AElig", 0xC6, null)`, nested tuples
included), or a keyed entry, `[key] = value` or Add-style `{ key, value }`, whose **value** is data
(the key is table structure, not mutated content). This is broader than "bare literal": a static
`Dictionary<K, V>` of small `new(...)` records — a JSON-schema map, a format table — is data, not
logic, and collapses like any other table. Object-*property* initializers (`new Foo { Bar = 1 }`, an
`IdentifierName` LHS) are deliberately **not** entries, so a builder-style object with many literal
properties is never mistaken for a table.

A keyed entry's value may also be a plain reference to a static member (`{ "az", Singular }`, #684)
or a constant collection: a collection expression or array creation whose elements are data or such
references (`["flex"] = [PropertyId.FlexGrow, PropertyId.FlexShrink, PropertyId.FlexBasis]`, #804;
enum members and consts are static references). Those values need data keys as well, and so does a
constant value that names a member (`Kind.A`, `Kind.Read | Kind.Write`): under a computed key
(`[prefix + "a"] = Rule`) the key is logic the collapse would hide. Data spelled without a name
(literals, `string.Empty`, and creations and tuples of those) accepts any key. A value naming a
local, a parameter or instance state is a runtime value, so its table keeps its per-key mutants.

The tuple rule closes an inconsistency (#804): Starling's WHATWG entity table,
`(string Name, int Cp1, int? Cp2)[] Table = [("AElig", 0xC6, null), …]`, made 2,261 cold
(`.cctor`) mutants, while the same 2,231 entries spelled `new Entry("AElig", 0xC6, null)` would have
been one. Switch-expression arms are not table entries and keep their per-arm mutants: Starling's
`CreateInitialValue(id) => id switch { PropertyId.Display => new CssKeyword("inline"), … }` maps a
property to its initial value, and its survivors are real "initial value never asserted" gaps.

**The creation can be left out.** `string[] X = { "a", … }` on a field or auto-property is the same
table as `string[] X = new string[] { "a", … }` and collapses in the same places, with the same
threshold, routing and `--data-detail` entries. The bare initializer is no expression of its own, so
both arms of the schema spell the creation out, from the declared type. The shapes that keep their
entries' mutants are the ones the spelled form keeps: a local, a multi-dimensional array (each row is
an initializer) and the outer array of a jagged one (each inner table collapses on its own).

**Deferred:** a bare `int[]`/`List<T>` **local** that merely *happens* never to be mutated. Proving
that needs whole-method flow analysis, and a mutable-typed local is a weaker proxy for reference
data (more likely an algorithm table whose per-entry survivors are *real* gaps). Left per-element
for now; revisit with a "never written after init" data-flow check if it proves worthwhile.

### The caveat

The residual risk is a **false positive** — a data-context collection whose elements are
semantically load-bearing (magic protocol constants where each value matters). Mitigations: a
conservative size threshold (`> DataTableMinElements`), an all-elements-are-data requirement
(literals, compile-time constants, literal-argument creations and tuples, static references), and
A3-as-default (never a
*silent* drop — the table always contributes its one "is it used" verdict). `--data-detail` restores
full per-entry mutation for anyone who wants it.

Pinned by the `DataTable` engine fixture (`tests/fixtures/DataTable`): a static `new() { … }` table,
an `IReadOnlyList<int>` local, a `ReadOnlySpan<char>` local, and a static
`Dictionary<string, Schema>` `{ [k] = new(...) }` lookup table each collapse to one HOM, while a
bare `var`-typed `string[]` local and a sub-threshold static table keep mutating element-by-element.

## Range tables: a table spelled as a `||` chain (#613)

A lookup table is not always a collection. Markdig's `CharHelper.IsRightToLeft` and
`IsLeftToRight` are RFC 3454's bidi tables generated as code, one long chain each:

```csharp
return c >= 0x0005D0 && c <= 0x0005EA ||
       c >= 0x0005F0 && c <= 0x0005F4 ||
       … ||
       c == 0x0005BE || c == 0x0005C0 || …;
```

With 23 and 293 ranges they made 2,050 per-term mutants, 1,962 of them among Markdig's 3,124
survivors (63%), every one a flip of one range edge or one `&&`/`||`. They are collapsed like a collection
table (`RangeTables.cs`): a `||` chain whose every term is a range (`x >= C1 && x <= C2`, any of
the `>`/`<`/`C <= x` spellings, one lower and one upper bound) or a point (`x == C`), with
compile-time-constant bounds, all on one plain operand (a name, a member of one, an element at a
constant index), and more than `DataTableMinElements` ranges, gets two `DataTable` mutants instead
of its per-term ones:

| Symbol | Replacement | Killed when a test… |
|---|---|---|
| `range table (23 ranges, 11 values) -> (1 entry)` | the first term | checks a member past the first entry |
| `range table (23 ranges, 11 values) -> true` | `true` | checks a non-member |

Two mutants rather than A3's one, because the killed per-term mutants on the corpus went both
ways: a chain read false for its members (`|| -> &&`) or true for non-members (`&& -> ||`,
`<= -> >`, `== -> !=`). None was an edge flip: inside the three tables found (11, 23 and 293
ranges) 0 of 651 `>= -> >`/`<= -> <` mutants were killed, against 32 edge kills in the 14 small
chains (2-3 ranges: ASCII letter, digit and hex classes) that stay per-term.
`--data-detail` restores the per-term mutants, tagged `Data`. The threshold and the evidence:
[`wayfinder/RANGE-TABLES.md`](wayfinder/RANGE-TABLES.md).

## Helpers that build a static table (static-init-only routing)

The detection above is syntactic: a literal is cold when it sits *inside* a static initializer
or static constructor. A table built by a helper is the common variant, and the helper's body is
just as much type initialization:

```csharp
private static readonly FrozenDictionary<string, IHtmlTagRenderer> Defaults = BuildDefaults(false);

private static FrozenDictionary<string, IHtmlTagRenderer> BuildDefaults(bool convertTables)
{
    // runs once per process, inside the .cctor, before any warm mutant is active
}
```

Until this routing existed, `BuildDefaults`'s mutants were scored warm. A warm lane has always
initialized the type by the time a helper mutant is active, so the mutant never executes and
comes back a false Survived (Html2Markdown's `MarkdownRenderer.cs:49` and `:52`, see
[`REALWORLD-HTML2MARKDOWN.md`](REALWORLD-HTML2MARKDOWN.md)). Recheck catches these by
measurement, but it stands down on a slow coverage pass and its reroute count varies between
identical runs.

csc-mutato now computes, once per compilation, the functions reached **only** from static
initializers and static constructors, transitively (`StaticInitReach`,
`src/Mutato.CscWrapper/StaticInitReach.cs`). Their mutants carry `StaticInit` in the catalog and
the orchestrator sends them cold with the `.cctor` mutants. The catalog keeps the real method
name, so reports still say `BuildDefaults`, not `.cctor`.

The rule is "when in doubt, warm", because a false hit costs a full-suite cold run per mutant and
a miss is still backstopped by recheck. A function qualifies only if it is a private method,
private property accessor or local function; is not virtual, abstract, an override, extern,
partial, an extension method or an interface implementation; carries no attributes; is not a
pattern-bound name (`GetEnumerator`, `Add`, `Dispose`, `Deconstruct`, …); is never spelled by a
string literal (reflection); and **every** reference to it is a direct call from a static
initializer, a static constructor, or another qualifying function. A method group, a delegate
creation, a `nameof`, an ambiguous or `dynamic` binding, or a call from instance code, an
instance initializer or a public member disqualifies it, and the disqualification propagates to
the helpers below it. An iterator or `async` body is an unknown caller too: initialization only
creates the iterator or starts the task, and the rest runs later. A lambda counts as part of its
enclosing function only when it is passed straight to an eager materializer (`ToDictionary`,
`ToArray`, `ToFrozenDictionary`, `Any`, …) as a parameter declared as a delegate, which runs it
during the call; any other lambda (including one passed as `FirstOrDefault`'s default or
`Aggregate`'s seed, which are returned) may run after initialization and stays warm.

A routed mutant goes cold only if the coverage pass saw it execute. One that never ran (a type no
test touches, a branch initialization never takes) stays warm and reads NoCoverage, as any
unexecuted site does, rather than Survived from a green cold run.

Pinned by `tests/Rewriter.Tests/StaticInitRoutingTests.cs` (direct, transitive, recursive,
static-local-function and getter positives; instance caller, method group, shared helper, lazy
lambda, returned lambda, iterator/async, `dynamic`, unary read of a setter, reflection, `nameof`,
internal and dead-code negatives) and end to end by the
`StaticInitHelper` engine fixture, whose helper mutants are Killed under `--no-recheck` and
falsely Survive without the routing, and whose never-executed helper reads NoCoverage.

## Implementation hooks (grounded in the code)

Detection is nearly free — the engine already resolves these literals to `.cctor` via
`IFieldSymbol.IsStatic` in `Describe` (`src/Mutato.CscWrapper/Support.cs`), so "this is a static
data table" is already known at rewrite time.

- **Detect + collapse (A3):** intercept the data table's *creation expression*
  (`ImplicitArrayCreation` / `ArrayCreation` / `ObjectCreation` or `ImplicitObjectCreation` with a
  collection **or** dictionary/indexer initializer / `CollectionExpression`) in `SchemataRewriter`;
  require it to be inside a static field/property initializer with `> DataTableMinElements`
  all-*data* elements (`IsDataEntry`); emit one `DataTable` schemata mutant (reduce initializer to
  first element) and **do not recurse into the elements** (so no per-element mutants). Mirrors the
  existing `InConstantContext` ancestor-walk and the opt-in numeric-literal mutator
  (`--numeric-literals` / `CSC_MUT_NUMERIC`).
- **Bucket (B1):** a `Data` flag on the catalog record threaded rewriter → `CatalogMutant` →
  CLI `Mutant`; scoring (`Program.cs`) counts only `!Data` toward killed/survived; a
  `data coverage` summary line aggregates the `Data` mutants; the Stryker JSON emits them as
  `Ignored` with a `statusReason` preserving the real Killed/Survived outcome, so external
  mutation-score tooling excludes them too. Gated on `--data-detail` / `MUTATO_DATA_DETAIL`.

## Measured effect on the lunr-core run (shipped)

Default (A3), whole `Lunr` library:

| | before | after |
|---|---|---|
| total mutants | 779 | **661** |
| cold (.cctor) | 198 | **80** |
| covered score | 70.9% | **81.8%** |
| cold phase | +11.7 s | **+2.6 s** |
| wall time | 21.7 s | **14.8 s** |
| survivors | 210 | 110 |

`EnglishStopWordFilter` collapsed **119 mutants → 1** `DataTable` HOM, **killed** (the suite does
exercise filtering). `EnglishStemmer`'s two suffix→replacement tables were left alone at the time,
but only because the first gate accepted bare literals; nobody judged them. They are Add-style
`Dictionary<string, string>` pairs (`{ "ational", "ate" }`), not tuples, and once Add-style entries
became data `step2list` (21 pairs) collapsed to one `DataTable`, killed. `step3list` has 7 pairs, under
`DataTableMinElements`, so it keeps 14 per-entry survivors. Re-run on Dec 4 2026 (#804, lunr-core
`499f4aa`), tuple entries changed nothing here: 737 mutants and identical verdicts before and after,
since Lunr has no tuple tables. The score now reflects the logic instead of the stop-word corpus.

`--data-detail` (scoped to the stop-word filter): headline stays **100% (1/1 HOM killed)**, plus a
separate `data cov  : 16.0% (19/119 static-data-table entries pinned by tests, excluded from
score)` — the same 19 load-bearing entries from the original analysis. The Stryker JSON emits the
119 entries as `Ignored` with `statusReason: "data-coverage: Killed|Survived"` (followed by `; ` and
the deciding path and evidence when there is one, #467), so external tooling
excludes them from the score too while preserving each real outcome.

## Where it landed in the code

- Rewriter (`src/Mutato.CscWrapper/DataTables.cs`): `VisitImplicitArrayCreationExpression` /
  `VisitArrayCreationExpression` / `VisitObjectCreationExpression` /
  `VisitImplicitObjectCreationExpression` (target-typed `new()`) / `VisitCollectionExpression`
  → `IsDataTable` (`> DataTableMinElements` elements, all `IsDataEntry`, in a `IsDataContext`) →
  `EmitDataTable` (one `DataTable` collapse HOM; under `--data-detail`, also visit the elements with
  `_inDataTable` set so each is tagged `Data`). The two object-creation visitors accept either a
  collection or a dictionary/indexer initializer via `IsTableInitializer`; `IsDataEntry` accepts
  literals, literal-argument object creations and tuples, and keyed entries whose value passes
  `IsDataValue` (data, a static reference, or a constant collection of either; recursively). Pinned
  by `tests/Rewriter.Tests/DataTableEntryTests.cs`.
  `IsDataContext = InDataMemberInitializer || IsReadOnlyCollectionTarget || IsTableFactoryBody`
  (pinned by `tests/Rewriter.Tests/TableFactoryTests.cs` and `InstanceTableTests.cs`). Catalog `Mutant` record gains
  `Data`.
- Env `MUTATO_DATA_DETAIL` (`src/Mutato.CscWrapper/Program.cs`), CLI `--data-detail` /
  config `DataDetail` (`src/Mutato.Cli/Program.cs`, `MutationConfig.cs`).
- Scoring/report (`src/Mutato.Cli/Program.cs`): data mutants excluded from score, survivors list,
  and exit gate; a `data cov` line aggregates them. `ReportSchema` emits them as `Ignored` +
  `statusReason`.
