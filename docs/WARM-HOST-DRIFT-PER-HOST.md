# Which warm hosts drift — all four measured, and the answer is none of them

Measured 2026-08-11 for [#294](https://github.com/StuDevLabs/mutato/issues/294), on
macOS/arm64, with the harness in
[`experiments/E39_RerunDrift`](../experiments/E39_RerunDrift/README.md). Companion to
[`WARM-HOST-DRIFT.md`](WARM-HOST-DRIFT.md), which holds the original one-configuration
measurement and what it does to a score.

## The question, and the answer

[#259](https://github.com/StuDevLabs/mutato/issues/259) measured exactly one configuration —
`--host vstest` driving xunit.v2 on Giraffe — and found a warm worker getting ~0.15 s slower on
every rerun of the *same* tests. The other three hosts were unmeasured, and the expectation was
that the **pattern** of which ones drift would localise the leak: all four pointing at the
shared machinery, only `vstest` pointing at `VsTestWorker` or the adapter re-entry.

Neither. **No host drifts. One target does.**

Across 24 rerun series over 12 test suites and all four hosts, the only series that grow are
Giraffe's under `vstest` — and they reproduce there to within 1% across independent runs. Every
other pairing, including the *same host over the same framework on another target*, is flat or
mildly *decreasing* (JIT settling over the first few reps).

## The table

40 reruns of one mutant's covering tests in one warm worker, generous budgets so nothing can be
truncated. `ratio` is median(last 3) / median(first 3); `slope` is least-squares ms per rerun.

| target | suite | host | tests | rep 1 | rep 10 | rep 20 | rep 40 | ratio | slope |
|---|---|---|---:|---:|---:|---:|---:|---:|---:|
| **Giraffe** `385eeed` | xunit.v2 (F#, ASP.NET) | **vstest** | 427 | 468 ms | 1695 ms | 2526 ms | 5902 ms | **9.87×** | **+132.0** |
| **Giraffe** (repeat run) | xunit.v2 | **vstest** | 427 | 475 ms | 1684 ms | 2580 ms | 5873 ms | **9.62×** | **+133.7** |
| Giraffe, scoped to `ShortGuidTests` | xunit.v2 | vstest | 7 | 467 ms | 1669 ms | 2501 ms¹ | — | 4.32×¹ | **+125.1** |
| NSubstitute | NUnit | vstest | 780 | 25.5 ms | 17.5 ms | 17.7 ms | 18.4 ms | 0.72× | −0.06 |
| Fantomas.Core | NUnit (F#) | vstest | 2840 | 64.0 ms | 62.2 ms | 69.3 ms | —² | 1.11× | +0.11 |
| Polly.Core | xunit.v3 | xunit | 762 | 11.0 ms | 0.5 ms | 0.4 ms | 0.4 ms | 0.48× | −0.05 |
| Polly.Core | xunit.v3 | mtp | 762 | 79.0 ms | 52.2 ms | 50.8 ms | 54.4 ms | 0.95× | −0.29 |
| Alba | xunit.v3 (ASP.NET) | xunit | 663 | 13.2 ms | 0.5 ms | 0.5 ms | 0.5 ms | 0.57× | −0.05 |
| JustSaying | TUnit | mtp | 285 | 23.7 ms | 1.9 ms | 1.8 ms | 1.7 ms | 0.63× | −0.10 |
| JustSaying | TUnit | tunit-direct | 285 | 19.7 ms | 1.1 ms | 1.0 ms | 3.3 ms | 0.52× | −0.08 |
| `RerunDrift` fixture | xunit.v3 | xunit | 120 | 13.1 ms | 0.2 ms | 0.2 ms | 0.3 ms | 0.74× | −0.05 |
| `RerunDrift` fixture | xunit.v3 | mtp | 120 | 46.0 ms | 4.2 ms | 4.4 ms | 6.2 ms | 0.88× | +0.05 |
| `RerunDrift` fixture | xunit.v2 | vstest | 120 | 11.7 ms | 0.8 ms | 0.8 ms | 0.8 ms | 0.78× | −0.05 |
| `RerunDrift` fixture | NUnit | vstest | 120 | 11.1 ms | 4.3 ms | 4.3 ms | 4.4 ms | 0.95× | −0.02 |
| `RerunDrift` fixture | TUnit | mtp | 120 | 20.4 ms | 1.0 ms | 0.9 ms | 0.9 ms | 0.67× | −0.07 |
| `RerunDrift` fixture | TUnit | tunit-direct | 120 | 6.4 ms | 0.06 ms | 0.06 ms | 0.05 ms | 0.46× | −0.02 |

¹ 20 reps, so the ratio is over a shorter run — read the slope, which is the same as unscoped.
² 30 reps.

Rep 1 is uniformly the slowest rep everywhere except Giraffe: that is the host's own JIT, not
drift, and it is why the ratio is taken over medians of three rather than endpoints.

The fixture rows are the like-for-like control the ticket asked for: **one library, four suites
asserting the same things**, so `xunit` vs `mtp` vs `vstest` vs `tunit-direct` is a comparison
between hosts rather than between four codebases (see
[`gen-fixture.py`](../experiments/E39_RerunDrift/gen-fixture.py)). `mtp` spans two of the
suites and `vstest` spans two, which is what would have separated "this host accumulates" from
"this adapter accumulates" — had anything accumulated.

## What that rules out

Everything the map had queued as a candidate, except one.

- **Not the shared machinery.** `WarmHostLoop`, `WorkerPool`, the per-`RUN` bookkeeping and the
  woven-deadline plumbing are common to all 24 series. Every one that isn't Giraffe's is flat. A
  leak there would show up on every host, at whatever scale.
- **Not the `vstest` host.** It is flat on NSubstitute (780 NUnit tests), on Fantomas.Core (2840
  NUnit tests over F#) and on both fixture suites, including the xunit.v2 + `xunit.runner.visualstudio`
  pairing that drifts on Giraffe. Same host, same adapter version, no drift.
- **Not the MTP host, and not its per-`RUN` `ITestApplication`.** [#295](https://github.com/StuDevLabs/mutato/issues/295)
  flagged that mutato builds an entire new `ITestApplication` per `RUN` while MTP's own protocol
  spec declares `MultiRequestSupport: false`, and that if *that* host drifted the finding would be
  bigger than a leak. It does not drift — Polly.Core (762 tests, 40 reps) and JustSaying (285) are
  both flat. The construction is expensive but **constant**: ~51 ms per rerun on Polly against
  0.4 ms for the native xUnit host. That is a wall-clock matter, not a correctness one.
- **Not accumulating assemblies or load contexts.** `--stats` polls the worker after every rep.
  Loaded-assembly and `AssemblyLoadContext.All` counts are **pinned** in every series, Giraffe
  included: 124 assemblies / 2 ALCs at rep 1 and at rep 40, 73 / 2 in the scoped run, 58 / 2 on the
  fixture. This directly retires #295's strongest source-level lead — xunit's `AssemblyHelper`
  *is* a non-collectible `AssemblyLoadContext` constructed per adapter entry, but on the evidence
  it is not being constructed per `RUN`, or not retained.
- **Not suite size.** Giraffe scoped to its 7 pure `ShortGuid` tests drifts at +125 ms/rep against
  +133 unscoped. A 1200-test synthetic suite under the same host and framework is flat at 2.5 ms.
- **Not what the tests do.** Alba's 663 tests each spin an in-memory ASP.NET server (a 17 s
  coverage pass) and its reruns are 0.5 ms flat. The fixture's xunit.v2 suite was re-grown with
  `Microsoft.AspNetCore.TestHost` tests of Giraffe's exact shape — fresh `TestServer` per test —
  and stayed at 0.8 ms flat over 25 reps.
- **Not F#.** Fantomas.Core is F#, its test assembly is bigger than Giraffe's, and it is flat.

What is left is the pairing itself: **xunit.v2 driven through the VSTest adapter over
*Giraffe's* test assembly**. Not the host, not the adapter, not the framework, not the shape of
the tests, and not the size of the suite — each of those is exonerated by a flat series that
holds it constant.

## Two facts to hand the diagnosis

**The degradation is process-wide, not confined to the `RUN` path.** Re-running the *whole
suite* after 40 reruns costs **9.50 s** against **1.12 s** for the same `COVER` at the start of
the session — an 8.5× degradation of a code path that ran once, at the beginning, and was never
part of the loop. On every flat target the second `COVER` matches the first (Alba 16.97 s →
17.03 s; Polly 4.28 s → 4.10 s). Whatever this is, it is not a slow branch inside
`VsTestWorker.RunTests`; it is the process getting worse at everything.

**Heap grows monotonically, and only on the drifting series.** Giraffe: 75 MB at rep 1 → 308 MB
at rep 40, sawtoothing upward at roughly +5 MB per rerun of a *single* test. Fantomas holds at
~165 MB across 30 reps; the fixture oscillates in a 10 MB band. Retention plus a live set that
each collection has to walk is consistent with both observations above — it degrades everything
in the process, and it is invisible to assembly and ALC counts.

The cheapest known reproduction is now **~35 seconds**:

```bash
python3 experiments/E39_RerunDrift/drift-bench.py \
  --tests ~/conductor/workspaces/Giraffe/tests/Giraffe.Tests/bin/mutato/Debug/net10.0/Giraffe.Tests.dll \
  --host vstest --test-class Giraffe.Tests.ShortGuidTests --reps 20 --stats -v --final-cover
```

Seven tests, no ASP.NET path exercised, 0.4 s coverage pass — and +125 ms per rerun.

## The fixed cost, which is the same anomaly

`WARM-HOST-DRIFT.md` recorded, as a separate curiosity, that one rerun of *one* test costs
0.48 s on Giraffe where the whole 427-test suite costs 1.16 s, and the map listed "whether the
per-request fixed cost shares a root cause with the drift" as not yet specified. Measured across
every host, the per-`RUN` floor is a rounding error on a suite pass — except on the one target
that drifts:

| target · host | per-`RUN` floor (1 covering test, median) | whole-suite `COVER` | floor as share of a suite pass |
|---|---:|---:|---:|
| **Giraffe · vstest** | **468 ms** (rep 1; it only grows) | 1.12 s / 427 tests | **42%** |
| NSubstitute · vstest | 17.6 ms | 1.32 s / 780 | 1.3% |
| Polly.Core · mtp | 51.4 ms | 4.63 s / 762 | 1.1% |
| Fantomas.Core · vstest | 59.3 ms | 12.80 s / 2840 | 0.5% |
| JustSaying · mtp | 1.8 ms | 1.62 s / 285 | 0.1% |
| JustSaying · tunit-direct | 1.1 ms | 1.61 s / 285 | 0.07% |
| Polly.Core · xunit | 0.4 ms | 4.28 s / 762 | 0.01% |
| Alba · xunit | 0.5 ms | 16.97 s / 663 | 0.003% |

Two orders of magnitude separate Giraffe from the next-worst host, on the same axis. **The
anomalous fixed cost and the drift live on exactly the same one of eight pairings**, which is
about as much evidence for a shared cause as co-occurrence can give without a mechanism. The
diagnosis should treat them as one bug until something separates them.

## Cost versus covering-test count

Also flat, on every host — 10 covering tests instead of 1 barely moves the bill, which is
[#299](https://github.com/StuDevLabs/mutato/issues/299)'s arithmetic and confirms across all
four hosts what #259 saw on one:

| target · host | 1 covering test | 10 covering tests |
|---|---:|---:|
| Polly.Core · xunit | 0.4 ms | 0.7 ms |
| Polly.Core · mtp | 51.4 ms | 36.9 ms |
| NSubstitute · vstest | 17.6 ms | 26.4 ms |
| JustSaying · mtp | 1.8 ms | 6.5 ms |
| JustSaying · tunit-direct | 1.1 ms | 6.5 ms |
| Giraffe · vstest | 468 ms (rep 1) | 482 ms (rep 1) |

The per-`RUN` cost is dominated by its fixed component everywhere. On `mtp` that component is
~51 ms of `ITestApplication` construction; on `xunit` and `tunit-direct` it is sub-millisecond.

## What this changes for the map

- **[#298](https://github.com/StuDevLabs/mutato/issues/298) has a much smaller search space and
  a much faster reproduction.** It is not looking for a leak in code every host shares; it is
  looking at one target, and it can iterate in 35 s. The candidate list it was given can be
  crossed off down to "adapter re-entry state" — and even that must explain why the same adapter
  over NUnit, over a C# xunit.v2 suite, and over an ASP.NET xunit.v2 suite is flat.
- **The "should the MTP host be driven this way" question does not need a ticket** on drift
  grounds. It doesn't drift. Its ~51 ms fixed cost is a wall-clock question and stays out of
  scope where the map put it.
- **[#302](https://github.com/StuDevLabs/mutato/issues/302) has a threshold problem, and the
  curve says so.** Two things. First, a 10-rep guard on `tests/fixtures/RerunDrift` has nothing to
  catch — the fixture never drifts, on any host, so a guard built on it would pass forever and
  prove nothing. Second, the proposed "3× over 10 reps" does not clear the real curve. Both
  Giraffe runs, cut off at N reps:

  | reps | ratio, median-of-3 | ratio, raw last/first |
  |---:|---:|---:|
  | 5 | 1.36× · 1.36× | 2.02× · 1.99× |
  | 10 | 2.29× · 2.33× | 3.62× · 3.55× |
  | 20 | 4.22× · 4.36× | 5.40× · 5.43× |
  | 40 | 9.87× · 9.62× | 12.61× · 12.37× |

  At 10 reps a returning leak of exactly this magnitude reads **2.3×** on the robust statistic —
  under a 3× gate. The raw endpoint ratio clears it at 3.6×, but that is the statistic that a
  single slow rep can move, which is the flake the ticket is trying to avoid. 20 reps buys
  4.2–4.4× robustly and is the cheaper fix than loosening the statistic. (The two runs agreeing to
  within 0.15× at every cut-off is itself the reassuring part: the *curve* is stable, it is the
  short prefix of it that is small.)
- **[#303](https://github.com/StuDevLabs/mutato/issues/303)'s caveat is narrower than feared, but
  not narrow enough to skip.** Only one corpus target measured here drifts, so the published
  percentages are not uniformly inflated. But a target's exposure is not predictable from its
  host — Giraffe and NSubstitute run the same host, and one is 10× off — so a per-document note
  is still the honest thing, and it should say the inflation is *target-specific and unmeasured*
  rather than *universal*.

## Reproducing all of it

```bash
# the whole fixture matrix (six host/suite pairings, 40 reps each — about 3 minutes)
for h in xunit mtp; do python3 experiments/E39_RerunDrift/drift-bench.py \
  --project tests/fixtures/RerunDrift/RerunDrift/RerunDrift.csproj \
  --tests-project tests/fixtures/RerunDrift/RerunDrift.Xunit.Tests/RerunDrift.Xunit.Tests.csproj \
  --host $h --reps 40 --stats --final-cover; done
# ... and XunitV2/vstest, NUnit/vstest, TUnit/{mtp,tunit-direct} the same way

# the one that drifts
python3 experiments/E39_RerunDrift/drift-bench.py \
  --project ~/conductor/workspaces/Giraffe/src/Giraffe/Giraffe.fsproj \
  --tests-project ~/conductor/workspaces/Giraffe/tests/Giraffe.Tests/Giraffe.Tests.fsproj \
  --tf net9.0 --host vstest --reps 40 --stats -v --final-cover
```
