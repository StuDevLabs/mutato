# Return-value family: measured, and default-on

Ticket [#412](https://github.com/StuDevLabs/mutato/issues/412), roadmap tranche 1 row 1 ("the
headline absence"), under the spec [#407](https://github.com/StuDevLabs/mutato/issues/407).
Measured with the corpus A/B harness ([#408](https://github.com/StuDevLabs/mutato/issues/408),
`scripts/corpus-ab`): in flag mode while the operator was gated (passes 1–4, `run.sh`), then
in control-catalog mode against `main` once it was default-on (the final check,
`run-default-on.sh`). Raw output:
[`experiments/E44_ReturnValue`](../../experiments/E44_ReturnValue). Date: 2026-10-20.

> ℹ️ **Reading the survival rates below.** Every rate is *survivors as a share of COVERED
> mutants*, and every comparison is against the **same run's** shipped operators — never
> against another target or another day. #355's rule applies: a score diff under ~1 point
> is noise, so nothing here is argued from a delta.

**Disposition: `default-on`.** On the final build, against `main`, no mutant of any shipped
category is lost on any of the five targets, and the only category that changes is
`Return`. The new set survives at **3.8% / 3.5% / 7.0% / 13.0% / 0.0%** of covered against
the control's **18.0% / 18.8% / 20.9% / 23.4% / 5.6%**: under the shipped rate on every
target, by 2–5× on four of them. Of the 48 survivors, 30 are genuine test gaps, 11 are
environment-only code (Windows registry, runtime polyfills, deterministic-build path
mapping), 5 are unclear and 2 are likely equivalents.

> ⚠️ **These rates are measured after tuning.** Two equivalence classes and one noise idiom
> were found on LunrCore, Shouldly, Cake.Core and OpenTelemetry.Api and refused at source,
> and the final numbers come from those same four targets, so they are not out-of-sample.
> The refusals remove whole classes (`…HashCode`, fluent receivers) rather than individual
> survivors, and the rate cleared the bar before them too: 10.7% / 18.2% against shipped
> 18.0% / 21.0% on the pass-1/2 runs that first saw them. The only held-out target is
> MinVer, added after all tuning, and it is small (13 new mutants, none surviving).

It took four gated passes to get there, and the first three each found something the unit
tests could not: two whole-file reverts and one latent bug in the guard pass. They are
recorded below because the next row through this harness will meet the same shapes.

## The transform

At every return site, under the category `Return`:

| declared type | mutant | refused when the value is already |
|---|---|---|
| `bool` | `return !(e)` | — |
| numeric (`int`, `long`, `double`, `decimal`, …) | `return 0` | a zero constant (`0`, `0L`, `0u`, `0.0`, a zero `const`) |
| `string` | `return ""` | `""`, `string.Empty` |
| reference, where null is admitted | `return null` | `null` |

A return site is a block `return e;`, an expression body (method, property, indexer,
accessor, operator, local function) or a lambda's. For `async Task<T>` / `ValueTask<T>` the
value mutated is the awaited `T`, never the task. "Null is admitted" is NRT-aware: the
declared type is annotated (`T?`) or written outside a nullable context, so the mutant adds
no warning to a project that treats warnings as errors. A generic `T` is mutated only when
it is constrained to a reference type and admits null.

### The returned expression is still evaluated

The schema is `(Sel(id)==id && MutantContext.Evaluated(e) ? 0 : e)`, where
`Evaluated<T>(T) => true` lives in the injected runtime. An active mutant still runs the
call, the `await` and the side effects that produced the original value; only the value the
caller sees changes. The roadmap's V claim is that this mutant "kills only when the caller
asserts the return". A mutant that also skipped `e` would die to any test that saw `e`'s
side effect, which is BlockRemoval's question, not this one. `!(e)` evaluates `e` anyway.
`Sel()` stays first in the condition, because the backstop's `Pruner` and error
attribution read the mutant id from there. `ReturnValueTests` activates a numeric mutant
and checks both that the method returns 0 and that the call producing the value still ran.

### Refused, and compiled with the operator on in `ReturnValueTests`

- **Not a value to replace:** `void` and bare-`Task` returns, `ref` / `ref readonly`
  returns, iterators, a `throw` expression, `dynamic`.
- **No replacement is type-valid:** a non-nullable reference in a nullable context, an
  unconstrained generic `T` (or `T?`), a nullable value type, `char`, enums and other
  structs, and a numeric value that converts to the declared type only as a constant
  (`byte M() => 5;`, where the ternary has no natural type below C# 9).
- **A lambda whose return type comes from its own body:** a `var` local's natural type,
  `Select`'s `TResult`, an explicit or inferred `Run<T>(Func<T>)`. The replacement could
  change what the compiler infers. A lambda written into a fixed slot (`Func<int, int> f =
  …`, `Where`'s `Func<T, bool>`, an explicit `int () => …`) is mutated. Expression-tree
  lambdas never are.
- **A target-typed value:** `default`, `new(…)`, `[…]`, or a conditional / switch whose
  arms all are. It reports its target's type but has none of its own, so it can be neither
  negated nor passed to `Evaluated` (CS0411).
- **A value containing a preprocessor directive** (below).
- **Another shipped operator already emits the same mutant** at the root of the value, so a
  second row would count one mutant twice: Boolean flips `return true;`, Unary drops the
  `!` of `return !x;`, Equality swaps `==`/`!=`, Comparison's arm set holds the negation
  of every relational operator on numeric operands, and String empties `return "abc";`.
  A `const` string reference is not a literal and String leaves it alone, so it keeps its
  Return mutant.
- **`GetHashCode` and hash helpers** (any method whose name ends in `HashCode`): an
  equivalence class, below.
- **A fluent API returning its receiver**, for the `null` class only: a noise idiom, below.
- **A `Task` or `ValueTask` returned without `async`**, for the `null` class: that is the
  task itself, so nulling it crashes the caller's `await` rather than changing an answer.
  The value is mutated where the method is `async`. (Found in code review, not by the
  corpus.)

## The corpus check

The final check, default-on against `main` (`results/*.default-on.txt`):

| target | commit | scope | nullable | control → run | new | new covered / survived | new surv% | control surv% |
|---|---|---|---|---|---|---|---|---|
| LunrCore | `499f4aa` | full suite | enabled | 643 → 677 | 34 | 26 / 1 | 3.8% | 18.0% |
| Shouldly | `ff69151d` | full suite | annotations | 2028 → 2424 | 396 | 314 / 11 | 3.5% | 18.8% |
| Cake.Core | `329e253` | full suite, `--tf net10.0` | disabled | 2526 → 3104 | 578 | 431 / 30 | 7.0% | 20.9% |
| OpenTelemetry.Api | `454041748` | full suite | enabled | 899 → 959 | 60 | 46 / 6 | 13.0% | 23.4% |
| MinVer.Lib (held out) | `f1eff89` | `Tests.Lib` | disabled | 139 → 152 | 13 | 13 / 0 | 0.0% | 5.6% |

Gated pass 4 (`results/*.pass4.txt`, flag mode) measured the same mutants on four targets
before two review fixes: refusing a nulled `Task`, and narrowing the fluent rule to the same
type. Those two changes are why Cake.Core goes from 628 new mutants to 578. Pass 4 had
OpenTelemetry.Api at 3 survivors; the default-on run has 6 from the same 60 mutants, all
three of which also survived on pass 2. Verdicts flip between runs of the same mutants
(`KILL-PERCENTAGE-CAVEATS.md`), and the control's own rate moved 2 points between the two
runs.

MinVer was added for the final pass, after every refusal had been tuned on the other four,
and its suite is a different shape from theirs (xunit.v3 on the MTP host, git-driven
fixtures). It is small: 13 new mutants is a sanity check that the final rules do not break
an unseen nullable-disabled target, not a second measurement of the rate.

### Survivor composition (final check, all 48)

- **LunrCore (1), genuine.** `Index.Query`'s `(a, b) => a + b`, the combiner `Upsert` uses
  only when one query repeats a term in the same field. No test does.
- **Shouldly (11).** 7 genuine: control-character detection in the diff output (2),
  common-prefix lengths and a common-suffix length in the two difference highlighters (3),
  cross-type numeric equality in `EquivalencyComparison.IsNumeric` (`int` against `long`),
  and `ReflectionShapeProvider.FindGenericInterface`'s branch for a type that *is* the
  generic interface. 3 environment-only: `DeterministicBuildHelpers`' path mapping, which
  runs only under a deterministic CI build. 1 equivalent: `EqualityComparer`'s typed
  fast-path test, where both paths compute the same equality — the fast-path class #357
  named, which no syntactic refusal can spot. (It was killed on pass 4, and two
  suffix-length mutants that survived there were killed here: verdicts flip between runs.)
- **Cake.Core (30).** 18 genuine: `PathCollection` / `FilePathCollection` /
  `DirectoryPathCollection` `Add`/`Remove` results nobody asserts (5), the path type
  converters (4), `FileExtensions.Open` (2), `GetFullName`, `GetDirectoryName`,
  `CheckPackageVersion`, `PerformSetup`, `GetEnvironmentVariables`, `InstallAddins`,
  `ScriptHost.Task`. 8 environment-only: the Windows registry wrappers (3) and the runtime
  polyfills (`Is64BitOperativeSystem`, `GetBuiltFramework`, `TryCreateNetCoreAppFramework`,
  `SpecialPathHelper.GetFolderPath`, `CakeEnvironment.GetSpecialPath`). 4 unclear: the
  configuration parser's `Consume`/`Expect`, the glob parser's `Accept` and the glob
  visitor's `Pop` return what they consumed, and a caller that discards it would make
  those equivalent; not traced.
- **OpenTelemetry.Api (6).** 4 genuine: `ActivityExtensions.TryGetStatus` returning the
  negated found-flag, `TraceContextPropagator.TryExtractTracestate`'s negated result,
  `StatusHelper.GetTagValueForStatusCode` returning `""`, and
  `ExceptionExtensions.ToInvariantString` returning `""` (low-value: it feeds log output).
  1 unclear: `Tracer.WithSpan` returns its argument after activating it — fluent in spirit,
  but a static method, so the receiver rule does not reach it. 1 likely equivalent:
  `TracerKey.GetOrderedTags`' `return 1;` → 0 in a sort key, for the tag sets tested.
- **MinVer (0).**

## What the first three passes found

Each pass ran all targets in sequence and stopped at the first failed revert check.

### Pass 1: a directive inside the value (Shouldly)

Shouldly failed the revert check: all 115 mutants in `Internals/Numerics.cs` were lost.
`IsNumericType` returns `obj is double or float or … or ushort` with
`#if NET5_0_OR_GREATER / or Half / #endif` spliced into the pattern. A directive is
leading trivia of the *next* token, so the active `#if` sat inside the returned expression
while its `#endif` sat on the `;` outside it. Copying the value into the schema copied an
unbalanced `#if`. **Refused:** a returned expression that contains a directive. An
*inactive* branch is disabled text on the `;`, outside the value, and is mutated normally.

LunrCore passed pass 1, and 2 of its 3 survivors were `GetHashCode() → 0`, as was 1 of
Shouldly's. That was the first equivalence class (below).

### Pass 2: the fluent idiom (Cake.Core), and a misread revert (OpenTelemetry.Api)

Cake.Core passed the revert check at 18.2% against the shipped 21.0% — a rate that clears.
The composition did not: 96 of its 108 survivors were `null`, and **75 were one idiom, a
fluent API returning its receiver** (`return builder;`, `return toolSettings;`,
`return Does(builder, …)`, `builder.Process(b => …)`). Cake.Core is nullable-disabled, so
every reference return took a `null` mutant. In a nullable-enabled codebase a fluent return
type is non-nullable and is refused for that reason alone, which is why LunrCore,
Shouldly and OpenTelemetry.Api show almost none of it. This is #361's lesson again:
composition can fail N when the rate passes.

OpenTelemetry.Api failed the revert check on `BaggagePropagator.cs` (114 lost). Pass 2
blamed `return new(buffer.Slice(0, written));` without reading the backstop's reason. A
target-typed `new(…)` really does fail (CS0411, pinned in `ReturnValueTests`), so that
refusal stands, but it was not this revert, as pass 3 showed.

Also from pass 2: OpenTelemetry.Api's 8 survivors included three hash helpers not named
`GetHashCode` (`TracerKey.GetTagsHashCode`, `GetValueHashCode` ×2).

### Pass 3: a latent bug in the guard pass (OpenTelemetry.Api)

The same file reverted again. Re-instrumenting it alone with `MUTATO_LOG` set gave the real
reason: **CS1040**, a directive that is not first on its line. `GuardRewriter` turns a
mutated `=> e;` into `{ GuardStack(); return e; }` and dropped the `;`, which carried the
line's newline, so an `#endif` on the next line fused onto the block's `}`. The error sits
outside any schema, so the backstop cannot pin it on a mutant id and reverts the file.

**The bug predates this operator.** Any mutant inside an expression body directly above a
directive triggers it, and `GuardRewriterTests` reproduces it with plain Arithmetic and no
flag. Return made it common by putting a schema in nearly every expression body. The fix
moves the `;`'s trailing trivia onto the `}`.

The snippet tests could not see it, because they compiled the mutated syntax trees node by
node, and a tree can hold trivia the parser would never produce.
`Snippets.AssertMutatedCompiles` now round-trips every tree through its text first, as the
real csc does. All 60 rewriter tests pass under the stricter check.

**Methodology note for the next row:** when the revert check fails, read the backstop's
reason before changing the operator. Re-instrument the one file with `MUTATO_LOG=<path>`
and `--files "**/<File>.cs" --baseline-only`, or add `MUTATO_NO_BACKSTOP=1` to keep the
broken file in `obj/mutato/…/mutants/` to read.

## The refusals the corpus earned

**`GetHashCode` and hash helpers — an equivalence class.** A constant hash honours the
contract (equal objects, equal hashes), so no test that compares or looks up by equality
can see `return 0`; only a dictionary's speed changes. Refused in any method whose name ends
in `HashCode`: `GetHashCode` overrides, `IEqualityComparer<T>.GetHashCode` implementations,
and helpers like OpenTelemetry.Api's. Six survivors across three targets before the
refusal, none after.

**A fluent API returning its receiver — a noise idiom, `null` class only.** `return this;`,
and any return from an extension method whose return type is exactly its receiver's type
(`b.Does(s)`, `services.AddX()`, `T With<T>(this T s)`, and their delegations). A
transform whose types share only a generic definition (`IEnumerable<string>
Names(this IEnumerable<int>)`) returns a new value and keeps its mutant. The caller
already holds that object, so `null` is visible only to a test that chains, and a library's
own suite almost never chains. This is a judgement, not an equivalence: a broken chain
would break every Cake script. But it is one question asked 75 times on one target and
answered "no test chains" every time, and it would dominate the survivor list of every
nullable-disabled builder or DI-registration library. On gated pass 4 Cake.Core went
from 108 survivors to 32, and its `null` class from 24.0% to 8.3%. The other three classes
(`!(e)`, `""`, `0`) cannot apply to a reference return and are unaffected.

## Known overlaps for the rows after this one

- **Pattern operators (#416)** will add `is` ↔ `is not`. A bool `return x is T;` then gets
  the same mutant from both operators. Whichever row lands second should extend
  `NegationAlreadyOffered` (or its own refusal) to cover it.
- **Interpolated-string flip (#411)** will empty `$"…"`. A string `return $"…";` then gets
  `""` from both. Same remedy: String's literal refusal here should grow to cover
  interpolated strings when #411 ships.
- **Null-handling (#413)** is a different site (`??`, `?.`), but `return a ?? b;` will take
  both a Return `null` and a coalesce mutant. They are different mutants, not duplicates.
