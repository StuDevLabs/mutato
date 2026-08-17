# Real-world run: NSubstitute (NUnit / MTP) — **streak run 2/4, TRIPPED**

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
