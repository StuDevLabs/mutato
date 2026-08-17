# Real-world run: ZLinq (xUnit v3 / MTP runner)

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — it predates the `vstest` host the bug required (2026-07-14).
> It is a default-settings run, so it can still mis-score first-touch mutants in either
> direction. Both caveats, the exposure rule and the per-document verdict:
> [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are unaffected
> either way.**

Date: 2026-07-09. Target: **Cysharp/ZLinq** — a zero-allocation LINQ implementation
("LINQ to Span", "LINQ to SIMD", "LINQ to Tree" for FileSystem/JSON/GameObject) by Cysharp.
Shallow clone at `~/conductor/workspaces/mutation-testing-play/ZLinq`.

## Target profile — a new shape: an all-generic-struct, SIMD-heavy operator library

- **Library** `src/ZLinq/ZLinq.csproj` targets `netstandard2.0;netstandard2.1;net8.0;net9.0;net10.0`,
  `LangVersion 14`, `AllowUnsafeBlocks`, `IsTrimmable`. ~113 source files, most of them one LINQ
  operator each (`Chunk`, `GroupBy`, `Aggregate`, `Zip`, `Average`, …). The entire operator surface
  is **generic value-type structs** — `struct Chunk<TEnumerator, TSource> where TEnumerator : struct,
  IValueEnumerator<TSource>, allows ref struct` — with the public entry points as extension methods on
  a non-generic `ValueEnumerableExtensions` partial. Heavy `System.Numerics.Vector<T>` / SIMD paths
  and `ArrayPool` rental in the hot loops.
- **Tests** `tests/ZLinq.Tests` target `net6.0;net8.0;net9.0;net10.0`, **xunit.v3 3.0.1** (1.1.0 on
  net6) with `UseMicrosoftTestingPlatformRunner=true` + `TestingPlatformDotnetTestSupport=true` —
  i.e. **plain `xunit.v3`, MTP runner, NOT the `xunit.v3.*.mtp-v2` package split**. Shouldly for
  assertions, PolySharp for polyfills. Pristine suite on net10: **1182 passed, 2 skipped, ~3.7 s**.
- Firsts: first **Cysharp** target; first library whose **whole public surface is generic
  ref-struct value enumerators** (`allows ref struct`); first **SIMD/`Vector<T>`-dense** operator
  library. Lib max TFM (net10) == test runtime (net10), so no TFM-below-runtime asymmetry.

## Result

Whole library, auto-detected TFM (target **net10.0**, tests **net10.0**), host mtp (auto), 11 workers:

| mutants | killed | survived | no-coverage | covered score | wall |
|---|---|---|---|---|---|
| 1786 | 930 | 295 | 561 | **75.9%** | **31.4 s** |

Phases: build 15.3 s · coverage 4.1 s · warm 12.0 s (~101 ms/mutant). **Baseline green first try
(1182 tests), no reverts, no false kills** — only Killed / Survived / NoCoverage in the report. 4
hard-kill hang mutants (buffer/loop-bound flips → infinite loops) were all caught cleanly by the
outer timeout + worker respawn (4 respawns, 0 crashes leaked out). The engine handled the
`allows ref struct` generic value enumerators, the `Vector<T>` SIMD code, and the source-generated
operator files in the instrument compile without issue. The 561 no-coverage mutants are genuine test
gaps — `CopyTo`/SIMD fast-paths, `netstandard`-only branches, and rarely-exercised operators the
suite doesn't touch — not an engine artefact (they map to real, uncovered source). Survivors are
domain-typical: SIMD `smallerLength >= Vector<T>.Count` capacity-guard `>=`→`>` flips the tests never
size to the boundary, `ArrayPool.Return(clearArray: false)`→`true` (unobservable), defensive
`ThrowIfNull` block-removals on already-validated args.

## Rough edge found + FIXED — a type `--filter` never matches a generic type

The first scoped smoke run was `mutato --filter ZLinq.Linq.Chunk` (the natural way to scope to the
`Chunk` operator). It reported **`0 mutants … in ZLinq.Linq.Chunk`** — nothing to score. Chunk is
manifestly mutable code, so this was wrong.

Root cause (`src/Mutato.CscWrapper/Program.cs`): the declaring-type name the filter matches against is
a Roslyn **display string** (`sym.ContainingType.ToDisplayString()`), and for a generic type that
string carries the type-parameter list:

```
ZLinq.Linq.Chunk<TEnumerator, TSource>      // what the matcher sees
ZLinq.Linq.Chunk                            // what the user typed
```

The matcher was `t == f || t.StartsWith(f + ".")`. Neither holds — `"…Chunk<TEnumerator, TSource>"`
is not `"…Chunk"` and does not start with `"…Chunk."` (it starts with `"…Chunk<"`). So **every mutant
in a generic type was silently excluded.** For most libraries a type filter still catches the
non-generic classes, so the gap is easy to miss — but ZLinq's *entire* operator surface is generic
structs, so **no type `--filter` could scope any operator at all.** (A namespace filter like
`ZLinq.Linq` still worked, because `StartsWith("ZLinq.Linq.")` holds — which is exactly why this
slipped past every prior real-world run: those libraries were filtered by namespace or had non-generic
types to catch.) A `--filter "ZLinq.Linq.Chunk<TEnumerator, TSource>"` wouldn't have rescued it either
— filters are comma-split first, so the type-arg comma shreds the name.

**Fix**: strip angle-bracket groups (depth-counted, nesting-safe) from **both** the filter and the
declaring-type name before comparing, so the natural bare filter matches a generic type:

```
"ZLinq.Linq.Chunk<TEnumerator, TSource>"  ->  "ZLinq.Linq.Chunk"
"Outer<T>.Inner<U>"                       ->  "Outer.Inner"
```

Verified: the identical `--filter ZLinq.Linq.Chunk` invocation now scopes to the struct — **29
mutants, 78.6 % covered** (was 0). Namespace and non-generic-type filters are unchanged (stripping is
a no-op when there are no angle brackets). Pinned by a new engine fixture `GenericTypeFilter` +
`GenericTypeFilterTests` (a generic `Box<T>` in one file, a non-generic `Plain` sibling in another;
asserts a `Box` filter now yields `Box.cs` mutants **and** still excludes `Plain.cs`).
Revert-verified: the fixture fails without the Program.cs change. Engine regression harness 15/15.

## Takeaways

- Engine is solid on a genuinely new code shape — an all-generic, `allows ref struct`, SIMD-dense
  value-enumerator library: clean baseline, no reverts/false-kills, hangs contained by
  timeout+respawn, 75.9 % covered in 31 s on ~1.8k mutants. Plain `xunit.v3` + MTP runner (no
  `mtp-v2` package) bound the warm host with no special handling.
- The one rough edge is a real usability bug with broad reach: **type `--filter` silently matched
  nothing for generic types.** High-performance .NET libraries increasingly make their whole surface
  generic structs (ZLinq, SIMD/Span libraries, allocation-free builders), so "scope to one generic
  operator" is a first-class need. Now arity-insensitive.
