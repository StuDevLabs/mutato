# Benchmark: Mutato against Stryker.NET on eleven open-source libraries (2026-12-09)

The numbers behind the landing page's benchmark chart (`web/src/components/BenchmarkChart.astro`).
Mutato `0.9.1-dev.g8d6a39c3f` (main at `8d6a39c3`) against Stryker.NET **5.2.0**, the current
release. Scriban was re-measured on 2026-12-10, with both tools, on Mutato `0.9.2-dev.gad9f63e5a`
(main at `ad9f63e5`): see [Scriban, re-measured](#scriban-re-measured). The site shows nine of
the eleven: Handlebars.Net and Stateless are left off it (2026-12-10), and their numbers stay below.
Each project was timed through Stryker.NET once, then through Mutato twice: a first run
from an empty cache, and a second run with no code changes.

**Outcome:** on the five charted projects, Mutato's first run was a median **4.5× faster** than
Stryker.NET (3.9× to 10.8×), and its second run a median **9.5× faster** (6.7× to 20×).
Stryker.NET usually tested more mutants, so per mutant tested the first run was a median **3.6×
faster**. With Handlebars.Net (4.8×, 12×) and Stateless (2.6×, 3.6×) as well, the seven-project
medians are the same: 4.5×, 9.5× and 3.6×. Stryker.NET gave no time for the other four: it stops on GuardClauses and
FluentValidation, and we stopped it on Markdig and Humanizer after hours, roughly halfway and 40%
through. Mutato failed one of them too: Humanizer's baseline stops on a 500 ms timing assertion.

## How the projects were picked

Before measuring anything, we listed well-known .NET libraries that Mutato has run before (so a
Mutato failure would not decide the list), spanning small suites where both tools are dominated by
the build to large ones. Every project on the list is reported here, including the four with no
Stryker.NET time; the site leaves off Handlebars.Net and Stateless. NodaTime was left off because a Stryker.NET run on it would take most of a day;
that omission can only flatter Stryker.NET.

## Method

- **Machine:** stu-devbox, 8 cores / 16 threads, 27 GB, Linux, shared with other sessions. Each
  timed step held the shared timing lock (`~/.cache/perf-timing.lock`), so no other timed run
  overlapped it, but other sessions' builds did: load averages at start are in each step's log.
- **Same footing:** each project pinned to one commit and cloned once per tool; restored and built
  before timing (`setup.sh`), so no step downloads packages. Wall clock is `/usr/bin/time` around
  the whole command: project analysis, build, initial test run, mutation testing and the report.
- **Defaults:** Stryker.NET with its default per-test coverage analysis and concurrency (8 on this
  box); Mutato with its default 8 lanes. Mutato's first run starts from an empty cache
  (`MUTATO_CACHE_DIR` per project and pass): no history, no precompiled images.
- **Flags each project needed:** `--target-framework`/`--tf net10.0` where the tests multi-target
  newer frameworks; Stryker.NET runs from the target's folder with `--test-project` (from the
  tests' folder it picks up a solution file, as in Stateless). Polly runs Stryker.NET with the
  `eng/stryker-config.json` its CI uses (which skips block and statement mutants) at concurrency 8,
  and both tools with Polly's CI environment (`MinVerSkip`, `SKIP_POLLY_ANALYZERS`). Humanizer's
  suite runs only on the Microsoft Testing Platform, so Stryker.NET needs `--test-runner mtp`.
- **Scriban's `TestAot`** is skipped in both tools' clones: `setup.sh` removes the AOT app's
  project file, and the test then calls `Assert.Ignore`. See [Scriban, re-measured](#scriban-re-measured).
- **Two passes:** every timed step ran twice (pass 2 after a clean rebuild, with fresh caches),
  except where noted; the published time is the median, which for two runs is their mean. Handlebars.Net's
  second Stryker.NET run was killed when the job passed 20 GB of memory, so its Stryker time is one
  run.
- **The second run** reuses Mutato's run history: it re-checks each previous kill with the test
  that killed it, and reuses survivors whose code and covering tests haven't changed. Survivor
  reuse was on by default then; it is opt-in (`--reuse`) since, so these second runs are
  `--reuse` runs. Stryker.NET's incremental mode (`--since`, `--with-baseline`) is opt-in and was
  not used.

## Results

| Project | Commit | Tool | Wall (median) | Runs | CPU | Mutants tested | Score | Speed-up |
| --- | --- | --- | ---: | --- | ---: | ---: | ---: | ---: |
| [GuardClauses](https://github.com/ardalis/GuardClauses) | `dfa042c53` | Stryker.NET | — | no time, see below | | | | |
|  |  | Mutato, run 1 | 14 s | 15 s / 13 s | 31 s | 89 | 85.4% |  |
|  |  | Mutato, run 2 | 4.3 s | 4.6 s / 4.1 s | 9 s | 89 | 85.4% |  |
| [Stateless](https://github.com/dotnet-state-machine/stateless) | `56bc787b8` | Stryker.NET | 1 m 07 s | 1 m 12 s / 1 m 02 s | 7 min | 916 | 63.5% |  |
|  |  | Mutato, run 1 | 25 s | 27 s / 24 s | 62 s | 731 | 67.4% | 2.6× |
|  |  | Mutato, run 2 | 19 s | 25 s / 12 s | 45 s | 731 | 67.4% | 3.6× |
| [MoreLINQ](https://github.com/morelinq/MoreLINQ) | `d217ab1e8` | Stryker.NET | 2 m 11 s | 2 m 25 s / 1 m 58 s | 14 min | 2,323 | 80.7% |  |
|  |  | Mutato, run 1 | 34 s | 41 s / 26 s | 95 s | 1,093 | 84.3% | 3.9× |
|  |  | Mutato, run 2 | 14 s | 17 s / 11 s | 39 s | 1,093 | 84.3% | 9.5× |
| [FluentValidation](https://github.com/FluentValidation/FluentValidation) | `5903fa658` | Stryker.NET | — | no time, see below | | | | |
|  |  | Mutato, run 1 | 49 s | 57 s / 40 s | 4 min | 2,939 | 91.3% |  |
|  |  | Mutato, run 2 | 28 s | 33 s / 24 s | 3 min | 2,939 | 91.3% |  |
| [Polly](https://github.com/App-vNext/Polly) | `289f29808` | Stryker.NET | 3 m 56 s | 4 m 08 s / 3 m 43 s | 10 min | 375 | 100.0% |  |
|  |  | Mutato, run 1 | 41 s | 42 s / 40 s | 110 s | 476 | 89.7% | 5.7× |
|  |  | Mutato, run 2 | 35 s | 33 s / 37 s | 53 s | 476 | 89.7% | 6.7× |
| [Mapster](https://github.com/MapsterMapper/Mapster) | `cbc1e5f04` | Stryker.NET | 10 m 34 s | 11 m 22 s / 9 m 47 s | 86 min | 2,151 | 64.2% |  |
|  |  | Mutato, run 1 | 2 m 27 s | 2 m 32 s / 2 m 22 s | 20 min | 1,736 | 68.6% | 4.3× |
|  |  | Mutato, run 2 | 1 m 04 s | 1 m 31 s / 37 s | 6 min | 1,736 | 68.4% | 9.9× |
| [Scriban](https://github.com/scriban/scriban) | `2c2dc6521` | Stryker.NET | 16 m 43 s | 18 m 03 s / 15 m 24 s | 136 min | 8,514 | 61.7% |  |
|  |  | Mutato, run 1 | 1 m 33 s | 1 m 34 s / 1 m 32 s | 16 min | 6,531 | 66.2% | 10.8× |
|  |  | Mutato, run 2 | 50 s | 51 s / 49 s | 6 min | 6,511 | 66.3% | 20.2× |
| [Handlebars.Net](https://github.com/Handlebars-Net/Handlebars.Net) | `11a2daa42` | Stryker.NET | 17 m 30 s | 17 m 30 s | 150 min | 3,487 | 66.7% |  |
|  |  | Mutato, run 1 | 3 m 39 s | 3 m 34 s / 3 m 43 s | 44 min | 2,633 | 70.1% | 4.8× |
|  |  | Mutato, run 2 | 1 m 30 s | 1 m 30 s / 1 m 31 s | 14 min | 2,632 | 70.0% | 11.6× |
| [YamlDotNet](https://github.com/aaubry/YamlDotNet) | `4f7e6e346` | Stryker.NET | 14 m 30 s | 14 m 30 s / 14 m 30 s | 123 min | 4,515 | 64.5% |  |
|  |  | Mutato, run 1 | 3 m 13 s | 3 m 13 s / 3 m 14 s | 31 min | 3,630 | 68.2% | 4.5× |
|  |  | Mutato, run 2 | 1 m 39 s | 1 m 38 s / 1 m 41 s | 13 min | 3,630 | 68.2% | 8.7× |
| [Markdig](https://github.com/xoofx/markdig) | `df722d0de` | Stryker.NET | — | no time, see below | | | | |
|  |  | Mutato, run 1 | 4 m 33 s | 4 m 33 s | 41 min | 7,234 | 78.4% |  |
|  |  | Mutato, run 2 | 2 m 20 s | 2 m 20 s | 16 min | 7,234 | 78.4% |  |
| [Humanizer](https://github.com/Humanizr/Humanizer) | `4574b9388` | Stryker.NET | — | no time, see below | | | | |
|  |  | Mutato, run 1 | — | no time, see below | | | | |
|  |  | Mutato, run 2 | — | no time, see below | | | | |

Score is killed / (killed + survived + no coverage), from each tool's Stryker-schema JSON.
Mutants tested is killed + survived. The two tools generate different mutants (different
operators, different carve-outs), so their counts and scores are not comparable one to one.

## Scriban, re-measured

The first Scriban numbers (Stryker.NET 18 m 26 s; Mutato `8d6a39c3` 2 m 30 s and 1 m 14 s, so 7.4× and
14.9×) ran the whole suite, including `TestAot.AotPublishProducesNoWarnings`. That test shells out
to `dotnet publish` of an AOT app inside the clone, which builds Scriban in Release, and reaches no
mutant. Parallel test runs race on that app's `obj/` folders. Each Mutato run leaves them in one
of two states. In one, every later publish fails fast and is set aside. In the other, every
publish rebuilds for longer than Mutato's 5.6 s cold-run stall guard, and 118–165 cold runs per
run 1 score Killed on an inferred verdict ([#926](https://github.com/StuDevLabs/mutato/issues/926)).
Our first runs happened to start in the good state. Re-running on main hit the bad one on both
versions. Stryker.NET's 1,263 static mutants run the whole suite too, so it pays for the publishes
as well.

So Scriban was re-measured with `TestAot` skipped in both tools (above): two passes, each after a
clean rebuild, with Mutato at `ad9f63e5`. To keep the version change apart from the dropped test,
Mutato `8d6a39c3` was also run once without `TestAot`:

| Scriban, without `TestAot` | Run 1 | Run 2 |
| --- | ---: | ---: |
| Mutato `8d6a39c3` (one pass) | 2 m 01 s (build 33 s) | 52 s |
| Mutato `ad9f63e5` (two passes) | 1 m 33 s (build 11 s) | 50 s |

Most of the gain from `8d6a39c3` to `ad9f63e5` is the faster csc-mutato rewrite (#921). Every
Scriban run without `TestAot` killed 5,325–5,326 mutants, with no stalls. The other six charted
projects were not re-run on `ad9f63e5`.

## Projects with no Stryker.NET time

- **GuardClauses:** Stryker.NET's initial test run stops ("Initial test run could not be
  completed"). Some theories build their names from `DateTime.Now`, so the tests it discovers never
  match the tests that run. Turning coverage analysis off is config-file only and would not be a
  default run.
- **FluentValidation:** a source generator (Zomp.SyncMethodGenerator) emits code that no longer
  compiles once mutated; Stryker.NET's safe mode can't roll it back and it stops.
- **Markdig:** Stryker.NET first stopped on `AssemblyVersion("..0.0")`: Markdig sets the version in
  a target after MinVer runs, and Stryker.NET's project analysis never runs that target.
  `MinVerMajor=1 MinVerMinor=6` (version only) gets it through, to 25,179 mutants (20,733 tested).
  We stopped it after 1 h 49 m at about mutant 12,500.
- **Humanizer:** with the MTP runner Stryker.NET captures coverage one test at a time; for 61,580
  tests that took 1 h 32 m, twice. The longer of two tries was about 40% through its 14,579 mutants
  after 5 h 20 m (about 33 mutants a minute); we stopped both. **Mutato has no time for it either:**
  its baseline run stops red on `SinhalaLocaleParityTests.WordsToNumber_ChargesSparseScaleScansToTheWorkBudget`,
  which asserts a sparse-scale parse takes under 500 ms. It took 671, 680 and 703 ms in three
  baseline runs, while the test passes on its own on net10.0 and net11.0, and in Stryker.NET's
  initial run. The same commit ran clean in the 2026-12-01 sweep, when Mutato still built the tests
  for net10.0; this build picks net11.0. A Mutato bug to look into, not a Humanizer one.

## Re-running it

```bash
scripts/realworld/install-mutato.sh            # prints the mutato install to pin
dotnet tool install dotnet-stryker --version 5.2.0 --tool-path ~/realworld/tools/stryker-5.2.0
export BENCH_DIR=~/realworld/stryker-bench MUTATO=<the path above>
scripts/realworld/stryker-bench/setup.sh        # clone, clean, restore, build
job run bench --mem 20G -E BENCH_DIR -E MUTATO -- env REP=1 scripts/realworld/stryker-bench/bench.sh
scripts/realworld/stryker-bench/setup.sh        # clean rebuild before the next pass
job run bench2 --mem 20G -E BENCH_DIR -E MUTATO -- env REP=2 scripts/realworld/stryker-bench/bench.sh
python3 -I scripts/realworld/stryker-bench/mkdata.py --out web/src/data/benchmarks.json --date <day>
```

`bench.sh` skips any step whose `.time` file exists, so a pass can be resumed after a failure. Runs,
logs and both tools' reports for this benchmark are in `~/realworld/stryker-bench/runs/rep{1,2}/`;
the superseded Scriban runs (with `TestAot`, and a failed Stryker.NET `--test-case-filter` try, which
breaks its initial run on Scriban's Inconclusive tests) are in `~/realworld/stryker-bench/runs-archive/`.
