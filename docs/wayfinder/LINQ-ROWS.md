# Extended Linq siblings and Linq unwrap: measured

Tickets: [#414](https://github.com/StuDevLabs/mutato/issues/414) (extended Linq siblings) and
[#415](https://github.com/StuDevLabs/mutato/issues/415) (Linq unwrap). Both are children of
[#407](https://github.com/StuDevLabs/mutato/issues/407). Date: 2026-10-30. Harness:
`scripts/corpus-ab` in flag mode, with both rows gated, from `2bed420`. Raw output and the run
script are in [`experiments/E48_LinqRows`](../../experiments/E48_LinqRows). Targets and pinned
SHAs are in `results/targets.txt`.

## Verdicts

| Row | Category | Disposition | Pooled survival of covered | Same runs' shipped set |
|---|---|---|---:|---:|
| `MaxBy↔MinBy`, `Order↔OrderDescending`, `SkipLast↔TakeLast`, `Append↔Prepend`, `Union↔Intersect`, `Concat↔Except`, `Count→Sum` (#414) | `Linq` | **default-on**, no flag | **0%** (0 / 5) | 16.7% (964 / 5758) |
| `xs.Where(p)` / `xs.Distinct()` / `xs.Reverse()` → `xs` (#415) | `LinqUnwrap` | **opt-in**, `--linq-unwrap` (N fails on rate and composition) | **54.5%** (6 / 11) | 16.7% |

**The sibling sample is thin, and the verdict says so.** Four full suites yielded 7 new sibling
mutants, 5 of them covered, and every one was a `Concat↔Except` swap. The other six pairs never
fired on these targets. The disposition rule holds on all three counts: per-file counts are
identical, the rate is not above the shipped set's, and there are no survivors to read. It also
holds for a structural reason: these are rows in a table that already ships, under a stronger
compile proof than that table's. What the corpus does not show is the survivor composition of
`MaxBy`, `Order`, `SkipLast`, `Append` or `Union`. If one of them turns out noisy, the table
entry can be removed on its own.

## What was built

- **Extended siblings** are a second Enumerable table, `SiblingSwap.LinqExtended`, reported
  under `Linq`. Because it is a separate table, adding it moved no row of the shipped one: the
  pre-#414 rows are pinned in `LinqSiblingTests.The_shipped_Linq_rows_emit_as_before`, and
  `RewriteParityTests` is unchanged.
- **Each swap is bound before it is offered.** The shipped table proves a sibling by arity
  alone. That is not a proof for these rows:
  - `Count(pred)` and `Sum(selector)` have the same arity and never the same delegate type.
  - `Count()` over `long` or `int?` has a `Sum()`, but it returns `long` / `int?`. That is the
    `Count→LongCount` hazard: a moved type surfaces statements away and reverts the whole file.
  - On an `ImmutableHashSet<T>`, `set.Concat(xs)` binds to Enumerable, while `set.Except(xs)`
    binds to the set's own instance method, which returns a different type.

  So the swapped call is bound speculatively where the original stands. It must resolve to the
  sibling on `System.Linq.Enumerable` and return exactly the original's type.
- **`Count→Sum` therefore reaches one shape only:** `Count()` over a sequence of `int`. The
  ticket's example refusal reads "`Count()` without a selector → no `Sum`". No `Count`
  overload takes a selector. `Count(pred)` never has a compiling `Sum`, because a `Sum`
  selector returns a number, not a bool. Read literally, the ticket's rule would refuse every
  site. The rule as built is "only where `Sum` has a matching overload that returns the same
  type". It refuses `Count(pred)` and `Count()` over strings, longs and nullable ints, and it
  emits `ints.Count()` → `ints.Sum()`.
- **The extended rows are refused in a `?.` chain and where the result is discarded**, as the
  String table's rows are. The shipped Linq rows keep their pinned behaviour.
- **Linq unwrap** (`LinqUnwrap`) replaces the call with its receiver. It applies only to
  Enumerable's own extension called in reduced form, and only where the receiver's static type
  *is* the call's result type, so the unwrapped site has the type the original had. Refused:
  - `List<T>`, array, `string` and `IOrderedEnumerable<T>` receivers
  - `Queryable.Where`
  - `List<T>.Reverse()` (void instance), `MemoryExtensions.Reverse` (span) and `Array.Reverse`
  - the static spelling `Enumerable.Where(xs, p)`
  - `?.` chains
  - a discarded result
  - a variable declared in the call outside a lambda
  - expression trees

  Each refusal is compiled with the backstop off (`LinqUnwrapTests`). The behavioural test
  activates a `Where` unwrap and gets the unfiltered sequence back.

## Targets

| Target | SHA | Arguments |
|---|---|---|
| Shouldly (tuning) | `ff69151d` | `--project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj` |
| Cake.Core (tuning) | `329e253` | `--project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0` |
| Html2Markdown (tuning) | `b9f7c50` | `--project src/Html2Markdown/Html2Markdown.csproj --tests-project test/Html2Markdown.Test/Html2Markdown.Test.csproj --tf net8.0`, with `TestPath` set to the fixtures dir |
| LunrCore (held out) | `499f4aa` | `--project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj` |

All four use full suites with `-w 4`, run in sequence, each from a private clone under
`/tmp/linq-corpus`. Two targets were tried and dropped:

- **Humanizer**, the densest Linq user in the corpus, does not build under mutato at
  `55e4dda1`. Its `Humanizer.Analyzers` Roslyn-variant projects fail; this is the engine bug
  E42 recorded. Html2Markdown stands in for it.
- **OpenTelemetry.Api** was a second held-out candidate. Its clone pins an 11.0 RC SDK that is
  not installed here, so it never reached a baseline.

## Results

**Revert check: PASS on all four.** The per-file counts of every pre-existing category are
identical with both flags off and on. The only cells that changed are `Linq` gains, which are
the new sibling rows. No mutant was lost, so no file was reverted.

| Target | Siblings total / cov / surv | Unwrap total / cov / surv | Shipped cov / surv |
|---|---:|---:|---:|
| Shouldly | 3 / 2 / 0 | 3 / 2 / 0 | 2008 / 350 (17.4%) |
| Cake.Core | 1 / 0 / 0 | 8 / 6 / 5 | 2720 / 508 (18.7%) |
| Html2Markdown | 1 / 1 / 0 | 2 / 2 / 1 | 356 / 19 (5.3%) |
| LunrCore (held out) | 2 / 2 / 0 | 1 / 1 / 0 | 674 / 87 (12.9%) |
| **Pooled** | **7 / 5 / 0** | **14 / 11 / 6 (54.5%)** | **5758 / 964 (16.7%)** |

**Emission is sparse, and the type rule is why.** Across four libraries the two rows offered
21 mutants. Most real Linq runs on `List<T>`, arrays or the result of a `Select`/`OrderBy` that
is then materialised. Unwrap refuses every `List<T>`/array/`IOrderedEnumerable` receiver by
design, and the textual counts of `.Append(` and `.Concat(` are dominated by
`StringBuilder.Append` and `string.Concat`. LunrCore's `Union`/`Intersect` calls are its own
`ISet` type, not Enumerable's.

### Sibling composition

| Status | Swap | Site |
|---|---|---|
| Killed ×2 | `Concat() -> Except()` | LunrCore `Clause.cs:155`, `:163` (`Fields.Concat(fields)`) |
| Killed ×2 | `Except() -> Concat()` | Shouldly `ShouldBeSubsetOfMessageGenerator.cs:17`, `ShouldBeEnumerableTestExtensions.cs:188` |
| Killed | `Concat() -> Except()` | Html2Markdown `MarkdownTableTagRenderer.cs:194` |
| NoCoverage ×2 | `Concat() -> Except()` | Cake `IDirectory.cs:116` (default interface method), Shouldly `ReflectionShapeProvider.cs:167` |

There were no survivors.

### Unwrap composition: 1 of 6 survivors genuine

| # | Survivor | Reading |
|---|---|---|
| 1 | Cake `Globber.Match` (`Globber.cs:52`): `.Distinct(_comparer)` unwrapped | **Genuine.** No test globs two patterns that reach the same path, so de-duplication is unasserted. |
| 2–4 | Cake `CakeEngine.RunTargetAsync` (`:178`, `:189`, `:204`): `.Where(t => t != null)` after `.Select(y => _tasks.FirstOrDefault(…))` | **Unreachable filter.** The graph is built from the registered tasks, so the lookup never misses. It is defensive code no test can make fire. |
| 5 | Cake `ProcessArgumentBuilder.FilterUnsafe` (`:136`): `.Where(token => token.Safe != token.Unsafe)` before `sb.Replace(token.Unsafe, token.Safe)` | **Equivalent.** Without the filter, the extra tokens do `Replace(x, x)`. |
| 6 | Html2Markdown `AbstractListRenderer.RenderListItem` (`:95`): `.Where(nested => nested.Length != 0)` before `builder.Append(nested)` | **Equivalent.** Appending `""` is a no-op. |

The killed unwraps are the ones a reader would expect a test to see: Shouldly's
`ShouldContain`/`ShouldAllBe` predicates, Html2Markdown's `li` child filter, Cake's file-load
glob, LunrCore's duplicate-field check.

## Disposition (#407's rule)

- **Extended Linq siblings: default-on.** Per-file counts are identical. The rate is 0 / 5
  against the shipped 16.7%. No survivors, so there is nothing for composition to fail on. The
  `--linq-siblings` gate (wired in `2bed420`) is removed. The rows report under `Linq` with
  `<Method>() -> <Sibling>()` symbols.
- **Linq unwrap: opt-in behind `--linq-unwrap`.** The floor is **N**, on both counts:
  - The rate is 54.5% against the shipped 16.7%, three times higher.
  - Five of the six survivors are filters whose removal no test can observe: a no-op filter
    before an idempotent sink, or a null filter after a lookup that never misses.

  The flag description names this floor.

**What flips unwrap:** survivor composition on more full-suite targets reading predominantly
genuine. A sample of 11 covered mutants is small, and Humanizer, the target the roadmap
expected to be densest, is still unmeasurable. A spelling for "filter feeding an idempotent
sink" might also do it, but that shape is too varied to make a carve-out.
