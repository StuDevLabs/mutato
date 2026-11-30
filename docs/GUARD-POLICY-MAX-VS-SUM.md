# Budget-guard policy: max vs sum, measured on Polly.Core

**Question** (2026-07-14): the cooperative budget guard learns each test's **max**
reported magnitude during baseline and kills any single mutant-run report over
`8×max`. Why max and not **sum** (a cumulative "bucket that must not overflow")?
A max policy is blind to a mutant that multiplies the *number* of normal-sized
waits (retry-count inflation); a sum policy would see it. Is max an over-fit to
Polly.Core, the corpus the guard was designed against?

**Method.** Wired `GuardedFakeTimeProvider : FakeTimeProvider` (reporting
`CreateTimer` due-times via `MutationTesting.Report`) into all 15
`new FakeTimeProvider()` sites of Polly.Core.Tests (the minsk xunit-v3 port),
then ran the full mutation pass twice with two env-gated diagnostics added for
the experiment: `MUTATO_REPORT_LOG` (every Report call: phase, mutant, test,
magnitude) and `MUTATO_BUDGET_OBSERVE=1` (log-only guard, so streams are never
truncated by the live policy and verdicts are the no-guard ground truth), plus
`MUTATO_VERDICT_LOG` (per-mutant verdict/kind/armed-ceiling). Policies were then
replayed offline over identical streams: MAX at 8×, per-test SUM and per-run SUM
at k ∈ {2, 4, 8}.

## Corpus shape (the first finding)

394 mutants, baseline green (777 tests), score 81.2% both runs.

- **Two tests** produce essentially all reports.
  `InfiniteRetry_Delay_Does_Not_Overflow_2163` — 2 049 exponential-backoff
  retries capped at `MaxDelay = 30 s` — contributes 2 049 of the 2 050 baseline
  entries (max 30 000 ms, sum 61.34 M ms). One timeout test contributes a single
  10 000 ms report.
- 66/391 warm mutants got a non-zero armed ceiling (51 @ 240 000 from the retry
  test, 15 @ 80 000 from the timeout test); 26 produced reports in their runs.

## Results

| population (run 2) | mutants | with reports | MAX 8× fires | SUM fires (k=2/4/8) |
|---|---:|---:|---:|---:|
| hard-kill (the hang tail) | 17 | 3 | 0 | 0 / 0 / 0 |
| killed by tests | 300 | 11 | 0 | 0 / 0 / 0 |
| survived | 74 | 12 | 0 | 0 / 0 / 0 |

**Neither policy fires, ever, at any k.** Three mechanisms, each independently
sufficient:

1. **Polly defensively clamps.** Every guarded mutant's stream is
   baseline-identical: n = 2 049–2 050, max = exactly 30 000, sum within ±0.03 %.
   Even the clamp-*removal* mutant (`RetryHelper.cs:107` BlockRemoval — which
   SURVIVED) never requested more than 30 000 ms: the delay is clamped again
   elsewhere before the timer request. A production-hardened library bounds its
   own waits, so no delay-inflation mutant can push a request past any sane
   ceiling — max has nothing to catch.
2. **Retry counts don't inflate through the guard either.** The retry loop's
   iteration count is pinned by a *test-side* completion condition
   (`succeedAfter` counter), not by mutable library arithmetic — sums stay at
   baseline, so sum has nothing to catch that max misses. The scenario sum is
   for did not occur once in 394 mutants.
3. **The real hang tail is un-guardable by magnitude reports.** Of 17 hard-kill
   hangs, 14 produced *zero* reports (blocked awaits / completion-condition
   hangs in ObjectPool, HedgingExecutionContext, ScheduledTaskExecutor,
   DisposeHelper, TimeProviderExtensions…) and 3 produced one normal-sized
   report from an unrelated test. Hangs live where no guarded provider is in
   the path.

Two structural observations that survive beyond this corpus:

- **Attribution.** 17.5 % of mutant-run reports (6 150/35 100, identical both
  runs) resolve to `*` — pooled threads with no ambient test context. A per-test
  SUM policy silently loses those; a per-report MAX bound needs no attribution
  at all. Max is structurally cheaper to get right.
- **Baseline stability.** Across two runs the guarded test's baseline sum varied
  0.03 % (2 049 jitter draws average out). Sum ceilings would have been stable
  *here*, but a test with 3 jittered waits has no such averaging — sum compounds
  variance where max takes a single order statistic.

## Answer

**Max is not over-fitted to Polly.Core — it never fires on Polly.Core.** The
per-report bound was validated on the synthetic E27 harness (unclamped inflated
delay), a scenario a well-defended library prevents in its own code. Sum's
target scenario (many normal-sized waits) did not materialize either, and sum
adds two real costs (attribution, variance) for zero measured benefit. Keep the
per-report max bound; do not build a cumulative policy on this evidence.

The actionable finding is about the hang tail: it is 100 % blocked-await /
completion-condition hangs, which no magnitude policy can reach — the report
fires at a *request site*, and these hangs have none. That is precisely the
class a per-mutant **cancellation token** (`MutationTesting.CancellationToken`,
flowed into test-helper waits) addresses, which turns that design direction from
an argument into a measurement. The guard's remaining unique value is narrower
but real: it kills *before* an uncancellable wait starts, where a token can only
cancel waits that observe it.

**Caveat.** One corpus, one adapter (TimeProvider), fake-clock-heavy suite. A
target without defensive clamping (hand-rolled backoff arithmetic) is where max
would fire; a queue-depth or allocation adapter is where sum-like semantics
might earn a place. Revisit if such an adapter ever ships.

## Artifacts

- Streams/verdicts: `/tmp/mutato-exp` (run 1), `/tmp/mutato-exp2` (run 2, logs
  armed ceilings); analyzer `/tmp/mutato-exp/analyze.py`.
- Diagnostics kept in-tree (env-gated, inert by default): `MUTATO_REPORT_LOG` +
  `MUTATO_BUDGET_OBSERVE` in `Mutato.Runtime/MutantContext.cs`,
  `MUTATO_VERDICT_LOG` in `Mutato.Cli/Orchestrator.cs`. (`MUTATO_REPORT_LOG` and
  `MUTATO_BUDGET_OBSERVE` were removed in #716.)
- Guard wiring in the corpus: `~/conductor/workspaces/Polly-v1/minsk`
  (Polly.Core.Tests: `Helpers/GuardedFakeTimeProvider.cs`, 15 sites swapped,
  ProjectReference to `Mutato.Testing`).
