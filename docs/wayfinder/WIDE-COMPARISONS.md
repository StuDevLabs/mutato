# Comparison past the primitive numerics (#1000)

**Shipped default-on 2026-12-15.** The Comparison row's boundary shift and negation
(`<`→`<=`, `<`→`>=`, and the rest of the quartet) now reach every comparison whose swapped
operator binds: `DateTime`, `DateTimeOffset`, `TimeSpan`, enums, lifted (nullable) operands and
user-defined comparison operators. Relational-pattern bounds (`is >= 1000 and < 2000`) were
measured beside it and are **held for a decision** (last section).

Raw output: [`experiments/E1000_WideComparisons/`](../../experiments/E1000_WideComparisons/)
(`run.sh` holds the exact commands, `results/` each target's `analysis.txt` and survivors).

## The gap

`BinaryCandidates` (`src/Mutato.CscWrapper/Binary.cs`) gave Arithmetic and Comparison one gate:
both operands' converted type had to be a primitive numeric (`IsNumeric`, a `SpecialType`
allow-list). That gate is right for Arithmetic (`+` on a string must not become `-`), but a
relational swap keeps the expression's type, `bool`, so G1 needs only the replacement operator
to exist. The gate left out:

- `DateTime` (a special type, but not a numeric one), `DateTimeOffset` and `TimeSpan`;
- every lifted comparison, `int? > 0` included, because the converted type is `Nullable<T>`;
- enums and user-defined comparison operators.

The issue's repro (xUnit, a suite that never pins a boundary) shows it: mutato 0.9.5 offered
boundary mutants only on the `int` control line, Stryker.NET 5.2.0 on all six. With this change
mutato's boundary survivors there match Stryker's on the five comparison lines (`DateTime`,
`DateTimeOffset`, `TimeSpan`, `int?`, `DateTime?`) and the negations die; the two pattern bounds
survive too behind `--pattern-bounds`, which is not on main.

## The rule (G1)

Past the numeric gate, a `<`/`<=`/`>`/`>=` gets the same two swaps as a numeric one, each
offered only where it binds:

- a **built-in** operator (enums, lifted numerics, pointers): built-in relational operators come
  in full sets of four, so every swap binds;
- a **user-defined** operator (`DateTime`, `TimeSpan`, a domain type): C# requires `<` with `>`
  and `<=` with `>=`, not all four, so the swap is bound speculatively and kept only if it
  resolves to an operator whose result is the original's type (`UserOperatorSwapBinds`, the
  check `&`/`|` already use);
- **dynamic** and any comparison whose result isn't `bool`: left alone.

One shipped rule had to follow. Return's `!(e)` on a returned comparison was skipped as a twin of
Comparison's `<` → `>=`. On a lifted comparison it is not a twin: both `n > 0` and `n <= 0` are
false on null, but `!(n > 0)` is true. Return now keeps its negation where the operands are lifted
or where Comparison's negation swap doesn't bind.

## Measurement

Gated as `--wide-comparisons` (with `--pattern-bounds` beside it, its own symbols), committed,
then measured with `scripts/corpus-ab/batch.sh` at `bba6f6fd` and, after the Return fix, at
`5e61c2e4`. The symbols carried the operand family (`[time]`, `[enum]`, `[user]`, `[numeric?]`)
for the split; the default-on commit drops that suffix, so a shipped mutant reads `<  ->  <=`
whatever its operands.

Targets: **Polly.Core** (TimeSpan-dense: delays, timeouts, break durations; pinned for this at
`289f2980`), **Cake.Core**, **JustSaying** (DateTime/TimeSpan-dense configuration; its
timing-flaky `ChannelsTests` class left out after it failed both baseline tries), a **Humanizer**
scope (the files densest in relational patterns and its DateTime humanize strategies, new row
`humanizer-bounds`), and **Shouldly**, held out: nothing in the operator was tuned on it.

Revert check: no target lost a mutant of a shipped category except Return, 1–3 per target, each
a returned comparison of `DateTime`/`TimeSpan`/an enum whose `!(e)` the new negation replaces
(the dedupe above, as intended). Build time is flat.

| target | new | covered | survived | shipped surv% (same run) |
| --- | ---: | ---: | ---: | ---: |
| Polly.Core | 28 | 18 | 0 | 8.8% |
| Cake.Core | 26 | 18 | 0 | 15.6% |
| Shouldly (held out) | 6 | 6 | 0 | 16.2% |
| Humanizer (scoped) | 20 | 20 | 6 | 15.3% |
| JustSaying | 24 | 18 | 14 | 37.5% |
| **pooled** | **104** | **80** | **20 (25%)** | 17.2% |

By family: `DateTime`/`DateTimeOffset`/`TimeSpan` 68 new, 54 covered, 20 survived; enums 30,
26, 0; user-defined 4, none covered; lifted 2, none covered (lifted comparisons are rare in these
five; the repro and the Rewriter tests carry them).

The fair baseline is the shipped row the new mutants join, not the whole shipped set: in the same
runs the numeric boundary shift (`<` ↔ `<=`) survives at **45.6%** (195 of 428) and the numeric
negation at 7.5%. The new boundary shifts survive at 35% (14 of 40), the new negations at 15%
(6 of 40), every one of those six on JustSaying's untested validation below.
(`results/boundary.txt`.)

**V (are the kills assertions?)** Of the 101 kills in the new sets, 10% were a runtime fault
(index out of range, a domain `ArgumentOutOfRangeException`), against 11.5% for the shipped set
(`results/kills.txt`, `kills.py` from E527).

**Composition of the 20 survivors.**

- **14 genuine gaps, all on JustSaying.** `SqsBasicConfiguration.Validate` checks a queue's
  message retention, error-queue retention and delivery delay against SQS's minimum and maximum
  (`MessageRetention < MinimumRetentionPeriod || MessageRetention > MaximumRetentionPeriod`), and
  `SubscriptionGroupSettingsValidation` refuses a negative timeout. The suite runs the validation
  only with valid values: even the negations survive. These are the business boundaries the
  issue describes.
- **6 equivalent, one idiom, on Humanizer.** `var tense = input > comparisonBase ? Future : Past`
  (six overloads): at equal instants the distance is zero and the output is "now" whatever the
  tense, and the `DateOnly` overload returns early on `==`. No carve-out can spot that a later
  branch hides the tie.

## Relational-pattern bounds: held for a decision

`--pattern-bounds` shifts a bound inside a relational pattern (`>= C` ↔ `> C`, `<= C` ↔ `< C`),
the pattern spelling of the boundary shift. Every shift is bound on its own: one that empties
the pattern (`u is <= 0` on a `uint`, `x is >= 1 and <= 1`) or subsumes a later arm is refused,
and in a switch a shift whose constant an earlier arm already takes (`< 0 => …, 0 => …, > 0 =>
…`) is refused as equivalent: with the constant in the bound's place, that arm is subsumed.

| target | new | covered | survived |
| --- | ---: | ---: | ---: |
| Cake.Core | 1 | 1 | 1 |
| Shouldly (held out) | 12 | 12 | 10 |
| Humanizer (scoped to pattern-dense files) | 81 | 77 | 38 |
| Polly.Core, JustSaying | 0 | — | — |
| **pooled** | **94** | **90** | **49 (54%)** |

That fails #407's rule against the whole shipped set (17%), but not against the row it joins:
the binary boundary shift survives at 46% in the same runs, and on Humanizer, where nearly all
the sites are, 47% against the pattern spelling's 49%. The survivors are the same kind the
binary row leaves:

- Shouldly's 10 are Unicode range edges (`codepoint is >= 0x200B and <= 0x200F`); the same
  file's binary spellings (`cp >= 0x1F1E6 && cp <= 0x1F1FF`) already survive the same flips.
- Humanizer's are minute and count boundaries in clock notation and number forms
  (`normalizedMinutes is > 25 and < 30`, `% 100 is >= 11 and <= 99`) and char classes
  (`c is >= 'A' and <= 'Z'`): genuine untested edges for the most part.
- Cake's one is equivalent: `GenericTypeArguments is { Length: > 0 }` behind `IsGenericType`.

The pattern operator is on the branch `pattern-bounds-1000` (commit `5e61c2e4`, gated behind
`--pattern-bounds`), not on main. Whether it ships, and default-on or opt-in, is open:
[#1017](https://github.com/StuDevLabs/mutato/issues/1017).
