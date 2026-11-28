# OSS sweep 2, Nov 24 2026: 96% of sampled verdicts right, but two engine bugs make reports silently wrong

2026-11-24 · mutato `1a6e808` (main, after #577–#601) · 16 threads / 8 cores, 27 GB, shared box (load 3–45
from other sessions and this sweep's own ground-truth builds, so wall times are upper bounds) · default flags
unless stated · every run under `job` with a 14 GB cap and the shared timing lock, three runs back to back
with history on, each in a fresh clone.

**Outcome.** Thirteen libraries: the four quick targets of the [first sweep](REALWORLD-OSS-SWEEP-2026-11.md)
plus Markdig and NodaTime from its re-sweep, for comparison, and eight mutato had never seen (Cronos, Superpower,
GuardClauses, error-or, MoreLINQ, YamlDotNet, Parlot, Fluid; a ninth, semver, can't run its own suite on any
installed runtime).

- **What got better since the first sweep.** No flag is needed any more on FluentValidation or Pidgin, `init` picks
  the right pair everywhere (or `--yes` takes its right top pick), the red-baseline and build-path messages now
  say exactly what to do, run-1 kills that run 2 overturns are down 3x (44 → 14 on the four repeat targets), and
  Markdig run 2 is now faster than run 1 instead of 40% slower.
- **Performance.** First runs: about a minute or less for the seven libraries with up to ~3,000 mutants
  (Stateless, FluentValidation, Pidgin, Superpower, GuardClauses, error-or, MoreLINQ; Cronos 1.5 minutes),
  4–19 minutes for 4,000–14,000 mutants (YamlDotNet, Scriban, Fluid, Parlot, Markdig), 88 minutes for NodaTime's
  25,000-test suite. Run 2 saves 10–70% (it reuses survivors only);
  run 3 is 3–8x faster than run 1 wherever there is more than a few seconds of work, except on hang-heavy
  suites, which wait for a third hang before reusing one (Fluid 1.7x).
- **Verdicts.** Ground truth agrees with **211 of 219** sampled kills and survivors on the 14 reports that are
  valid, and the later run was right on 77 of 96 run-to-run changes (46 of 46 outside Fluid and NodaTime).
- **Usefulness.** 41 of 112 sampled survivors (37%) point at a test worth writing, 36 are low value, 35 are
  equivalent, and none has a wrong verdict; the useful share runs from Superpower's 10/15 to Cronos's 2/15.
  About 1 real missing test per 2–4 survivors read.

Three new engine bugs, and two of them make a report wrong without saying so:

1. **The report reads the wrong TFM's mutant catalog** when the test project reaches a multi-targeted target
   twice (Parlot through its netstandard2.0 source generator, NodaTime through `NodaTime.Testing`). The second
   compile overwrites `obj/mutato/mutants.json`, so verdicts are pinned to the wrong source: only 4% (Parlot)
   and 32% (NodaTime) of reported ids sit on the line that ran. This also invalidates the NodaTime
   full-library findings of the #576 re-sweep: with a 30-line local fix, NodaTime's sampled survivors go from
   1/8 right to 7/8, and history goes from "makes it worse" to fixing 13 run-1 errors for 4 new ones.
2. **A covering test that skips itself at runtime turns survivors into kills.** `UnderRan` counts only passed
   tests, so Scriban's `Assert.Ignore` in 84 `error` round-trip tests makes every mutant they cover read
   "covering tests under-ran" → Killed: 122 kills, and 7 of the 7 sampled really survive.
3. **`LangVersion` below 10 fails the whole run**: the injected `__MutantContext.g.cs` uses a file-scoped
   namespace (Cronos pins C# 9).

Memory is the other thing a new user trips on: Fluid (one test class at 4 GB per process) and NodaTime run 2
were OOM-killed at 14 GB and 12 GB caps, because lane and cold admission over-commit. And in-process caches
are still the one source of false survivors: Fluid's tzdata cache (4 of 8 sampled survivors false) and
NodaTime's pattern cache (1 of 8), the #569 family.

## Targets and results

Run 1 → 2 → 3, history on. Score is the covered score (NoCoverage left out), the second figure counts
NoCoverage as survived.

| Target @ commit | Tests (host) | Mutants | Wall 1 → 2 → 3 | CPU 1 → 3 | Score (covered / all) | Changed 1→2 / 2→3 | Ran clean? |
| --- | --- | ---: | --- | --- | --- | --- | --- |
| [Stateless](https://github.com/dotnet-state-machine/stateless) `56bc787` | 474, xUnit v2 (VSTest) | 972 | 29.3 → 21.5 → 20.2 s | 83 → 23 s | 89.6% / 67.4% | 0 / 0 | yes |
| [FluentValidation](https://github.com/FluentValidation/FluentValidation) `5903fa6` | 894, xUnit v2 (VSTest) | 3,037 | 50.9 → 29.0 → 12.9 s | 307 → 31 s | 94.4% / 91.3% | 0 / 0 | yes (was `--no-await-guard`) |
| [Pidgin](https://github.com/benjamin-hodgson/Pidgin) `103dfc6` | 149, xUnit v3 (MTP, auto) | 1,169 | 53.1 → 29.4 → 12.9 s | 474 → 70 s | 79.9 → 79.2% / 61.0% | 6 / 0 | yes (was `--host mtp`) |
| [Scriban](https://github.com/scriban/scriban) `2c2dc65` | 1,324, NUnit (VSTest) | 8,109 | 6:01 → 3:12 → 0:57 | 2,943 → 437 s | 82.0 → 82.1% / 66.8% | 8 / 0 | yes, but 122 false-ish kills (bug 2) |
| [Markdig](https://github.com/xoofx/markdig) `df722d0` | 7,559, NUnit (VSTest) | 13,137 | 18:10 → 16:31 → 2:24 | 10,398 → 920 s | 75.3% / 72.3% | 1 / 0 | plain `dotnet build` first (hint names it) |
| [NodaTime](https://github.com/nodatime/nodatime) `6e024dd`, stock | 25,082, NUnit (VSTest) | 5,974 | 1:30:47 → OOM at 12 GB | 57,821 s | 87.4% / 87.2% (mis-mapped, bug 1) | – | no: bug 1, run 2 OOM |
| NodaTime, patched (bug 1 fixed), 14 GB cap | | 5,986 | 1:27:47 → 50:11 → 10:46 | 58,685 → 6,418 s | 87.7 → 87.5% / 87.3% | 18 / 6 | yes, with the fix |
| [Cronos](https://github.com/HangfireIO/Cronos) `1123418` | 1,877, xUnit v2 (VSTest) | 893 | 1:36 → 1:26 → 0:24 | 967 → 83 s | 91.8 → 91.7% / 87.9% | 1 / 0 | no: bug 3; 12 tzdata tests red |
| [Superpower](https://github.com/datalust/superpower) `bac1b4b` | 275, xUnit v2 (VSTest) | 795 | 19.6 → 9.5 → 7.0 s | 124 → 17 s | 84.9% / 67.3% | 0 / 0 | yes (`init --yes`) |
| [GuardClauses](https://github.com/ardalis/GuardClauses) `dfa042c` | 959, xUnit v2 (VSTest) | 96 | 8.1 → 3.6 → 5.1 s | 9 → 9 s | 92.1% / 85.4% | 0 / 0 | yes |
| [error-or](https://github.com/amantinband/error-or) `d7cdea2` | 228, xUnit v2 (VSTest) | 78 | 11.4 → 3.6 → 3.4 s | 12 → 6 s | 74.4% / 74.4% | 0 / 0 | yes |
| [MoreLINQ](https://github.com/morelinq/MoreLINQ) `d217ab1` | 2,387, NUnit (VSTest) | 1,236 | 61.3 → 26.6 → 14.9 s | 347 → 28 s | 91.1% / 82.4% | 0 / 0 | yes (`init --yes`) |
| [YamlDotNet](https://github.com/aaubry/YamlDotNet) `4f7e6e3` | 2,013, xUnit v2 (VSTest) | 4,317 | 3:44 → 2:14 → 0:45 | 2,113 → 308 s | 82.0 → 81.2% / 68.3% | 26 / 4 | yes (needs its git submodule) |
| [Parlot](https://github.com/sebastienros/parlot) `2b61074`, stock | 12,774, xUnit v3 (in-proc) | 13,641 | 19:10 → 8:29 → 3:51 | 12,296 → 1,812 s | 80.0% / 43.9% (mis-mapped, bug 1) | 8 / 0 | no: bug 1; plain build first |
| Parlot, patched (bug 1 fixed), run 1 only | | 13,825 | 17:11 | 10,669 s | 79.7% / 44.1% | – | yes, with the fix |
| [Fluid](https://github.com/sebastienros/fluid) `8985280` | 5,267, xUnit v3 (in-proc) | 9,652 | 9:10 → 6:50 → 5:24 | 7,413 → 3,451 s | 79.0 → 78.7% / 57.0% | 28 / 9 | no: OOM at 14 GB; 5 test classes excluded |
| [semver](https://github.com/WalkerCodeRanger/semver) `4e10217` | – | – | – | – | – | – | no: its .NET Core suite discovers 0 tests anywhere |

Parlot's 45% NoCoverage is real: 89% of it is source-generation code (`GenerateSource`, `GenerateClimb`, …) that only
`Parlot.SourceGenerator.Tests` exercises. Fluid's 2,666 NoCoverage include its generator, whose tests are excluded.

### Against the first sweep (same commits)

| Target | Run 1 wall then → now | Run 3 wall then → now | Changed 1→2 then → now | Flag then → now |
| --- | --- | --- | --- | --- |
| Stateless | 34.5 → 29.3 s | 9.4 → 20.2 s | 0 → 0 | none |
| FluentValidation | 37.5 → 50.9 s | 13.1 → 12.9 s | 3 → 0 | `--no-await-guard` → none |
| Pidgin | 38.3 → 53.1 s | 12.6 → 12.9 s | 14 → 6 | `--host mtp` → none |
| Scriban | 4:38 → 6:01 | 1:02 → 0:57 | 27 → 8 | none |
| Markdig (#576) | 20:32 → 18:10 | 2:44 → 2:24 | 5 → 1 (run 2: 28:40 → 16:31) | none |
| NodaTime (#576) | 74:01 → 87:47 (patched) | 4:55 → 10:46 (patched) | 19 → 18 (patched) | none |

Run 1 is 30–40% slower on FluentValidation, Pidgin and Scriban, from clean replay (#568: every
warm kill's failing test re-run with no mutant active; 19–190 s of lane time per target) and, on
FluentValidation, the await guard now being on. In exchange run 1 is far more stable: the run-1 kills that
run 2 overturned are down from 44 to 14 across the four (and 5 → 1 on Markdig), and ground truth says every one of
the 14 left was a run-1 error. Run 3 is unchanged except Stateless (see *Rough edges* #9). NodaTime is slower in all three runs (run 3: 377 mutants re-run, 39 of them hangs) on a box at load 20–35
against 4–13 last time; respawning fresh workers (1,712 in run 1, 1,446 then) is most of its cost.

## Rough edges, in the order a user meets them

| # | Target | What happened | Workaround | Severity |
| --- | --- | --- | --- | --- |
| 1 | Cronos | **Run fails, 0 mutants**: `__MutantContext.g.cs(10,1): error CS8773: Feature 'file-scoped namespace' is not available in C# 9.0`. Cronos sets `<LangVersion>9.0</LangVersion>`; the injected runtime (`src/Mutato.Runtime/MutantContext.cs`, embedded as-is) has used `namespace Mutato;` since July. The message says "the target built UNMUTATED", but not why or what to do. | raise `LangVersion` to 10 | **bug**: inject a block-scoped namespace (and keep the runtime source C# 7.3-clean, or downlevel it at inject time) |
| 2 | Cronos | Red baseline on Linux: 12 `Asia/Amman` DST cases fail against 2022+ tzdata. Mutato now names the failing tests (#391 better), but its only escape hatch is `--exclude-test-class`, which would drop `CronExpressionFacts`, the main class (1,500 tests). | skip the 4 theories locally | wanted: `--exclude-test <name>` or "exclude what's red at baseline" |
| 3 | semver | Plain `dotnet test` discovers 0 tests: xunit.runner.visualstudio 2.8 has no asset for its netcoreapp3.1/net5.0 TFMs, so NuGet picks the net462 adapter. Mutato prints the adapter's `TypeLoadException` stack, "discovered 0 tests", then "worker failed to start". | none short of porting the suite | message: say "the suite discovers no tests under plain `dotnet test` either" |
| 4 | Pidgin, Superpower, YamlDotNet, MoreLINQ, Fluid, Parlot | `init` can't auto-pick; its top suggestion was right on all 6, and `--yes` takes it (#570). Benchmark and sample projects are offered as "test projects" (Superpower.Benchmarks, YamlDotNet.Samples, Parlot.Benchmarks). | `init --yes` | cosmetic |
| 5 | Markdig, Parlot | Build step reads `bin/Debug/...` (Markdig's SpecFileGen; Parlot's source generator embeds `bin/Debug/netstandard2.0/Parlot.dll`). The #571 hint names the missing file and the exact `dotnet build` to run. On Parlot it takes two rounds: the hint asks for `src/Parlot`, the rerun then asks for `src/Samples`. | a plain build of the test project | good; suggest building the test project, which covers every hardcoded path at once |
| 6 | Fluid | **OOM-killed at a 14 GB cap**, twice: once in the baseline, once 20 s into mutation. `SourceGenerationTests` peaks at 7.4 GB per process and `ForLoopUsageTests` at 4.2 GB; 8 lanes plus up to 16 cold runs of that do not fit. The slow-test note (#573) did name `ForLoopUsageTests` (57% of predicted warm time) and print the exclude flag. | `--exclude-test-class` for 5 classes | **bug-ish**: admission sizes lanes from the coverage pass, not from the worst test (#592) |
| 7 | NodaTime | **Run 2 OOM-killed at a 12 GB cap** within 4 minutes (run 1 fit; the #576 re-sweep peaked at 10.4 GB under 11 GB). Run 2 admits 206 killer-first cold runs "up to 16 at a time" next to 8 warm lanes, ~0.7 GB each. | bigger cap (the patched run 2 fit in 14 GB) | **bug-ish**: cold admission should count warm lanes' memory |
| 8 | Parlot, NodaTime | **Bug 1** (catalog from the wrong TFM). See below. | none | **bug**, silent |
| 9 | Stateless | Run 3 is no faster than run 2 (20 s; 9.4 s in the first sweep). One cold mutant hangs every run and waits out the 15 s cold hard-kill on a 2.6 s suite; a hang is reused only after three in a row. | – | minor |
| 10 | Scriban | **Bug 2** (skipped tests → under-ran kills). See below. | none | **bug**, silent |
| 11 | Superpower, Parlot | Lambdas stored in static properties (`public static TextParser<long> IntegerInt64 { get; } = input => { … }`) are routed cold as `.cctor` code: `Describe` walks out of the lambda to the property and names it `.cctor`. They run at call time, so a warm lane could judge them. Costs a full-suite cold run each (Superpower: 89 of 795 mutants) and loses coverage: 8 of 9 sampled cold survivors are in parsers **no test ever calls**, reported Survived instead of NoCoverage. 55 of Superpower's 95 survivors are such cold one-shots. | – | **bug**: route a stored lambda by its call site (`StaticInitReach` already treats a lambda that may outlive the call as warm) |
| 12 | NodaTime, Parlot, Fluid | The ETA is wrong on long runs: NodaTime said "~48m left" at 125 of 5,727 (75 minutes to go) and "<1m left" at 2,790 (24 to go); Parlot "<1m left" at 3,262 of 7,438 (5 to go). Markdig's was accurate. | – | ETA (#573) under-weights the slow tail |
| 13 | Markdig | 1,966 of 3,124 survivors (63%) are boundary flips in two generated RFC 3454 range tables (`CharHelper.IsRightToLeft/IsLeftToRight`, one `c >= 0x05D0 && c <= 0x05EA \|\| …` chain each). The #560 data-table collapse covers collection literals, not a long `\|\|` chain of constant ranges. | – | collapse a constant-range chain like a data table |
| 14 | Markdig | JSON report 247 MB, HTML 68 MB, orchestrator 4.4 GB at the end (#593, unchanged). | `--no-html` | known |
| 15 | YamlDotNet | 30 kills overturned by the next run (26 from run 1, 4 from run 2), and the later run was right on all 30: hard-kills and `SerializeConcurrently` timeouts under load 15–25. 1% of kills. | – | known shape (#320) |
| 16 | Parlot | `recheck: skipped — the coverage pass took 73s`: the first-touch check is silently off on the slow suites where it matters most. | `--recheck` | design choice; worth a louder line |
| 17 | Fluid | 221 of `TimeZoneAbbreviations.cs`'s 272 mutants read Survived; it parses tzdata once per zone into a static 64-slot cache, so a warm lane only runs the parser if no earlier test asked for that zone. All 4 sampled are false survivors (#569's shape, not caught by #579's lazy-init rule). The first-touch recheck catches some of them, but not stably: it found 51 first-touch mutants in run 1 and 38 in run 2 (the coverage pass runs tests in parallel, so which test fills the cache varies), and the 13 it dropped were run-1 kills that run 2 scored as survivors, all wrong. | – | **bug-ish**: union the first-touch set across runs in the history |
| 18 | Fluid, Parlot, NodaTime | Hang-heavy suites barely speed up on repeat: a hang is reused only after three hung runs, so Fluid run 3 still re-ran 247 hard-kills (1.7x over run 1), Parlot 84. | – | #386 |
| 19 | all | Linked-source warning (#572) fired correctly on FluentValidation and MoreLINQ (`Subject.cs`, 25 mutants). | – | fixed well |

### Bug 1: the report reads the wrong TFM's catalog

`Parlot.Tests` (net10.0) references `Samples`, which references `Parlot.SourceGenerator` (netstandard2.0),
which references `Parlot`. So the tests' build compiles `Parlot.dll` twice: net10.0 (what the tests load) and
netstandard2.0 (what the generator loads). The wrapper scopes itself with `MUTATO_ONLY=<TargetFileName>`
only, so it instruments both, and both write the one catalog per configuration,
`obj/mutato/mutants.json`. The netstandard2.0 compile finishes last. Its ids diverge from net10.0's at the
first `#if NET…` (Parlot: id 750; NodaTime: id 1966), so the report pins each verdict on whatever the
netstandard2.0 build numbered that id:

| Target | Ids in the tested build | Ids in the catalog | Same file and line |
| --- | ---: | ---: | ---: |
| Parlot (this sweep) | 13,825 | 13,641 | 581 (4%) |
| NodaTime (#576 re-sweep, clone still on disk) | 5,986 | 5,974 | 1,924 (32%) |

Example: the report shows id 6156 as `PatternLiteral.cs:38` `!predicate` → `predicate`, Survived. In the
tested build id 6156 is `ParserPrinter.cs:284` `text.Length` → `0`. The real PatternLiteral mutant (id 6259) was
killed by `FurthestFailureTests.Pattern_Which_Needs_More_Chars_Fails_At_Its_Start`.

Consequences:
- Ground truth on the stock NodaTime report says 7 of 8 sampled survivors are wrong, because it applies the
  mutants the report names, not the ones that ran (the patched run below gets 7 of 8 right).
  The #576 re-sweep's "half of NodaTime's survivors are false (#569)" and "history makes NodaTime worse" were
  measured on the same mis-mapped catalog, so they need re-measuring before #569 relies on them.
- The scoped probe I ran to chase NodaTime's "cold full suite passed" survivors (`--files FormatHelper.cs`) was
  mis-mapped too.
- FluentValidation's DI project references FluentValidation at the same TFM as the tests, so it is one
  compile and not affected. Of this sweep's 13 targets only Parlot and NodaTime compile the target twice.

Local fix (uncommitted in this worktree, 30 lines): `InstrumentationRequest.OnlyTargetFramework`
(`MUTATO_ONLY_TF`), set from the resolved target TFM; the wrapper passes through a compile of the target whose
output directory isn't that TFM, and the TFM joins the cache key. With it, NodaTime instruments only net8.0 and
its catalog holds the 5,986 ids that ran (the netstandard2.0 compile still happens, unmutated). Same commit, fresh
clone, run 1: 5,986 mutants (5,974 stock), 87.7% (87.4% stock), 1:27:47. Ground truth on a fresh sample: **7 of 8
survivors and 7 of 8 kills right**, against 1 of 8 survivors on the stock report. The one false survivor is a real
pattern-cache case (`TimePatternHelper.cs:184`, #569); the false kill is a fresh-worker hard-kill on a
`ToString` string mutant. So NodaTime's false-survivor rate is about 1 in 8 sampled, not the half the #576 re-sweep
reported.

Parlot on the patched build: 13,825 mutants (13,641 stock), 79.7% (80.0% stock), 17:11; per-file NoCoverage now
matches a hand recount (`PrecedenceParser.cs` 835, `Separated.cs` 369, `OneOf.cs` 312). Ground truth on a fresh
sample: 7 of 7 survivors and 7 of 8 kills right; the false kill is the 1,000,000-iteration loop guard on a
legitimately long test (`ShouldParsePrefixChainsLongerThanTheStack`, #440).

### Bug 2: runtime-skipped covering tests make survivors read as kills

`WorkerResult.UnderRan(n)` is `Failed == 0 && Passed < n`. Scriban's `ScriptRewriterTests` parse every test
template, exercising most of the lexer and parser, and then `Assert.Ignore` the 84 `error` cases. Those 84
tests are in every covering set they touched, can never pass, and so every mutant they cover that the other tests
don't kill is re-run, "still short", and scored Killed: "covering tests under-ran — 1119 of 1203 ran, twice".
That is 122 of Scriban's kills; 84 is the most common deficit, as are 70 and 12 (subsets). Ground truth: 7 of
the 7 that compiled really survive. The first sweep's 7 under-ran kills on Scriban were right, so the
mechanism is specific to the skip. Fix: count skipped and inconclusive results as ran, or compare against the
tests that passed in the baseline. NodaTime (10 non-passing results at baseline) re-checked 7 under-ran
survivors and none stayed short.

## Are the findings useful?

A seeded sample of 15 survivors per new target (all 7 on GuardClauses), each read against the code and the
tests and sorted the same way as in the first sweep. Parlot is classified on the mutants that really ran
(bug 1).

| Target | Sampled | Useful | Low value | Equivalent | Wrong verdict |
| --- | ---: | ---: | ---: | ---: | ---: |
| Superpower | 15 | 10 | 2 | 3 | 0 |
| Markdig | 15 | 8 | 6 | 1 | 0 |
| error-or | 15 | 6 | 8 | 1 | 0 |
| Parlot | 15 | 5 | 5 | 5 | 0 |
| YamlDotNet | 15 | 4 | 3 | 8 | 0 |
| MoreLINQ | 15 | 4 | 2 | 9 | 0 |
| Cronos | 15 | 2 | 7 | 6 | 0 |
| GuardClauses | 7 | 2 | 3 | 2 | 0 |
| **All** | **112** | **41 (37%)** | **36 (32%)** | **35 (31%)** | **0** |

The useful ones also cluster: Superpower's 10 come to about 5 missing tests, error-or's 6 to 2, Markdig's 8 to
about 4. So a developer reading a report gets one real test to write per 2–4 survivors read, and the first
handful in each report are the most valuable.

Useful examples, each a test the suite plainly lacks:
- **Superpower** `Numerics.IntegerInt64`, `NaturalUInt64`, `HexDigitsUInt64` are never called by any test
  (`IntegerInt64.Parse("-42")` → `-42L`), and the hex tests never use an uppercase `F` (`CharInfo.cs:26`
  `ch <= 'F'` → `<`; `HexDigitsUInt32.Parse("FF")` → 255).
- **Markdig** `TestRoundtrip.TestSpec` ignores its `expected` HTML and checks only that the text round-trips, so a
  trivia-parser failure that falls back to literal text survives (`LinkHelper.cs:980`, `[a](<b c>)`).
  `Urilize("Ĳsselmeer", true)` → `"ijsselmeer"`: 775 of `CharNormalizer`'s 1,268 entries are unreached.
- **error-or** Switch tests put their assertions inside the callback and only check `NotThrow()`, so removing
  `onValue(Value)` survives. `Error.Validation("A","d").Equals(Error.Validation("B","d"))` is never asserted false.
- **Cronos** reverse search: `L` with a day of week (`"0 0 L * MON"`) and an explicit day equal to the month's
  last day are untested for `GetPreviousOccurrence`; the reverse suite has 34 tests against the forward 68.
- **MoreLINQ** `FullGroupJoin` with a negative-hash key (`& 0x7FFFFFFF` → `^` survives), 4-sequence `EquiZip`.
- **YamlDotNet** anchors and aliases in `YamlDocument.Save` (round-trip tests compare only type and value);
  `WithNamingConvention` on the static builders.
- **GuardClauses** `OutOfRange` with equal bounds; `NotFound` with a custom exception on the string-key overload.

Low value and equivalent, by idiom:
- **Hash mixing** (`^` → `|`, `*397` → `/397` in `GetHashCode`): 5 of Cronos's 15, error-or's `ComposeHashCode`.
- **Error-message and label text**: Superpower's parser expectation labels, Cronos and error-or messages.
- **Unreachable-by-construction branches**: YamlDotNet's libyaml-derived emitter flags (8 of 15 equivalent),
  MoreLINQ's `Debug.Assert`s and early-return boundaries, Parlot's `ParseWithoutValue` fast-path flags.
- **Perf-only**: pooling, capacity hints (Parlot, Pidgin).
- **Generated tables** (Markdig's RTL ranges, rough edge 13): 63% of Markdig's survivors, each a real but
  near-worthless single-codepoint boundary.

Two things the operator set leaves out, checked:
- error-or's ~1,900 lines yield only 78 mutants: its logic is `if (IsSuccess) return Value; return
  onError(Errors);` repeated across overloads, and a bare boolean condition is only negated under
  `--force-conditionals`. Running with it adds 58 mutants and 1 survivor (the tests do pin both paths), and on
  Stateless 394 mutants and 30 survivors with the score unchanged (89.6 → 89.7%). The gate costs little.
- GuardClauses' 96 mutants from 1,461 lines: guard bodies are `throw` with message construction, carved out.

## Are the verdicts right? Ground truth

Each mutant applied to a clean clone, built (analyzers and warnings-as-errors off, as in mutato's own build),
and run through the real suite in a fresh process (`scripts/realworld/groundtruth.py`). 8 survivors and 8 kills
per target from run 1, seeded; every run 1→2 and 2→3 verdict change; and on Scriban 8 under-ran kills.

| Target | Survivors right | Kills right | Changes 1→2: later run right | Changes 2→3 |
| --- | ---: | ---: | ---: | ---: |
| Stateless | 8 / 8 | 8 / 8 | – | – |
| FluentValidation | 8 / 8 | 8 / 8 | – | – |
| Pidgin | 8 / 8 | 8 / 8 | 6 / 6 | – |
| Scriban | 7 / 8 | 7 / 7 (+ under-ran: **0 / 7**) | 8 / 8 | – |
| Markdig | 8 / 8 | 7 / 7 | 1 / 1 | – |
| Superpower | 7 / 7 | 8 / 8 | – | – |
| GuardClauses | 7 / 7 | 8 / 8 | – | – |
| Cronos | 8 / 8 | 8 / 8 | 1 / 1 | – |
| error-or | 8 / 8 | 8 / 8 | – | – |
| MoreLINQ | 8 / 8 | 8 / 8 | – | – |
| YamlDotNet | 8 / 8 | 8 / 8 | 26 / 26 | 4 / 4 |
| Fluid | 4 / 8 | 8 / 8 | **14 / 27** | **2 / 4** |
| Parlot, patched (bug 1 fixed) | 7 / 7 | 7 / 8 | – | – |
| NodaTime, patched (bug 1 fixed) | 7 / 8 | 7 / 8 | 13 / 17 | 2 / 2 |
| NodaTime, stock (mis-mapped: wrong mutants applied) | 1 / 8 | 8 / 8 | – | – |

- The one wrong survivor (Scriban `StringFunctions` ctor `SetValue("escape", …)`) is the same first-touch mutant
  as in the first sweep, and the report now marks it "first touch only … may not reproduce" (#567).
- Outside Fluid and NodaTime every run-to-run change went the later run's way: run 1's leftover errors are
  warm-state kills (5 of Pidgin's 6 are the MTP "Waiting 10 seconds for foreground threads" console leak, #598)
  and timeouts under load (YamlDotNet).
- Fluid's run 2 is wrong on 13 of its 27 changes, all in `TimeZoneAbbreviations.cs`: run 1 had them killed by
  first-touch cold runs, and run 2's recheck didn't flag them again (rough edge 17).
- NodaTime (patched): run 2 corrects 13 run-1 kills (fresh-worker re-decisions after a carried-over failure, and
  `MutationTimeoutException` under load) and gets 4 wrong (3 in pattern construction, #569, which killer-first
  ordering makes likelier). History is a net gain there too.

## Ground-truth harness trips (not mutato's)

- Scriban's `AotPublishProducesNoWarnings` shells out to `dotnet publish` and fails in any `dotnet test` on
  this box (MSB4216, no task host). Excluded from ground truth; mutato's in-process run passes it.
- Pidgin and error-or build with StyleCop as errors; ground truth builds with `-p:RunAnalyzers=false
  -p:TreatWarningsAsErrors=false`, as mutato's mutated compile effectively does.

## Issues filed

| Issue | What | Rough edge | Fixed by |
| --- | --- | --- | --- |
| #605 | Catalog from the wrong TFM when the tests reach the target twice (patch described there) | 8, bug 1 | #616 |
| #606 | `UnderRan` counts runtime-skipped covering tests as not run | 10, bug 2 | #617 |
| #607 | Injected runtime needs C# 10 (`LangVersion` 9 fails the run) | 1 | #618 |
| #608 | Stored lambdas in static initializers routed cold as `.cctor` | 11 | #619 |
| #609 | Memory admission ignores warm lanes and heavy test classes (extends #592) | 6, 7 | #621 |
| #610 | ETA collapses to "<1m left" with half the run to go | 12 | #622 |
| #611 | First-touch set unstable across runs; union it in history | 17 | #620 |
| #612 | Hang reused only after three hung runs | 9, 18 | #623 |
| #613 | Collapse long constant-range `\|\|` chains like data tables | 13 | #625 |
| #614 | Setup and output papercuts (zero-test suites, `init` lists benchmarks, two-round build hint, silent recheck skip) | 3, 4, 5, 16 | #624 |

All ten were fixed and merged by 2026-11-26. #621 left one gap open as #626 (fresh workers start
outside memory admission).

Comments added: #391 (`--exclude-test`, Cronos), #569 and #576 (NodaTime evidence void, re-measured), #593 (Markdig
report size unchanged), #598 (5 of Pidgin's 6 run-1 errors).

## Re-running

The sweep scripts (`series.sh`, `analyze.py`, `mkset.sh`, `gt.sh`, `gtsum.py`, `batch-*.sh`) are not in the
repo. They live on the dev box in `~/realworld/runs/sweep-1124`, beside the run logs and reports, as for the
first sweep. The ground-truth steps wrap `scripts/realworld/groundtruth.py`; copy that directory to repeat the sweep.

```bash
M=$(scripts/realworld/install-mutato.sh)                  # ~/realworld/tools/mutato-1a6e80895
R=~/realworld/runs/sweep-1124; C=~/realworld/clones/sweep-1124
job run s1124-<name> --mem 14G -E MSBUILDDISABLENODEREUSE -- $R/series.sh <name> $C/<Repo> [flags]
RUNS=$R python3 -I $R/analyze.py <name> $C/<Repo>          # per-run table and verdict changes
$R/mkset.sh <name> $C/<Repo>; $R/gt.sh <name>              # ground-truth set and run (clean clones in sweep-1124-gt)
python3 -I $R/gtsum.py <name> ...
```

Local changes to targets: Cronos `LangVersion` 9 → 10 and 4 `Asia/Amman` theories skipped; Fluid run with
`--exclude-test-class '*SourceGenerationTests,*SourceGeneratorTests,*MemberAccessorGeneratorTests,Fluid.Tests.ForLoopUsageTests,Fluid.Tests.FilterExpressionTests'`;
YamlDotNet `git submodule update --init YamlDotNet.Test/yaml-test-suite`; Markdig and Parlot a plain
`dotnet build` first. `series.sh` runs 1–3 under the shared timing lock; `batch-*.sh` are the queues used.
