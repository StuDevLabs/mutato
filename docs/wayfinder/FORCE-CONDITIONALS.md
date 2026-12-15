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

**Updated 2026-12-15 ([#1026](https://github.com/StuDevLabs/mutato/issues/1026)):** the bare-bool
`if` sub-shapes, pooled into the `if` rows below in #453, were measured on their own on six
targets. `if`/`else` over a bare bool is now default-on; the else-less `if` over a bare bool stays
opt-in under a flag of its own, `--bare-if-conditions`
([section](#bare-bool-if-and-ifelse-on-their-own)).

**Disposition, per sub-shape:**

| sub-shape | disposition | why, in one line |
|---|---|---|
| ternary, **bare-bool** condition (`ctx.IsInList ? a : b`) | **default-on** | no shipped mutant at the site; 19.5% survival against 17.4% shipped; 23 of 25 survivors are new signal, about half plain test gaps |
| ternary, comparison / negation / pattern / compound condition | opt-in (`--force-conditionals`) | 26.7% survival, above shipped on 3 of 4 targets; 22 of 55 survivors repeat a shipped survivor at the site |
| else-less `if`, forced true or false | opt-in | 20.0% pooled, but Lunr's bare force-false is 50% (cancellation polls), and Shouldly's survivors are mostly failure-message text |
| `if`/`else` over a comparison, negation, pattern or compound condition, forced true or false | opt-in | rate passes (14.6% with bare conditions pooled in), composition fails: 19 of Shouldly's 21 survivors are message text or vendored code |
| `if`/`else` over a **bare bool**, measured on its own | **default-on** | 15.1% survival against 15.1% shipped on six targets; half the survivors are plain gaps, the rest platform checks and message text: the bare-bool ternary's make-up. [Below](#bare-bool-if-and-ifelse-on-their-own) |
| else-less `if` over a **bare bool**, measured on its own | opt-in, own flag (`--bare-if-conditions`) | 23.5% against 15.1%; a fifth of the survivors are one idiom (cancellation polls forced false), two in five guards, platform checks, message text, fast paths or idempotent bodies |
| loop (`while` / `do` / `for`), forced false | opt-in | 8.7% survival, but the kill is coverage-shaped and only 3 of 11 survivors are new signal |
| loop forced **true** | rejected, not offered | never exits on its own; the loop guard kills it, not an assertion |
| force-false on an else-less jump-bodied `if` | already `--guard-removal` (#357) | never emitted by this row, flag on or off |

Per-file counts of every shipped category were identical with the flag off and on, on all four
targets. No file reverted.

## Bare-bool `if` and `if`/`else` on their own

Ticket [#1026](https://github.com/StuDevLabs/mutato/issues/1026). The rows above pooled the
bare-bool `if` with comparison and compound conditions, so it was never decided on its own,
although it is the `if` sub-shape no shipped operator mutates at all (the reason the bare-bool
ternary went default-on). It is also the shape Stryker.NET's `NegateConditionMutator` (category
`Boolean`, on by default) reaches: on Polly @ `f12ab7bf`, Stryker made 73 negate-condition mutants
on bare-bool `if`/`while` conditions (64 killed) and mutato made none by default.

Measured with the corpus A/B harness in batch mode, from commit `afd6925e` (the gated commit),
with a flag that opened exactly these sub-shapes at that commit, `--bare-if-conditions`: an `if`
or `if`/`else` whose condition is a bare bool (since the disposition below, the flag opens the
else-less `if` only), forced true and forced false, with the same refusals and labels
as `--force-conditionals` (force-false on a jump-bodied guard stays `--guard-removal`'s). Run
script, pooling scripts and raw output:
[`experiments/E1026_BareIfConditions`](../../experiments/E1026_BareIfConditions). Date:
2026-12-15. Targets: #453's four (Html2Markdown, LunrCore, Shouldly, Cake.Core), Polly.Core (the
motivating target, pinned at `289f2980` in `targets.tsv`) and OpenTelemetry.Api, held out: no
forcing run had used it, and nothing was tuned on any target.

**Revert check:** `PASS` on all six. The flag added 12 / 100 / 131 / 260 / 48 / 56 mutants
(607, +6.9% on the shipped count) and removed none.

**Survival of covered**, survivors / covered against the same run's shipped set:

| sub-shape | H2M | Lunr | Shouldly | Cake | Polly | OTel.Api | **pooled** |
|---|---|---|---|---|---|---|---|
| *shipped* | *18/396 (4.5%)* | *76/682 (11.1%)* | *355/2204 (16.1%)* | *397/2567 (15.5%)* | *40/472 (8.5%)* | *198/850 (23.3%)* | ***1084/7171 (15.1%)*** |
| **bare `if`, all** | 0/12 | 37/92 (40.2%) | 19/115 (16.5%) | 41/218 (18.8%) | 4/48 (8.3%) | 16/43 (37.2%) | **117/528 (22.2%)** |
| `if` → true | 0/10 | 11/44 | 10/71 | 23/116 | 4/25 | 8/22 | 56/288 (19.4%) |
| `if` → false | 0/2 | 23/36 | 5/22 | 13/70 | 0/11 | 7/13 | 48/154 (31.2%) |
| `if`/`else` → true | – | 1/6 | 2/11 | 2/16 | 0/6 | 0/4 | 5/43 (11.6%) |
| `if`/`else` → false | – | 2/6 | 2/11 | 3/16 | 0/6 | 1/4 | 8/43 (18.6%) |

On the two suites whose shipped set rarely survives, it rarely survives either: Html2Markdown
0 of 12, Polly.Core 4 of 48 against 8.5%. On Shouldly it matches the shipped rate. On Cake.Core it
is three points above, and on LunrCore and OpenTelemetry.Api far above.

**By condition class** (`results/classes.txt`), four idioms account for 35 of the 117 survivors:

| class | forced true | forced false |
|---|---|---|
| cancellation poll (`if (ct.IsCancellationRequested) yield break;`) | 1/23 | **19/20** |
| log or telemetry guard (`if (this.IsEnabled(…))`, `if (telemetry.Enabled)`) | 3/3 | 2/3 |
| `Dispose(bool)`'s `if (disposing)` | 2/2 | 1/2 |
| platform check (`IsUnix()`, `IsOSPlatform(…)`, `isWindowsPlatform`) | 5/6 | 2/4 |
| everything else | 50/297 (16.8%) | 32/168 (19.0%) |

**Lunr's 50% on bare force-false is specific to else-less force-false.** All 19 surviving polls
are `if (cancellationToken.IsCancellationRequested) yield break;` forced false: `yield break` is
not a `throw`/`return`, so the guard carve-out does not take it, and only a test that cancels
mid-enumeration can kill it. The same polls forced **true** die 22 times in 23: any enumeration
notices. Refusing all four classes would leave 82 of 465 (17.6%) against 15.1%, still above, and
the platform checks are not equivalents (they are killable on another OS; #453 kept them).

**Composition**, all 117 survivors read by hand from the source line and its neighbours:

- **Plain test gaps: 48 (41%).** Cake.Core's file-system probes (`toolsFile.Exists`,
  `context.FileSystem.Exist(path.Path)`), blank-input checks (`string.IsNullOrWhiteSpace(path)`
  forced false ×3), UNC and `~` path handling, script code generation (`method.IsGenericMethod`,
  `type.IsByRef`, `char.IsControl(c)`), `settings.ToolTimeout.HasValue`; OpenTelemetry.Api's
  baggage and trace-context parsing (`if (duplicateKey)`, `if (bestAttempt)` both ways,
  `char.IsAsciiDigit(c)`); LunrCore's stemmer rules forced off (a rule no test word reaches);
  Polly's `if (incrementAttempts)` and `ChaosLatencyStrategy`'s `ShouldInjectAsync`.
- **Cancellation polls: 20.** One gap, twenty copies, all on LunrCore, all else-less.
- **Equivalent on the suite's inputs: 20.** Bodies that change nothing when the condition is
  forced true (Lunr's stemmer `if (re.IsMatch(w)) w = re.Replace(w, …)` ×9, `~` expansion on a
  path with no `~` ×2) and fast paths whose two branches agree (`stream.CanSeek` ×4 on seekable
  test streams, `task.IsCompleted`, a `Lazy` `IsValueCreated`, two dedupe caches, `IsRecording`).
- **Failure-message text and vendored code: 12**, all Shouldly (`MessageGenerators/`,
  `DifferenceHighlighting/`, the vendored `ExpressionStringBuilder`), as in #453.
- **Depends on the machine: 9.** Cake.Core's platform checks ×6, Shouldly's `IsWindows()` and
  `DeterministicBuildHelpers` ×2.
- **Log, telemetry and dispose guards: 8.** OpenTelemetry.Api's `EventSource.IsEnabled` ×4 and
  `if (disposing)` ×3, Polly's `telemetry.Enabled`.

The two `if` sub-shapes part here, which is why the ticket asked for them apart:

| | covered | survived | plain gaps | the rest |
|---|---|---|---|---|
| `if`/`else` over a bare bool | 86 | 13 (15.1%) | 6 | 4 platform checks, 3 message text or vendored |
| else-less `if` over a bare bool | 442 | 104 (23.5%) | 42 | 20 cancellation polls, 20 equivalent on the suite, 9 message text, 8 guards, 5 platform |

### Disposition

- **`if`/`else` over a bare bool → default-on, both directions.** The rate is the shipped set's
  to the decimal (13 of 86, 15.1%; forced true 11.6%, forced false 18.6%), and the survivors have
  the bare-bool ternary's make-up: half plain gaps (Lunr's stemmer rules ×3, `ToolTimeout.HasValue`,
  `char.IsControl`, an empty baggage key), the rest machine-dependent (`IsUnix()`,
  `isWindowsPlatform` ×2, `IsWindows()`) and message text (Shouldly ×3). It is that ternary's
  statement spelling: `if (c) x = a; else x = b;` was unmutated while `x = c ? a : b` was not. It
  is cheap, 86 covered mutants over six targets (+1%), and on Polly every one of its 22 was killed.
  The sample is small (13 survivors), so this rests on the precedent as much as on the count.
- **Else-less `if` over a bare bool → opt-in, own flag, N.** 104 of 442 (23.5%) against 15.1%,
  above on four of six targets, and the composition fails: a fifth of the survivors are one
  repeated idiom, and two in five are guards, platform checks, message text, fast paths or bodies
  that change nothing. **Lunr's 50% from #453 is specific to else-less force-false** (above), and
  this is where it lives. It ships as `--bare-if-conditions`
  (`"operators": ["bare-if-conditions"]`), separate from `--force-conditionals`, so a suite that
  wants all of Stryker's negate-condition sites takes them without the comparison, negation,
  pattern and compound forcing and the loops the wider flag adds. On a strong suite it is cheap
  and clean (Polly.Core at its corpus pin: 36 covered, 4 survived). `--force-conditionals` still includes it.

**What flips the else-less `if`:** a refusal for force-false whose lone body is a loop exit
(`yield break`, `break`, `continue`), which takes the cancellation polls out as the guard
carve-out takes `throw`/`return`, together with a log-guard refusal in the carve-out registry
(`EventSource.IsEnabled`, `ILogger.IsEnabled`), then a re-measure on fresh held-out targets. On
this data that leaves the rate a little above the shipped set (about 18% against 15%) with the
message-text, fast-path and platform survivors still in it, so it is not a foregone pass.

### Polly, against Stryker

A packed local build on Polly @ `f12ab7bf` (Core, Extensions, RateLimiting and Legacy, the
mutato migration's `.mutato/config.json`), with `--bare-if-conditions`, reproduces the ticket's
`--force-conditionals` table for these sub-shapes mutant for mutant: else-less `if` 55 killed,
9 survived, 2 no coverage; `if`/`else` 22 killed, none survived. By default it now makes the 22
`if`/`else` mutants. Stryker's negate-condition made 73 on bare-bool `if`/`while` conditions there;
mutato's default covers the `if`/`else` ones, and `--bare-if-conditions` the else-less rest.
Mutants on these sites carry the `ForcedConditional` category, which a `// Stryker disable Boolean`
comment does not reach yet ([#1027](https://github.com/StuDevLabs/mutato/issues/1027)).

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
  value-per-mutant objection, measured. *(Since #1026, its bare-bool part also has a flag of its
  own, `--bare-if-conditions`; measured apart, it still fails.)*
- **`if`/`else` → opt-in, composition.** The rate passes (14.6%), but the survivors are mostly
  message text and vendored code. *(Since #1026, the bare-bool `if`/`else` is decided apart and
  ships default-on: see the section above.)* **What flips it:** survivors reading predominantly genuine on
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
