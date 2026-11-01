# Real-world run: ChebyshevSharp (xunit v2 / VSTest, numerical library) — **moving off Stryker: 20x faster, but a default run over-reports kills by ~100 through a 10 s budget ceiling and a poisoned `Lazy<T>`**

> ⚠️ **Reading the kill percentage below:** mutato's default score here (82.9%) is **inflated by
> false kills**. Ground truth puts about 103 of its 126 extra kills (the ones Stryker scored
> Survived) as false. Two mechanisms cause them, and both are new to the corpus:
> 1. a **per-mutant budget ceiling below the test's own clean runtime** (`--timeout` 10 s,
>    while tests take 12–44 s);
> 2. an **exception cached by a test's `static Lazy<T>`**, which "kills" every later mutant in the
>    same warm lane.
>
> Corrected for the measured false kills, the two tools score within about a point of each other
> (mutato ≈ 76.7%, Stryker ≈ 75.6%). **Both mechanisms are fixed on this branch** (see
> [Mitigations](#mitigations-prototyped-and-measured)): ground-truth agreement goes from 16/54 to
> 50/54 and the score to 76.1%, at 34 minutes instead of 4. See
> [False kills: two mechanisms](#false-kills-two-mechanisms). **Mutant counts are unaffected.**

Date: 2026-10-31. Target: **[0xC000005/ChebyshevSharp](https://github.com/0xC000005/ChebyshevSharp)**
@ `50b3514`: multi-dimensional Chebyshev tensor interpolation (dense, spline, sliding, Tensor
Train), with finance examples built on QLNet. mutato at `8c808b1` (this branch's base), packed by
`scripts/realworld/install-mutato.sh` to `~/realworld/tools/mutato-8c808b1ea`. Stryker.NET
**5.0.0** (the project pins 4.14.1; see Pre-flight). Linux, 16 cores, 27 GB. Both tools ran at
**8-way concurrency**, each in its own `job` unit (`MemoryMax=12G`), one at a time.

**Outcome: migrates easily, runs about 20x faster, but the default run can't be trusted on this
suite.**
- `init --from-stryker` imported the config in 0.16 s with no arguments.
- One test needed a one-line fix to run under `bin/mutato/`.
- **mutato: 4 m 16 s wall, 15 CPU-min, 0.5 GB peak. Stryker: 1 h 32 m wall, 693 CPU-min.**
- **The verdicts disagree on 131 mutants.** Ground truth on a 54-case stratified sample found
  mutato right on all 5 of Stryker's extra kills. It also found 11 real kills Stryker missed.
- **But most of mutato's extra kills are false**: 21 of 29 non-timeout kills and 17 of 20 sampled
  timeout kills. `--timeout 200` removes the timeout half. The `Lazy<T>` half stays, and
  `--audit 25` is what flags it (11 of 408 verdicts flip on execution order).

Reports (tailnet only):
[mutato, default](https://stu-devbox.mongoose-escalator.ts.net/2026-11-01-0013-chebyshevsharp-mutato-default.html) ·
[mutato, `--timeout 200 --audit 25`](https://stu-devbox.mongoose-escalator.ts.net/2026-11-01-0013-chebyshevsharp-mutato-timeout200-audit.html) ·
[Stryker 5.0.0](https://stu-devbox.mongoose-escalator.ts.net/share/2026-11-01-0013-chebyshevsharp-stryker5.html)

## Why this target

- **It runs Stryker in CI**: `.github/workflows/mutation.yml` runs weekly and is scoped by
  `stryker-config.json` to 4 files (`TensorShape.cs`, `ExtrudeSlice.cs`, `ChebyshevTT.cs`,
  `TensorTrainKernel.cs`, about 5.6 kLOC). It is a real migration, and the job is **cancelled at
  its 45-minute timeout in 23 of its last 26 runs**. So upstream has a live reason to want
  something faster.
- **xunit v2 on VSTest** with FsCheck, 1,804 tests.
- **A slow, lopsided suite**: 2 m 20 s per run, dominated by a handful of finance "case study"
  tests that build 60–65-dimensional surrogates once per process through `static Lazy<Report>`
  fixtures (12–44 s each). No earlier corpus target had tests individually slower than mutato's
  10 s budget ceiling.

It was already on the TARGETS candidate list (`gh search code --filename stryker-config.json`).

## Pre-flight

- `dotnet build` succeeds on SDK 10.0.403. The library multi-targets `net8.0;net10.0`, and the
  tests are `net10.0` only.
- **The baseline was red on this box: 312 of 1,804 failed** with `DllNotFoundException:
  libopenblas.so`. The OpenBLAS native package needs `libgfortran.so.5`, which GitHub's Ubuntu
  image has and this box doesn't. Fixed without touching the system: `apt-get download
  libgfortran5 libquadmath0`, then extract to `~/realworld/tools/libgfortran`, then pass
  `LD_LIBRARY_PATH` to every job (`-E LD_LIBRARY_PATH`). After that: **1,804 passed, 2 m 20 s**.
  Same environment for both tools.
- **Stryker 4.14.1 (the pinned version) can't discover tests here.** Its bundled VSTest throws
  `NullReferenceException` in `ProxyDiscoveryManager.InitializeDiscovery`, then *"did not report
  any test"*. It works in upstream CI (1,790 tests found), so it's environmental. I didn't chase
  it: **Stryker 5.0.0** works, it is the current release, and 4.14.1 itself prints the upgrade
  notice. The Stryker numbers below are 5.0.0 with the repo's config unchanged, plus `-c 8`.
- The config sets no `concurrency`, `ignore-methods`, `ignore-mutations` or `since`, and the
  source has no `// Stryker disable` comments. So nothing that mutato can't import is in play.

## The migration, in the order a user meets it

### `init`: clean

`mutato init --plain --from-stryker` with no `--project`/`--tests-project` took **0.16 s**. It
picked the pair from the Stryker config's `project`/`test-projects`, imported the four `mutate`
globs, `thresholds.high` and `thresholds.break`, and listed `solution`, `reporters` and
`thresholds.low` as not imported, each with the reason. Nothing to fix.

### Trip 1 (worked around in the test): a fixture path that walks up from `bin/Debug/<tfm>`

The first run stopped at the baseline gate, which is the right behaviour:

```
! baseline NOT green: 1803 passed, 1 failed
  ChebyshevSharp.Tests.TestJsonMigrationDimOrder.Test_load_v0_9_0_fixture_backfills_identity —
  DirectoryNotFoundException : Could not find a part of the path
  '/…/ChebyshevSharp/tests/tests/ChebyshevSharp.Tests/fixtures/v0.9.0_sin3d_tt.json'.
```

The test builds `AppContext.BaseDirectory/../../../../../tests/ChebyshevSharp.Tests/fixtures/…`,
which assumes `bin/Debug/net10.0`. mutato's private output (`bin/mutato/Debug/net10.0`) is one
level deeper. GloSharp was rejected from the operator corpus for the same thing. The csproj
already copies that fixture to `<output>/fixtures/`, so the fix is one line (committed locally
as `b5b7f31` in both clones, and worth upstreaming):

```csharp
string fixturePath = Path.Combine(AppContext.BaseDirectory, "fixtures", "v0.9.0_sin3d_tt.json");
```

The escape hatch, `--shared-output`, would also have worked. It leaves mutated assemblies in the
real `bin/`, so the test fix is the better advice. **The error message could say this**: the
doubled `tests/tests` segment in the missing path is a recognisable signature.

### Trip 2 (not fixed, needs flags): the defaults don't fit a suite with 44 s tests

Nothing *fails*. The run completes and the summary looks healthy, but its verdicts are wrong in a
way the user can't see without `--audit`. See the next two sections.

## The runs

| | Stryker 5.0.0 | mutato default (run 1) | mutato default (run 2) | mutato `--recheck --timeout 200` | mutato `--timeout 200 --audit 25` |
| --- | ---: | ---: | ---: | ---: | ---: |
| mutants (report) | 6,470 | 1,659 | 1,659 | 1,659 | 1,659 |
| compile error | 177 | 0 | 0 | 0 | 0 |
| ignored (mutate filter, block-covered) | 3,851 | 0 | 0 | 0 | 0 |
| tested | 2,442 | 1,659 | 1,659 | 1,659 | 1,659 |
| killed (incl. timeout) | 1,852 (13) | 1,376 | 1,376 | 1,385 | 1,354 |
| survived | 511 | 256 | 256 | 247 | 278 |
| no coverage | 79 | 27 | 27 | 27 | 27 |
| score (killed / tested) | 75.8% | 82.9% | 82.9% | 83.5% | 81.6% |
| covered score | 78.4% | 84.3% | 84.3% | 84.9% | 83.0% |
| wall | **1 h 32 m 16 s** | **4 m 16 s** | 3 m 47 s | 7 m 00 s | 14 m 57 s |
| CPU (user+sys) | 693 min | 15.0 min | 13.6 min | 26.7 min | 92.6 min |
| peak RSS (largest process) | 0.75 GB | 0.51 GB | 0.61 GB | 0.59 GB | 0.70 GB |

Stryker's wall breaks down as follows: about 3 minutes to build and run the initial tests, about
8 minutes to create mutants and run per-test coverage, then about 76 minutes testing 2,363
mutants. mutato's default wall: build 12.6 s, coverage pass 156 s (61%, **serial** on the
in-process VSTest host), warm sweep 87 s. The coverage pass is one serial suite run, so it sets a
floor near the suite's own 2 m 20 s.

The `--timeout 200` runs are slower for a structural reason. A mutant that hits an expensive
`Lazy` factory now runs it to completion (up to 44 s) instead of being cut off at 10 s. The
audit then adds a second pass. Run 4 also recycled 18 drifting workers, against 1–9 in the
others. No other `job` unit was active, but load average was 5–6, so some contention from other
sessions can't be ruled out.

**Stryker was run once, not twice.** A second 90-minute run would only have measured Stryker's
noise, and nothing here turns on it.

## Findings compared

`compare.py` on Stryker run 1 against mutato run 1:

- **1,588 pairs, 1,148 identical** (same span and replacement), 440 same-family on the same line.
- **Identical pairs agree on 1,065 of 1,148**; all pairs agree on 1,444 of 1,588.
- **Scope**: Stryker tested 783 more mutants, mostly families mutato doesn't generate or
  collapses: `update` 298 vs 10, `string` 204 vs 57, `unary` 180 vs 29, `statement` 278 vs 115,
  `linq`, `nullcoalescing`, `block`. Stryker has 72 survivor lines where mutato tested nothing.
  mutato adds `return` (54) and `pattern` (17).
- **131 verdict disagreements**: 126 where mutato killed and Stryker didn't, 5 the other way.

### Ground truth

54 of the 131 were ground-truthed, sharded over four clean clones: every Stryker-only kill, every
non-timeout mutato-only kill, and a seeded random 20 of the 97 cooperative-timeout mutato-only
kills. Each case applied the mutant, built, and ran the **full suite** in a fresh process with a
600 s cap. That was 75 runs (family pairs get both sides applied), taking 57 minutes.

| disagreement | n | mutato right | Stryker right |
| --- | ---: | ---: | ---: |
| Stryker killed, mutato survived | 5 | **5** | 0 |
| mutato killed (non-timeout), Stryker survived | 29 | 8 | **21** |
| mutato killed (coop timeout), Stryker survived, sampled | 20 of 97 | 3 | **17** |

- **Stryker's 5 extra kills are all false.** Four come from one finite-difference test
  (`TensorTrainDerivativeTests.Test_FD_Gamma`) on the FD step-size lines `ChebyshevTT.cs:693-695`
  (e.g. `h * 1.5` → `h / 1.5`); the suite passes with each applied. The fifth is a Stryker
  `Timeout` on `ChebyshevTT.cs:2356` (`o != 0`) that runs fine.
- **11 real kills Stryker missed**, confirmed. Six are a better variant of the same family:
  for example `ChebyshevTT.cs:1274` `position < 0` → `position >= 0`, and
  `ChebyshevTT.cs:1549/1553` loop bounds `<` → `>=`. Stryker generated only `>`, which
  survives. Five are **the same mutant, which Stryker scored Survived**: for example
  `TensorTrainKernel.cs:677` `nk + 1`, `:543` `bestError / 0.9`, and `:745` `maxSweeps + 1`.
  Those lines run inside the finance tests' `Lazy` factories. A plausible reason is that Stryker
  also reuses one testhost, so the factory's result is already cached when the mutant is
  switched on. That would make them the mirror image of mutato's mechanism 2 below. Not verified.
- **About 103 of mutato's 126 extra kills are false** (21 + 17/20 × 97 ≈ 103). Taking them out
  gives mutato **1,273 / 1,659 ≈ 76.7%**. Stryker, less its 5, is **1,847 / 2,442 ≈ 75.6%**.
  Neither correction covers mutants both tools killed or mutants only one tool generated.

## False kills: two mechanisms

### 1. The budget ceiling sits below the test's clean runtime

`SweepBudget.AdaptiveMs` is `clamp(4 × predicted, 1.5 s, --timeout)`, and `--timeout` defaults
to 10 s (`src/Mutato.Cli/SweepBudget.cs:136`). The coverage pass measured four tests above that:
**44.1 s, 44.1 s, 11.9 s and 11.8 s** (the `CallableBond…` and `FixedRateBond…` case studies). Any
mutant those tests cover gets a budget shorter than the *unmutated* test, so it is Killed by
`MutationTimeoutException` whatever the mutation does. The clearest case is
`TensorShape.cs:22`, `"Shape"` → `""`: an exception-message argument on a path no test takes,
reported Killed by timeout. The default run has **252 cooperative-timeout kills**, 229 of them
on one test.

`--timeout 200` removes them (252 → 5). Nothing in the default output warns that a measured test
is slower than the ceiling, though the engine knows it after the coverage pass.

### 2. A `static Lazy<T>` caches the exception and poisons the warm lane

The finance tests share an expensive fixture:

```csharp
private static readonly Lazy<CallableNaiveSurrogateDiscoveryReport> DefaultReport =
    new(() => CallableNaiveSurrogateDiscovery.RunDefault(Pricer));
```

A default `Lazy<T>` (`ExecutionAndPublication`) **caches an exception thrown by its factory and
rethrows it on every later `.Value`**. In a warm lane, the first mutant that breaks the factory
for real is killed correctly. That's for example `ChebyshevTT.cs:269` `method == "cross"` →
`!=`, which sends a 65-dimension build down the TT-ALS path, which throws `OverflowException:
TT-ALS requires materializing the full Chebyshev grid`. From then on, every mutant in that lane
whose covering set includes `Default_report_records_full_65d_tensor_infeasibility` is "killed"
by the cached exception, equivalent mutants included.

- In the `--timeout 200` run, **269 kills carry that same `TT-ALS requires materializing…`
  message**, across 38 lines of `ChebyshevTT.cs` and 230 mutants in `TensorTrainKernel.cs`. 36
  of the 37 false kills ground truth found that are still Killed there carry it.
- In the default run the same path showed up as cached `MutationTimeoutException`s: the first
  mutant to touch the 44 s factory timed out under the 10 s ceiling, and the timeout was cached.
- `FixedRateBondAccuracyRecipeSearchTests` does the same with a cached `IndexOutOfRangeException`
  (`TensorTrainKernel.cs:715-759`, a dozen equivalent mutants).

This is the CSLA first-touch class (`REALWORLD-CSLA-ISOLATION.md`) with a new carrier: here the
cached state is an *exception*, and it lives in the *test* project, not a dependency. mutato's
defences behave as follows:

| defence | what it did here |
| --- | --- |
| `--recheck` (auto) | **auto-skipped**: "the coverage pass took 156s … default runs it only under 60s" |
| `--recheck` (forced) | ran, then reported **"suite is idempotent in-process, no first-touch-only mutants — warm lanes are safe here"**. False reassurance: the unmutated suite *is* idempotent, and the poison only exists after a mutant throws inside the factory. |
| drift watch / timeout-burst recycle | recycles on slowness and timeout bursts only, not on a burst of identical exceptions across distinct mutants |
| `--audit 25` | **caught it**: 11 of 408 re-decided mutants flipped on order alone, all on the `TensorTrainKernel.cs` lines ground truth flagged |

### Run-to-run noise

The two default runs agree on **all 1,659 verdicts**. Here that is a warning, not a comfort. The
warm-lane schedule is deterministic, so the same mutant poisons the same lane both times.
Reordering (the audit pass, or the different budgets in runs 3 and 4) moves the score between
81.6% and 83.5%.

## Rough edges that are NOT mutato's

- `libgfortran.so.5` missing on the box (OpenBLAS native dependency): environmental.
- Stryker 4.14.1 can't discover tests on this box (VSTest NRE). 5.0.0 works.
- Upstream's Stryker CI job hits its 45-minute timeout in 23 of 26 runs: the 4-file scope
  produces 2,363 tested mutants against a 2-minute suite.
- Stryker's own false kills on `Test_FD_Gamma` (4) and one false `Timeout`.

## Mitigations, prototyped and measured

Both false-kill mechanisms are fixed on this branch, and **neither fix needs a flag**. Every
run below is mutato with default settings at `-w 8`, scored against the same 54 ground-truth
cases (each one is mutato's mutant applied to a clean clone, with the full suite run).

| | default today (run 1) | budget fix + carried-exception re-decision |
| --- | ---: | ---: |
| ground-truth cases right (of 54) | 16 | **50** |
| score (killed / tested) | 82.9% | **76.1%** (Stryker 75.8%, ground-truth estimate ≈76.7%) |
| killed / survived / no coverage | 1,376 / 256 / 27 | 1,263 / 369 / 27 |
| cooperative-timeout kills | 251 | 5 |
| wall | 4 m 16 s | **33 m 46 s** (Stryker: 1 h 32 m) |
| CPU | 15 min | 249 min (Stryker: 693 min) |

Report: [mutato, mitigated](https://stu-devbox.mongoose-escalator.ts.net/2026-11-01-0350-chebyshevsharp-mutato-mitigated.html).

### Fix 1: the ceiling may trim headroom, never cut into the measured cost

`SweepBudget.AdaptiveMs` (and `InactivityMs`) now clamp at `max(--timeout, 2 × prediction)`
instead of at `--timeout`. 2× is the warm-lane contention factor #329 measured. `--timeout`
still bounds every mutant whose covering tests fit under half of it: a 3 s prediction still gets
10 s, not 12 s. A hang inside a slow test is still caught by the per-test watchdog. When the
raise applies, the run says so:

```
budget    : 4 test(s) measured too slow for the 10s --timeout ceiling (slowest 45.2s); the ceiling
            is raised to 2× their measured cost for the mutants they cover, so a slow test is not
            mistaken for a hang
```

The 252 cooperative-timeout kills drop to 5. An existing unit test pinned a second instance of
the same bug: 200 covering tests of 100 ms (20 s predicted) got a 10 s budget, so even the
unmutated covering set would have been "killed". That test now expects 40 s.

### Fix 2: a kill on a carried exception is re-decided in a fresh worker

A default `Lazy<T>` and a faulted `Task` rethrow the **same exception object** on every later
access. That is verified, and it's what makes this exact rather than heuristic.
`CarriedExceptions` hooks `AppDomain.FirstChanceException` in the worker and tags each exception
object, the first time it is thrown, with the mutant whose run threw it. When a mutant's run fails
and one of its throws is an object first thrown under a **different** mutant, the run observed a
failure that existed before it began. `RES` then carries that origin mutant's id. The orchestrator
kills the worker, spawns a fresh one, and re-decides the mutant there, where it is the first
toucher.

- It is **not a requeue**. The tail of the shared queue lands on another warm lane, which has
  likely cached the same failure.
- A false positive costs one respawn and one rerun, never a verdict: the fresh reading is the one
  that counts.
- On this run it fired **5 times**, and 3 of the 5 kills survived in the fresh worker. Without it,
  the same poison reached **269** mutants (the `--timeout 200` run). Replacing the worker at the
  first victim stops the poison spreading, so the fix costs 5 respawns, not 269 reruns.

### Measured and rejected: an execution witness

The 4 cases still wrong are kills that ground truth found and mutato and Stryker both miss. The
first idea was to make the runtime record whether the active mutant executed, and in which
covering tests. A survivor whose covering tests passed *without executing it* would then be
re-decided in a fresh worker. Prototyped (commit `1247bb1`) and measured:

- **129 survivors re-decided, 0 overturned, wall doubled to 71 minutes.**
- The reason: in all 4 cases (and the fifth case from the earlier run) **the killing test is not in the mutant's
  coverage at all**. Test A executes the mutant; test B fails, either through state A leaves
  behind, or because xunit runs classes in parallel and B captures console output that A's
  mutated verbose build writes into (`TestSplineVerboseAndDisplay.VerboseBuild`,
  `Slider_Build_Verbose_Allows_HighDimensional_Partitioned_Grid`).
- No coverage-based tool can see these, which is why Stryker misses the same ones. Some may also
  be parallel-test flakes in the ground truth itself. Removed.

### What the fixes cost

The mitigated run spends 99% of its warm phase (14,027 s of 14,123 s) in the 201 mutant runs
over 5 s. Those are the survivors and late kills covered by the 43–45 s case-study tests, which
now run to completion instead of being cut off at 10 s and scored Killed. That is the price of a
true verdict, and Stryker pays it too (it is where its 92 minutes go). The 4-minute default was
fast because it was wrong. mutato stays **2.7× faster on wall and 2.8× cheaper on CPU** than
Stryker at equal accuracy. The remaining lever is the suite's own: those few tests dominate.

## Code changes in this run

- `SweepBudget`: the ceiling floor at 2× the prediction, plus `OverCeiling()` for the run note (Fix 1).
- `CarriedExceptions` (new), `WarmHostLoop`, `WorkerProtocol` (`RES` carries the origin mutant;
  read as 0 from an older worker), `Orchestrator` (re-decision in a fresh worker, run note,
  and elapsed/budget columns in the `MUTATO_VERDICT_LOG` diagnostic) (Fix 2).
- Tests: `SweepBudgetTests` (the ceiling floor, and the corrected 200-test case),
  `WarmHostLoopTests` (a carried `Lazy` exception names its origin mutant, and a fresh exception
  with the same message does not), `WorkerProtocolTests` (round trip, and an older worker's
  4-field `RES`).
- In the target: one local commit (`b5b7f31`, both clones) resolves the v0.9.0 fixture from the
  output directory (Trip 1).

## Issues to file

1. ~~Budget ceiling below a covering test's measured baseline~~: Fix 1 on this branch.
2. ~~Lane poisoning by a cached exception~~: Fix 2. The `--recheck` line that called warm lanes
   safe now says it only covers the unmutated suite.
3. ~~Tests that walk up from `bin/<config>/<tfm>`~~: mutato's output moved to
   `bin/mutato-<config>/<tfm>`, the same depth, so Trip 1 no longer happens. A hint keyed on a
   doubled segment would have missed GloSharp, whose missing path is `…/bin/fixtures/…`. Baselines
   on unmodified checkouts: ChebyshevSharp went from 1 failed to green, GloSharp from 2 failed to
   green.
4. **Kills invisible to coverage-based selection** (test A executes the mutant, test B fails):
   shared by Stryker. No proposal yet. Worth a corpus measurement of how often a full-suite run
   kills a coverage-selected survivor.

## Re-running this baseline

```bash
R=ChebyshevSharp; O=~/realworld/runs/$R
export LD_LIBRARY_PATH=~/realworld/tools/libgfortran/usr/lib/x86_64-linux-gnu   # see Pre-flight
cd ~/realworld/clones/$R            # 50b3514 + b5b7f31 (fixture-path fix)

# Stryker 5.0.0, the repo's config
job run $R-stryker --mem 12G -E LD_LIBRARY_PATH --dir $PWD -- \
  /usr/bin/time -v ~/realworld/tools/stryker5/dotnet-stryker --config-file stryker-config.json -c 8

# mutato
M=~/realworld/tools/mutato-8c808b1ea/mutato
$M init --plain --from-stryker
job run $R-mutato --mem 12G -E LD_LIBRARY_PATH --dir $PWD -- \
  /usr/bin/time -v $M --plain --workers 8 --json $O/mutato-1.json            # default
job run $R-mutato-fit --mem 12G -E LD_LIBRARY_PATH --dir $PWD -- \
  /usr/bin/time -v $M --plain --workers 8 --timeout 200 --audit 25 --json $O/mutato-4.json

# compare + ground truth (sample in $O/gt-sample.json, sharded gt-shard{0..3}.json)
python3 -I scripts/realworld/compare.py $O/stryker-1.json $O/mutato-1.json --md $O/compare.md --json $O/disagreements.json
job run $R-gt0 --mem 6G -E LD_LIBRARY_PATH -- python3 -I $PWD/scripts/realworld/groundtruth.py $O/gt-shard0.json \
  --repo ~/realworld/clones/$R-gt \
  --build-cmd 'dotnet build tests/ChebyshevSharp.Tests/ChebyshevSharp.Tests.csproj -v q -nologo' \
  --test-cmd 'dotnet test --no-build tests/ChebyshevSharp.Tests/ChebyshevSharp.Tests.csproj' --timeout 600
```

Artifacts are in `~/realworld/runs/ChebyshevSharp/`: logs, all JSON and HTML reports,
`compare.md`, `noise-mutato.md`, `gt-sample.gt.jsonl`.
