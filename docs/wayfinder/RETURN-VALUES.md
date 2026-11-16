# Return-value family: measured, and default-on

Ticket [#412](https://github.com/StuDevLabs/mutato/issues/412), roadmap tranche 1 row 1 ("the
headline absence"), under the spec [#407](https://github.com/StuDevLabs/mutato/issues/407).
Measured with the corpus A/B harness ([#408](https://github.com/StuDevLabs/mutato/issues/408),
`scripts/corpus-ab`) in flag mode, from commit `cc6ec5a` (the last gated commit). Run script
and raw output: [`experiments/E44_ReturnValues`](../../experiments/E44_ReturnValues).
Date: 2026-10-19.

> ℹ️ **Reading the survival rates below.** Every rate is *survivors as a share of COVERED
> mutants*, and every comparison is against the **same run's** shipped operators — never
> against another target or another day. #355's rule applies: a score diff under ~1 point
> is noise, so nothing here is argued from a delta.

**Disposition: `default-on`.** Per-file counts of every shipped category are identical with
the operator off and on, on all five targets. On the four full-suite targets the new set
survives at **6.8%** of covered (61 of 892) against the shipped set's **20.2%** (1009 of
4994) in the same runs: about a third of the shipped rate, on every target. Of the 61
survivors, 4 are equivalents, 20 are fluent methods returning their own receiver, 11
depend on the machine the suite runs on, and 26 are plain test gaps. Three compile
hazards and two equivalence classes surfaced on the corpus and are refused or fixed at
source, so none of them is in these numbers.

## The transform

At every return site, the returned value is replaced by its declared type's default, or
negated for `bool`, under the category `Return`:

| declared type | mutant | symbol |
|---|---|---|
| `bool` | `return !(e)` | `return e -> return !(e)` |
| numeric (`int`, `long`, `double`, `decimal`, …) | `return 0`, typed to the declared type (`0L`, `0D`, `(byte)0`) | `return e -> return 0` |
| `string` | `return ""` | `return e -> return ""` |
| a reference type that admits null (annotated `T?`, nullable-oblivious, or a type parameter known to be a reference type) | `return null` | `return e -> return null` |

The sites are block returns, expression bodies (methods, properties, indexers, accessors,
operators, local functions), expression and block lambdas assigned to a member (a field or
property initializer, or an assignment to a field or property), and the awaited value of
`async Task<T>` / `ValueTask<T>`. Collection emptying stays `not-yet` and out of scope.

It is an expression schema (`(Sel(id)==id ? 0 : e)`) on the returned value; no new
emission builder. `SchemataRewriter.ReturnValue` in `Mutato.CscWrapper/Support.cs` decides
every site.

### Refused, and compiled in `ReturnValueTests`

Every snippet is compiled with the backstop off, and `Snippets` now re-parses each mutated
tree from its text before compiling, as the backstop does. That is what caught the
directive hazard below, which was a valid tree but invalid text.

- **Already the default.** A constant zero of any numeric type, `""`, `string.Empty`,
  `null`, `default`. The String operator still reaches the empty strings: `""` gets its
  marker, and so has `string.Empty` since #528 (`STRING-EMPTY.md`), so neither spelling
  goes unmutated.
- **A mutant a shipped operator already offers.** A `bool` literal (Boolean flips it),
  `!x` (Unary gives `x`), `a == b` / `a != b` (Equality), a numeric comparison
  (Comparison's `<` → `>=` is `!(a < b)`), and a string literal (String blanks it). These
  would be the same mutant twice, so `return false` is refused, not mutated to `!false`.
- **Not a value.** `ref` / `ref readonly` returns, iterators, `void`, a bare `async Task`,
  a throw expression, and a `Task` returned without `async` (null there is a crash at
  the caller's await, not a returned value).
- **Null the type does not admit.** A non-nullable reference in a nullable-enabled
  context (CS8603), a nullable value type, an unconstrained or `struct` type parameter,
  `dynamic`.
- **A value that reaches the return type by a target-typed conversion.** `$"…"` returned
  as `FormattableString` / `IFormattable` has the natural type `string` inside the
  ternary (CS0029). An `int` constant narrowed to `byte` / `ushort` binds only by C# 9's
  target-typed conditional. A lambda or method group has no natural type at all. Identity,
  reference and numeric widening, target-typed `new()` and collection expressions stay.
- **Lambdas not assigned to a member.** Their return type is often inferred from the body
  (`Select(x => x.Length)`, `var f = () => 1`), so it is not a declared contract.
- **A declaration the negation would duplicate** (`return int.TryParse(s, out var v) && v > 0`).

#### Found by the corpus, not by the a-priori walk

1. **A preprocessor directive inside the value** (Shouldly, first pass). `Numerics.cs`
   returns `obj is double or … or ushort` with `#if NET5_0_OR_GREATER or Half #endif`
   inside the pattern. The negation writes the value twice, the repeated `#if` has no
   `#endif`, and the file fails CS1027. The backstop removed all 115 shipped mutants in
   the file. Refused: a value whose span contains a directive.
2. **`GetHashCode()` overrides → `0`** (LunrCore, first pass: both of its survivors). A
   constant hash keeps the Equals/GetHashCode contract, so only a test that asserts a
   hash value can tell. Refused for overrides. Not refused, and left in the numbers: an
   `IEqualityComparer<T>.GetHashCode(T)` implementation (one Cake survivor) and a private
   hash helper (two OpenTelemetry survivors). Extending the refusal to those is the
   obvious next step.
3. **A value that assigns an `out` parameter** (Cake.Core, second pass).
   `return GenerateCode(method, out hash);` replaced by `""` skips the call that assigns
   `hash`, so the return fails CS0177. The backstop pinned that on the enclosing `if`'s
   Equality and Logical mutants. Refused.
4. **CS1040 after a mutated expression body** (OpenTelemetry.Api, first run). This was not
   a Return refusal but a latent bug in the guard pass. A mutated expression-bodied member
   is turned into a block for the recursion guard, and the `;` it drops carried the line's
   newline. An `#endif` after the member then landed mid-line, and the backstop reverted
   all of `BaggagePropagator.cs`. It was latent because few expression bodies carried a
   mutant before this operator. Fixed: the block's `}` keeps the `;`'s trailing trivia.

The code review on the branch found two of the conversion refusals above (FormattableString,
narrowed constants) and the non-async Task. They are tested, but no corpus run had hit them.

## Targets

| target | commit | args | role |
|---|---|---|---|
| LunrCore | `499f4aa` | `--project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj` | tuning |
| Shouldly | `ff69151d` | `--project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj` | tuning |
| Cake.Core | `329e253` | `--project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0` | tuning |
| OpenTelemetry.Api | `454041748` | `--project src/OpenTelemetry.Api/OpenTelemetry.Api.csproj --tests-project test/OpenTelemetry.Api.Tests/OpenTelemetry.Api.Tests.csproj` | held out; surfaced hazard 4 |
| FusionCache | `cfe6339` | E41's: `--test-class FusionCacheTests.DependencyInjectionTests --host mtp` | held out for the final commit |

LunrCore, Shouldly, Cake.Core and OpenTelemetry.Api ran their full suites. OpenTelemetry.Api
was meant to be the held-out target, and its first run found hazard 4. That fix is to the
guard pass, not to a refusal or carve-out, so the composition reading was not tuned on it.
To be safe, FusionCache was added as a fresh held-out target for the final commit. It
runs E41's DI-scoped test class, because its full suite does not hold still
(`docs/REALWORLD-FUSIONCACHE.md`).

OpenTelemetry's `global.json` pins SDK 10.0.402, so it was installed with `dotnetup` into
the clone's own `.dotnet/` directory.

## 1. Revert check: per-file counts

Final commit, all five targets: **`PASS: per-file counts identical for every pre-existing
category`**. No shipped mutant was lost anywhere.

Earlier passes failed this check, which is how hazards 1, 3 and 4 were found. Shouldly
pass 1 lost all 115 mutants in `Numerics.cs`. Cake.Core pass 2 lost one Equality and one
Logical mutant in `PropertyAliasGenerator.cs`. OpenTelemetry.Api's first run lost all 114
in `BaggagePropagator.cs`. The pass-2 analyses are kept in `results/pass2/`. Pass 1's raw
output was not kept (its directory was reused for pass 2). Its numbers are quoted here
from the session: LunrCore 34 new, 2 survivors, both `GetHashCode`; Shouldly's
`Numerics.cs` revert.

## 2. Survival of covered (final commit)

| target | new (total / covered / survived) | new surv% | shipped surv% (same run) |
|---|---|---|---|
| LunrCore | 31 / 24 / 0 | 0.0% | 18.0% (109/605) |
| Shouldly | 327 / 247 / 13 | 5.3% | 19.6% (318/1619) |
| Cake.Core | 783 / 573 / 42 | 7.3% | 21.0% (434/2068) |
| OpenTelemetry.Api | 58 / 48 / 6 | 12.5% | 21.1% (148/702) |
| **pooled, full suites** | **1199 / 892 / 61** | **6.8%** | **20.2% (1009/4994)** |
| FusionCache (DI scope) | 148 / 37 / 24 | 64.9% | 62.6% (326/521) |

By symbol, pooled over the four full suites:

| symbol | total | covered | survived | surv% |
|---|---|---|---|---|
| `return null` | 585 | 414 | 33 | 8.0% |
| `return ""` | 331 | 270 | 9 | 3.3% |
| `return !(e)` | 201 | 151 | 10 | 6.6% |
| `return 0` | 82 | 57 | 9 | 15.8% |

FusionCache's rate is a property of its scope. One DI test class covers a sliver of the
library, and the new set survives at the shipped set's rate under it, as E41's
assignment removal did. It tells us nothing about N. Its revert check is the part that
counts, and it passes.

Volume: 5–31% more mutants per target (Cake.Core +31%, nullable-oblivious, so every
reference return admits null; Shouldly +16%; OpenTelemetry.Api +6%; LunrCore +5%). That is the "headline absence"
the roadmap names.

## 3. Composition of the 61 full-suite survivors

| class | n | what |
|---|---|---|
| genuine gap | 26 | Shouldly's common-prefix/suffix length helpers (6), `IsNumeric`, `IsLeaf`, `FindGenericInterface`. Cake's `HashSet.Add`/`Remove` results passed through `PathCollection` and friends (5), the configuration token stream's `Expect`/`Consume`, `GetFullName` for arrays, `GetDirectoryName`, glob parser `Accept`/`Pop`, the script-cache hash, `InstallAddins`, `GetEnvironmentVariables`. OpenTelemetry's `TryGetStatus`, `ToInvariantString`, `GetTagValueForStatusCode`. |
| fluent receiver | 20 | `return builder;` in Cake's `CakeTaskBuilder` extensions (18), `WithToolSettings`'s `return toolSettings;`, OpenTelemetry's `Tracer.WithSpan` returning its argument. |
| environment-dependent | 11 | OS / path helpers whose value depends on where the suite runs: Cake's `Is64BitOperativeSystem`, special-folder lookups, framework detection, Windows short-path expansion (3); Shouldly's deterministic-build path-map helpers (3). |
| equivalent | 4 | hash helpers not covered by the override refusal (3), Shouldly's `ShouldUseTypedEquatableFastPath` (both paths agree by design). |

**The fluent receiver is the one class to watch, and it is not an equivalent.** On Cake.Core
the same idiom is killed 51 times and survives 19 (27% of covered), against 23 of 503
(4.6%) for every other Return mutant. Tests that chain the builder kill it, and tests that
call a builder method for its side effect and drop the result do not. A `null` there breaks
every chaining caller, so the survivor is a real untested contract. It is low value,
though, and concentrated in one fluent-API-heavy target. It is the first place to look if
the operator ever reads noisy. Unlike #361's message-shaping assignments, which nobody
should assert, a fluent return is something a suite can and usually does assert.

## Disposition

#407's rule: per-file counts identical off/on (**yes, all five targets**); the new
category's survival of covered not materially above the shipped set's (**6.8% against
20.2%, lower on every target**); survivor composition predominantly genuine (**yes**: 4 of
61 are equivalents, and the largest non-gap class is killable and killed elsewhere on the
same target). **Default-on.** The gate and the `--return-values` flag are removed.
`Return` is emitted on every run.

Expect scores to drop on upgrade. Most new mutants are killed, but they add to the
denominator, and every uncovered return is now a `NoCoverage` row.

## Follow-ups

- Extend the `GetHashCode` refusal to `IEqualityComparer<T>.GetHashCode(T)`
  implementations (one survivor here).
- Collection-typed return emptying (`[]`, `Array.Empty<T>()`) stays `not-yet` on the
  roadmap.
- Engine fixtures that pin counts moved with the operator: KnownVerdicts gained ten
  `Return` rows (one survivor, `ZeroBlind`, inside its documented gap), and the drift
  watch's tests were re-pinned (squeeze: 6 requeues over 24 mutants; drift: one class, 12
  mutants, so exactly one recycle).
