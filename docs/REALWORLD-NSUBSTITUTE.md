# Real-world run: NSubstitute (NUnit / MTP) — **streak run 2/4, TRIPPED**

> **Re-measured 2026-10-30 — see [the section at the end](#re-measured-2026-10-30).** Current main
> scores **83.7–83.9%** on the same commit, against 82.5% after the #83 fix. Every verdict that moved
> was checked against the real test suite, and none is a regression. One finding is new: with
> default settings at `-w 4`, the run cannot finish inside a 5 GB memory cap.

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — leg 2 of the rule is absent (NUnit's adapter does not
> re-enter per run) and this pairing was measured directly and found flat. It is a
> default-settings run, so it can still mis-score first-touch mutants in either direction. Both
> caveats, the exposure rule and the per-document verdict:
> [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are unaffected
> either way.**

Date: 2026-07-15. Target: **[nsubstitute/NSubstitute](https://github.com/nsubstitute/NSubstitute)**
@ `6b48630` — the friendly .NET mocking library. Full clone at `~/conductor/workspaces/NSubstitute`.
Wayfinder **#46 streak run 2/4**, dimension **NUnit-on-MTP** — mutato's **first NUnit target**.

**Outcome: the streak trips.** mutato builds, instruments, baselines green, and produces a plausible
final score (80.9%), but the run exposes a genuine engine defect: **failing NUnit tests hang
`RunTests` inside the in-process VSTest host**, so every kill degrades from a fast in-process
assertion-fail into a watchdog timeout + worker respawn (557 respawns, 180s where a comparable run
is ~10s). Per the map's rules a mutato-introduced friction event **resets the streak to 0**. The fix
needs real NUnit-adapter work and is **too big for a confident inline fix**, so it graduates to its
own ticket rather than being made this session.

## Target profile

- **Library** `src/NSubstitute/NSubstitute.csproj` → `AssemblyName = NSubstitute`, multi-targets
  **`net8.0;netstandard2.0`**, strong-named (`PublicSign` on non-Windows), `Castle.Core` 5.1.1
  (DynamicProxy). `TreatWarningsAsErrors`.
- **Tests** `tests/NSubstitute.Acceptance.Specs/NSubstitute.Acceptance.Specs.csproj` — **NUnit 4.5.1**
  + **`NUnit3TestAdapter` 6.1.0 (MTP 2.0)**, `<EnableNUnitRunner>`, `OutputType=Exe`. Multi-targets
  `net10.0;net9.0;net8.0;net462`; `global.json` has only `"test": { "runner":
  "Microsoft.Testing.Platform" }`. The `ProjectReference` to NSubstitute is unpinned (consumes the
  library's `net8.0`).
- Baseline is healthy: `dotnet run -f net8.0` → **802 total, 780 passed, 22 skipped, 0 failed,
  ~1.5s** (NUnit adapter 6.1.0 on MTP).

## What happened

1. **Clone + steering.** `--tf net8.0` (documented, streak-neutral) pins the run to the library's max
   TFM and away from the Windows-only `net462` leg. Single-pass build clean under the strict ruleset:
   `NSubstitute.Acceptance.Specs.csproj (net10.0)` + instrumented `NSubstitute.dll (net8.0)`.
2. **Host auto-selected `vstest`** — correct: NUnit is neither xUnit v3 native nor a bindable MTP
   shim (mutato's MTP host drives only `xunit.v3.mtp-v2` / `TUnit.Engine`), so NUnit routes to the
   in-process VSTest adapter (`NUnit3.TestAdapter.dll`, serial). This is mutato's first NUnit target.
3. **Baseline green (780 tests).** Instrument + coverage attribution both clean: **743 mutants**
   (734 warm, 9 cold), only 53 no-coverage.
4. **The blocker.** The warm phase ran to completion but almost every kill was a **hard-kill**:

   ```
   mutants : 743   killed 558 (timeout: 0 coop + 557 hard-kill)   survived 132   no-coverage 53
   score   : 80.9% (covered)
   workers : 11 (557 respawn),  warm 681 covered @ ~216 ms/mutant
   phases  : build 8.2s · coverage 1.6s · warm 171.0s · total 180.8s
   hard-kill tail: 557 unguarded (covering tests reported no budget baseline)
   ```

   For comparison, the MSTest run one day earlier (dotnet-debounce, same in-process VSTest host) was
   76 killed with **1** hard-kill in 8.6s. 557 hard-kills + 557 respawns is not a normal profile.

## Root cause (proven)

**A failing NUnit test hangs `NUnit3TestExecutor.RunTests` inside the in-process host — no result
callback, no return — so the kill is only caught by the outer watchdog (timeout → `Exit(87)` →
respawn).** Established by isolating a pure-logic type and instrumenting the worker:

- **Not genuine hangs.** Scoped to `NSubstitute.Core.Arguments.ArgumentFormatter` (pure string
  formatting — a `String`/`Equality` mutation there *cannot* infinite-loop): **4/4 mutants hard-kill**
  at the 3000ms watchdog, budget 1500ms, no baseline. Pure logic ruling out real infinite loops.
- **The hang is on the failure path.** Temporary `RunTests` ENTER/RETURN diagnostics showed the COVER
  call (full 802 cases, mutant inactive) **returns** with real per-test durations, but every RUN call
  (the covering subset, mutant active) **enters and never returns**, emitting **zero** `RecordResult`
  callbacks. Survivors — mutant active but all covering tests still *pass* — return fine. So the hang
  correlates exactly with a covering test **failing** under the active mutant.
- **`Duration` capture is fine** (COVER records 0.1–41.8ms per test). "No budget baseline" is a
  *downstream* symptom, not the cause: because the RUN hangs before reporting, the adaptive per-mutant
  budget falls to its 1500ms floor and the mutant is hard-killed at the watchdog.

So NUnit's adapter, running inline (`NumberOfTestWorkers=0`) against mutato's stub `IRunContext` /
`IFrameworkHandle`, **deadlocks the moment a test result is a failure/error** instead of reporting it
and continuing. Candidate mechanisms for the fix ticket to pin: NUnit's inline engine awaiting a
callback the stub context never completes on failure; a blocking result/output writer; or the
adapter's failure path expecting a richer run context than the stub provides. The MSTest and xUnit v2
adapters don't exhibit this — they report failures through `RecordResult` and return.

**Verdicts are still correct** (a hard-kill scores Killed; survivors correctly Survived — 80.9% is
believable), so this is a **robustness + performance** defect, not a scoring one. But it makes the
whole NUnit dimension degrade to timeout-per-kill + respawn, which reads as a hang/failure on a fresh
target — friction under the map's rules.

## Streak bookkeeping

- **Streak: reset to 0** (mutato-introduced friction on the NUnit-on-VSTest-host failure path). The
  clean MSTest run (dotnet-debounce, was 1/4) no longer counts toward the *consecutive* streak.
- **Fix graduates to its own ticket** — this is not a debounce-style one-liner; it needs NUnit-adapter
  failure-path investigation. The NUnit dimension keeps its slot; the fresh first-try re-attempt uses
  a **different** NUnit repo (NSubstitute is now "seen" and becomes the fix's validation target):
  backups `JasonBock/SpackleNet` (cleanest MTP-2.0 config) or `dgg/nmoneys` (verify its adapter-5.0.x
  = MTP-1.x host pin first). That re-run is **blocked on the fix**.
- Everything up to the warm-kill mechanism was clean: strict build green, baseline 780/780 green, 743
  mutants instrumented, coverage attributed — the engine's build/instrument/coverage path handled a
  strong-named DynamicProxy NUnit repo with no changes. Only the **warm-kill host path** tripped.

## The fix — skip `Cancel()` for NUnit (shipped, [#83](https://github.com/slang25/mutato/issues/83))

A stack capture of a held-open hung worker (`dotnet-stack` on the fixture below) pinned it exactly:

```
System.Threading.ManualResetEventSlim.Wait
NUnit.Framework.Api.NUnitTestAssemblyRunner.WaitForCompletion   ← main thread blocked here
...NUnit3TestExecutor.RunTests
Mutato.Cli.VsTestWorker.RunCases
—— and a second thread ——
NUnit.Engine.Runners.WorkItemTracker.WaitForCompletion
NUnit.Engine.Runners.MasterTestRunner.StopRun
```

The worker's **bail-on-first-failure** calls `ITestExecutor.Cancel()` the moment a covering test
fails (one failure = killed, so the rest are waste). For NUnit3TestAdapter **6.x** that maps to
`MasterTestRunner.StopRun`, whose `WorkItemTracker.WaitForCompletion` **deadlocks** under our serial
`NumberOfTestWorkers=0` in-process config — so `RunTests` never returns and the watchdog is the only
kill path. (Adapter 5.x, the classic-VSTest `NUnitVsTest` engine fixture, doesn't latch — which is
why the harness never caught it.)

**Fix:** `VsTestWorker.CancelRun` skips `exec.Cancel()` for the NUnit adapter
(`CancelDeadlocks` — executor namespace `NUnit.*`) and lets `RunTests` finish. The failure is already
recorded (bail is a perf optimisation, not correctness), and the poisoned woven deadline
(`ArmDeadline(1)`) makes the remaining covering tests' mutated code abort fast, so the run returns in
~test time. xUnit v2 / MSTest honour `Cancel()` without latching and still bail early — untouched.

**Impact on NSubstitute** (re-run validating the fix — does **not** count toward the streak):

| | hard-kills | respawns | wall | killed / survived | score |
|---|---|---|---|---|---|
| before | 557 | 557 | 180.8s | 558 / 132 | 80.9% |
| after | 2 | 2 | **20.0s** | 569 / 121 | **82.5%** |

The 2 remaining hard-kills are the normal genuine-slow/hang tail (dotnet-debounce had 1). **New
`tests/fixtures/NUnitMtp` fixture** (NUnit 4.6.1 + adapter 6.1.0 + `EnableNUnitRunner` — the MTP-2.0
shape NSubstitute ships, distinct from the classic-VSTest `NUnitVsTest`) + `VsTestHostTests
.NUnit_on_MTP_failing_test_is_a_fast_kill_not_a_watchdog_hang` (asserts exact verdicts **and** no
`hard-kill tail`), **revert-verified** (fails on the pre-fix engine), full harness **28/28 green**.

## Related

Same "host doesn't cleanly handle a framework's execution semantics" family as the MTP-1.x adapter
finding (EnumerableAsyncProcessor) and the MSTest MTP-shadow crash ([#77](https://github.com/slang25/mutato/issues/77));
here it's the NUnit adapter's failure path under the in-process VSTest host (E33).

## Re-measured 2026-10-30

This section re-runs the same commit (`6b48630`, `--tf net8.0`) on current main, after three changes:

- [#443](https://github.com/StuDevLabs/mutato/pull/443) credits NUnit coverage to the test that
  actually ran. It sets `CollectDataForEachTestSeparately`, so NUnit3TestAdapter delivers
  synchronous events instead of using its async event pump.
- [#442](https://github.com/StuDevLabs/mutato/pull/442) adds the Verify quirk. It does not apply
  here, because there is no Verify in the test closure.
- [#450](https://github.com/StuDevLabs/mutato/pull/450) turns the recheck pass on by default.

The July figures above are kept as they were. Everything below is a Release build of mutato at
`0f839a6`. Three other engines were rebuilt on the same box for comparison:

- the July engine (`cc9acf8`, the #83-era build that produced the "after" row above);
- main with only #443's runsettings line removed;
- main with `--no-recheck`, which isolates #450.

### Results

| engine | workers | mutants | killed | survived | no-cov | score | cold runs | wall |
|---|--:|--:|--:|--:|--:|--:|--:|--:|
| July "after #83", as recorded above | 11 | 743 | 569 | 121 | 53 | 82.5% | 9 | 20.0s |
| July engine `cc9acf8`, re-run here | 4 | 743 | 550 | 140 | 53 | 79.7% | 9 | 67.4s |
| main, defaults | 4 | — | — | — | — | — | — | **OOM-killed, 3/3** |
| **main, defaults, run 1** | **1** | **912** | **709** | **138** | **65** | **83.7%** | **18** | **117.0s** |
| **main, defaults, run 2** | **1** | **912** | **711** | **136** | **65** | **83.9%** | **18** | **127.6s** |
| main, `--no-recheck` | 4 | 912 | 710 | 137 | 65 | 83.8% | 9 | 44.8s |
| main without #443, `--no-recheck` | 4 | — | — | — | — | — | 499 | OOM-killed at 6 min |
| main without #443, `--no-recheck` | 1 | 912 | 708 | 139 | 65 | 83.6% | **567** | **1426.6s** |

Reports: [main, defaults](https://stu-devbox.mongoose-escalator.ts.net/2026-10-30-1356-nsubstitute-remeasure-main.html) ·
[July engine](https://stu-devbox.mongoose-escalator.ts.net/2026-10-30-1356-nsubstitute-remeasure-jul15-engine.html)
(tailnet only).

**Mutant count, 743 → 912.** This is the operator set growing since July: 188 sites are new and
19 are gone. The baseline is identical (780 green).

**Noise.** The two default runs differ on 2 mutants: `SubstituteFactory.cs:56` and
`ProxyIdInterceptor.cs:35`. Each is covered by about 710 tests.

### Finding: default settings cannot finish in a 5 GB cap at `-w 4`

Three default runs at `-w 4` were OOM-killed at the cap, 36–48s in, each at about mutant 755 of 829.
A per-process memory sampler on the unit pinned the culprit. It is two **cold** full-suite runs,
mutants **740 and 741**. Each one grows steadily to about 2.4 GB in 34s, against a normal cold run
of about 3s.

Both mutants are in `CastleDynamicProxyFactory.AllMethodsExceptCallRouterCallsHook
.ShouldInterceptMethod` (line 215), flipping `&&` to `||`. That makes DynamicProxy intercept
methods it must not, such as base `object` members and `ICallRouterProvider`.

- **Why they run cold.** Castle caches each proxy type, so the hook only runs the first time a type
  is proxied. That makes the mutant first-touch. #450's default-on recheck rightly reroutes the
  nine first-touch mutants to cold runs, so there are 18 cold runs here where July had 9.
- **Why memory is the problem.** A cold run has a 30s deadline and a 40s hard kill, and nothing
  bounds its memory. Cold runs go four at a time at `-w 4`. Two of these, plus four warm lanes, do
  not fit in 5 GB.

The verdict itself is right: both score Killed at `-w 1`, where the unit peaks at about 3.0 GB.

**This predates #450.** Main without #443 hits the same wall, OOM-killed at 6 minutes. It got
there through #124's cold routing of `*`-covered mutants, with `CastleDynamicProxyFactory.cs:215:20`
cold twice at once. The exposure is cold runs with no memory guard, run `--workers` at a time,
whatever routes a runaway mutant into them.

On a box without a cap the run would finish, because the hard kill fires at 40s. Under a cap it
loses the whole run. That is why the headline rows above are `-w 1`.

### What #443 changed: cost, not verdicts

With #443 removed, **558 mutants are "covered outside any test context"** (the `*` sentinel). #124
routes them all to cold full-suite runs: **1426.6s at `-w 1`, against 117–128s** with #443 at the
same `-w 1`.

The verdicts barely notice. Main without #443 differs from main on 8 of 912 mutants, and the score
moves 83.6% → 83.8%.

- Five go Survived → Killed with #443. Each gains covering tests, or loses its `*`.
- Three go Killed → Survived without recheck. Two of them, `CastleDynamicProxyFactory.cs:221` and
  `:224`, are first-touch proxy-hook mutants: the counterfactual's cold run killed them, and
  main's warm lane cannot. Main's default recheck kills `:224` again (see below).

#443 does not inflate covering sets: the mean is 109 tests per covered mutant without it and 128
with it. It puts coverage back on real tests.

### What changed since July, mutant by mutant

On sites present in both the July engine and main (`--no-recheck`, same `-w 4`), **24 go
Survived → Killed and 9 go Killed → Survived**. 21 of the 33 were `*`-covered under the July
engine. Every Killed → Survived flip, and a sample of 7 Survived → Killed, was then checked against
**ground truth**: the mutation applied by hand to a clean checkout, and the real NUnit suite run
(`dotnet run`, net10.0, 802 cases).

**Killed → Survived (9): none is a regression.**

| site | mutation | real suite | verdict |
|---|---|---|---|
| `SubstituteFactory.cs:55` | `FirstOrDefault(IsDelegate)` → `LastOrDefault` | 780/780 green | July's Kill was false |
| `SubstituteFactory.cs:56` | `FirstOrDefault(IsClass)` → `LastOrDefault` | 780/780 green | July's Kill was false |
| `CastleDynamicProxyFactory.cs:89` | remove `VerifyNoConstructorArgumentsGivenForInterface` | 780/780 green | July's Kill was false |
| `CastleDynamicProxyFactory.cs:197` | `additionalInterfaces != null` → `== null` | 780/780 green¹ | July's Kill was false (a watchdog timeout) |
| `ClearUnusedCallSpecHandler.cs:9` | remove `pendingSpecification.Clear()` | 780/780 green¹ | July's Kill was false |
| `EventSubscriptionHandler.cs:29` | `&&` → `\|\|` in the pre-filter | 780/780 green | July's Kill was false |
| `Call.cs:71` | `Length > 0` → `>= 0` | 780/780 green | July's Kill was false |
| `ArgumentMatchInfo.cs:24` | `PadRight(Length + 1)` → `- 1` | 780/780 green | July's Kill was false |
| `CastleDynamicProxyFactory.cs:224` | `!= typeof(object)` → `==` | **134 tests fail** | first-touch; main's default **Kills** it² |

¹ Built with `TreatWarningsAsErrors=false`, as mutato demotes it. The repo's own setting rejects
the mutant at compile time.

² It survives only under `--no-recheck`. Castle caches the proxy type, so the warm lane never
re-runs the hook. That is the first-touch false survivor #450's default-on recheck exists for, and
with defaults it is Killed in both runs.

So 8 of July's kills were **false kills**: the real suite cannot detect these mutants. One mechanism
is on record. `CastleDynamicProxyFactory.cs:197` is in the July log's hard-kill tail, with 511
misattributed covering tests and a 5958ms budget derived from their misattributed timings. That
is #443's "wrong timing" half. The other seven were plain failures in a July warm lane that ran
a misattributed covering set (the July engine passes `*` through as a test id that matches
nothing). Equivalent mutants cannot fail the real suite, so whatever failed was the lane, not the
code.

The doc's original argument that *"verdicts are still correct"* held for the deadlock it was about.
It did not hold for these.

**Survived → Killed (24): the sampled kills are real.** Each of the 7 sampled fails a named test
in the real suite:

| site | mutation | failing test |
|---|---|---|
| `ReceivedExtensions.cs:151` | `&&` → `\|\|` | `Throw_when_call_was_received_too_many_times_within_a_range` |
| `SubstituteExtensions.Returns.Task.cs:32` | remove `ReThrowOnNSubstituteFault` | `ShouldRethrowOriginalSubstituteException_TaskCallback` |
| `Core/Extensions.cs:87` | `!type.IsNested` → `type.IsNested` | `ShouldCorrectlyFormatNestedNonGenericTypeName` |
| `CallRouter.cs:29` | `==` → `!=` | `Clear_results` |
| `CouldNotSetReturnException.cs:27` | message → `""` | `Throw_when_blatantly_misusing_returns` |
| `IReturn.cs:48` | `Last()` → `First()` | `Return_multiple_results_from_the_same_call` |
| `Argument.cs:20` | `==` → `!=` | `Should_be_able_to_find_a_null_arg_by_type` |

These were July false survivors. Their covering sets were short of the test that kills them: for
example, `ReceivedExtensions.cs:132` had 5 covering tests under July and has 10 on main.

**One real kill that main misses, and pre-#443 main caught only by accident.**
`ClearLastCallRouterHandler.cs:15` removes `threadContext.ClearLastCallRouter()`, whose doc comment
says it exists *"to help prevent static state bleeding over into future calls"*.

- In the real suite it fails `FieldReports/StaticStateBleeding.Test_1_affected_by_test_0`. That
  test only calls `2.Returns(2)` and expects an exception. It never touches a substitute, so it
  can never cover the line. It fails only through state left behind by `Test_0`.
- **Per-test coverage selection cannot see that by design**, and Stryker.NET's per-test mode has
  the same blind spot.
- Main scores it Survived in every run, and the July engine did too. So relative to this document
  nothing changed.
- Main without #443 killed it, but only because misattribution made the mutant `*`-covered. That
  sent it to a cold full-suite run, where `Test_0` happens to run before `Test_1`.

This is the one verdict where #443 is "worse" than the engine before it. It is a known limit of
coverage-based test selection, not a #443 defect.

### Revised reading of the verdict above

The deadlock root cause, the #83 fix and the streak bookkeeping all stand. Two things change:

- The "after" score of 82.5% understated the suite in one direction and overstated it in the
  other. At least 7 false survivors and 8 false kills sat inside it.
- On today's engine the same commit reads **83.7–83.9%** over a larger mutant set, with no
  regressions found.
