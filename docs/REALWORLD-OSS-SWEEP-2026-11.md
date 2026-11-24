# OSS sweep, Nov 2026: fast and trustworthy on small suites, three engine bugs on big ones

2026-11-22/23 · mutato `e5c061df7` (main) · 16 cores, 27 GB, shared box (load 10–60 from other
sessions during the NodaTime and CsvHelper runs, so their wall times are upper bounds) ·
default flags unless stated · runs under `job` with 10–14 G caps.

**Outcome.** Seven OSS libraries mutato had never seen, run the way a new user would: `mutato init`, then
`mutato`. On small-to-medium suites it is fast (1,000–3,000 mutants in 35–40 s, 8,100 in 4 m 38 s) and
its verdicts hold up: ground truth on 85 sampled verdicts found every sampled kill right (40, including 8
timeout kills, plus 7 "under-ran" kills) and 35 of 38 survivors right. The three false survivors are all
in-process caches. About 60% of sampled survivors point at a test worth writing. Only 2 of 7 targets ran
clean with no flag or workaround, though. The rest tripped on 6 distinct rough edges, and the big suites
(CsvHelper, Markdig, NodaTime) were multi-hour or stalled because of three engine bugs, all fixed and
measured in the PR that adds this write-up:

1. NUnit's `AssemblySelectLimit` runs the whole assembly when given more than 2,000 cases. That
   produced ~23 false timeout kills on NodaTime.Text and made `--exclude-test-class` a no-op there. Fixing
   it cut NodaTime.Text from 18 m 39 s to 13 m 51 s and hard-kills from 251 to 31.
2. `{ "k", "v" }` dictionary entries aren't treated as data-table entries. Markdig's HTML entity table
   became 4,264 cold full-suite mutants (~4 h on its own). With the fix, cold mutants go from 5,642 to 59.
3. Preprocessor directives inside expression bodies. The rewrite broke `#if`/`#endif` balance, and the
   backstop reverted whole files: 926 CsvHelper mutants lost, all of `CsvWriter.cs`. With the fix, 0 are
   lost.

## Targets and results

| Target @ commit | Tests (host) | Mutants | Wall | CPU (u+s) | Score (covered / all) | Ran clean? |
| --- | --- | ---: | ---: | ---: | --- | --- |
| [Stateless](https://github.com/dotnet-state-machine/stateless) `56bc787` | 474, xUnit v2 (VSTest) | 972 | 34.5 s | 54 s | 89.6% / 67.4% | yes |
| [FluentValidation](https://github.com/FluentValidation/FluentValidation) `5903fa6` | 894, xUnit v2 (VSTest) | 3,037 | 37.5 s | 186 s | 94.4% / 91.4% | no: wrong target picked; build bails on a source generator; needs `--no-await-guard` |
| [Pidgin](https://github.com/benjamin-hodgson/Pidgin) `103dfc6` | 149, xUnit v3 mtp-v2 | 1,169 | 38.3 s | 405 s | 80.4% / 61.9% | no: red baseline (Roslyn clash); needs `--host mtp` |
| [Scriban](https://github.com/scriban/scriban) `2c2dc65` | 1,239, NUnit (VSTest) | 8,109 | 4 m 38 s | 2,288 s | 82.4% / 67.0% | yes (206 verdicts flagged unreliable in bulk) |
| [NodaTime](https://github.com/nodatime/nodatime) `6e024dd`, `NodaTime.Text` filter | 25,072, NUnit (VSTest) | 1,352 | 18 m 39 s | 12,084 s | 91.0% / 90.9% | full library stopped at 20 min (186 / 5,736 warm); scoped run OK |
| [CsvHelper](https://github.com/JoshClose/CsvHelper) `b4151b6` | 1,355, xUnit v2 (VSTest) | 5,820 of 6,746 | stopped after 30 min | | | no: 926 mutants lost to rewriter output; coverage pass 1,070 s for a 68 s suite; ~2.5 h projected |
| [Markdig](https://github.com/xoofx/markdig) `df722d0` | 7,559, NUnit (VSTest) | 18,720 | stopped | | | no: build fails (hardcoded `bin/Debug`); 5,642 cold mutants, ~4 h projected |

The score mutato prints is the covered score. The second number counts NoCoverage as survived, as
Stryker's headline does. On Stateless, Scriban and Pidgin a quarter to a third of mutants have no
covering test, and the terminal still says "nice and tight".

Plain-suite times for scale: Markdig 1 s, Scriban 1 s, FluentValidation 3 s, NodaTime 14 s,
CsvHelper 68 s.

## Rough edges, in the order a user meets them

| # | Target | What happened | Workaround | Fix |
| --- | --- | --- | --- | --- |
| 1 | FluentValidation | `init` auto-selected `FluentValidation.DependencyInjectionExtensions` as the target. The test project references it directly and the core library only transitively, so the "sole reference" rule beat the name match (`FluentValidation.Tests` → `FluentValidation`). It wrote the config without asking. | `init --project …` | Rank a name match above a sole *direct* reference, or ask when both exist. |
| 2 | CsvHelper, Markdig, Pidgin, NodaTime | Non-interactive `init` refuses an ambiguous repo. Its top suggestion was right in all four cases. | copy the suggestion | Fine as is. Perhaps `init --yes` to take the top one. |
| 3 | FluentValidation | **Whole run fails, 0 mutants.** `Zomp.SyncMethodGenerator` copies `[CreateSyncVersion]` async bodies into sync twins. The await guard's `await Guard(x)` becomes `Guard(List<…>)` there (CS1503). The backstop never sees generator output for mutated sources, so it bails the whole project. | `--no-await-guard` | **Fixed** (#564): the backstop reruns the generators over the mutated sources, and an error in a generated copy turns the await guard off in the source files that declare its type (here the 4 `[CreateSyncVersion]` files), then reverts them if that isn't enough. FluentValidation now runs without the flag: 3,037 mutants, none lost, the guard kept everywhere else. |
| 4 | Markdig | **Build fails.** A custom target runs `dotnet …/SpecFileGen/bin/$(Configuration)/…dll`, but mutato's output redirect put it in `bin/mutato-Debug`. | `dotnet build` once first | On MSB3073 naming a `bin/<Config>/` path that exists under `bin/mutato-<Config>/`, say so and suggest a plain build first. |
| 5 | Pidgin | **Baseline red.** `DocumentationTests` uses Roslyn (DocTest) and hits `MissingMethodException` in `Microsoft.CodeAnalysis` under the default xUnit v3 host. Mutato's own Roslyn wins in the default load context. | `--host mtp` | **Fixed** (#565), `ShadowedInternalsTests`: an xUnit v3 suite that ships another version of an assembly mutato carries, and uses its internals (here `Microsoft.CodeAnalysis.CSharp.Scripting` 4.12 on mutato's Roslyn 5.6), auto-selects the isolated MTP host, and the run says why. Pidgin's baseline goes green with no flag. |
| 6 | CsvHelper | **926 of 6,746 mutants lost (14%)**, including every mutant in `CsvWriter.cs`, the core writer. Expression-bodied members with `#if` inside lost directive trivia in the rewrite, and the backstop reverted the whole file. | none | **Fixed** (#561), 3 shapes, `ArrowDirectiveTests`: `#endif` before `=>` (constraint clause in `#if`), `#if` splitting the body, and `#if` between `\|\|` operands. With the fix, CsvHelper keeps 6,735 of 6,746. |
| 7 | Markdig | **5,642 cold (.cctor) mutants**, each a full-suite cold run (~4 h). The HTML entity table `new CompactPrefixTree<string> { { "Aacute", "Á" }, … }` wasn't collapsed: `IsDataEntry` has no case for an Add-style `{ k, v }` entry, the most common dictionary initializer. | none | **Fixed** (#560) (`DataTableEntryTests`). Markdig drops from 18,720 to 13,137 mutants and from 5,642 to 59 cold. |
| 8 | NodaTime, Markdig | `--exclude-test-class` didn't stop excluded NUnit tests running, and broad warm reruns ran the whole 25k-test assembly. **NUnit3TestAdapter runs the entire assembly when given more than 2,000 cases** (`AssemblySelectLimit`, default 2,000). On NodaTime.Text that meant 251 hard-kills and 589 respawns, and ~23 of the timeout kills were false (ground truth). | none | **Fixed** (#559): `AssemblySelectLimit` in mutato's runsettings. NodaTime.Text went from 18 m 39 s to 13 m 51 s and from 251 to 31 hard-kills. Of the 37 verdicts that changed, ground truth sides with the fix on 28 and with the old run on 9. |
| 9 | CsvHelper | **Coverage pass 15x the plain suite** (1,070 s against 68 s). `MutantContext.Hit` took the global lock on nearly every `Sel`: its per-thread memo is a 256-slot direct-mapped cache, and a hot parsing loop over 5,820 mutants keeps evicting itself. The inflated test costs then raised budgets: 74 tests "over the 10 s ceiling", and 104 cold full-suite runs predicted at 1,070 s against a 110 s deadline. | `--exclude-test-class *FuzzTests*` | **Fixed** (#562), in two steps. This PR: one memo slot per mutant id, so no lock after the first hit. Follow-up: the memo's own bookkeeping (thread statics, epoch check, resolver; ~35 ns a hit in the Debug build a target is instrumented in) was still most of the pass, so the VSTest host now signals each test boundary and a hit compares one int (~3 ns). CsvHelper's coverage run went from 1,135 s to 349–430 s (CPU 1,614 s to 603–662 s), the same as with `Hit` stubbed out. What's left against the 103 s serial plain suite is the instrumentation itself, not attribution. |
| 10 | CsvHelper, Markdig | **Warm phase dominated by the recursion guard.** `GuardStack()` sits at the entry of every method holding a mutant and reads `Stopwatch.GetTimestamp()` on every call. In tiny hot helpers (CsvHelper's `Portable.MatchBytes`, Markdig's bit-flag getters marked `AggressiveInlining`) that is most of the run. Markdig's 1 s suite costs ~4 s per mutant. | none | **Prototype in #563** (not in this PR): check the clock every 64th call, as `LoopStep` already does every 1,024th. Not yet measured end to end. Also worth doing: no `GuardStack` in a method that makes no calls, since it can't recurse. |
| 11 | Stateless, NodaTime, Markdig | A cold one-shot kill waits out the full cold deadline (20 s for Stateless's 2.6 s suite), so one hung cold mutant was half of Stateless's 34 s wall. NodaTime's 222 cold runs at ~100 s each with a 110 s deadline starve the warm lanes (warm made 186 of 5,736 in 19 min). Cold runs execute the *full* suite, even for a type only a few tests touch. | `--filter` | Run cold .cctor mutants against the tests that cover the type rather than the whole suite. Size the cold deadline from the measured suite time on an idle lane. |
| 12 | Scriban, Markdig | The run says "206 left in warm lanes … verdicts NOT reproducible", but no mutant in the JSON or HTML is marked. One of them is a confirmed false survivor (`StringFunctions..ctor` `SetValue("escape", …)`). | none | Tag those mutants (`statusReason`, plus a badge in the HTML), or score them separately. |
| 13 | all | Progress shows `… 186/5736 mutants (1150s …)` with no ETA. The note "N tests measured too slow" doesn't name them, and the tests that dominate warm time (CsvHelper's FuzzTests, Markdig's nesting stress test) are left for the user to find. | stack-sample a worker | Print an ETA. After the coverage pass, name the 3 tests with the largest share of the predicted warm time and suggest `--exclude-test-class`. |
| 14 | FluentValidation | The test project compiles its own copy of `Internal/ExtensionsInternal.cs` (`<Compile Include="..\FluentValidation\…">`). Its tests exercise that copy, so mutants in the file read as untested in the library. Mutato is right about the DLL, but a user reads it as a false survivor. | none | Warn when a target source file is also compiled into the test project. |
| 15 | cosmetic | "skipping TFM(s) newer than the net10 host runtime: net11.0" printed twice. Baseline progress counts tests up to 843, then reports "baseline green (894 tests)". Pidgin printed `obj/mutato/debug/Pidgin.dll` not found (lower-case config). | | |

## Are the findings useful?

I read a seeded sample of survivors on four targets (60 in all) and sorted each into **useful** (a test
someone should write), **low value** (real but not worth a test, or cosmetic), or **equivalent /
unobservable**.

| Target | Sampled | Useful | Low value | Equivalent |
| --- | ---: | ---: | ---: | ---: |
| Stateless | 14 | 10 | 3 | 1 |
| FluentValidation | 16 | 10 | 3 | 3 |
| Scriban | 16 | 11 | 2 | 3 |
| Pidgin | 14 | 7 | 5 | 2 |
| **All** | **60** | **38 (63%)** | **13 (22%)** | **9 (15%)** |

Useful examples, each a missing test the suite plainly lacks:
- **FluentValidation** `MemberNameValidatorSelector`: `propertyPath.StartsWith(memberName + ".")` →
  `StartsWith(memberName)` survives 30 tests. No test selects a property whose name prefixes another's
  (`Name` against `NameSuffix`), the classic bug this concatenation prevents.
- **FluentValidation** `RulesetValidatorSelector`: `&&` → `||` in the ruleset-applies condition survives 45
  tests.
- **Stateless** `PermitIf`: removing `EnforceNotIdentityTransition(destinationState)` survives 59 tests.
  No test checks that `PermitIf(trigger, sameState)` throws.
- **Scriban** `ScriptObject` indexer: removing `this.AssertNotReadOnly()` survives 313 tests, so a
  read-only object is writable through the indexer without any test noticing. Liquid's `append` and
  `split` builtins can be unregistered unnoticed.
- **Pidgin** `PooledList.Insert`'s bounds check and `SourcePosDelta.Equals` (`&&` → `||`) are both
  untested.

Low value is mostly two idioms:
- **Exception and error-message text.** String mutants in a `throw new …("…")` that the carve-outs don't
  reach (concatenated or `string.Format` messages), plus Pidgin's parser labels.
- **Fluent `return this` → `null`.** 17 of Stateless's 76 survivors and 22 of FluentValidation's 164. Each
  is real (no test chains after that overload) but they come in clusters of near-duplicates. The report
  would read better grouping them.

Equivalents: `Count > 0` → `>= 0` guarding an `AddRange` or a loop; `FirstOrDefault` → `LastOrDefault`
inside `if (count <= 1)`; `^` → `|` in a `GetHashCode`; `ArrayPool.Return` removed.

## Are the verdicts right? Ground truth

Each mutant was applied to a clean clone, built, and run through the real suite in a fresh process
(`scripts/realworld/groundtruth.py`). The sample was 8 survivors and 8 kills per target (6 survivors and
8 hard-kill timeouts on NodaTime).

| Target | Kills right | Survivors right | Wrong |
| --- | ---: | ---: | --- |
| Stateless | 8 / 8 | 8 / 8 | |
| FluentValidation | 8 / 8 | 8 / 8 | (1 read wrong at source level: the linked-copy case, #14) |
| Pidgin | 8 / 8 | 7 / 8 | `if (_returnUnit == null) _returnUnit = …` flipped. The lazy static cache is already set in a warm worker. |
| Scriban | 8 / 8 (+ 7 / 7 "under-ran → Killed") | 7 / 8 | `StringFunctions` ctor `SetValue("escape", …)`, one of the 206 flagged first-touch verdicts (#12) |
| NodaTime.Text | 8 / 8 (all hard-kill timeouts) | 5 / 6 | `DurationPatternParser` bound. The pattern cache built "H:mm" before the mutant was active. |

Every false survivor is the same mechanism: state cached in the warm process from before the mutant was
active. The first-touch recheck catches a site that only *runs* once. It doesn't catch a site that runs
every time but whose effect is cached (lazy-init null checks, bounded caches like NodaTime's
`PatternCache`). NodaTime also shows the reverse: a pattern cached while one mutant was active poisons
later mutants with real assertion failures (4 false kills in the A/B below). Mutato detects a carried-over
exception, but not a carried-over value.

**NodaTime.Text A/B (stock against the AssemblySelectLimit fix).** 37 of 1,352 verdicts differ.
Ground truth sides with the fix on 28: 23 stock kills were false timeouts from whole-assembly reruns, and
5 stock survivors were false. It sides with stock on 9 (5 survivors and 4 kills, both cache pollution).
The score moves from 91.0% to 89.6%, and the new figure is the more accurate one.

## Repeat runs (2 and 3)

The same build (`e5c061df7`), flags and clones as run 1, back to back, with run history on (the
default). Run 2 reuses survivors. Run 3 also reuses kills, because the same named test has now killed
them twice. A hang is reused only after three hung runs in a row.

| Target | Wall 1 → 2 → 3 | CPU 1 → 3 | Reused in run 3 (survivors / kills) | Score 1 → 2 → 3 | Verdicts changed 1→2 / 2→3 |
| --- | --- | --- | --- | --- | --- |
| Stateless | 34.5 → 29.1 → **9.4 s** | 54 → 25 s | 66 / 617 | 89.6 → 89.6 → 89.6% | 0 / 0 |
| FluentValidation | 37.5 → 39.2 → **13.1 s** | 186 → 29 s | 153 / 2,611 | 94.4 → 94.3 → 94.3% | 3 / 0 |
| Pidgin | 38.3 → 29.4 → **12.6 s** | 405 → 69 s | 166 / 671 | 80.4 → 78.9 → 78.9% | 14 / 0 |
| Scriban | 278 → 191 → **61.5 s** | 2,288 → 415 s | 1,098 / 4,876 | 82.4 → 82.2 → 82.2% | 27 / 0 |
| NodaTime.Text | 1,119 → 910 → **723 s** | 12,084 → 6,279 s | 111 / 918 | 91.0 → 90.6 → 90.7% | 7 / 2 |

- **Run 3 is 3–4.5x faster** on the four small and medium targets. Each re-checked a sample of its reused
  verdicts (3 to 325), and every one agreed with the history.
- **NodaTime only gets 1.5x.** Of the 314 mutants run 3 still runs, 163 are hard-kills. Those are mostly
  the false timeouts from NUnit's `AssemblySelectLimit` (rough edge 8), and each still costs a timeout plus
  a worker respawn until it has hung three runs in a row. The `AssemblySelectLimit` fix should remove most
  of them.
- **Run 1 over-scored.** Run 2 re-runs every run-1 kill (kills aren't reusable yet), with the last run's
  killer first and so in a different lane mix. 51 verdicts changed, nearly all from kill to survivor.
  Ground truth on the 50 that compiled: **run 2 is right on 42, run 1 on 8.** So run 1 had about 34 false
  kills: genuine assertion failures caused by state an earlier mutant left in the warm worker, which the
  carried-over-exception check doesn't catch. Run 2 brings in about 8 errors of its own, the same
  mechanism the other way round. Runs 2 and 3 then agree with each other (2 changes, both on NodaTime).

| Target | Changed 1→2 | Run 2 right | Run 1 right |
| --- | ---: | ---: | ---: |
| FluentValidation | 3 | 3 | 0 |
| Pidgin | 14 | 13 | 1 |
| Scriban | 27 (1 didn't compile) | 22 | 4 |
| NodaTime.Text | 7 | 4 | 3 |

So history makes repeat runs both faster and *more* accurate: re-running a kill in a new lane mix acts
as a free isolation audit. A first run, on the other hand, can overstate the score by 1–2 points on
suites with leaky shared state (Pidgin 80.4% → 78.9%). That argues for re-reading warm-lane kills in a
fresh lane on run 1 too, at least the ones whose failure isn't the mutant's own code, or sampling them
the way `--audit` does.

## Code changes in this PR

| File | Change | Test | Issue |
| --- | --- | --- | --- |
| `src/Mutato.Cli/VsTestWorker.cs` | `<AssemblySelectLimit>2147483647</AssemblySelectLimit>` in the NUnit runsettings | measured: NodaTime.Text A/B + ground truth | #559 |
| `src/Mutato.CscWrapper/Support.cs` | `IsDataEntry`: `ComplexElementInitializerExpression` (`{ k, v }`) is data | `DataTableEntryTests` (red→green), Markdig 5,642 → 59 cold | #560 |
| `src/Mutato.CscWrapper/Support.cs` | `Blockable` checks the arrow clause for directives; `Schemata` leaves a site with an inner directive alone | `ArrowDirectiveTests` (3 shapes, red→green), CsvHelper 0 mutants lost | #561 |
| `src/Mutato.Runtime/MutantContext.cs` | `Hit` memo: one slot per mutant id instead of 256 direct-mapped | profiled: lock gone from CsvHelper's coverage pass | #562 (part) |

The `GuardStack` clock-pacing prototype (rough edge 10) is not in this PR, since it hasn't been measured. The patch is in #563.

`Rewriter.Tests` 239 / 239, `Cli.Tests` 639 / 639, `Engine.Tests` 130 / 130.

## Follow-up issues

| Issue | What |
| --- | --- |
| #562 | Per-hit `ResolveTest` cost in the coverage pass on byte-level loops (#9) |
| #563 | `GuardStack` clock read per call; skip the guard in leaf methods (#10) |
| #564 | Source generators that copy method bodies (Zomp.SyncMethodGenerator) against the await guard (#3) |
| #565 | Roslyn-using test suites under the default xUnit v3 host (#5) |
| #566 | Cold runs: full suite per .cctor mutant, deadline sizing, starving warm lanes (#11) |
| #567 | Per-mutant flag for unreliable first-touch verdicts (#12) |
| #568 | Run 1 over-scores: false kills from warm-lane state (*Repeat runs*) |
| #569 | False survivors from values cached before the mutant was active (*Ground truth*) |
| #570 | `init` target ranking, `init --yes` (#1, #2) |
| #571 | Build fails on custom targets that hardcode `bin/$(Configuration)` (#4) |
| #572 | Warn about linked source files compiled into the test project (#14) |
| #573 | ETA, and naming the tests that dominate warm time (#13) |
| #574 | Output papercuts (#15) |
| #575 | Headline score hides NoCoverage; group near-duplicate survivors |
| #576 | Re-sweep CsvHelper, Markdig and full NodaTime on the fixed build, runs 1–3 |
| #386, #465 | Commented with the NodaTime hard-kill and warm-state numbers |

## Re-running

```bash
M=$(scripts/realworld/install-mutato.sh)          # ~/realworld/tools/mutato-<sha>
R=~/realworld/runs/oss-eval                       # run.sh, survivors.py, to_gt.py, logs, reports
C=~/realworld/clones/oss-eval                     # clones (+ <repo>-gt for ground truth)
job run oss-<name> --mem 12G -- $R/run.sh <name> $C/<repo> [flags]
python3 -I $R/survivors.py $R/<name>.json --sample 16 --seed 3
python3 -I $R/to_gt.py $R/<name>.json $C/<repo> out.json --status Survived --sample 8
```
Flags used: FluentValidation `--no-await-guard`; Pidgin `--host mtp`; Markdig needs a plain
`dotnet build src/Markdig.Tests` first; NodaTime `--filter NodaTime.Text`; CsvHelper
`--exclude-test-class *FuzzTests*`.
