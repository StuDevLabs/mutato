# Operators are scored on a fixed panel, old and new alike

**Status:** proposed, Dec 18 2026. Design only, nothing built yet. Issue: #1074. Amends `docs/MUTATOR-RUBRIC.md`
§Stage 2 and `docs/agents/adding-an-operator.md` steps 4–5. The gates (G1, G2), the `not-yet` overlay and the
four dispositions stay as they are. This ADR changes how the N and V floors are measured, what they are compared
against, and which operators they apply to.

## Context

The rubric already says what decides a disposition: G1 and G2 reject, and V, N and C decide between `opt-in` and
`default-on`. N, the floor that decides most cases, is "are survivors mostly genuine test gaps?". It is judged by
reading survivors, with "no fixed numeric cutoffs" (rubric §Stage 2). Since #407, every new operator has been built
behind a gate and measured before its disposition. Four things are wrong with how that works in practice:

1. **The bar moves with whoever reads the survivors.** Each ticket judges N in its own words, so two tickets with
   the same evidence land differently:
   - `Math.*` (roadmap row 11) stayed opt-in on survival rate alone (32.3% vs 19.9%), although 9 of its 10 survivors
     were genuine. By the rubric's own reading of N, that is a pass.
   - Relational pattern bounds (#1017) were default-on, then opt-in, inside one review.
2. **Shipped operators are never measured.** The 13 original categories were disposed a priori in July. Every
   measurement since has compared a new operator with "the same run's shipped set", so the shipped set is the
   yardstick and never on trial. F1 (String) and F2 (BlockRemoval) were flagged as N close calls in the rubric's
   first walk and have not been measured since. Nothing in the process can demote a default-on operator.
3. **Each ticket picks its own targets.** #413 used LunrCore, Shouldly and Cake.Core; #1050 used Cake.Core,
   Shouldly, Polly, OpenTelemetry.Api and FusionCache; #419 used JustSaying. Survival rates from different
   targets aren't comparable, and the shipped baseline moves with them (16.3% for #413, 19.9% for #419, 21.3%
   for #1050).
4. **Decisions aren't recorded where the next reader looks.** #500, NullHandling's first opt-in PR, was closed with
   no reason given while roadmap row 4 still said it had shipped. Widenings of shipped operators (#1050, `?.` call
   statements) and new carve-outs have no stated rule at all.

Survival rate on its own is the wrong number. A survivor that marks a real gap is what the tool is for. A user's
time is wasted by the survivors that no reasonable test would kill. Row 11's 32% survival was nearly all gaps.
Row 16's (NullHandling's) 48.6% was two-thirds noise. The rate ranks those two the wrong way round.

## Decision

### Terms

- **Panel**: a fixed set of corpus targets, each pinned to a commit in `scripts/corpus-ab/targets.tsv` (new column
  `panel`). Every disposition is measured on the whole panel, plus one **held-out** target that the operator's
  author didn't use while tuning. Changing the panel is an amendment to this ADR, and it bumps the panel's version,
  which every scorecard records.
- **Scorecard**: one run of the panel with every operator on, both default-on and gated. Per category, it reports:
  - mutants, covered mutants and survivors;
  - kills split into assertion and fault (`experiments/E527_ExprIncrement/kills.py`);
  - survivors by label;
  - waste rate and assertion share, defined below.
- **Survivor label**: one of the following.

  | Label | Meaning | Counts as waste |
  |---|---|---|
  | `gap` | a test the suite should have would kill it | no |
  | `equivalent` | no test can kill it: the behaviour is the same by definition or by flow | yes |
  | `convention` | a test could kill it, but no reasonable suite asserts it (message text, a default no test varies, a capacity hint, a null-tolerant receiver) | yes |
  | `unreached` | the mutated code never runs in any test, though its member is covered (the receiver is null in every test, #1050) | no: a coverage gap, reported apart |
  | `unsure` | the labeller can't tell | see **Rule** |

- **Ledger**: `scripts/corpus-ab/ledger.tsv`, with one row per labelled survivor: target, target SHA, the mutant's
  identity (`analyse.key`), label, a one-line reason, labeller and date. Targets are pinned, so a label carries
  over to every later scorecard in which the same mutant survives. Only new survivors need reading.
- **Waste rate**: `equivalent` plus `convention` survivors, divided by covered mutants. It answers: of the mutants
  this operator puts in front of a user, how many waste their time.
- **Assertion share**: assertion kills divided by all kills, excluding timeouts. This is V's measured half: a kill
  should mean that a test checked a value (row 12b's lesson).

### Panel, version 1

| Target | Why it's on the panel |
|---|---|
| `lunr` (LunrCore) | small and fast; nullable off; used by most past experiments |
| `shouldly` | assertion library, string-heavy; the F1 question |
| `cake` (Cake.Core) | large, call-heavy, lots of `?.`; the F2 question |
| `otel-api` (OpenTelemetry.Api) | nullable on, diagnostics-heavy; ADR 0006's carves are visible here |
| `polly` (Polly.Core) | async, resilience timing; durations and defaults |
| `openmcdf` | binary format code: arithmetic, bitwise, offsets |

Held-out pool, from which each disposition draws one target the author didn't use: `h2m`, `fusioncache`, `aes`,
`snappier`, `dekaf`, `superlinq`, `otel-sdk`. Every row is `ok` in `targets.tsv`. `justsaying` (flaky),
`humanizer` and `glosharp` (broken) stay off until they are green.

### Rule

An operator, a widening of one, or a carve-out is disposed by its numbers on the panel. Each number is set against
the **default-on line**: the same scorecard's values for the categories that are default-on today.

1. **The gates come first, as now.** A G1 or G2 failure, or a revert check with `lost > 0`, settles it before any
   numbers.
2. **Enough evidence.** At least 30 covered mutants, on at least 3 panel targets. Below that, the disposition is
   `not-yet` (unmeasured). An operator that doesn't ship yet stays opt-in.
3. **Default-on when both hold:**
   - its waste rate is no higher than the line's 75th percentile;
   - its assertion share is no lower than the line's 25th percentile.

   Otherwise it is opt-in, and the reason names the failing number.
4. **The same test runs on shipped operators.** On every scorecard, a default-on category above the waste line,
   or below the assertion line, is flagged. Its first remedy is a carve-out ticket, the F1/F2 precedent. If the
   carve-out can't bring it under the line, it is demoted to opt-in.
5. **Changes need a margin.** A promotion or demotion needs the number past the line by more than its sampling
   error (95% Wilson interval) on two consecutive scorecards. Otherwise the current disposition stands. This keeps
   pattern bounds from flipping on one run, and it applies to promotions and demotions alike.
6. **Widenings and carve-outs are scored on their difference.** Only the mutants a change adds (a widening) or
   removes (a carve-out) are scored, against the same line. #1050's 142 new mutants are scored as a set of their
   own, not mixed into BlockRemoval's.
7. **Unsure labels.** If more than 10% of a sample is `unsure`, the scorecard is incomplete for that category and
   nothing changes. Below that, `unsure` counts as waste. This is the rubric's conservatism clause, applied in the
   same direction to shipped and new operators.

**Sampling.** A category with at most 60 unlabelled survivors on the panel has all of them labelled. Above that, a
seeded random sample of 60 is labelled, and the category's waste is estimated from it. The interval in rule 5
reflects the sample size.

### Who decides what

- **The rule decides operators.** No single operator's disposition needs a judgement call, including one a user
  asked for. A requested operator is built behind a gate, and the scorecard disposes it.
- **Stu approves changes to the rule**: the panel, the percentiles, the minimum sample, the label set. Each is an
  amendment to this ADR, and it re-runs the latest scorecard under the new rule, so every operator moves together.
- **Labels are read, not guessed.** An agent may label survivors. A labeller other than the one who built the
  operator reviews the labels before they decide a disposition. The ledger records who labelled each row.

### Where dispositions live

`docs/OPERATOR-SCORECARD.md` is generated from the latest scorecard and the ledger: one row per category, with its
numbers, the line, its disposition and the ticket that last changed it. A PR that opens, closes or re-disposes an
operator updates it in the same commit, including a PR that is closed unmerged. The roadmap's rows link to it
instead of carrying numbers of their own.

## Considered and rejected

- **Fixed numeric cutoffs** (waste under 5%, say). The rubric rejected these because they depend on the corpus.
  A line drawn from the same scorecard's default-on set moves with the corpus and with the engine. When a better
  reach mark turns `unreached` survivors into NoCoverage, every category's numbers move together.
- **Survival rate as the measure.** It counts gaps against an operator. Row 11 versus row 16 is the
  counterexample (see **Context**).
- **Grandfathering the original 13.** That is what we do today. It makes the shipped set's own noise invisible,
  and it is why F1 and F2 have stayed open since July.
- **One panel per operator family** (numeric-heavy targets for `Math.*`, date-heavy targets for `DateTime`). That
  is fairer to narrow operators, but the line would no longer be comparable across families. A narrow operator
  that can't reach 30 covered mutants on the panel is `not-yet`, and its blocker is named: the panel lacks its
  idiom.

## Consequences

- **Bootstrap.** The first scorecard has to label a sample of every default-on category's survivors: about 13 × 60
  reads. That's a one-off cost, and the ledger keeps it.
- **Expected re-disposition candidates on the first scorecard:**
  - `Math.*`: low waste, so a likely promotion if the sample size passes.
  - String (F1) and BlockRemoval (F2): flagged or cleared at last.
  - `DateTime` units, NullHandling and pattern bounds: re-checked under the same line.
- **A panel run is a few hours of the box**, through `job`. It runs once per release, or when a PR asks for a
  disposition. It doesn't run on every PR.
- **A sharper `unreached` signal improves every row at once.** A reach mark on `?.` call statements (the #1050
  follow-up) would move their 16 `unreached` survivors out of the covered count. The rule doesn't need to change
  for that.
