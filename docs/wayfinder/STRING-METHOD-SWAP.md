# String-method swap: measured, and default-on

Ticket [#410](https://github.com/StuDevLabs/mutato/issues/410), roadmap tranche 1 row 2, under
the spec [#407](https://github.com/StuDevLabs/mutato/issues/407). Measured with the corpus A/B
harness ([#408](https://github.com/StuDevLabs/mutato/issues/408), `scripts/corpus-ab`). Run
script and raw output: [`experiments/E42_StringMethodSwap`](../../experiments/E42_StringMethodSwap).
Date: 2026-10-03.

> ℹ️ **Reading the survival rates below.** Every rate is *survivors as a share of COVERED
> mutants*, and every comparison is against the **same run's** shipped operators — never
> against another target or another day. #355's rule applies: a score diff under ~1 point
> is noise, so nothing here is argued from a delta.

**Disposition: `default-on`.** Per-file counts of every shipped category are identical with
the operator off and on, on all three targets. The new set survives at 25.4% of covered
(15 of 59) against the shipped set's 19.1% on the same runs. That is about one standard
error on a sample this size, nothing like guard removal's 2×. Two-thirds of the survivors
are genuine test gaps. The one equivalence class that would have dominated
(`IndexOf(…) != -1`) is refused at source, so it is not in these numbers.

## The transform

`StartsWith↔EndsWith`, `ToUpper↔ToLower`, `ToUpperInvariant↔ToLowerInvariant`,
`TrimStart↔TrimEnd`, `PadLeft↔PadRight`, `IndexOf↔LastIndexOf`: a one-token rename of a
`System.String` instance call, reported under the `StringMethod` category (the F# category
name). The table is F#'s row 15 (`instanceMethodSwap` in `Mutato.FscWrapper/RewriteCore.fs`)
entry for entry, and each side's comment points at the other.

It rides the **generalised sibling swap** (`Mutato.CscWrapper/SiblingSwap.cs`). The swap
used to be hard-wired to `System.Linq.Enumerable`; it is now driven by tables. Each table
names the containing type, the call kind (extension, instance or static) and the category.
For instance and static rows the semantic model proves, per site, that the sibling has the
resolved overload's exact parameter list and the same return type. `Math` (#419) and
`DateTime`/`TimeSpan` (#420) become table rows. `SiblingSwapTests` drives a `Math` row
through the lookup against the real BCL. The Linq table keeps its arity-only check and
emits exactly as before (`RewriteParityTests` is unchanged).

### Refused, and compiled in `StringMethodTests`

- **Look-alikes:** a user `StartsWith` on a non-string receiver, a string extension method
  with a BCL name, and the `MemoryExtensions` span overloads. None of these is a
  `System.String` member.
- **An overload with no twin.** On net10, `IndexOf(char, StringComparison)` has no
  `LastIndexOf` counterpart. It is the only unpaired overload in the table, found by
  reflecting over the runtime rather than reading the docs.
- **A swap that would change the result type.** The string table has none, but the rule is
  pinned through the lookup (`IndexOf` → `Contains`, same parameters, `bool`).
- **Sites a ternary schema cannot spell:** a call inside a `?.` chain
  (`s?.Trim().ToUpper()`, where the receiver is a member binding) and a discarded result
  (`s.ToUpper();` is CS0201 as a ternary, and an equivalent mutant anyway). The Linq table
  is not given these two refusals, so its emission stays byte-identical.
- **An existence test:** `IndexOf`/`LastIndexOf` compared with `-1` (`==`, `!=`, `>`, `<=`)
  or `0` (`>=`, `<`), either way round. Both methods agree on whether the value occurs, so
  the swap is a provable equivalent. `== 0` ("starts with") and `> 0` are positions and
  stay swappable. **This refusal came from the corpus, not from the a-priori walk.** The
  first pass emitted it, and it was 5 of the first 10 survivors: all three on LunrCore,
  two on Shouldly (`results/*.pass1.txt`).

## Targets

| target | commit | args |
|---|---|---|
| LunrCore | `499f4aa` | `--project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj` |
| Shouldly | `ff69151d` | `--project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj` |
| Cake.Core | `329e253` | `--project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0` |

All three ran their full suites, with no `--test-class` or `--filter`.

**Humanizer is missing, and Cake.Core stands in for it.** The roadmap and #410 name
Humanizer first. At `55e4dda1` mutato's build of `Humanizer.Tests` fails before any mutant
is offered. `Humanizer.Analyzers` has three Roslyn-variant projects (`Roslyn38`, `Roslyn48`,
`Roslyn414`) in one directory, and in mutato's build they fail with `CS0518: Predefined
type 'System.String' is not defined`. A different variant failed on each of two attempts.
They share one `obj/mutato/project.assets.json`, so this looks like a restore collision in
mutato's isolated intermediate path. A plain `dotnet build` of the same test project
succeeds. That is an engine bug, separate from this operator. Cake.Core replaces Humanizer
because its path, globbing and argument code is string-heavy (44 textual call sites of the
table's methods) and it has a clean full-suite run on record (`docs/REALWORLD-CAKE.md`).

## 1. Revert check

| target | A (off) | B (on) | new | per-file counts of shipped categories |
|---|---|---|---|---|
| LunrCore | 641 | 644 | 3 | **identical** |
| Shouldly | 2001 | 2028 | 27 | **identical** |
| Cake.Core | 2484 | 2526 | 42 | **identical** |

No file lost a mutant. Every offered swap compiled where it landed, so the backstop never
had a whole-file revert to make (the #357 hazard).

## 2. Survival of covered

| target | new: total / covered / survived | new surv% | shipped: covered / survived | shipped surv% |
|---|---|---|---|---|
| LunrCore | 3 / 3 / 0 | 0.0% | 602 / 101 | 16.8% |
| Shouldly | 27 / 21 / 6 | 28.6% | 1598 / 294 | 18.4% |
| Cake.Core | 42 / 35 / 9 | 25.7% | 2033 / 415 | 20.4% |
| **pooled** | 72 / 59 / 15 | **25.4%** | 4233 / 810 | **19.1%** |

The pooled excess is 6 points on 59 covered mutants. The binomial standard error at the
shipped rate is about 5 points there, so the excess is roughly one SE. On Shouldly it is
two survivors. This is not *materially* above the shipped set, the rubric's word. Compare
guard removal's 2× on every target. The uncovered new mutants sit in files the suites do
not reach at all: Shouldly's `SourceCodeTextGetter` (4) and Cake's `EnvironmentHelper` (4).

By symbol, pooled: `StartsWith→EndsWith` 5/23 survived, `TrimStart→TrimEnd` 3/5,
`TrimEnd→TrimStart` 1/10, `EndsWith→StartsWith` 2/5, `IndexOf→LastIndexOf` 2/5,
`LastIndexOf→IndexOf` 1/3, `ToUpperInvariant→ToLowerInvariant` 1/1, and the `ToLower` and
`ToLowerInvariant` swaps 0/7 between them (survived / covered throughout). No symbol is a noise factory. `TrimStart→TrimEnd`'s 3/5 is
three distinct genuine gaps (below).

## 3. Composition: every survivor read

**Genuine test gaps: 10 of 15.**

| target | site | swap | why it is a gap |
|---|---|---|---|
| Shouldly | `ExpressionStringBuilder.CheckIfAnonymousType` | `type.Name.StartsWith("<>")` → `EndsWith` | no test renders an anonymous type's name |
| Shouldly | `DeterministicBuildHelpers.EnsureTrailingSlash` | `EndsWith(separator)` → `StartsWith` | an absolute path without a trailing slash would kill it |
| Shouldly | `ShouldThrowMessageGenerator.GenerateErrorMessage` | `StartsWith("ShouldThrow")` → `EndsWith` | differs on `ShouldThrowAsync`, whose message nobody asserts |
| Shouldly | `ShouldMatchConfigurationBuilder.WithFileExtension` | `TrimStart('.')` → `TrimEnd` | the leading-dot normalisation is untested |
| Cake | `BracketWildcardSegment..ctor` | `TrimStart('!')` → `TrimEnd` | `[!abc]` negation globbing's content handling |
| Cake | `Path..ctor` | `EndsWith(":")` → `StartsWith` | drive-root paths (`C:`) |
| Cake | `PathHelper.Combine` | `StartsWith(UncPrefix)` → `EndsWith` | UNC paths |
| Cake | `PathHelper.Combine` | `TrimStart(\, /)` → `TrimEnd` | combining with a leading-slash second segment |
| Cake | `UsingStatementProcessor.Process` | `StartsWith("(")` → `EndsWith` | the `using (…)` script-directive branch |
| Cake | `UsingStatementProcessor.Process` | `IndexOf('(', start)` → `LastIndexOf` | the same branch, unreached |

**Noise: 5 of 15.** None of it is a class a syntactic carve-out could spell without also
refusing genuine sites:

- **Single-occurrence searches, 2.** Shouldly's `name.IndexOf('`')` in `GetDisplayName`
  (a generic type name carries one backtick), and Cake's
  `LastIndexOf("Attribute")` in `ParameterEmitter` (the suffix occurs once). The two methods
  differ only when the value occurs twice.
- **Agreement on the served input, 1.** Shouldly's `ShouldBeWithinRangeMessageGenerator`
  `StartsWith("ShouldNotBe")` → `EndsWith`: the method name it serves is exactly
  `ShouldNotBe`, which both match.
- **Case normalisation, 1.** Cake's `KeyNormalizer.Normalize` `ToUpperInvariant` →
  `ToLowerInvariant`: every key goes through the same normaliser, so either case works.
  The same idiom appears in any lookup keyed by a normalised string.
- **Message text, 1.** Cake's `ProcessRunner.GetProcessStartInfo` builds a log line with
  `TrimEnd()`. This is F1's family, and once the carve-out registry (#409) spans
  string-building calls inside logging arguments, the registry's question is whether to
  reach this site.

## Disposition

#407's rule asks for three things:

- per-file counts identical off and on: **yes**, on all three targets;
- survival of covered not materially above the shipped set's on the same runs: **yes**,
  pooled 25.4% vs 19.1%, about one SE;
- a survivor composition that reads predominantly genuine: **yes**, 10 of 15.

N clears. The gate and the `--string-methods` flag are removed, and the operator is
**default-on**. This is the first #407 row to flip. Expect scores on string-heavy targets
to dip slightly. Here that is 15 new survivors over three targets: real gaps, not a
regression.

**What would reopen it:** a full-suite target where single-occurrence searches or case
normalisation dominate the survivors. In that case, refuse `IndexOf↔LastIndexOf` when the
searched value is a single `char` literal. That is the first spelling to try, and the
corpus did not justify it here (1 of 15). Humanizer should be added to the measurement once
its build is fixed.
