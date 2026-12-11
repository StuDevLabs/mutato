# Pattern operators and C# pattern constants: measured

Tickets: [#416](https://github.com/StuDevLabs/mutato/issues/416) (pattern operators) and
[#454](https://github.com/StuDevLabs/mutato/issues/454) (C# pattern constants). Both are children
of [#407](https://github.com/StuDevLabs/mutato/issues/407). Date: 2026-10-30. Harness:
`scripts/corpus-ab` in flag mode. Raw output and the run script are in
[`experiments/E47_PatternOperators`](../../experiments/E47_PatternOperators). Targets and pinned
SHAs are in `results/targets.txt`.

## Verdicts

| Row | Category | Disposition | Pooled survival of covered | Same runs' shipped set |
|---|---|---|---:|---:|
| `is` ↔ `is not`, `and` ↔ `or` (#416) | `Pattern` | **default-on**, no flag | **9.4%** (12 / 127) | 17.2% (944 / 5503) |
| string/char constant in a pattern → `""` / `'\0'` (#454) | `PatternConstant` | **opt-in**, `--pattern-constants` (N fails) | **43.9%** (25 / 57) | 17.2% |

**Html2Markdown's 7 Stryker-only pattern survivors:** `--pattern-constants` reaches **7 of 7**.
They are `"ol"` at `AbstractListRenderer.cs` lines 21, 48 and 50, `"i"` at `BlockquoteTagRenderer.cs:68`,
`"strong"` and `"b"` at `:70`, and `"br"` at `:72`. mutato now reports all seven as survivors, the
same verdict Stryker gives
([`REALWORLD-HTML2MARKDOWN.md`](../REALWORLD-HTML2MARKDOWN.md), "Stryker-only"). The default-on
Pattern row catches none of them, because they are constants, not combinators.

## What was built

- **Pattern** flips `x is P` to `x is not P` and back. The older `o is T` type test is included;
  Roslyn parses it as a binary `is`, not a pattern. So does `x is Kind.A`, where the name binds
  to a constant: that one flips to `x is not Kind.A`. It also flips the combinators `and` ↔ `or` in
  is-expressions, switch-expression arms and case patterns.
- **PatternConstant** is the C# half of F#'s row of the same name and keeps its law. String and
  char literals are blanked. A literal that is already blank is skipped. Bool and numeric literals
  are out, and so are named constants. The row reaches is-expressions, property, list and nested
  patterns, switch arms, `case "x":` labels and case patterns. `--pattern-constants` is now the
  second gated row both front-ends honour (`GatedOperators.HonouredBy`), after `--force-conditionals` (#453).
- **Where the mutant goes.** A schema is an expression, and no pattern position admits one. So
  the site is the is-expression or, as in F#, the whole switch, and each mutant carries a full
  copy of it. A switch statement gets an `if / else if` chain of copies. A switch with more than
  8 mutants of one row is declined; that is F#'s `SmallCollectionMax`. Each mutant is recorded at
  its own sub-span (the constant or the combinator), not at the switch.
- **Refusal at the seam (`Binds`).** A switch copy can fail to compile where the original did
  not, and the error lands on a pattern or on the method's name rather than on a `Sel()` id. The
  backstop would then revert the whole file. The cases are:
  - a subsumed arm (CS8510, CS8120)
  - a duplicate case label (CS0152)
  - a switch statement that is no longer exhaustive, so the method's end becomes reachable (CS0161)
  - a pattern that can never match (CS8518)

  Every mutant except the plain `is` / `is not` flip is therefore bound alone, in a copy of the
  compilation with only that mutant applied. It is refused if it adds an error the member did not
  have. Warnings don't count, including elevated ones, because the mutated build runs with
  `/warn:0 /warnaserror-`. The unit tests compile every refused shape with the backstop off.
- **Other refusals:**
  - An is-expression that declares a variable anywhere: the ternary would declare it twice
    (CS0128), and a flip under `not` / `or` moves definite assignment (CS0165).
  - A combinator flip whose own node declares a variable (CS8780). A designation elsewhere in a
    switch arm is fine, because it is scoped to the arm.
  - A returned bool is-expression: the Return family already offers its negation.
  - Directives inside the site: duplicating the site makes them CS1027.

## Targets

| Target | SHA | Arguments |
|---|---|---|
| Html2Markdown (tuning) | `b9f7c50` | `--project src/Html2Markdown/Html2Markdown.csproj --tests-project test/Html2Markdown.Test/Html2Markdown.Test.csproj --tf net8.0`, with `TestPath` set to the fixtures dir |
| Shouldly (tuning) | `ff69151d` | `--project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj` |
| Cake.Core (tuning) | `329e253` | `--project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0` |
| LunrCore (held out) | `499f4aa` | `--project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj` |

All four use full suites with `-w 4`, and run in sequence on a shared box.

## Pass 1: both rows gated, measured from `81941f9`

On all four targets, the per-file counts of every shipped category were **identical** with both
flags off and on. No file was reverted.

| Target | Pattern cov / surv | PatternConstant cov / surv | Shipped cov / surv |
|---|---:|---:|---:|
| Html2Markdown | 20 / 0 | 25 / 10 | 326 / 17 (5.2%) |
| Shouldly | 79 / 14 | 24 / 15 | 1890 / 326 (17.2%) |
| Cake.Core | 19 / 2 | 7 / 0 | 2637 / 505 (19.2%) |
| LunrCore | 20 / 0 | 11 / 1 | 650 / 89 (13.7%) |

In pass 1, PatternConstant carried two candidate shapes, so their value per mutant could be read
from the same runs. Results pooled by symbol:

| Shape (symbol) | covered | survived | |
|---|---:|---:|---|
| `or-alternative constant -> ""` | 29 | 17 | Blanking an `or` alternative behaves as dropping it, so the two shapes share these sites. |
| `constant -> ""` / `'\0'` outside an `or` | 28 | 5 | Only the blank reaches these sites. This includes Html2Markdown's `"br"` arm. |
| `drop or-alternative` (type / enum / `null` alternatives) | 10 | 4 | Only the drop reaches these sites. Three of the 4 are fast-path type checks in Shouldly's `EnumerableProxy` (`null or IReadOnlyCollection<T> or ICollection<T> or ICollection`). Dropping one sends the value down the wrapping path, which gives the same answer: equivalent. |

**Decision: keep the blank (F#'s shape), drop the drop.** The overlap is behaviourally
identical. The sites only the blank reaches gave the 7th Html2Markdown gap. The sites only the
drop reaches were mostly equivalents.

Pass 1 also turned up one Pattern shape to refuse. `or -> and` between constants never matches,
so a k-way chain offers one always-false mutant k-1 times. Shouldly's `IsLeaf` (`"System.DateOnly"
or "System.TimeOnly" or …`) produced 4 such survivors beside the 7 blanked constants of the same
untested list. Both changes are in `2e86b91`.

## Final: Pattern default-on, PatternConstant A/B, measured from `06612bc`

Run A here already includes Pattern, since it is now shipped. Revert check: **PASS** on all four.

| Target | Pattern (default-on) cov / surv | PatternConstant cov / surv | Shipped excluding Pattern cov / surv |
|---|---:|---:|---:|
| Html2Markdown | 18 / 0 | 25 / 10 (40.0%) | 326 / 17 (5.2%) |
| Shouldly | 70 / 10 | 16 / 13 (81.2%) | 1890 / 319 (16.9%) |
| Cake.Core | 19 / 2 | 5 / 0 | 2637 / 499 (18.9%) |
| LunrCore | 20 / 0 | 11 / 2 | 650 / 109 (16.8%) |
| **Pooled** | **127 / 12 (9.4%)** | **57 / 25 (43.9%)** | **5503 / 944 (17.2%)** |

LunrCore's shipped survivors went from 89 to 109 between passes, with no change to any shipped
operator. Its second PatternConstant survivor (`case "version":` in `IndexJsonConverter.Read`) was
killed in pass 1. Both are drift on the shared box (#355): compare within a run, never across runs.

## After review: re-run from `855c244`

Review on #457 found four seam gaps. All four are fixed:
- The top-level flip and the `o is T` type-test flip are now bound too. The complement of an
  always-matching pattern is CS8518.
- A switch expression under a target-typed conversion is refused. A ternary of copies would
  change overload resolution even with no mutant active.
- A returned test that writes an `out` parameter keeps its flip, because Return offers no
  negation there.

The same four targets were re-run (`results/review`). Mutant counts are **identical** to the
final pass on every target, so none of the four shapes occurs in them. The revert check passes on
all four.

| | Pattern cov / surv | PatternConstant cov / surv | Shipped excluding Pattern cov / surv |
|---|---:|---:|---:|
| Html2Markdown | 18 / 0 | 25 / 10 | 326 / 17 |
| Shouldly | 70 / 12 | 16 / 7 | 1890 / 328 |
| Cake.Core | 19 / 2 | 5 / 0 | 2637 / 502 |
| LunrCore | 20 / 0 | 11 / 2 | 650 / 109 |
| **Pooled** | **127 / 14 (11.0%)** | **57 / 19 (33.3%)** | **5503 / 956 (17.4%)** |

Shouldly's verdicts drift between identical catalogs: shipped survivors went from 319 to 328,
and PatternConstant from 13 to 7. Neither disposition changes. Pattern stays below the shipped
rate, and PatternConstant stays about twice it.

## Composition

### Pattern: 12 survivors, all on Shouldly and Cake.Core

- **Shouldly, 10:**
  - 5 are in `Numerics.AreEqual`'s numeric-type dispatch (`expected is decimal || actual is
    decimal`, then `ulong`, `long`, `uint`). Flipping one side sends equal values down a
    wider-typed comparison, which agrees on most values. This is near-equivalent, and it is the
    numeric-tower idiom of an assertion library.
  - `EquivalencyComparison.IsNumeric` has 2 (`value is not Enum`, the TypeCode list). Both are
    genuine: no test passes an enum or a non-numeric TypeCode there.
  - 3 are single genuine-looking gaps in message rendering and shape discovery:
    `ExpressionStringBuilder`'s `node.Value is bool`, `EnumerableDifferenceHighlighter`'s
    `IEnumerable and not string` (`and -> or`), and `ReflectionShapeProvider`'s
    `kvpType is { IsGenericType: true }`.
- **Cake.Core, 2:** `version is null || version.Major < 5` (no test hits a null framework version)
  and `value is Missing && …` (no test of a `Missing` default parameter value). Both are genuine
  gaps.

The rate is below the shipped set's on every target. Shouldly sits at the shipped rate (14.3%
against 16.9%), and the other three are at or near zero. **N clears**, so the row is default-on.
The kills are assertion-shaped, as for the shipped Equality and Logical operators this row mirrors.

### PatternConstant: 25 survivors

- **Html2Markdown, 10:**
  - The 7 Stryker-only gaps above are all genuine: there are tests for `<em>`, `<strong>` and
    `<ul>`, but none for `<i>`, `<b>`, `<br>` inside a blockquote, or `<ol>` in the mixed-list paths.
  - 3 are char case labels in `Converter.StandardiseWhitespace`.
    - `case '\n'` → `'\0'` is equivalent on Linux: the default arm appends the same `\n` that
      `Environment.NewLine` is.
    - The two `'\r'` labels are genuine. No test feeds a lone `\r`, and Stryker's `i++` removal
      survives at the same site.
- **Shouldly, 13:**
  - 7 are one untested list: `ReflectionShapeProvider.IsLeaf` over type names (`DateOnly`,
    `TimeOnly`, `Half`, `Int128`, `UInt128`, `Rune`, `BigInteger`). It is a genuine gap, but it is
    one gap counted seven times. That is the data-table shape, sitting just under the cap of 8.
  - 5 are message-generator dispatch (`CanProcess` on `"ShouldBe" or "ShouldNotBe"`, and the
    begin/end-with family). Removing one name makes a different generator, or the default, write
    the failure message. That is F1's family (message wording), which no carve-out spells.
  - 1 is `RemoveBlock`'s `'(' => ')'`.
- **LunrCore, 2:**
  - `fieldName is "_index"` skips a pseudo-field in the IDF computation. It is genuine but
    low-value.
  - The `"version"` case is drift, killed in pass 1.

## Disposition by #407's rule

- **Pattern: default-on.** N clears (9.4% against 17.2% pooled, lower on all four targets), V
  holds (the survivors are mostly genuine or numeric-tower idiom), and G1 is enforced by `Binds`
  plus the designation refusals. The gate and flag are removed.
- **PatternConstant: opt-in, `--pattern-constants`.** The failing floor is **N**. Survival is 2.6×
  the shipped set's, and on an assertion library the survivors gather in name-dispatch lists: one
  untested list blanked seven times, and message-generator routing that only a message assertion
  can see. V is not in doubt, because this is the operator that reaches Html2Markdown's 7 genuine
  gaps.
  - **What flips it:** collapsing a k-constant `or` chain to one mutant (a HOM, the A3 data-table
    answer, lowering the cap from 8), or a carve-out for message-generator routing. Then
    re-measure on ≥ 3 full-suite targets and look at composition.
  - **F# parity:** it is the same flag, category, literal law and site rule. The C# side
    additionally refuses at the seam the copies that don't compile, while F# relies on its backstop.
