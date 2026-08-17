# Real-world run: Dekaf **full library** — mutato timing, and the Stryker wall

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — it predates the `vstest` host the bug required (2026-07-14).
> It is a default-settings run, so it can still mis-score first-touch mutants in either
> direction. Both caveats, the exposure rule and the per-document verdict:
> [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are unaffected
> either way.**

Date: 2026-07-10. Target: **thomhurst/Dekaf** @ `e6d39ac7` (pure-C# Kafka client, net10, TUnit 1.58
on Microsoft.Testing.Platform). Follow-up to [REALWORLD-DEKAF.md](REALWORLD-DEKAF.md), which ran only
the **dedicated scoped** mutation projects Dekaf ships for Stryker (Protocol reader/writer; Producer
accumulator/sender). This run answers: **how long does a _whole-library_ run take, and how does it
compare to Stryker?** Throwaway clone under `.context/Dekaf` (not `/tmp`, so no symlink trap).

## Headline — dedicated Protocol project (the real head-to-head)

Same scope both tools: mutate `Protocol/KafkaProtocolReader.cs` + `KafkaProtocolWriter.cs`, driven by
Dekaf's shipped `Dekaf.Tests.Mutation.Protocol` (146 curated Protocol tests), **concurrency 4**.

| Tool | Wall time | Covered | Killed | Survived | No-cov | Score (covered) | Score (incl. no-cov) |
|------|----------:|--------:|-------:|---------:|-------:|----------------:|---------------------:|
| **Stryker 4.16** (`test-runner: mtp`) | **33.5 s** | 379 | 286 | 93 | 195 | 75.5% | **49.83%** (its default) |
| **mutato** (auto host, `--workers 4`) | **11.6 s** | 243 | 172 | 71 | 148 | **70.8%** | 44.0% |

**mutato is ~2.9× faster wall-clock on identical scope + concurrency (11.6 s vs 33.5 s).** Where the
time goes: Stryker ≈ 7 s analysis/build + ~18 s initial-run & mutant-gen + ~8 s mutation testing;
mutato ≈ 8.5 s build + 0.4 s coverage + 2.7 s warm run — i.e. both are build-dominated at this small
scope, and mutato's setup is much leaner. The **scores land in the same ballpark** (covered ~71–76%);
the mutant counts differ (391 vs Stryker's 379 tested) because the two use different mutation-operator
sets and coverage attribution — expected, not a bug. (Stryker's headline **49.83%** counts the 195
no-coverage mutants in the denominator; mutato reports a **covered** score. Normalise and they agree
closely: 286/379 = 75.5% vs 172/243 = 70.8%.)

> The key that makes this run at all: Stryker's config sets **`"test-runner": "mtp"`**. Stryker's
> *default* runner is VSTest, which discovers **0 tests** on a TUnit/MTP project and aborts in ~7 s
> (`stryker-net#3094`) — see the whole-library attempt below. You must opt into the MTP runner.

## Whole `src/Dekaf` (no dedicated scoping)

| Tool | Scope | Result | Wall time |
|------|-------|--------|-----------|
| **Stryker** (default VSTest runner) | whole `src/Dekaf` | **0 tests discovered, aborts** | **~7 s** |
| **mutato** (MTP host) | whole `src/Dekaf`, 3162 mutants | 896 covered · **75.4%** · 220 survivors | **129 s (2 m 09 s)** |

Pointed at the whole library with the *default* runner, Stryker can't discover the TUnit/MTP tests at
all. With `test-runner: mtp` it works (as the Protocol head-to-head shows) but Dekaf deliberately keeps
each Stryker campaign **file-scoped** — the dedicated projects exist precisely because a whole-suite
run is impractical (see below). mutato drives TUnit/MTP natively either way.

## Environment leveling (throwaway clone only)

The box's newest SDKs and a few floating package pins make a *native* build of this repo fail in ways
unrelated to mutation testing. To let both tools build the **identical** source, in the clone only:

- **`global.json` → SDK 10.0.301** (repo has none → would roll to 11-preview).
- **`NuGetAudit=false`** — a transient Snappier advisory (NU1903) warnaserror-bricks restore.
- **`TreatWarningsAsErrors=false` + `EnforceCodeStyleInBuild=false`** — this box's analyzers escalate
  IDE/CA style rules the repo's CI SDK doesn't (368 style errors on a native build). mutato already
  demotes these internally; Stryker builds natively and would hit them, so relax for both.
- **`HangDump` pinned 2.0.2** — floating `*` dragged MTP Platform to 2.3.1 while TrxReport stayed
  2.0.2 → `MissingMethodException` (`NamedPipeServer.GetPipeName`).
- **TUnit pinned 1.58.0** — repo pins `TUnit 1.12.111` but a floating `Verify.TUnit *` dragged
  `TUnit.Core` to 1.58.0 → engine/core split → `TypeLoadException` (`TestRegistry.CreateTestVariant`).
- Skipped **1 flaky test** (`RecordAccumulator_FlushAsync_CompletesQuicklyDueToCompletionLoop`) — a
  100 ms wall-clock assertion that fails under a saturated CPU.

## Baseline suite — and why a naïve full run is slow

- The unit suite is **877 tests** and the repo runs each **25×** (`[assembly: Repeat(25)]`, to catch
  races). That's flakiness detection, orthogonal to mutation coverage — dropped to **1×** for both
  tools. Even at 1× the full suite is **~121 s**.
- **~110 s of that 121 s is a handful of async areas** — `Producer` / `Consumer` / `Networking` and
  the root API tests spin up producers/consumers that wait on real **connection timeouts**. Drop
  those test classes and the remaining **568 tests run green in 11.4 s**.

## mutato — whole library

`mutato --project src/Dekaf/Dekaf.csproj --tests-project …Dekaf.Tests.Unit.csproj --workers 8`

- **Instruments the whole library → 3162 mutants** (3124 warm, 38 cold `.cctor`) in ~15 s.
- **The async tests break both in-process warm hosts** on the *full* 877-test suite:
  - **MTP host**: the warm host **dies during the coverage pass** (stderr swallowed) — run aborts.
  - **`tunit-direct` host**: the serial coverage pass **hangs** (~test 53/877) on a connection-wait.
  This is precisely why Dekaf ships *dedicated scoped* mutation projects rather than pointing a tool
  at the whole suite.
- With the async test classes excluded (`<Compile Remove>` — library under test untouched), the
  well-behaved **568-test** suite drives a clean, completing whole-library run:

```
mutants   : 3162   killed 676   survived 220   no-coverage 2266   (6 hard-kill timeouts)
score     : 75.4% (covered = 896)
workers   : 8,  warm 858 covered @ ~79 ms/mutant,  cold 38
phases    : build 16.7s · coverage 11.8s · warm 13.0s · cold +87.6s (overlapped) · total 129.1s
wall time : 129.1s
```

Where the time goes: the **858 covered warm mutants take only 13 s**; the **cold `.cctor` phase (38
mutants, each a fresh process) dominates at ~88 s**. Coverage is Protocol-heavy (744/1593 Protocol
mutants covered); the 2266 no-coverage are the excluded async source — `Consumer` 424, `Producer`
398, `Networking` 288 (= 1110), plus 849 un-exercised Protocol message types.

### Host trade-off observed (same 3162-mutant catalog, same trimmed suite)

| host | warm rate | tail behaviour |
|------|-----------|----------------|
| `tunit-direct` | **~6 ms/mutant** (863 covered in ~5 s) | **hangs** on the last ~4 mutants — in-process infinite-loop mutants can't be killed without killing the worker; no clean finish |
| `mtp` | ~79 ms/mutant (858 in 13 s) | **robust** — hung mutants are process-killed + respawned; run completes |

Direct host is ~11× faster per warm mutant but can't survive a pathological hang tail in-process; the
MTP host is slower but finishes. On this target the MTP host is the one that produces a full number.

## Takeaways

1. **Stryker _can_ run TUnit/MTP — but only with `"test-runner": "mtp"` in the config** (opt-in). Its
   default VSTest runner discovers 0 tests and aborts (`stryker-net#3094`), which is what a naive
   whole-library invocation hits. With the MTP runner opted in, the dedicated-project head-to-head
   runs: **mutato 11.6 s vs Stryker 33.5 s (~2.9×), scores in the same 71–76% band.**
2. **A whole-library mutato run completes in ~2 min** here (3162 mutants), but only the non-async
   portion is *covered* — the async producer/consumer/networking tests are ~110 s of connection-wait
   per pass and destabilise the in-process warm hosts, which is exactly why Dekaf scopes its mutation
   campaigns. Full coverage of those areas wants the scoped-project treatment or fake-clock/hooked time.
3. **Cost drivers for the full run**: the cold `.cctor` phase (fresh process per mutant) >> the warm
   phase; and per-host tail-robustness (direct fast-but-fragile, MTP slow-but-complete).

No engine changes shipped — this was a measurement run. Logs/reports under `.context/` (`mutato-fullmtp.{json,html}`).
