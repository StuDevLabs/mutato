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
the operator off and on, on all three targets. Over two runs the new set survives at 27.1%
and 25.4% of covered (16 and 15 of 59), against the shipped set's 19.2% and 19.1% on the
same runs. That is 1.2–1.5 standard errors on a sample this size, nothing like guard
removal's 2×. Of the 18 new mutants that survived in either run, 11 are genuine test gaps.
The one equivalence class that would have dominated (`IndexOf(…) != -1`) is refused at
source, so it is not in these numbers.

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
  (`s?.Trim().ToUpper()`, where the receiver is a member binding) and a discarded result.
  A discarded result is `s.ToUpper();`, or the body of a void lambda or void
  expression-bodied member (`Action a = () => s.ToUpper();`). As a ternary it is CS0201,
  and it is an equivalent mutant anyway. The Linq table is not given these refusals, so its
  emission stays byte-identical.
- **An existence test over the whole string:** `IndexOf`/`LastIndexOf` with no
  `startIndex`/`count`, compared with `-1` (`==`, `!=`, `>`, `<=`) or `0` (`>=`, `<`),
  either way round or as a pattern (`is -1`, `is not -1`, `is >= 0`). Both methods agree
  on whether the value occurs, so the swap is a provable equivalent. Three cases stay
  swappable: `== 0` ("starts with") and `> 0` are positions, and a bounded search
  (`IndexOf(v, 5) != -1`) is not equivalent, because the two methods search from 5 in
  opposite directions. **This refusal came from the corpus, not from the a-priori walk.**
  The first pass emitted it, and it was 5 of the first 10 survivors: all three on
  LunrCore, two on Shouldly (`results/*.pass1.txt`).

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

## How it was run

The operator was built behind a `--string-methods` flag. It was first measured with the
harness's `flag` mode: run A off, run B on, one build. The flag was then removed, so the
**primary** measurement is the harness's `control` mode between two commits, which anyone
can re-run (`experiments/E42_StringMethodSwap/run.sh`):

- the control is a build of `27f321e`, the commit before the operator;
- the run is the commit that ships it.

The earlier `flag`-mode run (results `*.replicate.txt`) offered exactly the same mutants
at exactly the same sites. It serves as a second, independent scoring of them.

**Two runs, because one is not enough here.** The two runs scored the same mutants and
gave different verdicts on 8 (LunrCore), 84 (Shouldly) and 37 (Cake.Core) of them. That
is up to 5% of a target's covered mutants, in every category, and it is the run-to-run
verdict variance `docs/KILL-PERCENTAGE-CAVEATS.md` already records for other targets
(`results/status-flips.txt`). Five of the flips are new mutants. Against a new set of 59
covered mutants, that variance is the same size as the effect being measured. So every
figure below is given for both runs, and composition is read over every new mutant that
survived in **either** run.

## 1. Revert check

| target | control | run | new | lost, any category |
|---|---|---|---|---|
| LunrCore | 641 | 644 | 3 | **0** |
| Shouldly | 2001 | 2028 | 27 | **0** |
| Cake.Core | 2484 | 2526 | 42 | **0** |

Every changed cell is a `StringMethod` gain. No file lost a mutant. Every offered swap
compiled where it landed, so the backstop never had a whole-file revert to make (the #357
hazard). The `flag`-mode replicate agrees cell for cell.

## 2. Survival of covered

Primary run (committed builds):

| target | new: total / covered / survived | new surv% | shipped: covered / survived | shipped surv% |
|---|---|---|---|---|
| LunrCore | 3 / 3 / 0 | 0.0% | 602 / 109 | 18.1% |
| Shouldly | 27 / 21 / 5 | 23.8% | 1598 / 281 | 17.6% |
| Cake.Core | 42 / 35 / 11 | 31.4% | 2033 / 422 | 20.8% |
| **pooled** | 72 / 59 / 16 | **27.1%** | 4233 / 812 | **19.2%** |

Replicate: new 0/3, 6/21, 9/35. Pooled **25.4%** (15/59) against the shipped set's
**19.1%** (810/4233).

The pooled excess is 6–8 points on 59 covered mutants. The binomial standard error at the
shipped rate is about 5 points there, so the excess is 1.2–1.5 SE. On each target it is
between one and four survivors. This is not *materially* above the shipped set, the
rubric's word. Compare guard removal's 2× on every target. The uncovered new mutants sit in
code the suites do not reach at all: Shouldly's `SourceCodeTextGetter` (4) and Cake's
`EnvironmentHelper` (4).

By symbol, pooled, as survived/covered in the primary run (replicate in brackets):

| symbol | primary | replicate |
|---|---|---|
| `StartsWith→EndsWith` | 5/23 | 5/23 |
| `TrimEnd→TrimStart` | 2/10 | 1/10 |
| `IndexOf→LastIndexOf` | 4/5 | 2/5 |
| `EndsWith→StartsWith` | 2/5 | 2/5 |
| `TrimStart→TrimEnd` | 1/5 | 3/5 |
| `LastIndexOf→IndexOf` | 1/3 | 1/3 |
| `ToUpperInvariant→ToLowerInvariant` | 1/1 | 1/1 |
| the `ToLower` and `ToLowerInvariant` swaps | 0/7 | 0/7 |

`IndexOf→LastIndexOf` is the noisy pair, and the reason is named below: single-occurrence
searches. It is 5 covered mutants, too few to carve on.

## 3. Composition: every survivor read

Eighteen new mutants survived in at least one run.

**Genuine test gaps: 11 of 18.**

| target | site | swap | why it is a gap |
|---|---|---|---|
| Shouldly | `ExpressionStringBuilder.CheckIfAnonymousType` | `type.Name.StartsWith("<>")` → `EndsWith` | no test renders an anonymous type's name |
| Shouldly | `DeterministicBuildHelpers.EnsureTrailingSlash` | `EndsWith(separator)` → `StartsWith` | an absolute path without a trailing slash would kill it |
| Shouldly | `ShouldThrowMessageGenerator.GenerateErrorMessage` | `StartsWith("ShouldThrow")` → `EndsWith` | differs on `ShouldThrowAsync`, whose message nobody asserts |
| Shouldly | `ShouldMatchConfigurationBuilder.WithFileExtension` | `TrimStart('.')` → `TrimEnd` | leading-dot normalisation (survived in one run of two) |
| Cake | `BracketWildcardSegment..ctor` | `TrimStart('!')` → `TrimEnd` | `[!abc]` negation globbing's content handling |
| Cake | `Path..ctor` | `EndsWith(":")` → `StartsWith` | drive-root paths (`C:`) |
| Cake | `PathHelper.Combine` | `StartsWith(UncPrefix)` → `EndsWith` | UNC paths |
| Cake | `PathHelper.Combine` | `TrimStart(\, /)` → `TrimEnd` | a leading-slash second segment (one run each, with the next row) |
| Cake | `PathHelper.Combine` | `TrimEnd(\, /)` → `TrimStart` | a trailing-slash second segment |
| Cake | `UsingStatementProcessor.Process` | `StartsWith("(")` → `EndsWith` | the `using (…)` script-directive branch |
| Cake | `UsingStatementProcessor.Process` | `IndexOf('(', start)` → `LastIndexOf` | the same branch, unreached |

**Noise: 7 of 18.** None of it is a class a syntactic carve-out could spell without also
refusing genuine sites:

- **Single-occurrence searches, 4.** Three are `IndexOf` of a backtick on a CLR type name: Shouldly's
  `EquivalencyComparison.GetDisplayName`, and Cake's `TypeExtensions.GetGenericTypeName` and
  `NullableAnnotationContext.FormatGenericType`. A generic type's `Name` carries one
  backtick. The fourth is Cake's `LastIndexOf("Attribute")` in `ParameterEmitter`, where the
  suffix occurs once. The two methods differ only when the value occurs twice. Both Cake
  backtick sites were *killed* in the replicate and survived in the primary run. That is
  the verdict variance above, and a reason not to trust either single reading of them.
- **Agreement on the served input, 1.** Shouldly's `ShouldBeWithinRangeMessageGenerator`
  `StartsWith("ShouldNotBe")` → `EndsWith`: the method name it serves is exactly
  `ShouldNotBe`, which both match.
- **Case normalisation, 1.** Cake's `KeyNormalizer.Normalize` `ToUpperInvariant` →
  `ToLowerInvariant`: every key goes through the same normaliser, so either case works.
- **Message text, 1.** Cake's `ProcessRunner.GetProcessStartInfo` builds a log line with
  `TrimEnd()`. This is F1's family. Once the carve-out registry (#409) spans string-building
  calls inside logging arguments, the registry's question is whether to reach this site.

## Disposition

#407's rule asks for three things:

- per-file counts identical off and on: **yes**, on all three targets;
- survival of covered not materially above the shipped set's on the same runs: **yes**,
  27.1% / 25.4% pooled against 19.2% / 19.1%, i.e. 1.2–1.5 SE;
- a survivor composition that reads predominantly genuine: **yes**, 11 of 18.

N clears. The gate and the `--string-methods` flag are removed, and the operator is
**default-on**. This is the first #407 row to flip. Expect scores on string-heavy targets
to dip slightly: here, 15–16 new survivors over three targets, which are real gaps rather
than a regression.

**What would reopen it:** single-occurrence searches growing from a third of the noise
into most of it on further targets. The spelling to try then is to refuse
`IndexOf↔LastIndexOf` when the searched value is the backtick char literal, the CLR's
generic-arity separator. Three survivors on two targets, one of them flaky, did not justify a carve-out
yet. Humanizer should be added to the measurement once its build is fixed.
