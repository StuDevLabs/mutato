# Real-world run: fennecs (xunit v2 / VSTest, ECS library) — **moving off Stryker: 2.3x faster wall, 3x less CPU, and a suite that leaks a finite resource into warm lanes**

> ℹ️ **Reading the kill percentage below:** it is **inflated by false kills**, measured here at
> roughly 9 of the 14 kills Stryker disputed and 1 in a random sample of 30 that it didn't. The
> cause is new to the corpus: the suite leaks a **finite, process-wide resource** (fennecs' 255
> World tags) on every pass. One `dotnet test` process never runs out, but a warm lane that reruns
> the suite for hundreds of mutants does. See
> [False kills: the World-tag registry runs dry](#false-kills-the-world-tag-registry-runs-dry).
> Two identical runs also disagree on **13 of 1,152 verdicts**. **Mutant counts are unaffected.**
> The general exposure rule is in [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md).

Date: 2026-10-30. Target: **[outfox/fennecs](https://github.com/outfox/fennecs)** @ `09863c4`,
"the tiny ECS that could": an archetype-based entity-component system for .NET game engines
(Godot, Stride, MonoGame). 477★, pushed weekly. mutato at `078a900` plus this run's fixes, packed
from source and installed to a private tool path. Stryker.NET **5.0.0** (the current release).
Linux, 16 cores, both tools at the 12-way concurrency fennecs' own config asks for, each in its own
`systemd-run` unit with `MemoryMax=14G`. Runs were sequential, never overlapping.

**Outcome: migrated.** `mutato init` found and imported the Stryker config only after a fix, and the
first run then failed the build until a second fix. After that both tools scored the library within
half a point of each other. **mutato: 88.0% in 174s wall, 23 CPU-min, 4.4 GB peak. Stryker: 87.5% in
398s wall, 72 CPU-min, 14 GB peak** (at the unit's cap). Three bugs were fixed inline. One new
false-kill mechanism and three migration gaps are written up below for filing.

Reports (tailnet only):
[mutato](https://stu-devbox.mongoose-escalator.ts.net/2026-10-30-1700-fennecs-mutato.html) ·
[Stryker 5.0.0](https://stu-devbox.mongoose-escalator.ts.net/share/2026-10-30-1700-fennecs-stryker5.html)

## Why this target

- **Fresh dimension: a project that already has a Stryker config.** fennecs ships
  `src/stryker-config.json` with thresholds, `ignore-methods`, a solution build and
  `perTest` coverage. It also carries `// Stryker disable all` regions in the source. That makes it
  a real migration, not a greenfield run.
- **xunit v2 on VSTest** (`xunit 2.9.3` + `xunit.runner.visualstudio`), so mutato's fallback
  in-process VSTest host gets exercised. No earlier corpus run covered xunit v2 at this size.
- **4,295 tests in about 5 s**, over about 20 kLOC of library. That is cheap enough to run both
  tools in full and to ground-truth disputed mutants by hand.
- Heavy use of **process-wide static state**: a 256-slot World registry, static object pools
  (`MaskPool`, `PooledList<T>.Recycled`, `JobPool`) and a static type-id registry. Warm lanes are
  sensitive to exactly this.

How it was found: `gh search code --filename stryker-config.json`, then filtered against the
targets already in `docs/REALWORLD-*.md` and for activity and size.

## Pre-flight

`dotnet build` + `dotnet test` on the clean clone: **4,295 passed, 0 failed, about 7 s**. Both
`global.json` files pin SDK `10.0.100` with `rollForward: latestFeature` and resolve to the
installed `10.0.403`. The library builds with `TreatWarningsAsErrors`.

**fennecs' own Stryker config does not run under Stryker 5.** It sets `thresholds.low: 75` under
`break: 80`, and Stryker rejects it at startup: *"Threshold low must be more than or equal to
threshold break."* No CI job runs Stryker (`xUnit.yml` only builds and tests), so nothing
upstream notices. The Stryker baseline below was run with `-b 75` and is otherwise the config as
written. **Not a mutato problem.** mutato has no `low`, so the same thresholds import cleanly.

## The migration, in the order a user meets it

### Trip 1 (fixed): `init` doesn't see a Stryker config kept beside the solution

From the repo root, `mutato init` correctly refused to guess between the library and the Godot
demo, and printed the right pair first. Re-run with that pair, it wrote a config **with no import
and no mention of Stryker**. fennecs keeps the config in `src/`, next to `fennecs.slnx`. `init`
only looked in its own directory and in the test project's (`src/fennecs.tests/`), the two places
Stryker reads by default. A config that sits *between* those two folders was silently missed.

**Fix:** `StrykerImport.FindAbove(testsDir, root)` walks from the test project's folder up to
(not including) init's root. `InitCommand` uses it after the root lookup. Test:
`InitCommandTests.A_stryker_config_beside_the_solution_above_the_test_project_is_found` (red before
the fix).

### Trip 2 (fixed): `"configuration": "Debug|AnyCPU"` breaks the build

With the import working, the config carried `"configuration": "Debug|AnyCPU"` verbatim, and the
first run died in the build:

```
CSC : error CS2001: Source file '.../obj/mutato/DebugAnyCPU/net10.0/fennecs.GeneratedMSBuildEditorConfig.editorconfig' could not be found.
```

`Config|Platform` is *solution* configuration syntax. Stryker builds the solution and splits the
value itself (its log: `dotnet build fennecs.slnx -c Debug --property:Platform="Any CPU"`). mutato
builds the project pair and passed the whole string as `-c`. The failed run also leaves
`obj/mutato/Debug|AnyCPU/` and `obj/mutato/DebugAnyCPU/` behind.

**Fix:** the import splits on `|` and keeps the configuration. AnyCPU (in either spelling) is the
default and is dropped silently. Any other platform is listed under *not imported* as
`configuration (platform)` rather than lost. Test:
`StrykerImportTests.A_configuration_platform_suffix_is_split_off` (3 rows).

### Trip 3 (fixed): `"target-framework": "NET10.0"` reads as a missing TFM

The imported `"tf": "NET10.0"` produced:

```
! target has no NET10.0 build; instrumenting its nearest TFM net10.0 (target TFMs: net10.0)
```

The run was still correct, but by luck: `TfmPolicy.Resolve` compared TFMs case-sensitively, and its
version regex didn't parse the upper-case spelling. So the request fell through to the "newest
modern TFM" branch. On a target that also builds `net11.0`, that branch would have instrumented
the **wrong** TFM.

**Fix:** a case-insensitive exact match that answers in the target's own spelling (the one its
obj/bin paths use), and a case-insensitive version parse. Tests: two new
`TfmPolicyTests.Explicit_tf_clamps_to_what_the_target_really_builds` rows. The
`net8.0;net10.0;net11.0` + `NET10.0` row is the one that fails without the fix (it returned
`net11.0`).

### Fixed along the way: the Stryker JSON always said 80 / 60

`mutato --json` wrote `"thresholds": {"high": 80, "low": 60}` whatever the run's thresholds were,
so a Stryker viewer coloured fennecs' 88% against the wrong bands. `ReportSchema.BuildReport` now
takes the configured `thresholds.high` and `break` (as the schema's `low`). Unset, it keeps 80 / 60,
and `low` is clamped never to exceed `high`. Tests: `ReportThresholdsTests` (2). Run 2 writes
`{"high":90,"low":80}`.

### What the import leaves behind, and what that costs on this repo

After the fixes, init imports `workers 12`, `configuration Debug`, `tf`, `thresholds.high 90` and
`thresholds.break 80`, and lists the remaining 22 keys as not imported. Three of those change what
gets scored:

| Stryker scoping | fennecs uses it for | mutato |
| --- | --- | --- |
| `ignore-methods` | `*Debug.Assert`, `*Exception.ctor`, `ThrowWildcard`, `fennecs.*.Throw*` | **no equivalent**. Listed as not imported. *(Since #466: imported as-is into mutato's own `ignore-methods`.)* |
| `// Stryker disable all : …` / `// Stryker restore all` | object-pool prefill loops in `JobPool`, `PooledList`, `MaskPool` ("a tuning optimization, not behavior") | **ignored**. The comments are not read. *(Since #466: still not read, but `init` points at each one. All three wrap a whole static constructor, so it suggests `[ExcludeFromCodeCoverage(Justification = "…")]` there.)* |
| `ignore-mutations` | (empty here) | no equivalent |

Of mutato's 33 survivor lines that Stryker didn't share, **29 come from these two gaps**:

- 19 lines of `Debug.Assert` removals. mutato kept these on purpose at the time (`CarveOuts.cs`,
  roadmap F2). **That policy has since been reversed** (see Code changes): asserts and `ThrowIf*`
  guards are now carved whole, which removes these 19 lines and the 24 always-killed condition
  mutants inside the same asserts. The runs below predate the change.
- 4 lines in the disabled prefill loops.
- 6 lines of exception-message and `ThrowWildcard` arguments (`*Exception.ctor`, `ThrowWildcard`).

So a migrating user sees about 29 survivor lines that their Stryker setup had already triaged away.
That is the largest single source of report noise in this migration.

## The runs

| | Stryker 5.0.0 | mutato run 1 | mutato run 2 |
| --- | ---: | ---: | ---: |
| mutants created | 2,152 | 1,152 | 1,152 |
| not run: compile error | **241** | 0 | 0 |
| not run: ignored (`ignore-methods`, disable comments, "block already covered") | 533 | — | — |
| tested | 1,366 | 1,152 | 1,152 |
| killed (incl. timeout) | 1,206 (19 timeout) | 1,004 (4) | 1,003 (4) |
| survived | 160 | 137 | 138 |
| no coverage | 12 | 11 | 11 |
| **score** | **87.52%** | **88.0%** | **87.9%** |
| **wall** | **398 s** | **174 s** | **174 s** |
| CPU | 71.9 min | 23.1 min | 22.8 min |
| memory peak | 14 GB (at the cap) | 4.4 GB | 4.5 GB |

Where the wall goes:

- **Stryker:** analysis and build 9 s, initial test run with mutant generation 31 s, coverage
  capture 28 s, **mutant testing 329 s** (1,366 mutants, about 4.2/s across 12 testhosts).
- **mutato:** build and instrument 14 s, coverage plus recheck 47 s, **warm 112 s** (1,133 warm
  plus 19 cold, about 10/s across 12 lanes). The cold phase overlapped completely. 28 workers were
  recycled on rerun drift (#293), and 4 mutants were hard-killed.

Per-mutant mutato is about 2.4x faster on the same hardware at the same concurrency. CPU is about
3x lower, because there is no per-mutant process or testhost. Memory is 3x lower: Stryker's 12
VSTest testhosts reached the 14 GB cap.

**Scope differs, so the scores are not the same number.** Stryker generates about twice as many
mutants but loses 241 to compile errors ("Safe Mode" reverted whole methods, for example
`Aspect.DespawnDependencies`) and skips 390 more as "block already covered". mutato's 1,152
compile by construction. On `Aspect.cs:179` and `Query.cs:271`, mutato scored real survivors that
Stryker could only report as compile errors.

## Findings compared

| | lines with a scored mutant | survivor lines |
| --- | ---: | ---: |
| Stryker | 900 | 116 |
| mutato | 814 | 107 |
| both | 686 | **74** |

**426 mutations are textually identical in both tools** (same file, line and replacement). They
agree on **410**. The 16 disagreements were each applied to a clean checkout and run through the real
suite (`dotnet test`, Debug, fresh process):

| | ground truth agrees with Stryker | ground truth agrees with mutato |
| --- | ---: | ---: |
| mutato **Killed**, Stryker Survived (14) | **9** (mutato false kill) | 5 (Stryker false survivor) |
| mutato Survived, Stryker Killed (2) | 1 (`World.Aspects.cs:95`, mutato false survivor) | 1 (`Query.cs:271`, Stryker false kill) |

mutato's nine false kills: `Archetype.cs:153`, `:358`, `Aspect.cs:117`, `Cross.cs:460`,
`EntityPool.cs:37`, `Storage.cs:169`, `:172`, `:177` ×2. Stryker's five false survivors were real
gaps that the suite does catch, for example `Archetype.cs:134` (`&&`→`||`, killed by
`QueryBuilderTests.Any_Link_Overload_Matches_Either_Object`).

**The rest of mutato's kills.** 595 of mutato's kills have no identical Stryker mutant to check
against. A seeded random sample of 30 was run through the real suite:
**29 real kills, 1 false**. The false one is the `Debug.Assert` removal at `Key.cs:60`, which no
correct run can kill.

Rough extent: about 9 to 30 false kills out of 1,004, or **1 to 3 points of score**. The sample is
small; treat it as the order of magnitude.

The remaining survivor-line differences are scope, not verdicts:

- Stryker has 10 survivor lines that mutato doesn't mutate at all. Most are `Statement mutation`
  on `return;`, `sb.Append…` and `_tablesByType[type].Remove(…)`. Those are call removals, which
  mutato has behind `--call-removal`.
- mutato has 28 survivor lines that Stryker didn't test. Those are the `ignore-methods` and
  disable-comment gaps above, plus the compile-error recoveries.

## False kills: the World-tag registry runs dry

The nine false kills aren't stable. Scoped runs on `Storage.cs` alone gave the same mutants
different verdicts:

| `Storage.cs` scoped run | `:169 <=→<` | `:172 >→>=` | `:177 +→-` | `:177 >→>=` |
| --- | --- | --- | --- | --- |
| full run 1 (12 lanes) | Killed | Killed | Killed | Killed |
| scoped, default (12 lanes) | Killed | Killed | Survived | Survived |
| scoped, `MUTATO_NO_GUARDS=1` | Killed | Killed | Killed | Killed |
| scoped, `--workers 1` | **Survived** | **Survived** | **Survived** | **Survived** |
| ground truth | Survived | Survived | Survived | Survived |

Turning the guards off doesn't help, which rules out the loop guard (#440). One lane gets all four
right, which points at lane composition. The cause is in fennecs:

- `World.Registry.cs` holds a **static 256-slot `World?[]`** and a free-tag queue of 255. Every
  `new World()` claims a tag, and only `Dispose()` returns it (there is no finalizer).
- `ExhaustionTests.Too_Many_Concurrent_Worlds_Throws` deliberately drains all 255.
- **One unmutated pass of the suite leaks about 25 tags** (4,674 Worlds claimed, 229 free at the
  end). This was measured by logging the free count at each claim in an instrumented clone. In a
  fresh `dotnet test` process that is harmless.
- A warm lane is one process rerunning covering tests for about 90 mutants, so the leak
  accumulates. A killed mutant whose failing test throws before its `Dispose` leaks more. Once
  the queue is empty, **every test that creates a World throws "Too many concurrent Worlds"**, and
  the mutant that happens to be active is scored **Killed**.

Confirmed directly: the clone was patched to log exhaustion to a file, then the scoped `Storage.cs`
run was repeated on it. **Three warm processes ran the registry dry.** That run's second baseline
pass also failed one test (4,294 / 4,295), so recheck called the suite *not idempotent*. In both
full runs the two baseline passes stayed under 255 and recheck reported the suite as idempotent.
The drift watch's recycles (28 and 20 in the two runs) reset some lanes by accident, which is why
the damage is partial and moves between runs.

**Why the existing defences miss it.** #170's recheck catches state that differs between pass 1
and pass 2, and the first-touch reroute catches state cached once. This is neither: the state is
a **budget that drains a little on every pass**. Two passes don't empty it, but ninety do. `--audit`
would see the flips but not their cause, and nothing in the run output points at the registry.

**Suggested direction (to file, not done here):** confirm a warm kill before scoring it. Rerun the
first failing test with **no mutant active** in the same process. If it still fails, the lane is
poisoned: recycle it and re-score the mutant in a fresh process. That costs one test per kill and
covers any accumulating leak (tags, handles, ports, pool capacity), not just this one. The target
can fix its side too, by disposing Worlds in the 29 test sites that don't use `using`. That is
upstream's call.

### Run-to-run noise

Run 1 and run 2 (same tree, same flags, the only difference being this run's report and import
fixes) disagree on **13 of 1,152 verdicts (1.1%)**, while the score moves only 0.1 points. Ten of
the flips are in `Cross.cs`, mostly the default-on bare-bool ternary force
(`_directN = hasN ? (Storage<CN>)storageN : null!`). This is the same code where Stryker's
`Conditional (true)` survives every time. It is consistent with the poisoned-lane mechanism
landing on whichever mutant a dry lane happens to run.

## Rough edges that are NOT mutato's

- fennecs' Stryker config is invalid for Stryker 5 (`low 75 < break 80`). See Pre-flight.
- About 25 Worlds per suite pass are never disposed, against a process limit of 255. It is fine
  under `dotnet test`, but worth an upstream note if mutation testing is meant to be reliable.
- Stryker loses 241 mutants (11%) to compile errors, and Safe Mode reverts whole methods.

## Code changes in this run

| Change | Files | Tests |
| --- | --- | --- |
| init finds a Stryker config between the test project and the root | `StrykerImport.cs`, `InitCommand.cs` | `InitCommandTests` +1 |
| `Config\|Platform` configuration split on import | `StrykerImport.cs` | `StrykerImportTests` +3 rows |
| case-insensitive TFM match | `TfmPolicy.cs` | `TfmPolicyTests` +2 rows |
| Stryker JSON carries the run's thresholds | `ReportSchema.cs`, `Orchestrator.cs` | `ReportThresholdsTests` +2 |
| asserts and `ThrowIf*` guards get no mutant (reverses roadmap F2) | `CarveOuts.cs`, `Support.cs`, F# `RewriteCore.fs` | `CarveOutRegistryTests`, F# `CarveOutTests` +1 |

`Cli.Tests`: **325 / 325** passing.

## Issues to file

1. **Warm lanes accumulate leaked process-wide resources until tests fail: false kills that
   recheck can't see.** The evidence is the section above. Proposed fix: confirm each kill against
   the unmutated code in the same process. Related: #170, #441, #293.
2. **Stryker scoping doesn't carry over: `// Stryker disable` comments and `ignore-methods`.**
   They accounted for 29 survivor lines on this repo; 10 remain now that asserts are carved. Either read Stryker's comment syntax (or offer a
   mutato equivalent and have `init` point at it), or support a method-ignore list. Fixed by #466,
   without a mutato-specific marker. `ignore-methods` imports as-is and covers the 6 throw-helper
   and exception-message lines. `init` maps each disable region to `[ExcludeFromCodeCoverage]` on
   the static constructor it wraps, which covers the 4 prefill lines.
3. **The JSON report has no `killedBy` / `statusReason` for kills.** A disputed kill can't be
   traced to a test from the report, so diagnosing the nine false kills here took scoped re-runs
   and a patched target. Fixed by #467: every kill now carries `killedBy` (the first failing test,
   in `coveredBy`'s id space) and a `statusReason` naming the path that decided it and the failing
   test's message or the budget it overran.

## Re-running this baseline

```bash
git clone https://github.com/outfox/fennecs && cd fennecs   # @ 09863c4
mutato init --project src/fennecs/fennecs.csproj --tests-project src/fennecs.tests/fennecs.tests.csproj --from-stryker
mutato --plain --json .mutato/reports/run.json

# Stryker baseline (the shipped config needs break lowered to run at all)
cd src && dotnet-stryker -b 75 -r Html -r Json -r Progress
```

The ground-truth harness (apply one mutant to a clean clone, build, run `dotnet test`) and the
comparison scripts lived in `~/realworld/scripts/` on stu-devbox for this run.
