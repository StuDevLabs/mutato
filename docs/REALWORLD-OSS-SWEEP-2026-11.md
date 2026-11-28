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

The *Re-sweep on the fixed build* section below re-runs CsvHelper, Markdig and full NodaTime on that build: all three
now finish, and two new engine bugs showed up (#585, #592).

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
| 10 | CsvHelper, Markdig | **Warm phase dominated by the recursion guard.** `GuardStack()` sits at the entry of every method holding a mutant and reads `Stopwatch.GetTimestamp()` on every call. In tiny hot helpers (CsvHelper's `Portable.MatchBytes`, Markdig's bit-flag getters marked `AggressiveInlining`) that is most of the run. Markdig's 1 s suite costs ~4 s per mutant. | none | **Paced** (#563, `GuardStackTests`): the clock is read on every 64th call per thread, as `LoopStep` reads it every 1,024th; the stack probe still runs on every call. A Markdig suite pass with a mutant active is 15–26% faster, but whole runs are not measurably faster, so the guard does not dominate the warm phase after all. Markdig's slow first minutes are cold full-suite runs sharing the CPU (#566). Skipping the guard in methods that make no calls was not done: it gains little over pacing, and it would drop the deadline check in getters that an unguarded caller spins on. |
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
| #576 | Re-sweep CsvHelper, Markdig and full NodaTime on the fixed build, runs 1–3 (*Re-sweep on the fixed build*). Partial: CsvHelper all-tests run 3 stopped at 1,532 of 5,384 mutants, so it has no score and no run 2→3 comparison. Re-run CsvHelper (both configurations, runs 1–3) once #585 is fixed, since until then its verdicts are unreliable and an honest run takes ~5 h |
| #585 | A mutant that writes into `string.Empty` leaves a warm worker running 0 tests; under-ran kills (re-sweep) |
| #592 | No per-worker memory ceiling: an allocation-storm mutant OOM-kills a capped run (re-sweep) |
| #593 | 247 MB JSON report, 4.8 GB orchestrator spike writing it (re-sweep) |
| #594 | Killer-first ordering multiplies carried-over-exception respawns; Markdig run 2 40% slower (re-sweep) |
| #386, #465 | Commented with the NodaTime hard-kill and warm-state numbers |

## Re-sweep on the fixed build (#576)

2026-11-23 · CsvHelper and Markdig on `53e1bb76a` (#577's head), NodaTime on `4937367` (main once #577 merged: the
same engine, plus only a SkiaSharp bump for the splash image) · default flags unless stated · history on, three
runs back to back in a fresh clone · every run traced (`MUTATO_TRACE`), with an RSS sidecar sampling each process
every 2 s.

Timing conditions. Each run held the shared timing lock, and this was the only sweep work on the box (other jobs
pushed load to ~26 during NodaTime). There is one exception: CsvHelper runs 1 and 2 with `*FuzzTests*` excluded
ran before the lock rules, alongside other sweep threads' CsvHelper and NodaTime runs (load 60–196). Their wall and
CPU are upper bounds; their verdicts are unaffected.

**Outcome.** All three big suites now finish, and history pays off on two of them. Full NodaTime goes from "stopped
at 20 min, 186 of 5,736 warm" to 74 min, then 4 m 55 s on run 3. Markdig goes from "~4 h projected" to 20 min, then
2 m 44 s. NodaTime's run 3 hard-kills drop from 163 (on `NodaTime.Text` alone, stock build) to 15 on the whole
library, so the `AssemblySelectLimit` false timeouts are gone. CsvHelper finishes in about 30 minutes, but
neither that time nor its verdicts can be trusted: one mutant writes into `string.Empty` and leaves a warm worker
running zero tests, and that worker then scores most of the queue as conservative kills (#585). An honest run would
take 1.5 h with `*FuzzTests*` excluded and
~5 h without. The re-sweep turned up three more things: half of NodaTime's sampled survivors are false (pattern
caches, #569), a worker with no memory ceiling OOM-killed a capped CsvHelper run (#592), and Markdig's verdicts are
17 of 17 right.

| Target @ commit | Mutants | Wall 1 → 2 → 3 | CPU 1 → 2 → 3 | Reused in run 3 (survivors / kills / hangs) | Score 1 → 2 → 3 (covered) | Changed 1→2 / 2→3 | Peak memory |
| --- | ---: | --- | --- | --- | --- | --- | ---: |
| CsvHelper `b4151b6`, `--exclude-test-class *FuzzTests*` | 6,735 (0 lost) | 34:05* → 34:26* → 34:07 | 6,639* → 10,910* → 20,247 s | 246 / 951 / 0 | 96.0 → 94.6 → 91.9% (unreliable, #585) | 103 / 194 | 6.9 GB |
| CsvHelper `b4151b6`, all tests | 6,735 | 30:24 → 34:10 → stopped at 1:30:00 (1,532 of 5,384) | 16,688 → 20,634 s → – | 208 / 839 / 0 | 96.7 → 92.4% → – (unreliable, #585) | 277 / – | 10.4 GB |
| Markdig `df722d0` | 13,137 (59 cold) | 20:32 → 28:40 → **2:44** | 10,074 → 14,251 → 925 s | 2,955 / 8,984 / 0 | 75.3 → 75.2 → 75.2% | 5 / 2 | 7.4 GB |
| NodaTime `6e024dd`, full library | 5,974 (211 cold) | 1:14:01 → 29:03 → **4:55** | 52,450 → 17,294 → 2,519 s | 672 / 4,929 / 0 | 87.9 → 87.6 → 87.7% | 19 / 5 | 10.4 GB |

\* loaded box (see above).

CsvHelper's run times are not its real cost either. In every run one warm worker is poisoned (#585, below) and then
scores most of the queue in ~3 ms per mutant: 10,506 of run 1's 11,691 warm readings on the full suite. Full run 3's
poisoned worker happened to be recycled after 177 readings, so it paid the honest cost: real readings at 25 s each,
0.33 mutants/s, ~4.5–5 h projected. I stopped it at my 90-minute limit, so this configuration has no run 3 score
and no run 2→3 comparison. Completing it is left until #585 is fixed, because until then its verdicts are unreliable. With `*FuzzTests*` excluded, real readings
average 5.4 s, about 1.5 h a run.

### What changed against the first sweep

- **NodaTime, full library: done in 74 min.** Run 1 is still cold-bound: 222 cold full-suite runs at ~84 s each
  against a 110 s deadline keep the warm lanes at 0.3 mutants/s for the first 20 minutes, then warm runs at
  1.6/s (#566). Run 2 halves it. Run 3 reuses 5,601 verdicts and runs 336 mutants. Hard-kills go 28 → 18 → 15
  (`NodaTime.Text` alone on the stock build: 251, and 163 in run 3). Ground truth on 8 sampled run-1 hard-kills:
  7 are real (6 fail, 1 hangs) and 1 survives. The `AssemblySelectLimit` false timeouts are gone.
- **Markdig: done in 20 min.** The `{ k, v }` fix leaves 59 cold mutants. The warm phase, which crawled at
  ~0.6 mutants/s in the first 15 minutes (70 cold full-suite runs share the CPU), then runs the long tail of cheap
  mutants at tens per second. Run 3 reuses 11,939 verdicts, 7.5x faster than run 1. **Run 2 is 40% slower than run 1** (#594):
  it re-runs every kill with last run's killer first, and one mutant that breaks `EmojiMapping`'s static initializer
  leaves a cached `TypeInitializationException` that the next mutant trips over. That cost 2,159 fresh-worker
  re-decisions (510 in run 1), and 2,144 of them confirmed the kill.
- **CsvHelper: 0 mutants lost** (926 on the stock build). Its coverage pass is still the long pole, though. A/B on
  an idle box with the timing lock held, coverage pass only (`--baseline-only`):

  | Build | `*FuzzTests*` excluded | All tests |
  | --- | ---: | ---: |
  | plain `dotnet test` | 24.8 s | 27.2 s |
  | stock `e5c061df7` | 771 s (CPU 2,086 s) | 942 s (CPU 2,206 s) |
  | fixed `53e1bb76a` | 502 s (CPU 1,199 s) | 636 s (CPU 1,318 s) |

  The `Hit` memo fix cuts it by a third (CPU by 43%), but it is still 20–23x the suite. The remainder is
  per-hit attribution on byte-level loops (#562). The cold phase pays the same price. Its 104 cold .cctor runs
  are predicted at the coverage pass's ~500–1,000 s, against a 110 s deadline, so 83, 72 and 68 of them (runs 1–3)
  were hard-killed at the deadline. Ground truth on 8 of them: all 8 really are kills, but none of them was
  observed failing, and a cold mutant that survives would be hard-killed and scored Killed just the same (#566).

### Two new engine bugs, found by the re-sweep

1. **A mutant that writes into `string.Empty` poisons a warm worker for the rest of the run (#585).**
   `Utf8String.cs` allocates a string and fills it through `Unsafe.Add(ref MemoryMarshal.GetReference(...))`.
   The `""` mutants of that allocation (`FastAllocateString(...) => new('\0', length)` → `""`, and
   `var s = FastAllocateString(null, len)` → `""`) make it write into the process-wide interned empty string. The
   mutant itself is killed, but from then on the in-process adapter in that worker runs **zero tests** for every
   mutant, in ~3 ms each. One poisoned worker drains most of the queue: 6,698 of run 2's 7,001 warm readings. Each
   reading is "covering tests under-ran — 0 of N ran, twice" and scored Killed, the conservative verdict. The re-check
   runs in the same worker, and a zero-test run counts as completed, so the drift watch never recycles the worker.
   Under-ran kills: 4,791 → 4,411 → 3,304 across the three runs (each run is poisoned at a different point). Since
   an under-ran kill has no named killer, it is never reused, which is why CsvHelper's run 3 is no faster. CPU
   rises run over run as fewer readings take the 3 ms path. Ground truth on 29 sampled under-ran kills: **23 real,
   6 survivors** (1 more didn't compile). At ~20% wrong, roughly 1,000 of run 1's 6,248 kills are false, and
   CsvHelper's real covered score is nearer 80% than the 96% printed.
2. **No per-worker memory ceiling (#592).** CsvHelper's run 3 was OOM-killed at a 5G job cap and again at 8G, both
   times at ~4,300 of 5,206 mutants. The sidecar on a 12G rerun shows one warm worker going **0.5 → 4.4 GB in 4 s** on
   mutant 664 (`CsvReader.Dynamic.cs:122`, `Length - pos < length` → `>=`, so nearly every call allocates a fresh
   block). It grows at ~1 GB/s until the 7–10 s hang budget kills the worker. The verdict is right; the cost is that
   a run's peak memory is set by its worst mutant. Its twin in `TakeOffsets` (mutant 673) has never really run,
   because every run so far scored it on the worker poisoned by #585.

Smaller: Markdig's JSON report is 247 MB (6.7 M `coveredBy` ids, ~510 per mutant), and writing it takes the
orchestrator from 1.1 GB to 4.8 GB in the last 6 s, the run's peak (#593). NodaTime's 10.4 GB peak is 12 warm
workers at ~740 MB each (a 25,000-test suite), within an 11G cap.

### Ground truth

Same method as above (`groundtruth.py`: apply to a clean clone, build, run the real suite in a fresh process; a hang
is a kill). "Changes" are mutants whose verdict differs between consecutive runs; every one was run on Markdig and
NodaTime, and 32 of 102 on CsvHelper (all 17 with a named killer, 15 of the 85 under-ran).

| Target | Sampled survivors right | Sampled kills right | Changes 1→2: later run right / earlier right | Changes 2→3: later / earlier |
| --- | ---: | ---: | ---: | ---: |
| CsvHelper (FuzzTests excluded) | 7 / 8 | 23 / 29 under-ran kills, 8 / 8 cold hard-kills | 26 / 6 | not run |
| Markdig | 10 / 10 | | 5 / 0 | 2 / 0 |
| NodaTime | **4 / 8** | 7 / 8 hard-kills | **5 / 14** | 4 / 1 |

- **CsvHelper.** All 14 sampled run-1 under-ran kills that run 2 observed as survivors really survive, and so does
  the one change the other way (a run-2 under-ran kill), so #585 is the main source of change between runs. Of the
  16 named-test kills that turned into survivors in run 2, 12 really survive (state left in the warm worker, as in
  the first sweep, #568) and 4 don't. The one survivor that run 2 killed by name really survives. The false survivor in the
  sample is `CsvReader.Source.cs:418` (`head.Length > 6 || …`).
- **Markdig: every verdict checked is right.** Run 1's 5 changed kills were all false: each failed on a
  `NullReferenceException`, most likely state an earlier mutant left in the worker, and run 2 got them right. Run 3's 2 changes are survivors that
  run 2 reused, re-checked in a fresh worker and found killed, and the kills are right. So the rotating re-check
  of reused verdicts catches stale survivors.
- **NodaTime: history makes it worse.** All 19 run 1→2 changes are kill → survivor, and run 2 is wrong on 14. Nearly
  all are in pattern construction (`TimePatternHelper`, `DatePatternHelper`, `SteppedPatternBuilder`, the
  pattern parsers), as are 3 of the 4 false survivors in the sample. NodaTime caches built patterns, so a mutant in
  pattern construction never runs if an earlier mutant's tests already built that pattern in the worker. Run 2's
  killer-first order makes that likelier than run 1's coverage order did. That's #569 at about half of sampled
  survivors here (~8% in the first sweep), and it's order-dependent: run 3 flips 4 of them back to kills (3 rightly), and one more kill to a
  survivor (rightly).

So the first sweep's "history makes repeat runs more accurate" holds on Markdig and on CsvHelper's named-test
kills, but not on NodaTime, where a warm-lane survivor in cached pattern code can't be trusted in any run.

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

The re-sweep's scripts and outputs are in `~/realworld/runs/issue-576`: `series-locked.sh` (runs 1–3 under the timing
lock, traced), `series-rss.sh` (the same with the RSS sidecar), `analyze.py <name> <clone> [--flips out.json]` (the
per-run table and the changes between runs, in `groundtruth.py`'s shape), and `cov-ab.sh` (the coverage-pass A/B).
