# Conditional forcing on C#: measured per sub-shape

Ticket [#453](https://github.com/StuDevLabs/mutato/issues/453), the roadmap's "Conditional
forcing" row, under the spec [#407](https://github.com/StuDevLabs/mutato/issues/407). Measured
with the corpus A/B harness (`scripts/corpus-ab`) in flag mode, from commit `c7d8d16` (the
gated commit). Run script, pooling script and raw output:
[`experiments/E45_ForceConditionals`](../../experiments/E45_ForceConditionals). Date: 2026-10-30.

> ℹ️ **Reading the survival rates below.** Every rate is *survivors as a share of COVERED
> mutants*, and every comparison is against the **same run's** shipped operators, never
> against another target. #355's rule applies: a score diff under ~1 point is noise, so
> nothing here is argued from a delta.

**Disposition, per sub-shape:**

| sub-shape | disposition | why, in one line |
|---|---|---|
| ternary, **bare-bool** condition (`ctx.IsInList ? a : b`) | **default-on** | no shipped mutant at the site; 19.5% survival against 17.4% shipped; 23 of 25 survivors are new signal, about half plain test gaps |
| ternary, comparison / negation / pattern / compound condition | opt-in (`--force-conditionals`) | 26.7% survival, above shipped on 3 of 4 targets; 22 of 55 survivors repeat a shipped survivor at the site |
| else-less `if`, forced true or false | opt-in | 20.0% pooled, but Lunr's bare force-false is 50% (cancellation polls), and Shouldly's survivors are mostly failure-message text |
| `if`/`else`, forced true or false | opt-in | rate passes (14.6%), composition fails: 19 of Shouldly's 21 survivors are message text or vendored code |
| loop (`while` / `do` / `for`), forced false | opt-in | 8.7% survival, but the kill is coverage-shaped and only 3 of 11 survivors are new signal |
| loop forced **true** | rejected, not offered | never exits on its own; the loop guard kills it, not an assertion |
| force-false on an else-less jump-bodied `if` | already `--guard-removal` (#357) | never emitted by this row, flag on or off |

Per-file counts of every shipped category were identical with the flag off and on, on all four
targets. No file reverted.

## The transform

A condition is replaced by `true` and by `false`, under the category `ForcedConditional` (the
name fsc-mutato's gated row already uses). It is an expression schema on the condition:
`(Sel(a)==a ? true : Sel(b)==b ? false : (c))`. `SchemataRewriter.ForceCondition` in
`src/Mutato.CscWrapper/Support.cs` decides every site.

The symbol carries both splits: where the condition sits (`ternary`, `if` for an else-less
`if`, `if-else`, `while`, `do`, `for`) and what it is:

| kind | condition | what the shipped set already offers there |
|---|---|---|
| `bare` | `flag`, `ctx.IsInList`, `M()`, `s.EndsWith(x)` | **nothing** |
| `comparison` | `==`, `!=`, `<`, `<=`, `>`, `>=` | Equality / Comparison |
| `negation` | `!x` | Unary (`x`) |
| `pattern` | `x is T`, `x is null`, `x is not null` | nothing yet (#416 is building it) |
| `compound` | `&&`, `\|\|`, `&`, `\|`, `^` | Logical |

Sites where it is not emitted are listed below. Each of these is compiled in
`tests/Rewriter.Tests/ForceConditionalsTests.cs`, not argued:

- **Constant conditions** (`true`, a `const bool`, `const`-only expressions). Forcing one is a
  no-op or Boolean's mutant. Worse, `Sel()` makes the condition non-constant, which changes
  reachability: `while (true)` with only inner returns becomes CS0161 on the method name,
  outside every schema, and the backstop reverts the file (`InfiniteLoopConditionTests`).
  This also covers constant contexts.
- **Non-`bool` conditions**: a user type's `operator true` has no common type with `true`.
- **Declaring conditions** (`o is string s`, `TryGetValue(k, out var v)`). Forced true reads
  the variable unassigned.
- **Conditions that assign an outer local** (`int v; if (d.TryGetValue(k, out v)) …`). Forced
  true skips the write (CS0165). This is `FirstAssignsOuterVariable`, the rule `&&`↔`||` already
  uses.
- **Expression trees**.
- **Force-false on the guard shape** (an else-less `if` whose body is one `throw`/`return`).
  That mutant *is* guard removal, minus the condition's evaluation, so it belongs to
  `--guard-removal`. The two operators never emit on the same site (the test turns both
  flags on).
- **Loops forced true.**

## What was run

| target | commit | mutato args | role |
|---|---|---|---|
| Html2Markdown | `b9f7c50` | `--project src/Html2Markdown/Html2Markdown.csproj --tests-project test/Html2Markdown.Test/Html2Markdown.Test.csproj`, `TestPath` set to the fixtures dir | the ticket's motivating target |
| LunrCore | `499f4aa` | `--project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj` | tuning |
| Shouldly | `ff69151d` | `--project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj` | tuning |
| Cake.Core | `329e253` | `--project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0` | held out |

All four ran their full suites, at `-w 4`, one after another, in one `systemd-run` unit capped
at 5 GB, on private clones. Nothing was tuned between runs: the refusals were written before
the first run and no target surfaced a new one. So Cake.Core is held out in the strict sense.

## 1. Revert check

`PASS: per-file counts identical for every pre-existing category` on all four targets. The
flag added 81 / 374 / 900 / 1147 mutants and removed none.

## 2. Survival of covered

| target | shipped (same run) | ForcedConditional, all sub-shapes |
|---|---|---|
| Html2Markdown | 17 / 326 (5.2%) | 6 / 79 (7.6%) |
| LunrCore | 97 / 650 (14.9%) | 44 / 345 (12.8%) |
| Shouldly | 338 / 1890 (17.9%) | 185 / 807 (22.9%) |
| Cake.Core | 503 / 2637 (19.1%) | 204 / 1000 (20.4%) |
| **pooled** | **955 / 5503 (17.4%)** | **439 / 2231 (19.7%)** |

The whole row adds **37%** to the mutant count (2502 on top of 6719) and survives slightly above
the shipped set. That is the original V objection ("doubles mutants per predicate"), and as a
whole it is not wrong. Split by sub-shape, it holds for some sub-shapes and not others.

Survivors / covered, per target, then pooled:

| sub-shape | H2M | Lunr | Shouldly | Cake | **pooled** | new signal ¹ |
|---|---|---|---|---|---|---|
| *shipped* | *5%* | *15%* | *18%* | *19%* | *17.4%* | |
| ternary → true, bare | 0/6 | 0/2 | 3/24 | 8/32 | **11/64 (17.2%)** | 10 of 11 |
| ternary → false, bare | 2/6 | 0/2 | 5/24 | 7/32 | **14/64 (21.9%)** | 13 of 14 |
| ternary → true, not bare | 0/9 | 2/18 | 13/51 | 12/25 | 27/103 (26.2%) | 15 of 27 |
| ternary → false, not bare | 1/9 | 1/18 | 20/51 | 6/25 | 28/103 (27.2%) | 18 of 28 |
| if → true, bare | 0/10 | 6/44 | 10/72 | 23/116 | 39/242 (16.1%) | 36 of 39 |
| if → false, bare | 0/2 | 18/36 | 4/23 | 13/70 | 35/131 (26.7%) | 34 of 35 |
| if → true, not bare | 3/20 | 10/102 | 71/306 | 78/351 | 162/779 (20.8%) | 86 of 162 |
| if → false, not bare | 0/10 | 5/61 | 29/127 | 45/195 | 79/393 (20.1%) | 38 of 79 |
| if-else → true | – | 0/14 | 8/41 | 5/58 | 13/113 (11.5%) | 10 of 13 |
| if-else → false | – | 1/14 | 14/41 | 5/58 | 20/113 (17.7%) | 14 of 20 |
| loop → false | 0/7 | 1/34 | 8/47 | 2/38 | 11/126 (8.7%) | 3 of 11 |

¹ Survivors with **no shipped survivor inside the same condition span**: the shipped set does not
already report that site as weak.

By condition kind, pooled over every site: bare 19.0%, comparison 20.0%, compound 19.9%,
negation 22.9%, pattern 10.8%.

What the split shows:

- **Overlap is real where the ticket expected it, and absent where it didn't.** A forced
  comparison, negation or compound condition repeats a shipped survivor at the same site about
  half the time (156 of 330 non-bare survivors). A forced bare bool almost never does
  (103 of 109 are new signal), because no shipped operator puts any mutant on a bare-bool
  condition.
- **Bare-bool ternaries survive at the shipped rate.** 25 of 128 (19.5%) against 17.4%; per
  target, 17% against 18% on Shouldly and 23% against 19% on Cake.Core. On Html2Markdown it is
  2 of 12 against 5%, and both are the survivors Stryker reported (below).
- **Loops forced false are almost always killed.** 115 of 126. The kill is coverage-shaped:
  skipping a loop body entirely breaks any test that runs through it. The 11 survivors are
  mostly loops the shipped `<`/`<=` mutants already flag (8 of 11).

## 3. Composition

### Bare-bool ternary: all 25 survivors read

- **Plain test gaps: 14.** These include Html2Markdown's `ParagraphTagRenderer.cs:18` and
  `AbstractListRenderer.cs:38`, `context.IsInList ? …` forced false. They are two of the
  three Stryker-only survivors in [`REALWORLD-HTML2MARKDOWN.md`](../REALWORLD-HTML2MARKDOWN.md),
  now reproduced (the third, `AbstractListRenderer.cs:102`, is `builder.Length == 0 ? …`, a
  comparison condition; it survives here too, as `force ternary false (comparison)`). The
  others are Cake.Core's UNC separator (`isUnc ? Backslash : Slash`, both values),
  `type.IsByRef` (both values), `path.IsRelative` forced false, `path.HasExtension`, the
  reference-exists check, `string.IsNullOrWhiteSpace(code)`, `includeNamespace`; Shouldly's
  `type.IsArray`, and `string.IsNullOrEmpty(sourceFilePath)` forced false ×2 (the null input
  is never tested).
- **Depends on the machine: 5.** `IsUnix()`, `isWindowsPlatform`, `_runtime.IsCoreClr` on
  Cake.Core and `path.EndsWith(separator)` ×2 in Shouldly's `DeterministicBuildHelpers`.
  Forcing toward the value this Linux box already has is equivalent here and killable on
  another OS. The same class was 11 of 61 in the default-on return-value family.
- **Message or log text: 5.** Shouldly's message generators ×3, Cake.Core's
  `ProcessRunner` log verbosity and `CakeEngine` criteria message. This is F1's family, in a
  slot the carve-out registry cannot spell (a ternary *inside* the message argument).
- **Equivalent: 1.** `path.IsRelative ? path.MakeAbsolute(env) : path` forced true:
  `MakeAbsolute` on an absolute path returns it unchanged.

About half are plain gaps, a fifth depend on the machine and a fifth are message text. That is
the same make-up as the return-value family (26 of 61 plain gaps, 11 machine-dependent),
which ships default-on.

### Everything else

- **Cancellation polls.** `if (cancellationToken.IsCancellationRequested) yield break;` forced
  false: 41 covered, 16 survived, all on LunrCore, and they are the whole of Lunr's 50% on
  `if → false, bare`. Each one is killable only by a test that cancels mid-enumeration. They
  are real gaps, but sixteen copies of one gap.
- **Idempotent bodies (force-true).** `if (re.IsMatch(w)) w = re.Replace(w, …)` (Lunr's
  stemmer, 5), `if (!d.ContainsKey(k)) d[k] = …` (4), "ensure capacity" guards whose bodies do
  nothing when not needed (Html2Markdown ×2), and `if (customMessage != null) X = customMessage;`
  (Shouldly ×14, equivalent while `X` is already null). Forcing the condition true runs a body
  that changes nothing. These are equivalent on every input the suite uses, and no syntactic
  carve-out spots them: the idempotence is a property of the body.
- **Failure-message text and vendored code.** 101 of Shouldly's 185 survivors sit in
  `MessageGenerators/`, `DifferenceHighlighting/`, `ShouldlyMessage.cs` or the vendored
  `App_Packages/ExpressionStringBuilder`. In `if`/`else`, that is 19 of Shouldly's 21. Cake.Core's
  9 `if`/`else` survivors are 3 platform checks and 6 plain gaps.

## Disposition

#407's rule: a sub-shape goes default-on when its survival is not materially above the same
runs' shipped set **and** its survivors read as genuine. Otherwise it stays opt-in with the
failing floor named. Assignment removal (#361) set the precedent that composition can hold a
sub-shape back even when its rate passes.

- **Bare-bool ternary → default-on.** The rate is at the shipped set's on both big targets.
  The composition matches a row that already ships default-on. And it is the only mutant at
  the site: 23 of 25 survivors are new signal. It is also cheap: 146 mutants across four
  targets, +2.2% on the shipped count. This is Stryker's default `ToTrue`/`ToFalse` on the
  shape where mutato had no answer at all.
- **Non-bare ternary → opt-in, N.** 26.7% against 17.4%, and above shipped on Shouldly and
  Cake.Core. Two in five survivors repeat a shipped survivor at the site.
- **Else-less `if` → opt-in, N.** About 20% pooled. Composition is dominated by repeats of one
  gap (cancellation polls), idempotent bodies and message text, and it adds 1730 mutants: the
  value-per-mutant objection, measured.
- **`if`/`else` → opt-in, composition.** The rate passes (14.6%), but the survivors are mostly
  message text and vendored code. **What flips it:** survivors reading predominantly genuine on
  targets whose `if`/`else` is not mostly message rendering.
- **Loop forced false → opt-in, V.** It is rarely survived, and when it is, the shipped
  boundary mutant usually already says so (8 of 11). It asks the coverage question the
  original verdict described.
- **Loop forced true → rejected.** Not offered.

`--force-conditionals` turns on every opt-in sub-shape at once, as fsc-mutato's flag does. The
symbol labels make it possible to read them apart in a report.

## Caveats

- Four targets. Html2Markdown is small (81 new mutants), and LunrCore has only four bare-bool
  ternaries. The bare-ternary verdict rests mostly on Shouldly and Cake.Core (112 of its 128
  covered mutants).
- The composition reading is by hand, from the source line and its neighbours, not by
  writing killing tests.
- F# is unchanged. fsc-mutato's row forces every `if … then … else` (F#'s ternary and
  statement `if` are one construct) and stays gated.
