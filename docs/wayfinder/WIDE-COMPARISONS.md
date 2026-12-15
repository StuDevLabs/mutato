# Comparison past the primitive numerics (#1000)

**Shipped default-on 2026-12-15**; relational-pattern bounds shipped opt-in behind
`--pattern-bounds` (#1017). The Comparison row's boundary shift and negation
(`<`→`<=`, `<`→`>=`, and the rest of the quartet) now reach every comparison whose swapped
operator binds: `DateTime`, `DateTimeOffset`, `TimeSpan`, enums, lifted (nullable) operands and
user-defined comparison operators. The boundary shift also reaches relational-pattern bounds
(`is >= 1000 and < 2000` → `is > 1000 …`), measured beside it and shipped opt-in after Stu's
call on #1017 (last section).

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
survive too behind `--pattern-bounds`.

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

## Relational-pattern bounds (#1017)

Measured as `--pattern-bounds`, this shifts a bound inside a relational pattern (`>= C` ↔ `> C`, `<= C` ↔ `< C`),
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
the sites are, 47% against the pattern spelling's 49%. The rate passes; the composition does not.
Of the 49 survivors (`results/*.survivors.tsv`, rows whose symbol starts `is`):

- **10 equivalent.** 8 in Humanizer's `ResolveMinuteSuffixForRange`
  (`PhraseClockNotationConverter.cs` 320–332, an `if`/`else if` chain of `> 0 and < 25`,
  `> 25 and < 30`, …): it runs only after `GetRangeTemplate` matched, and that never matches at
  a bound (0, 25, 30, 35), so a shifted bound there is unreachable. 1 is an `if` chain within a method
  (`units is > 1 and < 5` after `if (units == 1) return …`). Cake's one,
  `GenericTypeArguments is { Length: > 0 }` behind `IsGenericType`.
- **9 observable only with other locale data.** `GetRangeTemplate`'s arms (371–374): the bucket
  template for 0, 25, 30 and 35 is tried first, so a shifted bound shows only in a locale whose
  bucket template is empty (7); the zero-filler test `normalizedMinutes is > 0 and < 10` shows
  only in a locale with a zero filler (2).
- **22 genuine but low-value.** Char classes (`c is >= 'A' and <= 'Z'`, Humanizer 12) and
  Shouldly's Unicode range edges (`codepoint is >= 0x200B and <= 0x200F`, 10), whose binary
  spellings in the same file already survive the same flips.
- **8 genuine edges**: argument validation (`maxUnit is < TimeUnit.Second or > TimeUnit.Year`),
  an `int` range on a decimal, a `DataUnit` enum range, Arabic plural bands
  (`% 100 is >= 3 and <= 10`) and a 28-to-30-day band.

Refusing all 10 equivalents would leave 39 of 80 surviving (49%), so the rate stays at the binary
row's; it is the share of survivors that point at a rule a suite should pin, 8 of 49, that keeps it
opt-in.

**Decision (Stu, 2026-12-15): opt-in**, behind `--pattern-bounds` (config key `pattern-bounds`),
on the rubric's N floor (composition), like the other middling rows. Its mutants are category
`Comparison`, symbols `is >=  ->  is >` and so on. **What flips it:** an equivalence refusal that
reaches the two classes above, `if`/`else if` chains (a bound an earlier branch already takes)
and code reached only from a matching range, then a re-measure on targets where pattern ranges
carry business rules rather than character classes.
