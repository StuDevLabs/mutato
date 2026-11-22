# Local initializer value: measured, and default-on

Ticket [#553](https://github.com/StuDevLabs/mutato/issues/553), under the spec
[#407](https://github.com/StuDevLabs/mutato/issues/407). Measured with the corpus A/B harness
(`scripts/corpus-ab`, batch mode) from commit `708db39`, the gated commit. Run script, analysis
scripts and raw output: [`experiments/E553_InitializerValue`](../../experiments/E553_InitializerValue).
Date: 2026-11-22.

> ℹ️ **Reading the survival rates below.** Every rate is *survivors as a share of COVERED
> mutants*, and every comparison is against the **same run's** shipped operators, never
> against another target or another day. #355's rule applies: a score difference under about
> 1 point is noise, so nothing here is argued from one.

**Disposition: `default-on`.** Per-file counts of every shipped category are identical with
the operator off and on, on all four targets. The new set survives at **10.2%** of covered
(49 of 479) against the shipped set's **16.2%** (893 of 5508) in the same runs, and lower on
every target. **86%** of its kills are a failed assertion and **3.0%** a runtime fault,
against 69% and 13.3% for the shipped set. Of the 49 survivors, 32 are genuine test gaps,
11 depend on the machine the suite runs on, 4 are message text, and 2 are equivalent. None
is caused by the call the mutant skips. `null` is emitted only where the local admits null
(an annotated `T?`, or under `var` an initializer that may be null): admitting it in nullable-oblivious code, as the Return family does, was
measured on Cake.Core and refused, because two thirds of those kills were a
`NullReferenceException`.

## The transform

A local whose initializer is a call, an `await` or another computed expression starts with
the value the Return family would give a `return` of the local's type, under the category
`InitializerValue`:

| local's type | mutant | symbol |
|---|---|---|
| `bool` | `e` → `!(e)` | `local = e -> local = !(e)` |
| numeric | `e` → `0`, typed to the local (`0L`, `0D`, `(byte)0`) | `local = e -> local = 0` |
| `string` | `e` → `""` | `local = e -> local = ""` |
| a reference that admits null (an annotated `T?`; under `var`, an initializer that may be null) | `e` → `null` | `local = e -> local = null` |

Before this, nothing changed the *result* of a call into code outside the project (the BCL, a
library). Its arguments were mutated, and a call into the project's own code was covered by
the Return mutants in the callee, but the value the local starts with never changed. This is
PIT's `NON_VOID_METHOD_CALLS` (off by default in PIT), scoped to local initializers.

It is an expression schema on the initializer (`(Sel(id)==id ? 0 : e)`).
`SchemataRewriter.InitializerValue` (`Mutato.CscWrapper/InitializerValue.cs`) decides each
site, and the type table is `DefaultValue` in `Support.cs`. That is the Return family's table,
moved out of `ReturnValue` so both operators call one copy: already-default values, a negation
a shipped operator already offers, and the negation of a `[DoesNotReturn]` call are refused
there once for both. `ReturnValueTests` pass unchanged across the move.

### Refused, and compiled in `InitializerValueTests`

Every snippet compiles with the backstop off. The dead-store walk, the capture and `catch`
reads, the write check, `using`, constants, interpolated strings, `Task`, anonymous types and
the carve-out lookup were each disabled once to watch a test fail.

- **Not a local declaration statement.** Fields, parameter defaults, `for` initializers,
  `fixed`, and `using (…)` resources. A `using var` local (it is disposed at the end of its
  scope), `const`, and `ref` / `ref readonly` locals.
- **An initializer that declares or writes a variable** (`d.TryGetValue(k, out var v)`,
  `Read(out w)`, `Next(ref i)`, `n = k = …`). The mutant skips the write, so the next read is
  CS0165, or an `out` parameter CS0177. The Return family only refuses an `out` parameter,
  because nothing reads a local after a `return`. An initializer is different: the method
  reads the local later.
- **Not a computed value.** A constant of any kind (literal, `const`, `default`, `null`,
  `1 << 3`): those are the literal operators' sites, and never a call's result. A bare copy
  of a local, a parameter or `this` (`var capped = value;`): the value came from a site
  that is already mutated. An increment or assignment (Update's and Assignment's sites).
- **A mutant a shipped operator already offers**, from the shared table: `!x`, `==` / `!=`,
  numeric comparisons, and `string.Empty`.
- **Not a value, or no natural type.** Lambdas (and method groups, which `PlainConversion`
  refuses), `stackalloc`, collection expressions, and target-typed conversions
  (`FormattableString`, `IFormattable`, interpolated-string handlers).
- **An interpolated string** (`var s = $"…"`). This is the site of the interpolated-string
  flip (roadmap tranche 1, row 3), which is not shipped yet, and `""` here would duplicate it.
- **Types the table has no value for.** `dynamic`, `Task` / `Task<T>` (a null task is a
  crash at the `await`, not a value), anonymous types, nullable value types, a reference that
  does not admit null.
- **The carve-out registry and `ignore-methods`.** `new ArgumentException(…)` (any carved
  call), and a call the user's `ignore-methods` lists.
- **Dead stores.** The mutant is equivalent when every path from the declaration overwrites
  the local, or leaves its scope, before reading it (`var n = F(s); n = 3;`, or `n` set on
  both branches of an `if`). This uses data-flow analysis: a forward walk of the body's
  Roslyn control-flow graph from the declaring assignment, which stops at a plain
  `local = value` whose value does not read the local. Anything else counts as a read and
  keeps the store live: `+=`, `++`, `out` / `ref local`, a member of a struct local, or a read
  in a branch condition. The graph does not see into delegates, so a capture by a lambda, a
  local function or a query clause (`from x in xs select x + n`) keeps it live. Nor does it
  have exceptional edges: a read in a `catch` or `finally` clause keeps it live, and so does
  an overwrite inside a `try` block that has a handler and does not hold the declaration
  (`try { n = int.Parse(s); } catch { } return n;` reads the initial value when `Parse`
  throws). A constant stored by the try block's first statement (`try { n = 3; }`) is still
  an overwrite, since nothing before it can throw. The analysis only ever refuses a site it can see through. The query and `try`
  cases came from review, after the measurement: both make the operator emit more, never
  less (see "After review" below).

`HostileShapesTests` gained two rows (initializers that declare or write a variable read
later, and initializers in typed, target-typed and nullable slots). The whole table passes
with every operator on.

### `null`: only where the local admits it

The Return family emits `return null` wherever the declared type is not annotated non-null,
oblivious code included. That raised Cake.Core's mutant count 31%. For a local the
question is whether that `null` makes a mutant a suite asserts on, or one that throws at the
next dereference, which any test reaching the line kills: the coverage-shaped kill that
[ADR 0001](../adr/0001-declarative-code-gets-no-mutants.md) argues against.

So the gated commit emits `null` only where the local admits it: an explicit type annotated
`T?`. Under `var` the declared type is always annotated, so the initializer decides, as the
compiler reads its nullability at the site. Roslyn projects the flow state onto the
expression's type, so a call returning `User?` or marked `[MaybeNull]` admits null, and a
`T?` member that was null-checked just before does not (`null` there could only throw).
`InitializerValueTests` pins both. A study commit (`283f2bb`, branch `study/553-oblivious-null`, not
merged) admitted `null` for oblivious types too, and ran on Cake.Core, which is
nullable-oblivious (6 of its 467 files opt in):

| Cake.Core | new | null mutants (total / covered / survived) | kills by fault / assert / other | fault share |
|---|---|---|---|---|
| annotated `T?` only (shipped) | 150 | 0 | | |
| oblivious admitted (study) | 427 | 277 / 242 / 8 (3.3%) | 155 / 38 / 41 | **66.2%** |
| shipped set, same run | | | 315 / 1272 / 465 | 15.4% |

The oblivious `null` survives rarely because it almost always throws: 155 of its 234 kills
are a runtime fault, nearly all a `NullReferenceException`, and only 38 are a failed
assertion. It would add 277 mutants to one target (+9.0% of Cake.Core's count, against +4.9%
without it) that score coverage, not assertions. **Refused.** Annotated-only `null` behaves:
17 covered on the four targets, 8 of 10 kills an assertion (`results/kills.txt`).

## Targets

| target | commit | args | role |
|---|---|---|---|
| LunrCore | `499f4aa` | `--project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj` | named by the ticket |
| Shouldly | `ff69151d` | `--project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj` | named by the ticket |
| Cake.Core | `329e253` | `--project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0` | named by the ticket |
| Html2Markdown | `b9f7c50` | `--project src/Html2Markdown/Html2Markdown.csproj --tests-project test/Html2Markdown.Test/Html2Markdown.Test.csproj --tf net8.0`, `TestPath` set | held out |

All four ran their full suites, from `targets.tsv` rows, at `-w 4`. The refusals were written
from the ticket, the operator guide and the Return family's history before any corpus run,
and no refusal or carve-out changed after the measurement, so all four targets are held out in
that sense. Html2Markdown was not looked at in any way before its run.

## 1. Revert check: per-file counts

**`PASS: per-file counts identical for every pre-existing category`** on all four targets, the
oblivious-null study run included. No shipped mutant was lost, and no file reverted.

## 2. Survival of covered

| target | mutants off → on | new (total / covered / survived) | new surv% | shipped surv% (same run) |
|---|---|---|---|---|
| LunrCore | 741 → 778 (+5.0%) | 37 / 34 / 2 | 5.9% | 15.8% (109/689) |
| Shouldly | 2544 → 2866 (+12.7%) | 322 / 284 / 35 | 12.3% | 18.9% (380/2012) |
| Cake.Core | 3085 → 3235 (+4.9%) | 150 / 134 / 12 | 9.0% | 15.8% (386/2438) |
| Html2Markdown | 380 → 407 (+7.1%) | 27 / 27 / 0 | 0.0% | 4.9% (18/369) |
| **pooled** | **6750 → 7286 (+7.9%)** | **536 / 479 / 49** | **10.2%** | **16.2% (893/5508)** |

By replacement, pooled:

| replacement | total | covered | survived | surv% |
|---|---|---|---|---|
| `""` | 326 | 307 | 20 | 6.5% |
| `0` | 141 | 108 | 16 | 14.8% |
| `!(e)` | 49 | 47 | 6 | 12.8% |
| `null` | 20 | 17 | 7 | 41.2% |

The `null` row is small and all on Shouldly. Its 7 survivors are 2 genuine gaps, 3 copies of
one untested fallback (a stack trace taken only when no caller expression is supplied) and 2
environment reads (`results/composition.tsv`).

### How the new mutants die (`kills.py`)

| set | kills | failed assertion | runtime fault | other | fault share |
|---|---|---|---|---|---|
| InitializerValue | 430 | 370 | 13 | 47 | **3.0%** |
| shipped (same runs) | 4615 | 3193 | 616 | 806 | 13.3% |
| shipped `Return` (same runs) | 867 | 520 | 197 | 150 | 22.7% |

A kill counts as a fault when a fault type is what was thrown, not the type a test expected
(xUnit's `Expected: typeof(X)` and Shouldly's `should throw X` are not read). A kill is a
failed assertion far more often than for the shipped set. The suites check the
value a call produced, so V holds.

### Is the site new code? (`overlap.py`)

341 of the 536 sites (**63.6%**) carry no other mutant: no shipped operator touched the
initializer, its arguments or its receiver. That is the gap this operator was opened for:
`var n = s.IndexOf(c);` had nothing on it before. 24 of the 49 survivors are at such sites.

### Cost: mutant count and wall time

Mutants grow by 4.9% to 12.7% per target (7.9% pooled). Wall time, from the frozen CLI with
the history off (`time.sh`, `results/time.txt`), two rounds of off then on per target:

| target | off (round 1, 2) | on (round 1, 2) | mean change |
|---|---|---|---|
| LunrCore | 17.7 s, 16.5 s | 17.1 s, 16.7 s | −1% |
| Shouldly | 91.2 s, 83.0 s | 87.0 s, 85.8 s | −1% |
| Cake.Core | 52.5 s, 51.0 s | 52.0 s, 51.6 s | 0% |
| Html2Markdown | 13.7 s, 14.1 s | 14.8 s, 14.3 s | +5% |

LunrCore, Shouldly and Cake.Core show no difference larger than their own round-to-round
spread (Shouldly's two flag-off runs differ by 8 s). Html2Markdown's mean rises 0.65 s, 13.9 s
to 14.55 s, which is more than either side's spread (0.4 s off, 0.5 s on). Two rounds cannot
say whether that is repeatable, so it is not read as a regression, or as nothing. Builds and
the warm lanes dominate the wall at this scale.

## 3. Composition of the 49 survivors

Each survivor was read at its source (`results/composition.tsv`).

| class | n | what |
|---|---|---|
| genuine gap | 32 | Shouldly's difference highlighter: the common-prefix and common-suffix lengths (6; the Return family found the same helpers), grapheme helpers for flags, skin tones and surrogate pairs (3), control characters on one side only, the context window, the tab-normalising hint (2). Shouldly's message wording for negated assertions and conditions (4), the approved-file discriminator, `FindGenericInterface` (2), the no-caller-expression stack-trace fallback (3), the vendored `ExpressionStringBuilder`. Cake's positional format index, configured tool and module paths (2), glob case sensitivity, `GlobVisitorContext.Pop`, the hashed span of the alias generator, the using-disposable check, the exit code handed to `HandleExitCode`. |
| environment-dependent | 11 | Shouldly's deterministic-build path mapping (9: repo root, environment variable, map file, base directory, entry assembly) and the original `SynchronizationContext`, null under the runner. Cake's `TERM` variable. |
| message text | 4 | A local read only by an exception message or a log line: LunrCore's parser error, Cake's `toolName`, the tool-resolution debug line, and the unpinned-package warning. |
| equivalent | 2 | A binary search's first pivot (LunrCore) and a `StringBuilder.EnsureCapacity` hint (Shouldly). |

**Cause split.** Replacing the value also skips the call that computed it, the composition
that kept `--call-removal` opt-in (#418). So every survivor was read for which effect could
have killed it. All 49 are value-change survivors. No surviving initializer mutates state:
they read properties, environment variables or files, or call pure helpers (`IndexOf`,
`Math.Min`, `Replace`, `string.Join`, `int.Parse` behind a numeric check). The closest case is
Shouldly's `LazyDiscoveredRepoRoot.Value`, whose first read caches, and it is
environment-dependent anyway. The #418 class (a call that repeats state another statement
already established) does not appear, because a call whose result is assigned to a local is
a call made for its value.

Two equivalents in 49 (4%) is about the Return family's rate (4 of 61). Message text is the
one class a refusal could reach (a local read only by carved arguments), at 4 of 49.

## Disposition

#407's rule:

- Per-file counts identical off and on: **yes, all four targets.**
- The new category's survival of covered not materially above the shipped set's: **10.2%
  against 16.2%, lower on every target.**
- Survivor composition predominantly genuine: **yes.** 32 of 49 are genuine gaps and 2 are
  equivalent. V is better than the shipped set's: 3.0% of kills are runtime faults.

**Default-on.** The gate and the `--initializer-value` flag are removed, and `InitializerValue`
is emitted on every run. Expect scores to move on upgrade: most new mutants are killed, but
they add to the denominator, and an uncovered initializer is now a `NoCoverage` row.

The F# front-end does not have this row. `let` bindings keep their computed value, and
`RewriteCore.fs`'s M5 comment records the difference. Measurement gave no reason to widen the
first cut.

## After review

CodeRabbit's review of the PR found two dead-store cases the walk refused wrongly, both now
live: an overwrite inside a `try` block that a handler can bypass, and a read in a query
clause. Its second pass narrowed the first: a constant stored by the try block's first
statement cannot be bypassed, so it is an overwrite again. Re-instrumenting the four batch
clones at the final commit (`review-sites.sh`, `results/review-sites.txt`) gives the same
`InitializerValue` sites as the measured runs on every target: 37, 322, 150 and 27, none
gained or lost. So the numbers
above stand without a re-run.

The same review found that `kills.py` counted the exception type a test *expected* as a
fault (`Expected: typeof(ArgumentOutOfRangeException)` with nothing thrown). With that fixed
and the reports regenerated, the new set's fault share is 3.0% (was 3.3%) and the shipped
set's 13.3% (was 13.4%). The oblivious-null study's 66.2% did not move.

## Follow-ups

- Refuse a `string` local that only carved arguments read (an exception message, a log
  template): 4 of the 49 survivors.
- `for` initializers and `using var` locals are left out of the first cut. A `using`
  resource set to `null` is a coverage-shaped kill at the next call on it.
- Mirror the row in the F# front-end if the C# numbers hold up on more targets.
