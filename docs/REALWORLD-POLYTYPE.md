# Real-world run: PolyType (xunit.v3.mtp-v2, F# deps, 70k-case suite)

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — it carries F# dependencies but ran before the `vstest` host
> existed, so the host leg is absent. It is a default-settings run, so it can still mis-score
> first-touch mutants in either direction. Both caveats, the exposure rule and the per-document
> verdict: [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are
> unaffected either way.**

Date: 2026-07-09. Target: **eiriktsarpalis/PolyType** — "a practical datatype-generic
programming library for .NET" (structural type model / shape provider used for serialization,
cloning, structural equality, validation, …). Full clone at
`~/conductor/workspaces/mutation-testing-play/PolyType`.

Mutated **`src/PolyType.Examples`** (the library's worked examples: JSON/CBOR/XML/YAML
serializers, an object cloner, a structural-equality comparer, a validator, a JSON-schema
generator, a configuration binder, an object mapper, a pretty-printer). Tests =
**`tests/PolyType.Tests`** (`xunit.v3.mtp-v2 3.2.2`). Runs use `--tf net10.0`.

## Target profile — several firsts for the engine

- **Massively-parameterised xunit v3 suite.** The one test project expands to **69,990 test
  cases** (755 test methods × the shape-provider × type-case matrix) and runs green in ~7 s via
  `dotnet run`. Nothing had exercised coverage-mapping / warm-host baseline enumeration at that
  case count before (prior biggest was SuperLinq ~1.9k). The warm host reports progress by test
  **method** (755) while the full baseline count (69,970) is the expanded case count — both
  correct, no discrepancy.
- **First target whose test project references F# projects.** `PolyType.Tests` P2Ps two F#
  projects (`PolyType.TestCases.FSharp`, `PolyType.Examples.FSharp`). `csc-mutato` only wraps the
  C# `Csc` task for the instrumented target; the F# projects build with `fsc` untouched. Worked
  with zero special handling.
- **CPM + strict global analyzers + a source generator.** `ManagePackageVersionsCentrally`,
  `Meziantou.Analyzer` and `PolySharp` as `GlobalPackageReference`, `TreatWarningsAsErrors=true`,
  C# 14 / `LangVersion=14`, `PolyType.SourceGenerator` referenced as an analyzer. Re-exercises the
  SuperLinq editorconfig/analyzer-severity fix and the Brighter warnaserror backstop — both held.
- `AllowUnsafeBlocks`, `IsAotCompatible`, `ProduceReferenceAssembly`, strong-named
  (`OpenKey.snk`), Nerdbank.GitVersioning. **Gotcha (environmental, not an engine bug):** a
  `--depth 1` shallow clone makes NB.GitVersioning throw `ThrowShallowClone` (MSB4018) at build —
  `git fetch --unshallow` fixes it. Worth a one-line note in the tool's "can't build the target"
  diagnostics.

## Results — the tool just worked

Focused run, `--files "**/Validation/*.cs"`:

| mutants | killed | survived | no-cov | score (covered) | wall |
|---|---|---|---|---|---|
| 52 | 38 | 7 | 7 | **84.4%** | 27.5 s |

Broad run across 8 Examples areas
(`Validation, StructuralEquality, Cloner, JsonSchema, ConfigurationBinder, ObjectMapper,
PrettyPrinter, Counter`):

| mutants | killed | survived | no-cov | cold(.cctor) | score (covered) | wall | ms/mutant (warm) |
|---|---|---|---|---|---|---|---|
| 420 | 312 | 75 | 33 | 37 | **80.6%** | 149 s | ~1498 |

Baseline green (69,970 cases) on both. **No false kills, no reverted mutants, no baseline errors,
no crashes.** The 3 hard-kills + 2 coop-timeouts were all `==`→`!=` equality mutants that send a
hash/equality loop non-terminating — correctly budget-killed (10 s ceiling) and the workers
respawned cleanly (3 respawns, 0 crash-fail). Survivors are genuine, high-value gaps:
union/polymorphic JSON-schema shape not asserted (`$type`/`required`/`properties` keys, `Pop()`
depth-tracking removals, getter/setter-nullability logic), `inherit:true`→`false` on attribute
lookup, `All`→`Any` on a union-case null check.

Per-mutant behaviour was correct throughout; the only actionable item is one heuristic gap below.

## Rough edges

### RE-1 (main) — A3 data-table collapse missed dictionary/indexer-initializer lookup tables — **FIXED**

`JsonSchemaGenerator.cs` holds a classic static lookup table:

```csharp
private static readonly Dictionary<Type, SimpleTypeJsonSchema> s_simpleTypeInfo = new()
{
    [typeof(bool)]     = new("boolean"),
    [typeof(int)]      = new("integer"),
    [typeof(DateTime)] = new("string", format: "date-time"),
    [typeof(Guid)]     = new("string", format: "uuid"),
    [typeof(Uri)]      = new("string", format: "uri"),
    // … ~35 entries
};
```

This is **data, not logic** — exactly what A3 exists to collapse — yet it produced **13 individual
per-entry string mutants** (`"uuid"`→`""`, `"date"`→`""`, `new("object")`→`new("")`, …), most of
which survive because the schema tests don't assert the `format`/`type` string of every primitive.
Those 13 are **17 % of all 75 survivors** in the broad run and 30 % of `JsonSchemaGenerator`'s
survivors — pure data-coverage noise dragging the "covered" score down and padding the report.

A3 misses this table on **two** independent counts (`src/Mutato.CscWrapper/Support.cs`):

1. **Initializer kind.** `VisitImplicitObjectCreationExpression` only collapses when the
   initializer `IsKind(SyntaxKind.CollectionInitializerExpression)` — i.e. the `{ a, b, c }` form.
   A dictionary/indexer initializer `{ [k] = v }` is an **`ObjectInitializerExpression`** whose
   elements are `AssignmentExpressionSyntax`, so it isn't even considered a table.
2. **Element shape.** `IsDataTable` requires `elems.All(IsLiteralConstant)`, and `IsLiteralConstant`
   accepts only bare literals (± unary minus). The values here are `new(...)` object-creations
   whose arguments are literals — still immutable data, but rejected.

**Fix (shipped this run).** `src/Mutato.CscWrapper/Support.cs`: the two object-creation visitors now
accept a dictionary/indexer initializer as well as a collection initializer (`IsTableInitializer`),
and the old bare-literal element predicate `IsLiteralConstant` is generalised to `IsDataEntry` —
which recursively accepts literals, unary-signed literals, object creations whose arguments and
initializer values are themselves data (`new("string", format: "date")`, `new()`), and `[key] = value`
dictionary entries whose value is data. Object-*property* initializers (`new Foo { Bar = 1 }`, an
`IdentifierName` LHS) are deliberately excluded, so a builder-style object isn't mistaken for a table.
The static/read-only-target gate is unchanged, so it still can't swallow a mutable algorithm table.

Verified: re-running `--files "**/JsonSchema/*.cs"` now emits **one cold `DataTable` HOM** for
`s_simpleTypeInfo` (killed — the schema tests do depend on the table) in place of the **13 per-entry
string survivors**, with **zero** mutants left in the table's line range. Pinned by a new
`Dictionary<string, Schema>` case in the `DataTable` engine fixture; engine suite green **14/14**.
See [`docs/DATA-TABLE-MUTANTS.md`](DATA-TABLE-MUTANTS.md).

### RE-2 (environmental → general fix) — a failed target build was hard to read — **FIXED**

A `git clone --depth 1` of any Nerdbank.GitVersioning target fails the build with a raw
`MSB4018 / ThrowShallowClone` stack. The deeper problem was general, not specific to that task:
on any build failure mutato dumped the full MSBuild stdout+stderr wall and trailed it with a terse
`build failed: <proj>`, so the *actual* diagnostic (a `CSxxxx` compile error, a crashing build
task, a restore error) was buried and easy to misread as an engine/csc-mutato fault.

**Fix (shipped this run, `src/Mutato.Cli/BuildTooling.cs`).** Rather than special-case known errors
(a hint table that would rot into a jumble), make *every* failure legible by surfacing what MSBuild
itself flagged. Each child build now runs with MSBuild's own errors-only file logger
(`-flp:logfile=…;errorsonly`), and both build entry points route failures through one shared
`FailBuild` helper that prints:

```
── BUILD FAILED ──  <proj>  (exit <code>)

<the error diagnostics MSBuild distilled — locale-correct, no stdout scraping>

  full build log: /tmp/mutato-build-<proj>-<pid>.log
```

Nothing is discarded — the complete output is parked in the temp log whose path is printed, and if a
failure emits no error-level diagnostic the helper falls back to the raw output. For the shallow-clone
case the user now sees the banner + the `MSB4018` line whose message literally says the clone lacks
the objects to compute version height; for an ordinary compile break they see the one `CSxxxx` line.
Verified end-to-end against a target with an injected syntax error (one `CS1525` line surfaced in
place of the wall) and the engine suite is green **14/14**.

## Takeaway

A large, sophisticated, dual-framework library (xunit v3 **and** TUnit in the same repo, F#
project references, CPM, strict analyzers, a source generator, unsafe/AOT code, 70k parameterised
cases) ran **first try with zero engine changes** and produced correct, high-quality results — the
70k-case suite exercised coverage-mapping an order of magnitude larger than any prior target and
held up. Two fixes shipped: **RE-1** (A3 data-table collapse now also covers
dictionary/indexer-initializer lookup tables — a very common idiom that was the main source of
survivor noise on this kind of target), pinned with a new engine fixture; and **RE-2** (a general
build-failure presentation fix — MSBuild `errorsonly` logger + a clear `BUILD FAILED` banner + a
full-log pointer, so any failed target build reads legibly). Regression suite green **14/14**.
