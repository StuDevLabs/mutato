# CSLA / static-state contamination — mutato reproduces stryker-net#3742

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — its test closure is C#-only, so the failing `FSharp.Core`
> bind the bug required cannot occur. The other error direction is not a caveat on this document
> so much as its subject: the **default-settings rows (41.1 / 41.2 / 40.6%) are contaminated by
> construction**, which is the finding, and the **`--recheck` row — 40.0%, canaries verified 100
> `Killed` + 100 `Survived` — is the remedied measurement** (§7). Quote 40.0%. Elsewhere in this
> repo that direction is unlabelled because nothing re-checked it; here it is measured on both
> sides. Both caveats, the exposure rule and the per-document verdict:
> [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are unaffected
> either way.**

Tracked as [#170](https://github.com/StuDevLabs/mutato/issues/170).

**Date:** 2026-07-28 · **Target:** [`gem4511/stryker-mtp-isolation-repro`](https://github.com/gem4511/stryker-mtp-isolation-repro) @ `905c783`
(CSLA 10.1.0, xunit.v3 3.2.2, net10.0) · **Host:** `xunit` (auto-selected) · **Platform:** macOS arm64

§1–3 are the CSLA reproduction. §4 is the options as first ranked — **now partly retired/superseded,
read it as history**. §5 (Polly.Core) and §6 (Brighter) are the sweeps that calibrated the detector and
forced two corrections to §4.2's claims. **§7 is what actually shipped as the fix** (`--recheck`), and
where the honest precision numbers live.

## Verdict

**mutato has the same defect**, at the same magnitude. It is not an MTP-runner quirk and it is not
Stryker-specific: it is inherent to reusing a test-host process across mutants when the code under
test — or, worse, one of its **dependencies** — caches state at first touch.

The run below also produces a cleaner, larger demonstration of the follow-on facet that
[npnelson found](https://github.com/stryker-mutator/stryker-net/issues/3742#issuecomment-5098673808):
serialising the run does not fix this, it just picks a different contamination order.

## Results

Baseline screen: plain `dotnet test` = **300 passed** on macOS before touching mutato.
1000 mutants, ~7.6s wall, 11 warm lanes.

| run | canary false-**Killed** /200 | `AddBusinessRules` mutants | score |
|---|---|---|---|
| 11 workers, run 1 | **10** | 100 `AddRule` Killed | 41.1% |
| 11 workers, run 2 | **7** | 99 Killed, 1 Survived | 41.2% |
| 11 workers, run 3 | **6** | 98 Killed, 2 Survived | 40.6% |
| `--workers 1` | 0 | **100 Survived (all false)** | **30.0%** |
| stateless control | 0 / 100 | — | 75.0% |
| `MUTATO_PRIME_LANE=1` (spike, §4.1 — **retired**) | 0 | 200 NoCoverage | 37.5% |
| **`--recheck`** (§7 — **shipped**) | **0** | **100 Killed + 100 Survived, correct** | 40.0% |

Run-to-run instability of the **whole** report, not just the canaries:

| pair | mutants whose verdict flipped |
|---|---|
| unprimed run1 vs run2 | 19 / 1000 |
| unprimed run1 vs run3 | 19 / 1000 |
| unprimed run2 vs run3 | 20 / 1000 |
| stable across all three | 971 / 1000 |
| **primed run1 vs run2** | **0 / 1000** |

### Why this is airtight without trusting anyone's equivalence proof

The repro is **100 byte-identical `AnswerN` classes with identical tests**. A genuinely killable
canary dies 200/200. **10/200 dying is nondeterminism by construction** — the repo's own
"delete every canary line, 300 tests still pass" proof is a bonus, not the load-bearing argument.

The stateless control (same shape, no process-global state) is clean at 100/100, which rules out
general mutato flakiness and isolates the cause to the shared static state.

## 1. Mechanism — temporal, not concurrent

The issue reporter inferred *"the shared test-server is reused across **concurrently-evaluated**
mutants, so a genuine failure produced by one mutant is attributed to another."*

**That inference is wrong for mutato**, and the mutato data suggests it is wrong for Stryker too.
mutato never has two mutants in flight in one process: each warm lane is a strict `RUN` → `RES`
round-trip (`WarmSweep.DriveAsync`), and the worker's own loop fully awaits one `RUN` before
reading the next line. There is no cross-talk to misattribute.

The leak is purely **temporal**. One lane = one process + one **non-collectible, worker-lifetime
ALC** (`IsolatedMtpHost.cs:58`) draining ~91 mutants, with **no state reset between them** — the
per-`RUN` teardown clears only `ActiveId`, the envelope ceiling, the deadline and `CurrentTest`.
Nothing touches user statics, `Lazy<T>`, singletons or DI containers.

CSLA freezes a type's rule set on first touch (`BusinessRuleManager._perTypeRules`, a
`static Lazy<ConcurrentDictionary<…>>`; `BusinessBase.InitializeBusinessRules()` calls
`AddBusinessRules()` exactly once per type). So:

> **whichever mutant on `AnswerN` a lane happens to run *first* freezes that type for every later
> mutant on `AnswerN` in that lane.**

Concurrency matters only because it randomises *who is first*. Both error directions follow:

- **False kill.** Lane W runs the killable `BusinessRules.AddRule(...)` removal on `Answer5` first →
  correctly Killed, but the cache is now frozen with *no rule*. A later canary mutant on `Answer5`
  in lane W inherits the ruleless cache → `IsValid` stays true → the test expecting `false` fails →
  the **equivalent** mutant is reported Killed.
- **False survivor.** The mirror: a lane touches `Answer5` first with an inert mutant, freezing a
  *healthy* rule set. Every later `AddBusinessRules` mutation in that lane is then a no-op → Survived.

## 2. `--workers 1` is not a mitigation — it is a worse contamination order

This is the sharpest result in the run. Serialising drives the canary false-kills to 0, exactly as
`--concurrency 1` does for Stryker — and it looks like a fix. It is not.

With one lane the order is deterministic, and the first mutant to touch each type is the
behaviourally-inert `base.AddBusinessRules();` removal, which freezes a **healthy** rule set. So all
**100 genuinely-killable `BusinessRules.AddRule(...)` removals go inert and are reported Survived**,
and the score falls 41% → **30.0%**.

Trading 10 nondeterministic false kills for 100 deterministic false survivors is not an improvement.
It is npnelson's two-mutant demonstration reproduced at 50× the scale.

## 3. Why the existing defenses miss

Same reason Stryker's [#3695](https://github.com/stryker-mutator/stryker-net/pull/3695) misses, and
exactly as [dupdob explains](https://github.com/stryker-mutator/stryker-net/issues/3742#issuecomment-5089359981):

mutato pre-routes two hazard classes to a fresh cold subprocess — `.cctor` mutants
(`Orchestrator.cs:64`) and `*`-coverage mutants whose execution could not be attributed to a test
(`Orchestrator.cs:139-154`). **Neither fires here.** The static lives in CSLA, a *dependency*, so it
is invisible to source analysis, and the mutants themselves are ordinary instance-method mutants that
attribute cleanly to their covering tests. This run reported `0 cold(.cctor)`.

mutato is also **worse off than Stryker on escape hatches**: `MutateOptions.cs` has no isolation flag
at all. Stryker at least has a `disable-mix-mutants` that is ignored by its mtp runner; mutato has
nothing to ignore.

This was **predicted in-repo and never acted on**: `docs/CECIL-REWRITE-SPIKE.md:305-310` names the
general case ("state cached at first touch — also `Lazy<T>`, singletons built during baseline") and
proposes differential verification — periodically re-run a sample of warm **survivors** cold and flag
any that die. Note that as specified it is **unsound**: survivors-only sampling would have caught the
100 false survivors and **none of the 10 false kills**.

## 4. What we can do about it

Ranked by value/cost *at the time*. **Kept as history — this ranking did not survive contact.** 4.1
shipped as a spike and is now retired; 4.2 shipped as `--audit` but proved to be a detector, not a fix;
the actual fix is §7, which is not in this list because it came out of the Brighter sweep. Read §5–§7
for what is true now.

### 4.1 Lane priming — measured, worked, now RETIRED (superseded by §7)

**Run the whole suite once unmutated when a lane spawns**, before it drains the mutant queue. Every
first-touch-cached static is then populated with *unmutated* values, so **no mutant can ever be the
first toucher** and the lane's verdicts stop depending on queue order.

Spiked behind `MUTATO_PRIME_LANE=1` (a ~4-line insertion before `READY`; every host already has the
exact call in its `COVER` branch). Initially only `XunitV3Worker` and `MtpWorker` — `VsTestWorker` was
missed, which is why the first Brighter attempt silently changed nothing (§7). Measured:

| | unprimed | primed |
|---|---|---|
| canary false-kills | 6–10 / 200 | **0 / 200** |
| verdicts flipping between identical runs | 19–20 / 1000 | **0 / 1000** |
| totals | 411 K / 589 S | 300 K / 500 S / **200 NoCoverage** |
| wall | 7.6s | 7.7s |

Two properties make this better than it first looks:

- **The 200 unobservable mutants come back as `NoCoverage`, not as a fabricated verdict.** Because
  the coverage worker primes too, `AddBusinessRules` never executes again during recording, so its
  mutants are never marked covered. mutato ends up saying *"I could not observe these 200"* — true,
  and excluded from the denominator — instead of inventing 100 Killeds by luck of ordering.
- **The residual error is one-directional.** After priming, a contaminated mutant can only be
  under-reported (NoCoverage or Survived), never falsely Killed. That is the safe direction: it
  understates the score and leaves the mutant visible for a human, and it makes a survivors-only
  cold re-verification (§4.3) **sound**, which it is not today.

**Retired 2026-07-30.** `--recheck` (§7) protects the same mutants and does it better: they get a
correct *verdict* in a cold process instead of being suppressed to `NoCoverage`, so they stay in the
score's denominator. Priming also actively breaks non-idempotent suites — it turned Brighter's
baseline red (§7) — which makes it a trap to leave lying around behind an env var. The code is gone
from all three hosts; the numbers below stay as the record that established the mechanism.

Priming was *not* a correctness fix — it made the run **deterministic and honest** rather than
**nondeterministic and wrong**. Cost is one extra full-suite run per lane, fully overlapped across
lanes; negligible here (+0.1s), but it is a real tax on slow suites and would want to be measured on
Polly/Brighter before defaulting it on.

**Open question before productizing:** priming changes the coverage denominator for *every* target,
including clean ones, by excluding first-touch-only code paths. That is arguably more honest across
the board, but it is a score-visible change and needs a wider sweep.

### 4.2 Detect and be loud — the isolation audit ✅ SHIPPED (`--audit <percent>`)

The highest value/cost item, and it composes with anything else. Contamination *is* order-dependence,
so measure order-dependence directly: **re-decide a slice of the mutants in a second pass whose lane
composition differs** and diff the verdicts. A disagreement on an *observed* verdict proves the
verdict is not reproducible — no heuristics, no dependency analysis, no guessing which statics matter.
Agreement is weaker: the second pass shares the warm model, so it can miss contamination both passes
reproduce identically. And a divergence proves non-reproducibility, **not its cause** — see §5, which
is what taught us that.

Implemented as a second `WarmSweep` over a deterministic stride of the catalog, with the queue order
**inverted** (SPT instead of LPT) so the second pass cannot re-derive the first pass's lane
composition and hand back the same contaminated verdicts. The first pass stays authoritative — a
divergence means neither verdict is trustworthy, and adopting the audit's answer would just swap one
arbitrary verdict for another, so statuses are restored and the finding is reported instead.

Measured on this target with `--audit 25`:

```
  phases    …
            warm         0.9s  ████                      12%
            audit        0.6s  ██▋                        8%

  isolation ⚠ 6 of 250 re-decided mutants changed verdict on execution order alone —
            not reproducible; see the note below

  ! isolation audit: 6 of 250 re-decided mutants changed verdict between passes.
      #137   Answers.cs:393:43   Killed → Survived   (Boolean)
      #197   Answers.cs:561:43   Killed → Survived   (Boolean)
      …
```

Line 393:43 and 561:43 are `// CANARY` lines — the audit names the false kills directly. The stateless
control at `--audit 100` reports `audit clean · 400 mutants re-decided, no verdict changed`, and its
score is unchanged, so the audit neither false-alarms nor perturbs what it observes.

Declines at `--workers 1` (one process ⇒ the second pass inherits the same frozen state and would
agree for the wrong reason). Default off. The Polly (§5) and Brighter (§6) sweeps have since happened and both
came in at 3–8% of wall, because a coverage-filtered warm phase is small next to build/coverage/cold —
the warm-dominated case never actually materialised. That weakens the case for default-off rather than
settling it, so the default is still a live question (#170).

**Still worth doing:** escalate the divergences to a **cold one-shot** for ground truth — the
mechanism already exists (`dotnet exec tests.dll` + `MUTANT_ACTIVE_ID`), it just has no user-facing
entry point, and it would turn "these verdicts are untrustworthy" into "this one is really a
survivor". Note the sampling arithmetic that makes the warm pass the right *detector*: contamination
here is ~1–2% of mutants, so a 12-mutant cold sample would catch it only ~11% of the time. Warm
re-runs are cheap enough to be near-exhaustive; cold runs are authoritative but far too sparse to
find the problem in the first place.

### 4.3 `--isolate` — an escape hatch that actually works

Route every mutant through the existing cold one-shot path (`disable-mix-mutants`, but real). Correct,
slow, honest. Worth having if only so the answer to "my target uses CSLA/Orleans/a static config
singleton" is something other than "we know, sorry." Best shipped as `--isolate <filter>` so the user
pays the process-per-mutant tax only for the types they know are hazardous.

Sound only in combination with §4.1 if we ever narrow it to survivors-only.

### 4.4 Type-distinct lane scheduling (cheap heuristic, ranked lower deliberately)

Contamination is keyed on *first touch of a type*, so constrain the queue: **a lane never runs two
mutants on the same declaring type.** On this target that is free — 100 types, 91 mutants per lane, so
no lane ever repeats a type and every mutant is a first toucher. In general it costs a lane recycle
roughly every `distinct-types` mutants.

Ranked below priming because it is a **silent partial fix**: it works when the state is keyed by type
(CSLA) and does nothing when it is a single global singleton shared across types. A heuristic that
fixes some runs invisibly is worse than a detector that flags all of them.

### 4.5 Dead ends, for the record

- **Static-hazard analysis over dependencies.** Stryker gave up here and they are right: a
  `static Lazy<ConcurrentDictionary<…>>` is ubiquitous and almost always benign. Any detector precise
  enough to catch CSLA would fire constantly.
- **Collectible ALC per mutant.** Already rejected in `docs/CECIL-REWRITE-SPIKE.md` as leak-prone; it
  also re-JITs per mutant and still would not reset native or process-level state.
- **Priming without priming the coverage worker.** Then coverage still records `AddBusinessRules`
  mutants as covered (fresh process ⇒ first toucher), and the warm lanes report them Survived —
  reintroducing the `--workers 1` failure. The two must move together.

## 5. Polly.Core sweep — what the detector found on a real target

Run to answer two questions: what does `--audit` cost where the warm phase is real work, and does a
mainstream library come back clean? Polly.Core @ `9ec88fd`, 381 mutants, plain suite screened green
(762 tests, 5.3s) first.

**Cost is negligible, but for a target-specific reason.** `--audit 25` cost 2.5–5.8s against a
139s wall (2–4%). That is not the general answer: Polly's wall is dominated by a 106s *cold* phase
(7 one-shot subprocesses) while the warm phase is only ~9s, so a quarter of the warm phase is noise
here. On a target where warm dominates, `--audit 100` still roughly doubles the run. Default-off
stands.

**It did not come back clean — and that is where the interesting part is.** Three flips across two
runs, none of them CSLA-style static caching:

| mutant | flip | actual cause |
|---|---|---|
| `#196 ResilienceContext.cs:94:25` | Killed → Survived | **hard-killed past its budget** in pass 1 |
| `#352 ObjectPool.cs:50:13` | Survived → Killed | racy pooled `Interlocked.CompareExchange` |
| `#257 RetryHelper.cs:107:22` | Survived → Killed | mutated `Debug.Assert` reached only for some jitter values |

### This broke the original claim, and the fix is in

The doc previously said a divergence "is proof of contamination — no benign explanation, so the audit
cannot produce a false alarm." **That was wrong twice over.**

**First, inferred verdicts.** `#196` never had an observed verdict: it hung past its budget and was
scored Killed on the conservative principle that an untrusted run is not a survivor. Mutants parked on
their budget boundary flip between *any* two runs. Those verdicts are timing-dependent by construction
and carry zero information about isolation. The audit now tracks which verdicts each pass **inferred**
(hard-kill, cooperative timeout, covering-set under-run) and reports their flips as a separate
timing note — `N flipped on timing, not isolation` — rather than as evidence.

**Second, cause attribution.** The two surviving divergences are real non-reproducibility, but neither
is leaked state:

- `ObjectPool.cs:50` is the line **Polly's own maintainers annotated**
  `// Stryker disable once equality : no means to test this`. Independent third-party evidence that
  "Killed" is the wrong answer there — and a nice corroboration of the false-kill mechanism on a real
  library. But the cause is a genuine race in `Return`'s `_fastItem` / `Interlocked.CompareExchange`,
  not a first-touch cache.
- `RetryHelper.cs:107` is `Debug.Assert(ticks >= 0, …)`. The warm host installs a throwing
  `TraceListener` so a mutated assert can't `FailFast`, so whether the mutant is observable depends on
  whether jitter produces a value that trips it — a random input, not shared state.

So a divergence proves **non-reproducibility, not its cause**. Three causes are now known in the wild:
leaked state (mutato's to fix), genuinely concurrent code, and randomized test inputs (both properties
of the suite). The report lists the candidates instead of asserting a mechanism it cannot see.

That distinction matters for what a user does next. All three mean "this verdict is a coin flip, treat
it as unknown" — but only the first is fixed by isolation, and telling someone their `ObjectPool` has
a static cache when it has a race would send them the wrong way.

## 6. Brighter sweep — the worst real-world case so far, and a mechanism match

Target: `Paramore.Brighter` @ `c73e932`, scoped `--files CommandProcessor.cs` (93 mutants), tests
`Paramore.Brighter.Core.Tests` (862 passing, screened green first, **117s suite**). Host:
**`vstest`** — a third host, which further kills the "MTP-runner quirk" reading.

Picked on a hypothesis, not at random: `CommandProcessor` holds five
`static readonly ConcurrentDictionary<string, MethodInfo>` reflection-binding caches
(`s_boundMediatorMethods`, `s_boundDepositCalls`, …) populated on first touch and never
invalidated. It also exposes a `public static void ClearServiceBus()`, which reads like a
maintainer who has already felt this.

| run | audit | diverged | score |
|---|---|---|---|
| 1 | 25% (22 mutants) | **6** (27%) | 72.1% |
| 2 | 100% (86 mutants) | **7** (8%) | **64.0%** |

**The score swung 8 percentage points between two identical runs** (72.1% → 64.0%) — an order of
magnitude worse than CSLA's ~0.6pp, on a real library.

**Four of the six divergences land inside the once-per-key binding blocks**, all `Killed → Survived`:

```
#36 CommandProcessor.cs:953:25    #44 …996:25    #56 …1202:25    #64 …1245:25

    var cacheKey = $"{requestType}:{transactionType.FullName}";
    if (!s_boundBulkDepositCalls.TryGetValue(cacheKey, out MethodInfo? bulkDeposit))
    {                                    // ← everything in here runs ONCE per key per process
        var bulkDepositMethod = typeof(CommandProcessor)
            .GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Where(m => m.Name == nameof(DepositPost)         // ← #36 mutates this
```

Exactly the CSLA mechanism, independently: pass 1's lane reached the binding code with the mutant
active (observable → Killed); by pass 2 an earlier mutant had populated the cache, so the block never
ran (inert → Survived). The other two (`823`, `1065`) are `Log.SaveRequest(s_logger, …)` removals in
the observability path, which flipped the other way.

## 7. Would running the coverage suite **twice** find these? Yes — SHIPPED as `--recheck`

> **Status: implemented.** `--recheck` (config `recheck`) runs the unmutated suite a second time at
> baseline, checks the suite is idempotent in-process, and reroutes first-touch-only mutants to the
> cold one-shot path. Measured results at the end of this section. Lane priming (§4.1) is **retired**
> — this supersedes it.


The idea: coverage records which mutant ids actually *executed*. Run the unmutated suite twice and
diff the two passes. A mutant present in pass 1 and absent in pass 2 sits in code that only runs on
first touch — which is exactly the hazard class, identified **before** any mutant is scored.

It works, and the CSLA data already proves it. The `MUTATO_PRIME_LANE=1` run is a pass-2 coverage
recording in disguise (the coverage worker primes, then records), and it produced:

```
NoCoverage total: 200
  of which on a base.AddBusinessRules() / BusinessRules.AddRule() line: 200
  anywhere else: 0
```

**200/200 exact, zero false positives** — precisely the two first-touch-only lines per business
object, and nothing else in a 1000-mutant catalog.

⚠️ **That precision belongs to the priming measurement, not to `--recheck` as shipped.** The live
coverage diff **over-approximates**, and the honest numbers are in "Measured, as shipped" below: 218
then 210 across two runs, against ~200 genuinely first-touch lines. Pass-2 coverage recording has its
own run-to-run variance. This matters less than it sounds, and the reason is worth stating plainly: a
false positive only sends a mutant cold unnecessarily, and a cold verdict is honest whether or not the
mutant needed isolating. So the *routing* wobbles while the *output* does not — see the verdict
stability check below. Over-approximating is the safe direction; do not tighten it into an exact test.

Why this is better than everything in §4:

- **It is a hazard detector, not a symptom detector.** §4.2's audit re-runs N mutants to catch a flip
  after the fact; this needs **one extra suite run in the coverage worker only** — one process, not
  per-lane, not per-mutant.
- **It enables a real fix, not just a warning.** Flagged mutants can be routed to the existing cold
  one-shot path, where they are genuinely observable. That is strictly better than lane priming,
  which makes them `NoCoverage` (honest but lossy) — here they keep their place in the denominator
  and get a correct verdict.
- **It fixes both error directions.** The poisoners *are* the first-touch-only mutants. Take them out
  of the warm lanes and the lane's first touch happens through unmutated code, so the cache is
  healthy and the equivalent mutants sharing that lane stop being falsely killed.
- **It generalises the `.cctor` rule mutato already has.** `.cctor` mutants are cold-routed today for
  exactly this reason, by *name*. This is the same rule *measured* — so it also catches `Lazy<T>`,
  singletons, `[ModuleInitializer]`, one-time DI registration, and keyed reflection memos like
  Brighter's, none of which a syntactic check sees.

Two implementation notes, both load-bearing:

1. **Pass 2 must record into a separate map.** Today's `Coverage` is `mid → set of test uids`; a
   second pass over the same tests dedups into the same set and the signal vanishes. Pass 1 stays
   authoritative for coverage; pass 2 is compared, then discarded.
2. **Do not prime the real coverage pass.** That is what lane priming does, and it costs you the
   first-touch mutants entirely (CSLA 41.1% → 37.5%).

### What it does not catch, and one thing it catches that nothing else does

It is blind to the non-state causes from §5 — Polly's `ObjectPool` race and its jitter-dependent
`Debug.Assert` execute in both passes and would not be flagged. So this and the audit are
complementary: the double pass finds and *fixes* the leaked-state class; the audit is the only thing
that sees races and randomness.

And then Brighter handed over the real prize. Priming its lanes (once `VsTestWorker` was taught the
same trick — it had been missed, which is why the first attempt silently changed nothing) turned the
**baseline red**:

```
! baseline NOT green: 858 passed, 4 failed
  MessageWrapCleanupTests.When_Wrapping_Clean_Up_The_Pipeline
    Expected: "|MySimpleTransform"   Actual: "|MySimpleTransform|MySimpleTransform"
  OnceOnlyAttributeWithWarnExceptionTests.When_Handling_A_Command_Once_Only_With_Warn_Enabled
    Expected: 1   Actual: 2
```

**Brighter's suite is not idempotent in-process.** Running the *unmutated* suite twice in one process
already fails, because transform-pipeline and once-only state accumulates. That closes the causal
loop on §6: the audit said 8% of Brighter's verdicts are non-reproducible, and this says why — every
warm lane is running mutants in a process whose state is drifting on its own, mutants or not.

So the cheapest, highest-value version of this idea is not even the per-mutant coverage diff. It is
the **one bit** that falls out of it for free:

> **run the unmutated suite twice at baseline and check it is still green.**

A red second pass means warm-lane mutation testing on that suite cannot be trusted at all, and it is
worth saying so up front rather than letting the user read a score that will move by 8 points on the
next run. Nothing else mutato does today would have told them.

### Measured, as shipped

**CSLA repro, `--recheck --audit 25`** — 218 first-touch mutants found, all rerouted cold:

| | canary false kills | `AddRule` (correct = **Killed**) | `base.AddBusinessRules()` (correct = **Survived**) | score | wall |
|---|---|---|---|---|---|
| warm (status quo) | 6–10 / 200 | 98–100 Killed *by luck* | 100 Survived | 40.6–41.2% | 7.6s |
| `--workers 1` | 0 | 100 **Survived (false)** | 100 Survived | 30.0% | — |
| lane priming (retired) | 0 | 200 **NoCoverage** | — | 37.5% | 7.7s |
| **`--recheck`** | **0 / 200** | **100 Killed** | **100 Survived** | **40.0%** | 24.3s |

Repeating the run twice: the first-touch **count** moved (218 → 210) but the **verdicts did not** —
0 of 1000 differed, same score, canary 200 Survived and `AddRule` 100 Killed both times. That is the
over-approximation property in action: which mutants get isolated is a little noisy, what mutato
reports is not.

Every verdict is correct, nothing is suppressed, and `--audit` independently reports
`audit clean · 196 mutants re-decided, no verdict changed` on the same run — the poisoners were the
whole cause, and removing them from the warm lanes removed the contamination. Cost is the second
coverage pass plus 218 cold runs (11.8s overlapped) on a 377ms suite.

**Brighter, `--recheck`** — the other branch fires and correctly refuses to act:

```
! --recheck: the suite is NOT idempotent in-process — a second unmutated run scored 858 passed, 4 failed
  State accumulates across runs, so every warm lane is drifting on its own and NO verdict in this
  run is reproducible. Fix the shared state (or scope the run) before trusting the score.
```

`0 cold` — no reroute attempted, because a pass-2 failure makes the diff unsound. Wall 139s → 254.7s,
the +84% the second pass costs on a 117s suite.

### Regression tests

`tests/Engine.Tests/RecheckTests.cs`, on two purpose-built fixtures. Unlike the audit, **both signals
are deterministic, so the positive cases are directly testable** — which is why this got the
verdict-level coverage the audit never could:

- `tests/fixtures/FirstTouchCache` — idempotent suite over a static memo plus a `Lazy<T>`. Asserts the
  first-touch mutants are found AND rerouted (Found == Rerouted), and that **no mutant lands on
  `NoCoverage`** — that assertion is the guard against regressing to the priming behaviour. It carries
  a deliberately-uncached control mutant that must *not* be flagged, which is what would catch a
  blanket false positive.
- `tests/fixtures/NonIdempotentSuite` — tests accumulate into statics, reproducing Brighter's exact
  failure shape (`"|MySimpleTransform"` → `"|MySimpleTransform|MySimpleTransform"`, and a once-only
  count of 1 → 2). Asserts the warning fires, that a report is still produced (the first pass was
  green; this is a trust warning, not a hard stop), and that **no reroute is attempted**.

One bug the fixtures caught before merge: `Found` was counted over the whole catalog while candidates
were drawn only from the warm queue, so a first-touch mutant the `.cctor` rule had *already* sent cold
made `Found > Rerouted` and printed a bogus "over budget, scope your run" message on a six-mutant
fixture. `Found` is now computed over the warm queue only.

## Reproduce

```bash
git clone https://github.com/gem4511/stryker-mtp-isolation-repro.git && cd stryker-mtp-isolation-repro
git checkout --detach 905c7834ba694760c0cb58fde254a42c37d7e3a0
(cd csla/CslaRepro.Tests && dotnet test)          # 300 passed — screen first

dotnet run --project src/Mutato.Cli -c Debug -- \
  --project  <repro>/csla/CslaRepro.Core/CslaRepro.Core.csproj \
  --tests-project <repro>/csla/CslaRepro.Tests/CslaRepro.Tests.csproj \
  --json report.json --no-html --plain
```

Then count, over the mutants on lines tagged `// CANARY -- removal`, how many came back `Killed`
(any non-zero count is a false positive), and diff the verdict map between two identical runs.
Add `--recheck` for §7 (the shipped fix), and `--audit 25` for §4.2's detector.

## Not filed upstream

The Stryker thread was not replied to. This is our defect too, in our own code, with a different
mechanism from the one the reporter inferred — the honest write-up belongs here first.
