# Math pairs and DateTime/TimeSpan unit swaps: measured

Tickets: [#419](https://github.com/StuDevLabs/mutato/issues/419) (`Math.*` pairs) and
[#420](https://github.com/StuDevLabs/mutato/issues/420) (`DateTime`/`TimeSpan` unit swaps). Both
are children of [#407](https://github.com/StuDevLabs/mutato/issues/407) and both are tables on the
generalised sibling swap from #410. Date: 2026-10-30. Harness: `scripts/corpus-ab` in flag mode,
both flags on in run B and the two rows told apart by category. Raw output and the run script are
in [`experiments/E48_MathDateTime`](../../experiments/E48_MathDateTime). Targets and pinned SHAs
are in `results/targets.txt`. Measured from commit `8679834` (the gated operators), with the CLI
copied aside before the first run.

## Verdicts

| Row | Category | Disposition | Pooled survival of covered | Same runs' shipped set |
|---|---|---|---:|---:|
| `Min↔Max`, `Floor↔Ceiling`, `Round↔Truncate` (#419) | `Math` | **opt-in**, `--math-methods` (N fails on rate) | **32.3%** (10 / 31) | 19.9% (1202 / 6032) |
| `AddDays↔AddHours` … `FromSeconds↔FromMinutes` … (#420) | `DateTime` | **opt-in**, `--date-time-units` (N fails on rate and composition) | **77.8%** (14 / 18) | 19.9% |

Per-file counts of every shipped category were identical with the flags off and on, on all four
targets, so no new mutant made the backstop revert a file.

#407's rule: default-on needs identical per-file counts, a survival rate not materially above
the shipped set's on the same runs, and a predominantly genuine survivor composition. Math passes
the first and third and fails the second. DateTime fails the second and third.

## What was built

Both rows are table rows on `SiblingSwap.cs`. A table names the containing type, the call kind
and the category. The semantic model then proves, per site, that the sibling exists with the
resolved overload's exact parameter list and return type.

- **Math** reads `System.Math` and `System.MathF` (the same closure holds for both):
  `Min↔Max`, `Floor↔Ceiling`, `Round↔Truncate`.
  - `Round(x, digits)`, `Round(x, MidpointRounding)` and the three-argument form have no
    `Truncate` twin, so the exact-overload proof refuses them. No special case is needed.
  - Rounding a value that is already integral (`Math.Floor((double)(a / b))`,
    `Math.Round((decimal)n)`, `Math.Ceiling((double)(long)x)`) returns it unchanged in every
    direction. It is refused as a provable equivalent.
  - Generic math (`T.Min`, `double.Max`) has a different containing type and is not claimed.
    Nor is a `using static System.Math` call, which has no qualifier to swap behind.
- **DateTime** is F#'s row 17, entry for entry:
  - `DateTime` and `DateTimeOffset` adders: `AddDays↔AddHours`, `AddMinutes↔AddSeconds`,
    `AddMilliseconds→AddSeconds`, `AddYears↔AddMonths`.
  - `TimeSpan` factories: `FromDays↔FromHours`, `FromMinutes↔FromSeconds`,
    `FromMilliseconds→FromSeconds`.
  - The float-taking and int-taking families never cross. net9's integer `From*` overloads swap
    where the sibling has the same parameter list (`FromDays(int)` ↔ `FromHours(int)`,
    `FromMinutes(long)` ↔ `FromSeconds(long)`). The multi-unit forms (`FromDays(int, int, …)`,
    `FromMilliseconds(long, long)`) have no twin and are refused.
  - A constant zero amount (`AddDays(0)`, `FromSeconds(0)`) is zero in every unit, so it is
    refused. A discarded result (`t.AddDays(1);`) and a call inside a `?.` chain are refused by
    the existing instance-table rules.
- **F#** gains `Round↔Truncate` in its static `Math` table. A tupled argument is screened out
  (`siblingNeedsOneArgument`), so only the one-argument form swaps. Both tables now name each
  other.

Unit tests: `tests/Rewriter.Tests/MathMethodTests.cs` and `DateTimeUnitTests.cs` (gate closed,
exact rows, refusals compiled with the backstop off, inert at baseline and live when selected),
and `tests/FscRewriter.Tests/Tranche3Tests.cs` (`Round_and_Truncate_swap_only_at_one_argument`).

## Targets

| Target | SHA | Arguments (all full suites, `-w 4`) | Role |
|---|---|---|---|
| JustSaying | `20e829f2` | `--project src/JustSaying/JustSaying.csproj --tests-project tests/JustSaying.UnitTests/JustSaying.UnitTests.csproj` | tuning (DateTime-dense) |
| Shouldly | `ff69151d` | `--project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj` | tuning (Math-dense) |
| Cake.Core | `329e253` | `--project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0` | tuning |
| LunrCore | `499f4aa` | `--project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj` | **held out** |

Three targets were tried and dropped, none for a reason in this operator:

- **Humanizer** (`55e4dda1`) is the densest DateTime target, with 260 sites in `FluentDate` and
  47 in `NumberToTimeSpanExtensions`. mutato's build of `Humanizer.Tests` fails in
  `Humanizer.Analyzers` with CS0012, twice. This is the engine bug
  [`STRING-METHOD-SWAP.md`](./STRING-METHOD-SWAP.md) recorded.
- **GloSharp.Core** (`86ed2b9`) was the first held-out choice. Its baseline is not green under
  mutato: two tests resolve fixtures relative to `bin/<config>/<tfm>`, which mutato's
  `bin/mutato/` layout moves.
- **OpenTelemetry** (`ae5f846f2`, the SDK project's Metrics are Math-dense) pins an
  `11.0.100-rc.3` SDK this box does not have.

JustSaying's `ChannelsTests` has a timing assertion that failed one baseline in two. The first
B run stopped on it; the rerun was green and is the one reported.

## Results per target

| Target | A | B | New | Revert check | Shipped surv / cov | Math surv / cov | DateTime surv / cov |
|---|---:|---:|---:|---|---:|---:|---:|
| JustSaying | 1155 | 1180 | 25 | PASS | 222 / 630 (35.2%) | 3 / 3 | 13 / 17 |
| Shouldly | 2522 | 2557 | 35 | PASS | 352 / 2008 (17.5%) | 7 / 24 | 1 / 1 |
| Cake.Core | 3396 | 3401 | 5 | PASS | 519 / 2720 (19.1%) | 0 / 3 | — |
| LunrCore (held out) | 726 | 727 | 1 | PASS | 109 / 674 (16.2%) | 0 / 1 | — |
| **Pooled** | | | **66** | | **1202 / 6032 (19.9%)** | **10 / 31 (32.3%)** | **14 / 18 (77.8%)** |

By symbol, Math was 30 `Min↔Max` covered (10 survived) and 1 `Round→Truncate` (killed). No
`Floor`/`Ceiling` site exists in these four libraries. Every DateTime mutant was a `TimeSpan`
factory: none of the four calls a `DateTime`/`DateTimeOffset` adder in library code. Most were
`FromSeconds↔FromMinutes` (13 covered, 10 survived). Uncovered (NoCoverage) and outside the
rates: Shouldly's five `Tolerance.cs` factories and five Math mutants in `Numerics.cs` and
`GraphemeClusterHelper.cs`, Cake's two `EnvironmentHelper.cs` maxima, and five JustSaying
factories.

**Is Math's rate just the files it lands in?** No. In Shouldly's three diff-highlighter files the
shipped set survives at 47 / 303 (15.5%), against Math's 7 / 20 there. The new mutants survive
where the shipped ones in the same files are killed.

## Survivor composition

### Math: 10 survivors, 9 genuine

| # | Target | Site | Reading |
|---|---|---|---|
| 616, 767 | Shouldly | `LineDiffFormatter` / `StringDifferenceHighlighter`, `minLen = Math.Min(expected.Length, actual.Length)` in the common-prefix scans | genuine: no test diffs strings where one is a prefix of the other, so scanning to the longer length never runs off the shorter |
| 622, 773 | Shouldly | the same files, `Math.Min(…) - prefixCount` in the common-suffix scans | genuine, as above |
| 639, 653 | Shouldly | `StringDifferenceHighlighter`, `maxLen = Math.Max(expected.Length, actual.Length)` | genuine: no test asserts the highlighted output for strings of unequal length |
| 176, 257 | JustSaying | `SnsMessagePublisher` / `SqsMessagePublisher`, `size = Math.Min(size, MaximumSnsBatchSize)` | genuine: no test publishes a batch larger than the cap |
| 809 | JustSaying | `JustSayingBus`, `batchSize = Math.Min(batchSize, 10)` | genuine, as above |
| 324 | Shouldly | `new List<string>(Math.Min(clusters.Length, 4))` | **equivalent**: a capacity hint |

The composition passes. Every genuine survivor is a bound or cap that the suite never drives
past, which is exactly what `Min↔Max` is for. The rate fails anyway: 32.3% against 19.9% is more
than half as high again, on the same runs.

The sample is the weakness. 31 covered mutants is thin, 24 of them are on Shouldly, and 7 of the
10 survivors come from two of its files. The corpus is light on numeric code. The best candidate
(OpenTelemetry Metrics) could not be built here, and `Floor`/`Ceiling` had no site at all. With a wider sample the rate could land either side of the line, so the roadmap names that
as what flips it.

### DateTime: 14 survivors, 5 genuine

| # | Target | Site | Reading |
|---|---|---|---|
| 17, 20, 21, 22, 23, 24 | JustSaying | `JustSayingConstants`: `DefaultVisibilityTimeout`, `DefaultPublisherRetryInterval`, `MinimumRetentionPeriod`, `DefaultRetentionPeriod`, `MaximumRetentionPeriod`, `MaximumDeliveryDelay` | **noise**: a documented default or limit that no unit test reads |
| 923 | JustSaying | `SubscriptionGroupSettingsBuilder`: `ReceiveBufferReadTimeout = TimeSpan.FromMinutes(5)` | noise: a builder default |
| 847 | JustSaying | `TokenBucketRateLimiter`: the replenish timer's period `TimeSpan.FromSeconds(1)` | noise: a timer interval the tests don't wait out |
| 2110 | Shouldly | `ShouldlyConfiguration.DefaultTaskTimeout = TimeSpan.FromSeconds(10)` | noise: a default timeout no test reaches |
| 335, 336, 337 | JustSaying | `SqsQueueByNameBase`: queue attributes read back with `TimeSpan.FromSeconds(attributes.…)` | genuine: a unit-conversion bug in the read-back would go unseen |
| 792 | JustSaying | `JustSayingBus`: the publish back-off, `FromMilliseconds(backoff * attempt)` | genuine |
| 939 | JustSaying | `SubscriptionGroupSettingsValidation`: `ReceiveMessagesWaitTime > TimeSpan.FromSeconds(20)` | genuine: the validation bound is never tested at its edge |

Both floors fail. The rate is nearly four times the shipped set's, and the survivors are mostly
one idiom: a constant duration that is a default or a limit, which suites do not assert.

Refusing a constant amount would not rescue it. It removes all 9 noise survivors, but it also
removes the genuine validation bound (#939). What remains is 4 covered mutants (the attribute
read-backs and the back-off), and all 4 survive. Only more date-heavy targets can say whether
that is these suites or the row.

## Reproducing

```bash
dotnet build src/Mutato.Cli -c Debug && cp -r src/Mutato.Cli/bin/Debug/net10.0 /tmp/mathdt-cli
CLI="dotnet /tmp/mathdt-cli/Mutato.Cli.dll" experiments/E48_MathDateTime/run.sh /tmp/e48
```

Clones are expected under `$CORPUS` (default `/tmp/mathdt-corpus`) at the SHAs in
`results/targets.txt`. Run each corpus job as its own systemd user unit
(`~/.claude/docs/long-jobs.md`).
