# The warm host gets slower every rerun — and the budget cannot see it

Measured 2026-08-07 on Giraffe (`385eeed`, 545 collected / 449 scored, xunit.v2 via
`--host vstest`) while resolving
[#218](https://github.com/StuDevLabs/mutato/issues/218). Engine-general, not F#-specific.

> **FIXED 2026-08-15. Everything below the fix note is the pre-fix record — keep reading it as
> history, not as current behaviour.** The mechanism is in
> [`WARM-HOST-DRIFT-DIAGNOSIS.md`](WARM-HOST-DRIFT-DIAGNOSIS.md)
> ([#298](https://github.com/StuDevLabs/mutato/issues/298)): the VSTest ObjectModel rebuilds a
> `DiaSession` per `RunTests` and `GetTypes()`es a second copy of the test assembly; every
> F#-typed entry asks for `FSharp.Core 11.0.0.0`, the worker's TPA pins `10.1.0.0`, and each
> failed bind leaves a **pinned `FileLoadException`** behind — ~1,400 of them and ~5 MB per
> rerun, all scanned by every GC, which is why the *process* got slower rather than the loop.
> [PR #311](https://github.com/StuDevLabs/mutato/pull/311) makes the bind succeed; the 468 ms
> per-`RUN` floor collapsed with the drift, because they were one bug.
> [PR #318](https://github.com/StuDevLabs/mutato/pull/318) added the guard — a per-worker drift
> detector plus worker recycle ([#297](https://github.com/StuDevLabs/mutato/issues/297)) — with
> **no change to `SweepBudget` at all**: budgets never move, drift gets loud.
> **[The proof run](#the-proof-run-2026-08-15) is at the bottom of this document.**

## The claim

A warm worker's cost to run **the same tests for the same mutant** grows linearly with how many
reruns it has already served. On Giraffe that is **0.48 s at the first rerun and 6.22 s at the
fortieth** — a 13× drift, roughly +0.15 s per rerun. The per-mutant budget is sized from the
*unmutated* per-test durations recorded in the coverage pass, so it has no term for this. Once
the drift passes the budget, the worker starts scoring `Killed (cooperative timeout)` on mutants
that are doing nothing wrong.

On this target the drift crosses the 1.5 s budget floor at about **rerun 11**, and each of the 11
warm lanes serves ~40 mutants. So roughly the first quarter of each lane's queue is scored
honestly and the rest is scored against a clock the *host* has already spent.

## The measurement

One warm worker, driven by hand over the stdio protocol (`COVER`, then the same `RUN` repeated).
No mutant changes, no test changes, no contention — one worker, one machine, nothing else running.

```
COVER (whole 427-test suite, inert)   1.16 s
RUN 24  (Helpers.fs,  1 covering test)   rep 1 0.48 s → rep 40 6.22 s
RUN 72  (ShortGuid.fs, 2 covering tests) rep 1 0.50 s → rep 40 7.02 s
```

`RUN 72`'s two tests are pure `string`/`Guid` functions — no `TestServer`, no HTTP, no
`IDisposable` fixture. It drifts exactly like `RUN 24`. **The leak is in the warm host, not in
the target's tests.**

Two corollaries fall out of the same table:

- **A single rerun of ONE test costs 0.48 s when the whole 427-test suite costs 1.16 s.** Even
  before any drift, the per-`RUN` fixed cost is ~40% of a full suite run.
- **Cost is flat in the number of covering tests.** Over a whole run (generous budget, so nothing
  is truncated): 1 covering test → median 2.87 s; 100+ covering tests → median 6.04 s. Whatever
  the time is going into, it is not the tests.

## What it does to a score

Four Giraffe runs, same commit, same machine, back to back. "Honest" is the run with a 20 s/15 s
budget floor, with its residual 30 timeout-kills re-decided by a cold one-shot (below).

| run | budget floor | timeout-kills | killed | survived | score |
|---|---|---:|---:|---:|---:|
| A | 1.5 s / 1 s (default) | 252 | 382 | 67 | 85.1% |
| B | 1.5 s / 1 s (default) | 247 | 404 | 45 | **90.0%** |
| E | 1.5 s / 1 s (default) | 255 | 393 | 56 | 87.5% |
| D | 20 s / 15 s | 30 | 310 | 139 | 69.0% |
| — | **honest** | 0 | 303 | 146 | **67.5%** |

**+17.6 points of bias, and 62 of 449 mutants flip verdict between two back-to-back runs of
byte-identical code.** The direction is always score-inflating: a stalled rerun converts a
survivor into a timeout-`Killed`, never the reverse.

## None of Giraffe's timeouts is a real hang

Run D's 30 residual timeout-kills clustered suggestively — `Streaming.fs` (11),
`RequestLimitation.fs` (7), `Negotiation.fs` (5), `Preconditional.fs` (4) — exactly the modules
where a mutated HTTP path *could* legitimately never complete. All 30 were replayed as cold
one-shots (fresh process, whole suite, 60 s cooperative deadline, 90 s hard kill):

```
30 of 30 completed in 1.7–2.1 s      (unmutated control: 1.7 s)
23 exited 2  (a test failed  → genuinely Killed)
 7 exited 0  (suite green    → genuinely Survived)
```

**Not one mutant in the library hangs.** The 7 that exit 0 mean even the generous-floor run D
fabricated 7 kills. A further 24-mutant sample of run D's *observed* verdicts (12 Killed, 12
Survived) was cold-replayed and agreed **24/24**, so run D is trustworthy everywhere except its
timeout tail.

Also worth stating plainly: at 1.8 s per cold one-shot, scoring all 449 mutants **cold** costs
`449 × 1.8 / 11 ≈ 73 s` against the warm phase's 286 s. On this target, *in this state*, the warm
lane is both slower and wrong.

> **Superseded once the drift was fixed — this is not a routing finding.**
> [#299](https://github.com/StuDevLabs/mutato/issues/299) examined it and declined. The 286 s was
> the bug, not the warm lane: post-fix the same 449 mutants score warm in **3.1 s**
> ([#300](https://github.com/StuDevLabs/mutato/issues/300)) against ~66 s for the same cold replay,
> so cold is ~20× *slower*, not 4× faster. And the inversion is structural rather than
> Giraffe-specific — a cold one-shot pays process startup plus the whole suite, where a warm rerun
> pays a filtered subset of that suite plus a per-`RUN` fixed cost measured at 0.4–51 ms on every
> host. Cold beating warm on wall is a symptom that the warm lane is sick, not a routing
> opportunity. Cold stays what it already was: a correctness route for `.cctor` bodies,
> `*`-sentinel mutants and first-touch rechecks.

## Why it is a bias, not noise — and why it is not confined to Giraffe

The inflation is not spread evenly. Per row, honest vs. default-floor run A:

| operator | n | honest | default | inflation |
|---|---:|---:|---:|---:|
| StringConcat | 7 | 57.1% | 100.0% | **+42.9** |
| Arithmetic | 18 | 61.1% | 94.4% | +33.3 |
| LogicalOperand | 44 | 50.0% | 79.5% | +29.5 |
| Boolean | 25 | 60.0% | 88.0% | +28.0 |
| Char | 24 | 50.0% | 75.0% | +25.0 |
| Comparison | 34 | 52.9% | 73.5% | +20.6 |
| String | 89 | 59.6% | 77.5% | +18.0 |
| BlockRemoval | 61 | 72.1% | 90.2% | +18.0 |
| Equality | 21 | 85.7% | 100.0% | +14.3 |
| Option | 25 | 88.0% | 96.0% | +8.0 |
| Guard | 16 | 93.8% | 93.8% | +0.0 |
| Logical | 22 | 86.4% | 86.4% | +0.0 |
| **TOTAL** | **449** | **67.5%** | **85.1%** | **+17.6** |

Which rows get hit is **dispatch order, not the row**. Run A gave the Guard row 0 timeouts; run
B gave it 3; run D's residual 30 contained 5 Guards. Char reads 75% in run A and **100%** in run
B, against an honest 50%. So a *relative* comparison between two rows inside one run is no safer
than the absolute number — both rows are being scored against whatever position their mutants
happened to land in.

> **Amended 2026-08-11 by [#294](https://github.com/StuDevLabs/mutato/issues/294).** This
> paragraph originally read the #192 observation — the timeout share collapsing from 39% on
> Giraffe (234 ms suite) to 9–10% on Fantomas.Core (2 s) and FsToolkit (1 s) — as the same drift,
> merely hidden for longer by a `4 × baseline` budget, and concluded that **the drift is present
> on every warm target**. That is wrong. Measured directly, Fantomas.Core under the same host
> does not drift at all: 2840 tests, 30 reruns, 59 ms flat, and its whole-suite pass costs no
> more after the reruns than before it (12.8 s → 10.0 s). Of eight target/host pairings measured, **only Giraffe under
> `vstest` drifts** — see [`WARM-HOST-DRIFT-PER-HOST.md`](WARM-HOST-DRIFT-PER-HOST.md). The
> inflation documented above is real and reproducible on this target; what does not follow is
> that every warm target carries it. ~~Which targets do is not predictable from the host, so the
> conservative reading is that any warm percentage *may* be inflated and none can be assumed to
> be.~~
>
> **That last sentence is superseded 2026-08-12 by [#298](https://github.com/StuDevLabs/mutato/issues/298).**
> It *is* predictable: the bug needed `--host vstest`, an adapter that rebuilds a `DiaSession`
> per `RunTests`, and a test assembly carrying a TPA-shadowed `FSharp.Core`. A run missing any
> leg cannot carry it. Every scored document in this repo is given a verdict under that rule in
> [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md) ([#303](https://github.com/StuDevLabs/mutato/issues/303)).

## Reproduce

```bash
# 1. one warm worker, one mutant, 40 reruns — the drift itself.
#    Hand-driven over the stdio protocol originally; now scripted, for any host/target:
python3 experiments/E39_RerunDrift/drift-bench.py \
  --project <target.fsproj> --tests-project <tests.fsproj> --tf net9.0 \
  --host vstest --reps 40 --stats -v --final-cover --csv series.csv
#    The fastest reproduction is Giraffe scoped to its 7 pure ShortGuid tests (~35s):
#    --tests <instrumented tests.dll> --host vstest --test-class Giraffe.Tests.ShortGuidTests --reps 20

# 2. score against a generous floor — patch SweepBudget's two floors:
#    MutantBudgetFloorMs 1500 -> 20000, TestBudgetFloorMs 1000 -> 15000, then
mutato --project … --tests-project … --tf net9.0 --plain --no-html --timeout 30

# 3. cold-replay one mutant with a generous deadline (the honest verdict)
MUTANT_ACTIVE_ID=<id> MUTANT_DEADLINE_MS=60000 \
  dotnet exec --runtimeconfig <worker.runtimeconfig.json> Mutato.Cli.dll \
  --worker --cold-run --tests <instrumented tests.dll> --host vstest
#    exit 0 = Survived · 2 = a test failed · 4 = past the deadline · 87 = stalled
```

`MUTATO_VERDICT_LOG=<file>` gives one line per scored warm mutant
(`id|status|kind|passed|failed|operator|location|symbol|envelopeCeiling`), where `kind` is
`res` / `coop-timeout` / `hard-kill` / `under-ran` — this is the only place the per-mutant
identity of the timeout tail is exposed. `MUTATE_TIMING=<file>` gives the per-mutant budget and
elapsed.

## The proof run (2026-08-15)

[#300](https://github.com/StuDevLabs/mutato/issues/300). Same commit, same machine, same
invocation as run A above — **no floor patching, no `--timeout`, no flags at all** — on the fixed
engine:

```bash
mutato --project src/Giraffe/Giraffe.fsproj \
       --tests-project tests/Giraffe.Tests/Giraffe.Tests.fsproj --tf net9.0 --plain
```

| run | timeout-kills | killed | survived | score | warm phase |
|---|---:|---:|---:|---:|---:|
| pre-fix A / B / E (defaults) | 252 / 247 / 255 | 382 / 404 / 393 | 67 / 45 / 56 | 85.1% / 90.0% / 87.5% | 286 s |
| **post-fix, run 1** | **0** | **303** | **146** | **67.5%** | **3.1 s** |
| **post-fix, run 2** | **0** | **303** | **146** | **67.5%** | **3.4 s** |

- **The honest number, to the mutant.** 449 scored, 303 killed, 146 survived — the "honest" row of
  the table above, not merely its total.
- **Zero timeout-kills.** All 449 rows of `MUTATO_VERDICT_LOG` read `kind=res`; there is no
  coop-timeout, hard-kill or under-ran tail left to cold-replay.
- **Not because the budgets got big.** 427 of the 449 budgets sit at the *untouched* 1.5 s default
  floor (max 2.28 s, for the 287-covering-test rows). Mean elapsed is **61 ms**, and the worst
  mutant in the run used **62%** of its budget. An "enormous budgets" fix would show as headroom;
  this shows as a floor nothing goes near.
- **62 flips → 0.** Joining the two runs' verdict logs by mutant id: **449 of 449 identical.**
- **The drift watch never fired** — 0 recycles, 0 requeues, no warning line, no trust note.
- **The per-operator table lands on the honest column throughout**, both `n` and %: StringConcat
  7/57.1 · Arithmetic 18/61.1 · LogicalOperand 44/50.0 · Boolean 25/60.0 · Char 24/50.0 ·
  Comparison 34/52.9 · String 89/59.6 · BlockRemoval 61/72.1 · Equality 21/85.7 · Option 25/88.0 ·
  Guard 16/93.8 · Logical 22/86.4. Every one of the twelve rows, exactly. The +42.9 → +0.0
  dispatch-order lottery is gone.

### The honest number is 67.5% — but Giraffe's *true* number is 71.3%

Criterion 3 asked for a cold second opinion on the residual timeout tail. There isn't one, so the
whole scored set got the second opinion instead: **all 449 mutants replayed as cold one-shots**
(fresh process, whole suite, 60 s deadline; median 1.63 s, unmutated control 1.17 s exit 0).

**432 of 449 agree. The 17 that don't all point the same way — warm `Survived`, cold `Killed`.**
That is the *opposite* direction from the drift, which only ever fabricated kills, so it is a
different bug and this fix neither caused nor hid it. Every one of the 17 is a module-level F#
binding — `FormatExpressions.fs`'s `dict [ … ]` format-char table and its `guidPattern` /
`shortIdPattern` literals, plus `EndpointRouting.fs`'s `guidPattern` — i.e. code that runs **once
per process, in the module's initializer**. A warm worker ran it during the coverage pass, so
flipping `MUTANT_ACTIVE_ID` afterwards changes nothing the test can observe.

That is the first-touch class [#170](https://github.com/StuDevLabs/mutato/issues/170) already
built a remedy for, and it confirms itself independently: `--recheck` flags **18** mutants as
first-touch and reroutes them cold — the same 17, plus one the warm lane had already killed.

| view | killed | survived | score |
|---|---:|---:|---:|
| default warm run | 303 | 146 | 67.5% |
| all 449 cold-replayed | 320 | 129 | **71.3%** |
| `--recheck` (18 rerouted cold) | 327 | 122 | 72.8% |
| `--recheck`, less its 7 fabricated timeout-kills | **320** | **129** | **71.3%** |

Two independent methods land on the same 320/129. **So the "honest 67.5%" this document
established is itself 3.8 points low** — honest about the drift, which is what it was measuring,
but under-scoring 17 first-touch mutants at default settings. Any downstream comparison against
Giraffe should quote 67.5% for the default-settings engine and 71.3% for what the suite actually
kills.

The `--recheck` row carries its own footnote, and it is a live defect: 8 of its mutants died as
`coop-timeout`, and cold replay says **7 of the 8 are honestly `Survived`**. They are the same
287-covering-test rows that used 62% of their budget in the quiet default run — sized from an
*uncontended* coverage pass, then run alongside 11 cold one-shots. Fabricated kills from
contention, not from drift.

> **Diagnosed and fixed** — [#320](https://github.com/StuDevLabs/mutato/issues/320) /
> [#326](https://github.com/StuDevLabs/mutato/issues/326). The contention was real but it was not
> the root: `4 × Σbaseline` has no per-test dispatch term, so these rows never had the 4× headroom
> they appeared to. See [the contention squeeze](#the-contention-squeeze-2026-08-18) — the same
> `--recheck` run on the fixed engine reads **320 / 129, 71.3%**, with zero fabricated kills.

## The re-pin (2026-08-16)

[#301](https://github.com/StuDevLabs/mutato/issues/301). **Nothing moved — and the reason is not
that the harness under-exercised the bug. It is that no checked-in fixture can host it.**

A full `Engine.Tests` run on the fixed engine is **54/54 green**: the `KnownVerdicts` expectation
file and the ~30 verdicts pinned inline across the other fixtures all still read what they read
before [PR #311](https://github.com/StuDevLabs/mutato/pull/311).

The ticket named two candidate explanations for a null result — the harness never crossed the
budget floor, or the fix did not take. Neither is right, and the third is sharper.
[`WARM-HOST-DRIFT-DIAGNOSIS.md`](WARM-HOST-DRIFT-DIAGNOSIS.md) needs all three of a per-`RunTests`
`DiaSession` re-entry, an **F#-typed test assembly**, and a TPA-shadowed `FSharp.Core` version
skew. `tests/fixtures` contains **no F# project at all** — not one `.fsproj`, not one `.fs` file —
so the middle leg is missing from every fixture in the harness, and `KnownVerdicts` is in any case
a C# TUnit suite on the auto-selected host, which never touches the ObjectModel's symbol reader
either. The fixture is not a weak detector of this bug class; it is not a detector of it. That load
falls entirely on [#302](https://github.com/StuDevLabs/mutato/issues/302), which the diagnosis had
already told to build the triple deliberately.

### The pins are right — all 33 cold-replayed

The standing rule is that no verdict moves without a cold second opinion. Nothing moved, so there
was nothing to confirm; the rule went to the *whole* fixture instead, as the proof run did on
Giraffe. Every one of `KnownVerdicts`' 33 mutants was replayed as a cold one-shot:

```bash
MUTANT_ACTIVE_ID=<1..33> MUTANT_DEADLINE_MS=60000 \
  dotnet exec tests/fixtures/KnownVerdicts/KnownVerdicts.Tests/bin/mutato/Debug/net10.0/KnownVerdicts.Tests.dll
```

**33 of 33 agree with the warm run** — 25 Killed, 8 Survived, unmutated control exit 0 — and all 31
warm rows of `MUTATO_VERDICT_LOG` read `kind=res`, so there is no timeout tail here either.

That includes both `.cctor` sites, `Limits.Cap` and `Dormant.Seed`, which the proof run flagged as
the one shape that could be mis-pinned in the **first-touch** direction. They cannot be:
`Orchestrator` routes every `.cctor` mutant cold unconditionally, so the fixture's module
initializers have always been scored in a fresh process. Nothing else in `Verdicts.cs` holds
run-once state.

### One pin does move — in CI, intermittently, and the fix did not cure it

Scanning all 26 failed `engine-tests` runs of the last 200 (since 2026-08-02) for a verdict
mismatch finds **five**, every one in the inflating direction:

| date | run | branch | mutant | failing test | carries PR #311 | mechanism named |
|---|---|---|---|---|---|---|
| 2026-08-03 | 30824285354 | `main` | `Verdicts.cs:16 Arithmetic a - b` | `Audit_of_a_clean_fixture_…` | no | **yes — `coop-timeout`** |
| 2026-08-09 | 31300336383 | `m6d-blame-front-run` | `Verdicts.cs:47 String ""` | `KnownVerdicts_parity_…` | no | no |
| 2026-08-10 | 31442625124 | `main` | `Verdicts.cs:41 Boolean true` | `Full_run_reproduces_…` | no | no |
| 2026-08-12 | 31564348376 | renovate | `Verdicts.cs:41 Boolean true` | `KnownVerdicts_parity_…` | no (4h before the merge) | no |
| 2026-08-15 | 31854557136 | renovate | `Verdicts.cs:41 Boolean true` | `Full_run_reproduces_…` | **yes** | no |

All three mutants involved are pinned `Survived`, which is the only direction a fabricated kill can
take, and each is *provably* Survived from the fixture's own source: `Fallback_gap_value_never_asserted`
asserts `Fallback() == Fallback()`, so a mutant flipping the literal cannot fail it. So these are
not verdicts to re-pin — they are the harness lying, at roughly 2.5% of runs, and the drift fix did
not end it (1 occurrence in the 15 post-fix runs; far too few to say whether the rate moved).

**One of the five names its own mechanism, and it is a cooperative timeout.** The 2026-08-03
failure landed in `Audit_of_a_clean_fixture_reports_clean_and_changes_no_verdict` — the only test
in the set that runs `--audit`, so a second pass re-decided all 31 warm mutants and said what it
found:

```
isolation audit clean · 31 mutants re-decided in a second pass, no verdict changed · 1 flipped on timing, not isolation

note      : 1 audited mutant(s) flipped on timing, not isolation — verdict inferred from a budget, not observed:
    #2     Verdicts.cs:16:51                Killed → Survived   (cooperative timeout)

… 31/31 mutants  (5s, 1 coop-timeout, 0 hard-kill, 0 respawn)
```

That is the fabricated kill caught in the act: the first pass spent the budget rather than
observing a failing test, the second pass — same mutant, same tests, no isolation difference —
came back `Survived`, and the run's single `coop-timeout` is that mutant. The audit reports
without overwriting, so the report still read `Killed` and the assertion still fired. It is the
same class the proof run's `--recheck` footnote names: a per-test budget floored at 1 s, sized on
an uncontended coverage pass and then spent on a contended 4-vCPU runner
([#320](https://github.com/StuDevLabs/mutato/issues/320)'s class, in the warm lane rather than the
cold one).

**The other four are still undiagnosed.** They landed in `Full_run_reproduces_every_forced_verdict`
and `KnownVerdicts_parity_under_the_isolated_host`, neither of which audits, so their output is a
bare `expected Survived, got Killed` with no `kind` column — nothing there distinguishes a
coop-timeout from a real kill. Same direction and same three mutants as the audit case, which is
suggestive, but it is not evidence; and three local runs under 2× core-count synthetic load did not
reproduce any of them. So `KnownVerdictsTests` now captures `MUTATO_VERDICT_LOG` and attaches the
offending mutant's row to the assertion message: the next occurrence arrives with its `kind`
column, whichever test it lands in, and names the mechanism itself.

## The CI guard (2026-08-16)

Criterion 4, from [#302](https://github.com/StuDevLabs/mutato/issues/302). The re-pin above left
this ticket carrying the load alone: `KnownVerdicts` is not a weak detector of the bug class, it is
**not a detector of it**, because `tests/fixtures` had no F# in it and the diagnosis needs a triple.
So the guard is a new fixture pairing plus one test, and no new engine surface at all.

### The fixture leg — `RerunDrift.FSharp.XunitV2.Tests`

An F# library and an F# xunit-v2 suite alongside the four C# ones, generated by the same
`gen-fixture.py`. It satisfies all three legs of #298's triple, and getting each one right took a
failed attempt first — the details, and how to keep them true, are in
[`experiments/E39_RerunDrift/README.md`](../experiments/E39_RerunDrift/README.md). The two worth
repeating here, because both fail *silently*:

- **The `FSharp.Core` pin is load-bearing.** Unpinned, the SDK's implicit `FSharp.Core` under this
  repo's `global.json` is the same 10.1.x mutato ships — no skew, no failed bind, nothing
  reproduced, and a fixture that builds and passes while guarding nothing.
- **Closure classes are what force the bind**, because a base type is resolved at type load and
  every `fun x -> ...` derives from `FSharpFunc<_,_>`. A draft with records, unions, options and
  lists but no lambdas produced **exactly zero** failed binds.

### What the guard asserts: a count, not a duration

`RerunDriftGuardTests` runs 24 mutants of that pairing through one warm lane, twice, and reads
`MUTATO_BIND_TRACE`:

| | worst repeated MISS | resolved raises | verdicts | test wall |
|---|---:|---:|---|---:|
| shipped resolver | **0** | 4 | — | 18 s for both |
| `MUTATO_INJECT_NAIVE_RESOLVER=1` | **10,000**, all one name | 2 | identical to the control | |

Row 1 is the guard, and the assertion is a *shape*: no assembly name may come back unresolved more
than a handful of times. One miss is ordinary — discovery fires the handler before the host ALC has
loaded the test closure. A miss that recurs is the bug itself, because a failed bind is never cached
as an answer, so every reflection touch re-fails and the runtime pins a fresh `FileLoadException`
per attempt until GC is scanning a handle table that grows with every rerun.

Row 2 is the proof the guard can fail. `MUTATO_INJECT_NAIVE_RESOLVER` restores the pre-#311
resolver, so the run leaks real pinned exceptions in a real worker rather than a faked delay —
without it, a fixture that had quietly stopped reproducing would read exactly like a healthy
engine, which is not hypothetical: it is how this fixture behaved on its first draft. The verdict
column is a property worth pinning while both runs are in hand — **the leak changes no verdict at
this scale**, which is exactly why the score is a useless detector of it and the counter is a good one.

### Both timing shapes were measured, and both were rejected

**The 3× ratio the ticket proposed.** Measured on this fixture the injected fault costs **1.83×**
over 10 reruns on a quiet machine (86 ms → 167 ms, +9.3 ms/rep, +400 binds/rep). The 13× figure
belongs to Giraffe's ~1,400 F#-typed entries, against this fixture's ~400 binds a rerun. A 3× gate
therefore lets the real bug straight through at fixture scale, and tightening it toward 2× walks
into runner noise — the scar this repo already has.

**Asserting on the drift watch instead** looks categorical — a worker was recycled or it wasn't —
but it is the same gate wearing a hat: the detector's tolerance is an absolute 500 ms
(`DriftDetector.ToleranceAbsMs`), and this fixture's gentler slope only clears it on a loaded
machine. The first draft of this test asserted exactly that, and **passed only because the box
happened to be sitting at load average 270** (72 orphaned busy-loops from an earlier experiment);
on a quiet machine, with the leak fully live, it failed. Worth recording as the thing that nearly
shipped: a guard calibrated by accident against a busy machine is a guard that goes green on CI and
red on a laptop, or the reverse.

The drift watch is still asserted silent in the healthy half — it is mechanism-agnostic, so it
covers whatever *else* might make a reused worker slower, and at Giraffe's scale it fires long
before CI would. It is the belt to the counter's braces, not the primary signal.

The 40-rerun instrument stays manual, as intended: `drift-bench.py` with `--reps 40 --stats`, plus
`MUTATO_BIND_TRACE` for the per-raise detail, is what you reach for when investigating, not
per-commit.

### The same number, in the field (2026-08-19)

[#323](https://github.com/StuDevLabs/mutato/issues/323) →
[#334](https://github.com/StuDevLabs/mutato/issues/334). Everything above guards *this* repository,
over one fixture built to host the triple. A user's run has no fixture and no guard, and the band is
real: a worker can pile up ten thousand failed binds while the drift watch's 500 ms tolerance never
clears — that is exactly what the 1.83× row means — and before this, nothing said a word. So the
worker now reports it, on **the same measurement the guard asserts**: the worst repeated miss on one
assembly name, not the `binds` total (whose healthy floor is a property of the target, because it
counts the ordinary misses discovery fires before the host ALC has the closure).

**Threshold 100, and it is not CI's `< 5`.** That assertion is calibrated on a fixture we control;
this fires on unknown projects with their own resolvers, where crying wolf retires the signal before
the run that needed it. The evidence base is two points, 0 and 10,000, which is not enough to
calibrate anything finer — the same reason #302 rejected a ratio. The constant is
`BindMissOdometer.RecurringMissThreshold` (the resolver it lived in is gone with the classic worker, ADR 0003).

**The worker pushes; the orchestrator never asks.** A worker leaves three ways and only `ByeAsync`
can answer a request — recycle and crash both `Kill()` — so ask-at-teardown would lose the number for
exactly the workers that had the problem. One unsolicited `BIND <count> <assembly>` line, safe
because both orchestrator readers discard lines they were not waiting for, as `PRG` already relies
on. Each reader claims the notice *before* testing the prefix it is waiting for, because the
coverage pass reads with prefix `""` (any line) — tested after, a `BIND` would come back as an
ordinary reply and be dropped by a caller that has no idea what it is, losing every notice from
the one worker that runs the whole suite. For the same reason the tally is keyed on the **spawn**
rather than on the `Worker` handle: discovery runs before `READY`, and a worker that crosses on
its way to a crash never gets a handle — which is precisely the worker whose number matters. It is re-pushed at each further power of ten, so **the reported count is a floor at decade
resolution** (`1,000` means 1,000–9,999) and every surface says "at least". Without that, announcing
only on first crossing would make every report read exactly `100` — the threshold restated, not the
size of the leak, and the size is the whole information content.

**Report only.** The drift watch owns recycle. Duplicating the remedy on a mechanism-specific signal
would fire on targets whose resolver behaviour nobody has measured, which is #320's argument. Three
surfaces, no new ones: one live console note on the first worker to cross, one summary `note :` line
carrying the run's totals, and a trust-banner sentence that **also states whether any worker was
recycled in the same run** — accumulating quietly under the tolerance and accumulating loudly enough
to retire a worker are different stories about the same run. There is no JSON surface: `--json` is
the Stryker schema and carries no run-health fields. `STATS` gains `missrepeat=` beside `binds=`;
`MUTATO_BIND_TRACE` is unchanged.

No new fixture — `RerunDriftGuardTests` asserts the line present in the leaking half and absent in
the clean one, in the 18 s run CI already pays for. On that fixture the live note reads:

```
! a warm worker has asked for FSharp.Core, Version=11.0.0.0, Culture=neutral, PublicKeyToken=…
  at least 100 times and never got it. …
note      : 2 warm worker(s) repeatedly failed to bind an assembly (worst: FSharp.Core,
  Version=11.0.0.0, …, at least 1,000 times). …
```

The **version is in the name on purpose**: a skew is the actionable part of #298's triple, and the
simple name alone would drop the thing a user can fix.

## The contention squeeze (2026-08-18)

[#320](https://github.com/StuDevLabs/mutato/issues/320) →
[#326](https://github.com/StuDevLabs/mutato/issues/326). The `--recheck` footnote above — 8
coop-timeout kills, 7 of them honestly `Survived` — turned out not to be about contention at all.
`4 × Σbaseline` has **no per-test dispatch term**, so a wide-covering mutant's nominal 4× headroom
is really ~1.6×; the engine's own 1.83× oversubscription then crossed it. The fix is a static
per-test term in the prediction plus **unconditional requeue-once** on any coop-timeout.

**This is a one-off measurement of the fixed engine, not a gate.** Machine at load average ~6 with
the run's own 11 warm lanes + 18 cold one-shots on 12 cores — i.e. harsher than the 1.83× the model
assumes.

### The `--recheck` run, re-run on the fixed engine

| | pre-fix (2026-08-15) | post-fix (2026-08-18) |
|---|---:|---:|
| killed / survived | 327 / 122 | **320 / 129** |
| score | 72.8% | **71.3%** |
| coop-timeout kills | 8 (7 fabricated) | 5, **all requeued** |
| fabricated kills in the reported score | 7 | **0** |

**320 / 129 is the cold-confirmed set** — the number #300 established by replaying all 449 mutants
as cold one-shots, reached here at default settings for the first time. Each of the 5 timeouts got
its second reading and the two directions both survived it: **#30, #34 and #246 flipped to
`Survived`** (297 tests passed, 0 failed on the rerun — the timeout was the squeeze), while **#29
and #245 stayed `Killed`** with a genuinely failing covering test. Requeue-once withdrew the
fabrications and kept the real kills, which is the whole of what it is for.

The withdrawal reaches the ledger, not just the counters: the requeue resets the mutant to
`Pending` before it goes back on the queue, so only the second reading can finalise a verdict. If
that reading never comes — Ctrl-C drains the queue, or a burst recycle cannot spawn its replacement
lane — the mutant is reported unscored and outside the denominator, rather than the report
publishing the reading the engine had just declared untrustworthy.

### The term is real, and it is six times smaller than #320's arithmetic assumed

`perTestMs = (SuiteWallMs − Σ caseMs) / caseCount`, printed by every run now (`budget    : + 0.44
ms/test of dispatch in the prediction`). On Giraffe:

| | |
|---|---:|
| coverage pass wall / measured cases | 950 ms / 417 |
| **term as derived** | **0.44 ms/test** |
| what a warm rerun of 287 filtered tests actually pays | **~2.87 ms/test** |
| widest mutant's budget, main → fixed | 2276 ms → **2781 ms** |
| its quiet utilisation, main → fixed | 61% → **50%** |

#320 inferred 2.85 ms/test from the mutant pair and assumed the coverage pass would recover it. It
recovers about a sixth, because the coverage pass is **one unfiltered whole-suite run** while every
consumer spends the number on a **filtered rerun** that re-applies a filter and rebuilds its
per-test plumbing on every `RUN`.

It is still enough for the budget: 50% clears #320's ~55% fabrication line, and the quiet default
run reads **67.5% (303 / 146) with all 449 rows `kind=res`** — zero coop-timeouts, zero requeues,
zero recycles, budgets still floored at 1.5 s for 400 of the 449.

It is **not** enough for `DriftDetector.Score`, which #326 expected to fall under 1 and which reads
**~1.23** on a healthy wide mutant, down from 1.48. Latent rather than live — a window is 10
consecutive completed runs and Giraffe has ~12 mutants that wide over 11 lanes — but on a suite
where most tests touch most code it would recycle healthy workers every window.
[#329](https://github.com/StuDevLabs/mutato/issues/329) carries it; the unit test pinning 1.23 is
labelled a characterisation, not an invariant.

> **Superseded 2026-08-18 by [#329](https://github.com/StuDevLabs/mutato/issues/329) —
> [`WARM-HOST-RERUN-COST.md`](WARM-HOST-RERUN-COST.md).** The 2.87 ms/test above is not a
> per-test cost. Measured directly, per-test dispatch on this target is **0.66 ms/test** against
> the shipped 0.44, and the 1388 ms is `212 ms steady × 3.26 (a lane's cold opening RUN, which
> LPT hands to the widest mutant) × 2.0 (11 lanes on 12 cores)`. The 1.23 is that cold opening
> run under contention, not a healthy wide mutant: **twelve mutants of identical width and
> identical prediction score from 1.23 to −0.72 in one run, and at `--workers 1` none of the 449
> clears the band.** So the residual is not width and no per-test term fixes it.

> **Settled 2026-08-20 by [#336](https://github.com/StuDevLabs/mutato/issues/336) — see
> [the trend test](#the-trend-test-2026-08-20).** No per-test term ever had to fix it: the 1.23 is
> a level, and the watch no longer fires on levels. A whole window sitting at the contended
> reading — the case a level test could not survive — now reads a trend of 0.

## The trend test (2026-08-20)

[#333](https://github.com/StuDevLabs/mutato/issues/333) → [#336](https://github.com/StuDevLabs/mutato/issues/336).
The watch shipped firing on a **level** — the median of the last 10 scores over 1 — and
[#329](https://github.com/StuDevLabs/mutato/issues/329) established that contention is a level
too: a flat 2.0× multiplier across 428 Giraffe mutants. A median-of-10 cannot tell them apart,
and by [#320](https://github.com/StuDevLabs/mutato/issues/320)'s own argument recycle is the
wrong remedy for the flat case — it spends more of the resource that is already short.

What decided it is not the false-positive risk (measured below, and latent on both targets) but
the shape of the evidence: **the level test's only demonstrated true positive is monotonic, while
both its demonstrated false positives are levels.** A test whose signal and whose noise are the
same shape is not tight, it is lucky.

| | |
|---|---|
| statistic | `median(newest 5) − median(oldest 5) > 1` over the same 10-observation window, less the growth the window's own widths explain ([below](#a-difference-of-medians-is-not-enough-on-its-own)) |
| a worker's first completed run | **not scored** (it is a measurement of process startup) |
| tolerance band | **unchanged** at `500 ms + 0.10 × predicted` |
| burst rule, budgets | **untouched** |
| sensitivity floor | fires only above `1 ÷ (W/2)` = **0.2 bands/rep** ≈ 100 ms/rep |

Rejected: an OLS slope (one outlier swings the fire decision, which is what the median was picked
to prevent), Theil–Sen (a pairwise-slope loop against `DriftDetector`'s pure-arithmetic culture),
Mann–Kendall (no magnitude term — it would fire on a 2 ms/rep rise), a 20-window (Giraffe averages
~40 completed runs per lane and NSubstitute ~29, so it would fire at most once or twice per lane
and take twice as long to say anything), a looser second level test as a belt
([#302](https://github.com/StuDevLabs/mutato/issues/302)'s uncalibratable-off-two-points shape),
and a self-anchored level (fires *permanently* once the machine gets busier mid-run).

**The floor is written down, not asserted away.** #259's own 150 ms/rep clears 0.2 bands/rep by
1.5×; a hypothetical 30 ms/rep leak does not, and accumulates ~1200 ms over a 40-rerun lane —
under the 1500 ms budget floor, but not comfortably under a tight budget. That residual is the
known cost of this window and is pinned as a test.

### The first-run exclusion is a slot, not an immunity

#333 argued that scoring a worker's cold opening run would inflate the first half and therefore
*suppress* a real rise. The direction is right and the magnitude is not, which is worth recording
because the number is smaller than the decision claimed: **the median is outlier-immune, so an
18-band opening observation moves the oldest half's median by exactly one rank**, and it has
rolled out of a 10-window by the run after the one where it could matter. On the injected series
the excluded and the scored detector fire on the *same* run.

What the exclusion actually buys is that the window spans ten **real** reps instead of nine, and
that the one observation guaranteed to be unrepresentative (#329: a freshly-spawned lane's opening
`RUN` costs 3.26× steady state on the widest covering set and 19× on a narrow one, and LPT hands
that slot to the widest mutant in the catalogue) is not one of the ten. Its direction is the
safety property: the excluded run is always the **oldest**, so scoring it could only ever lower
the trend — a cold opening run cannot fabricate one.

### The cold-open property, stated rather than left an accident

On a target with seconds of one-time cost, the first mutant in **every** lane can coop-timeout on
the opening `RUN` alone. **Requeue-once rescues each of them**, because the retry is placed at the
tail of the queue and therefore lands in a now-warm worker — the same mechanism, and the same
single retry, that a genuine hang re-times-out through and keeps its `Killed`. Lane priming is
explicitly **not** the remedy: it was retired for static-state contamination
([#170](https://github.com/StuDevLabs/mutato/issues/170)'s class), and re-introducing it to buy
wall time would trade correctness for speed.

### The false positive finally has a test

The level test's false positive never had one. A flat series — every observation clearing the
band, which is exactly what the old test fired on — now reads a trend of **0**, and so does a flat
2.0× multiplier over covering sets of wildly different width. The `DriftWatchTests` E2E needed
**no new fault and no new arithmetic**: `MUTATO_INJECT_DRIFT_MS` is already monotonic, so with the
first run excluded the window holds runs 2–11 (first-half median 0.96, second-half 2.16, a rise of
1.20) and the recycle lands on run 11 instead of run 10. Only its comment moved.

### A difference of medians is not enough on its own

Found in review of [PR #338](https://github.com/StuDevLabs/mutato/pull/338), before it landed, and
worth recording because the first version of this section got it wrong: it claimed the *band* is
what makes covering sets of different width comparable. The band makes their **jitter** comparable.
It does not make the score independent of the prediction, and under a flat multiplier the score is
not flat at all:

> `Score = overshoot × Leverage(predicted)`, where `Leverage(p) = p ÷ (500 + 0.1p)`

A multiplier holds `overshoot` constant by definition, so **every bit of variation it produces
across a window is leverage** — which runs from 0.04 on a 20ms covering set to 3.75 on a 3s one,
because the band's absolute half stops being the binding term. A window whose predictions *ascend*
therefore reads a pure 2.0× as growth: on `[20, 40, 60, 75, 120 | 200, 500, 900, 1500, 3000]` the
half-medians are 0.12 and 1.53, a rise of **1.41 > 1**, with nothing drifting. The shuffled series
the first test used passed only because it was shuffled.

Ordered is not a hypothetical shape. The **isolation audit's queue is deliberately SPT/ascending**
([#170](https://github.com/StuDevLabs/mutato/issues/170) — it must not reproduce the first pass's
lane composition), and a floor-tied primary queue can take it too. So under contention the shipped
statistic would have recycled healthy workers in the audit pass and put a drift note on a run that
had none — the [#302](https://github.com/StuDevLabs/mutato/issues/302) CI guard asserts those
counters are zero.

The fix subtracts the growth the widths already explain: `trend = growth(score) − overshoot ×
max(0, growth(leverage))`. It cancels **exactly**, not approximately — medians commute with a
positive scale, so under a flat multiplier `median(score) = overshoot × median(leverage)` in both
halves — and it cancels for **any** multiplier, because the overshoot is priced from the window's
own median rather than from #329's measured 2.0×.

Three properties of that correction, all of them costs or bounds rather than claims:

- **One-directional.** Both factors are clamped at 0, so it can only ever *withhold* a fire. Under
  LPT the widths descend, the leverage growth is negative, and an unclamped subtraction would add
  its magnitude — the same bug mirrored, fabricating a recycle out of queue order.
- **Dull where the widths rise.** In a window whose widths are rising, real drift is subtracted
  along with the multiplier. The window slides, so the next one whose widths are flat or falling
  sees that drift undiminished.
- **A residual under the absolute allowance.** The overshoot is estimated only from predictions
  ≥ 500ms, because below that a ratio is not a multiplier — a 5ms covering set carrying 300ms of
  fixed dispatch reads 60×, and pricing the correction off that would silence the watch on exactly
  the fast suites #259 was found on. A window with no qualifying observation gets no correction and
  needs little: under the allowance leverage spans at most 0.91, so an ordered flat multiplier
  there cannot reach the threshold below **~2.1×** — above the 2.0× #329 measured, and the residual
  this design accepts.

## What follows

1. ~~**Find and fix the per-rerun drift.**~~ **Done** — [#298](https://github.com/StuDevLabs/mutato/issues/298)
   diagnosed it and [PR #311](https://github.com/StuDevLabs/mutato/pull/311) fixed it; see the fix
   note at the top. The paragraph below is what was known before that. ~~Unknown whether it is mutato's `VsTestWorker`, the
   xunit.v2 adapter re-entry, or something both share; unknown whether the MTP / xunit-v3 /
   tunit-direct hosts drift too.~~ Answered in part by
   [`WARM-HOST-DRIFT-PER-HOST.md`](WARM-HOST-DRIFT-PER-HOST.md): **no host drifts, one target
   does.** `VsTestWorker` is flat on three other targets including two through the same adapter,
   and the MTP / xunit-v3 / tunit-direct hosts are flat everywhere measured. The degradation is
   process-wide (a whole-suite pass after 40 reruns costs 8.5× its first) and tracks a
   monotonically growing heap, with assembly and load-context counts pinned. What accumulates is
   [#298](https://github.com/StuDevLabs/mutato/issues/298).
2. ~~**Make the budget self-referential.**~~ **Overturned, then done differently.** Sizing a
   mutant's budget from unmutated per-test durations is what let a host-side cost be charged to
   the mutant — but once the accumulation itself was fixed,
   [#296](https://github.com/StuDevLabs/mutato/issues/296) concluded that absorbing drift into the
   budget would *re-create the invisibility*. Budgets stay baseline-sized and tight; the guard is a
   per-worker drift detector that recycles the worker and says so
   ([#297](https://github.com/StuDevLabs/mutato/issues/297),
   [PR #318](https://github.com/StuDevLabs/mutato/pull/318)). ~~And something in CI that fails if
   the class returns.~~ **Done** — [#302](https://github.com/StuDevLabs/mutato/issues/302), an F#
   fixture pairing that can actually host the bug plus a two-directional test over it; see
   [the CI guard](#the-ci-guard-2026-08-16).
3. **Re-baseline every warm-host percentage.** Mutant *counts* are unaffected — this touches
   verdicts only, so every disposition made on collected/dropped/reverted counts stands. Every
   disposition made on a kill percentage needs re-reading.
   ~~[#301](https://github.com/StuDevLabs/mutato/issues/301) (re-pin `KnownVerdicts`)~~
   **done — [nothing moved](#the-re-pin-2026-08-16), because the fixture cannot host this bug
   class.** ~~Still open: [#303](https://github.com/StuDevLabs/mutato/issues/303) (caveat the
   published percentages)~~ **done 2026-08-17 —
   [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md)**, which carries both components
   (the drift *and* the first-touch under-scoring) and gives every scored document in the repo a
   verdict under the exposure rule. Of the 31 documents publishing a percentage measured on a
   target, **four carry this bug** — all F#, all Giraffe-or-Expecto under `vstest` — and the rest
   are cleared by date, host or the absence of an F# bind. The thirty-second is *this* document,
   whose pre-fix tables are the bug rather than a victim of it. Re-measuring the affected ones
   stays [#260](https://github.com/StuDevLabs/mutato/issues/260)'s.

   **"Cleared of this bug" is not "stable", and one document says so out loud.** Fantomas.FCS's
   scoped `LexFilter.fs` scores are cleared here — NUnit3, measured flat — and still fabricate
   kills on provably-equivalent mutants, 10 in one sitting and 19 in another. That was written up
   as this drift and is now reclassified to the first-touch class or
   [#320](https://github.com/StuDevLabs/mutato/issues/320)
   ([`FSHARP-CORPUS.md`](FSHARP-CORPUS.md) §2). Nothing in it moves the localisation above: it is
   not a rerun-ordered slowdown, and this host+adapter pairing was measured flat over 30 reruns.
