# Spike: an infection screen in the coverage pass

**Status: no-go (2026-12-15).** Only this write-up and the scripts in `experiments/E980_InfectionScreen/`
are kept. The prototype, behind `MUTATO_SCREEN`, was removed before merge; it is in commit `734650b0`
on PR #991.

**The question.** Major-style conditional mutation: during the coverage pass, work out the
original's and each mutant's value at every operator site, and record per (mutant, test) whether
they ever differ. A mutant whose value never differs ("never infected") can't change what any test
sees. It could be skipped and reported as "needs a new input". A survivor that was infected is
reported as "needs an assertion" instead. Is that worth building?

## Answer

| go bar | result | verdict |
|---|---|---|
| never infected ≥10% of covered mutants, on ≥2 suites | 0–5.8% on 6 suites (Polly 0%, Kevlar 0.8%, Shouldly 2.8%, Humanizer 3.3%, Fluid 3.9%, DTP 5.8%) | **no** |
| 0 unexplained disagreements | every kill of a never-infected mutant is explained, but one is a **real miss** (DTP, a race), and the screened weave itself adds ~200 false kills on Fluid | **no** |
| coverage-pass cost below the run time saved | on paper yes: the never-infected mutants cost 0.4–1.8% of lane time, against +0–47% on the coverage pass (+20 s on Humanizer). Measured end to end, the saving is below run-to-run noise | **marginal** |

The share is low for a structural reason. Only binary operators whose operands both versions
evaluate the same way can be screened. That is 19–42% of covered mutants. Within that, equality
(`==`/`!=`) is always infected: it flips on every evaluation. Never-infected mutants are almost
all boundary comparisons (`<`↔`<=`, 8–25% of covered comparisons) and a few `&&`/`||`. Statement,
call, return, string and LINQ mutants are out of scope by design, and they are most of the
catalog.

What a screen *would* give is a better survivor message. Of the screened survivors, the split
between "needs input" and "needs assertion" is 63:83 on Shouldly, 359:425 on Humanizer and
265:348 on Fluid. That is a report feature, though. It doesn't need the skip, and it doesn't
need the go bar.

## How the prototype works

`MUTATO_SCREEN=1` changes what csc-mutato weaves at a binary operator site (`Screen.cs`). The
site still gets its usual schema, with the same mutant arms and ids. Only the original arm
changes: it binds each operand once with a pattern variable and, while the coverage pass runs,
computes each mutant's value from the bound operands:

```csharp
// a < b, mutants a <= b and a >= b
IsActive(7) ? (a <= b) : IsActive(8) ? (a >= b) :
  (a is var l7 && b is var r7)
    ? (MutantContext.Screening
        ? MutantContext.Screen(7, l7, r7, (x, y) => x < y, (x, y) => x <= y, (x, y) => x >= y)
        : l7 < r7)
    : throw new InvalidOperationException()
```

- `Screen` runs the original lambda and then each mutant lambda on the same operand values. A
  mutant is infected if its value differs (floating point compares bits, so NaN equals NaN and
  −0.0 differs from 0.0), or if one version throws and the other doesn't, or if both throw
  different exception types. The original's exception is rethrown unchanged.
- The lambdas capture nothing, so the compiler caches them. `Screen` is unrolled per arity (1–3
  mutants), so a warm screened site allocates nothing. The first version did allocate (an array of
  delegates and boxed values). That turned Humanizer's baseline red: two `DoNotAllocate` tests saw
  48,000 bytes. A test now pins 0 bytes.
- `&&` and `||` short-circuit, so the mutant (`&&`↔`||`) may read an operand the original skips,
  or the reverse. The weave screens them by hand. When the left operand already decides the result,
  the mutant's value is known without the right operand. Otherwise the right operand runs once and
  both values come from it. If the right operand throws or never returns, an open counter is still
  up at the end of the pass, and the mutant counts as infected ("assumed").
- Refused (woven as before): more than 3 mutants at the site, a user-defined operator, `dynamic`,
  pointers, ref structs, an operand that declares a variable, a `#if` inside the site, or C# below
  7.3.
- Constant operands stay inline. `u < 1` on a `uint` compares as `uint` only while the `1` is a
  constant, so binding it to a variable would change the code.
- The runtime records, per test, which screened mutants were infected, and the worker writes them
  next to the coverage file (`.infect`). With `MUTATO_SCREEN=skip`, the CLI then scores a covered
  mutant with an empty infection set as Survived ("never infected: … a new test input is needed")
  without running it.

The rewriter tests weave every snippet both ways. All 418 tests pass with the screen forced on.
`InfectionScreenTests` checks the parts specific to the screen:

- the same catalog, screened or not;
- every mutant behaves the same over an input grid;
- a reached-but-not-infected (mutant, input) pair gives the original's outcome;
- 0 bytes allocated when warm.

## 1. How many covered mutants are never infected?

Screened runs (`MUTATO_SCREEN=1` or `=skip`). Clones and arguments are those of the A/B runs for
#863/#871. Fluid and DTP were screened once. Polly, Kevlar and Shouldly were screened 2–3 times, and
the never-infected set was the same mutants every time.

| suite | covered | screenable | never infected | % of covered | % of screened | survivors: needs input / needs assertion |
|---|---|---|---|---|---|---|
| Polly.Core (xUnit) | 476 | 98 | 0 | 0% | 0% | 0 / 3 |
| Kevlar (TUnit) | 2,888 | 559 | 22 | 0.8% | 3.9% | 22 / 92 |
| Shouldly (xUnit) | 2,238 | 733 | 63 | 2.8% | 8.6% | 63 / 83 |
| Humanizer (xUnit) | 10,938 | 4,642 | 360 | 3.3% | 7.8% | 359 / 425 |
| Fluid (xUnit) | 6,965 | 2,773 | 275 | 3.9% | 9.9% | 265 / 348 |
| DedicatedThreadPool "DTP" (xUnit) | 104 | 40 | 6 | 5.8% | 15% | 5 / 16 |

By operator, never infected as a share of covered:

| operator | Humanizer | Fluid | Shouldly | Kevlar |
|---|---|---|---|---|
| comparison | 353 / 2,180 (16.2%) | 242 / 1,234 (19.6%) | 48 / 308 (15.6%) | 18 / 220 (8.2%) |
| logical `&&`/`||` | 3 / 765 (0.4%) | 18 / 505 (3.6%) | 15 / 202 (7.4%) | 2 / 171 (1.2%) |
| arithmetic | 4 / 1,198 (0.3%) | 15 / 704 (2.1%) | 0 / 103 | 2 / 126 (1.6%) |
| equality, bitwise | 0 | 0 | 0 | 0 |

## 2. Soundness: never infected, yet killed

A never-infected mutant can't change what the code under test computes on the inputs the coverage
pass saw. If the mutant run is deterministic and sees the same inputs, it can't kill. Every kill of
a never-infected mutant in a screened run, or in the plain runs of the same series, was traced.

| suite | never-infected kills | cause |
|---|---|---|
| Polly | 0 | |
| Kevlar | 4 over 4 runs | timing: a `MutationTimeoutException` on a rate-limiter queue test, a different mutant in each run, each Survived in the other runs |
| Shouldly | 1 over 5 runs | lane noise: an `IndexOutOfRange` in a warm lane, in 1 of 5 runs |
| Humanizer | 1 (3 with the earlier prototype) | the flaky test `SingularizeSpandicesPreservesMatchedCapitalization` (below), which kills a different set every run; once a fresh-worker timeout in 1 of 5 runs |
| Fluid | 10 | 6 deadline kills of equivalent mutants (mutato false kills); 3 from the screen's own frame growth; 1 flaky (below) |
| DTP | 1 | **a real miss**: a race (below) |

**Fluid's deadline kills (6).** For example, `initialCapacity < 0` → `<= 0` in `BufferFluidOutput`'s
constructor. The screen is right: nothing in the suite or the library passes 0 (the option defaults
to 16 KiB), so both versions are false. These are equivalent mutants on this suite. Each site is
covered by ~1,800–3,300 tests, nearly the whole suite. Every kill of them, in 9 earlier plain runs
and in this one, is a deadline kill:

- an `OperationCanceledException` at the cooperative deadline;
- an exit-87 overstay;
- or a timeout re-scored alone.

The "killing" test is different every time. A plain re-run of their files with `--timeout 60`
killed them the same way, because that flag only caps the computed budget. Plain Fluid kills all
~110 mutants covered by ≥2,500 tests in each of three runs. This is a pre-existing mutato false kill
on Fluid's whole-suite mutant runs, not a screen error. The screen is what exposed it: a deadline
kill of a never-infected mutant is a false kill by construction.

**Fluid's frame growth (3, and ~200 more).** The screened original arm declares pattern variables
and calls through a delegate. Each variable is a local of the enclosing method, so, most likely,
every frame of Fluid's recursive renderer gets bigger. `RecursionDepthTests.ShouldNotOverflowTheStackWithRecursiveIncludes` expects Fluid's own
depth-limit exception. In the screened build, mutato's stack guard (`MutationStackException`) fires
first. In the screened run that test killed 201 mutants, against 0–1 in four plain runs. The
screen's arms are inert outside the coverage pass, but their locals aren't. A real design would
have to move the screened arm into a helper method (one frame, not a bigger one) or weave it only
into the coverage build.

**Fluid `ch <= 'Z'` → `< 'Z'` (1).** No test identifier contains `Z`. The mutant is killed in 7 of 9
earlier plain runs, but by a different test each time: a `TypeInitializationException`, an
`Assert.Fail` in a golden test, or a failure carried over from another mutant. It survived the other 2.
It is covered outside any test context (`*`), so it's in code that runs during type
initialization. This is cold-start flakiness, not infection.

**DTP: a real miss (1).** `UnfairSemaphore.MaxWorker - count` → `+ count` in
`DedicatedThreadPool`. In the coverage pass `count` was 0 every time, so `-` and `+` agreed. Mutant
runs crash the worker (a `Debug.Assert` on the spinner count → SIGABRT) in 14 of 16 runs on record.
`count` is the number of outstanding requests, and whether it's non-zero depends on thread
scheduling. The screen sees one schedule. On racy code, "never infected" doesn't mean "this suite
can't kill it". `=skip` would have turned a reliable kill into a survivor.

**Humanizer's inflection race.** Three inflection tests (`SingularizeSpandices…`,
`InflectionsPreservePodiumWordBoundaries` and `PluralizePreservesAlternatePlurals…`) failed in 2 of 5
screened baselines and in none of 8 plain ones. That sent the run to a red baseline. The screened
code is deterministic for given inputs, and the same build passed 3 times. So this is a timing or
ordering race in the suite that the slower screened pass hits more often (`Vocabularies.Default` is
a `Lazy` with `PublicationOnly`). The same tests are behind the flaky never-infected kills above.

**Per-test narrowing is unsound too.** One extension of the screen is to run only a mutant's
infecting tests (on average 0.88–0.96 of its covering tests; under 1 for 12–21% of mutants). It
fails on shared state. Kevlar's `KevlarMetricEnrichment.cs:174` (`-`→`+`) is killed in every run
by a test that never infects it: an earlier test corrupts a shared `_enrichers` array under the
mutant, and the later one trips over it. Skipping whole mutants is safe from that. Narrowing their
tests isn't.

## 3. Coverage-pass cost

A series per suite: plain, skip, screened, plain, interleaved, on the same tool, each under the
shared timing lock. Coverage is the first (serial) pass. Build is a fresh instrumented build; the
instrument cache holds one entry, so a screened build that follows a plain one misses it.

| suite | coverage wall, plain → screened | coverage CPU, plain → screened | wrapper rewrite+backstop+csc, plain → screened |
|---|---|---|---|
| Polly | 4.3 → 4.3 s | 1.9 → 1.9 s | 2.3 → 2.2 s |
| Kevlar | 19.6 → 20.0 s (+2%) | 7.0 → 7.9 s (+12%) | 2.8 → 3.4 s (+19%) |
| Shouldly | 2.9 → 3.9 s (+34%) | 4.75 → 6.25 s (+32%) | 2.7 → 3.1 s (+12%) |
| Humanizer | 43.3 → 63.6 s (+47%) | 45.5 → 66.0 s (+45%) | 10.0 → 12.3 s (+22%) |
| Fluid (other tool, under load) | 4.1 → 6.6 s | 20.6 → 30.1 s | n/a |

The coverage pass is Debug code with the code under test optimized, and every screened evaluation
calls `Screen` through 2–4 cached delegates. Humanizer screens 42% of its covered mutants on hot
number-to-words paths, so it pays the most. On Humanizer that also pushes the coverage pass over the
60 s line above which the recheck pass is skipped by default. In the plain runs that pass rerouted 10 first-touch
mutants to cold runs, so the screen also costs some precision there.

## 4. Wall and CPU saved

What `=skip` could save is the lane time the plain runs spent on the mutants the screen calls never
infected, joined by site:

| suite | never infected | their share of plain lane time | coverage cost of the screen |
|---|---|---|---|
| Polly | 0 | 0% | ~0 |
| Kevlar | 22 | 0.4% (10.4–10.6 lane-s) | +0.9 CPU-s |
| Shouldly | 63 | 0.9–1.0% (18–20 lane-s) | +1.5 CPU-s, +1 s serial wall |
| Humanizer | 360 | 1.6–1.8% (459–527 lane-s) | +20.5 CPU-s, +20 s serial wall |
| Fluid | 275 | 0.2–2.3% (140–2,098 lane-s), most of it deadline false kills | +9.5 CPU-s |
| DTP | 6 | 4.8% (11–15 lane-s, a 40 s run) | ~0 |

On CPU, the saving beats the cost on every suite with any never-infected mutants. On wall, lane time
is spread over 8 workers while the coverage pass is serial. Humanizer saves ~60 s of lane wall for
20 s of coverage wall.

Measured end to end, it disappears in the noise:

| suite | plain wall | skip wall | plain CPU | skip CPU |
|---|---|---|---|---|
| Polly (nothing skipped) | 40.2 / 38.8 s | 41.3 s | 86 / 83 s | 98 s |
| Kevlar (22 skipped) | 344 / 335 s | 306 s | 902 / 780 s | 859 s |
| Shouldly (63 skipped) | 102 / 115 s | 115 s | 653 / 705 s | 683 s |
| Humanizer (360 skipped) | 383 / 353 s | 365 s | 3,896 / 3,797 s | 3,765 s |

Two plain runs differ by 3–13% on wall and up to 14% on CPU. The predicted saving is 0.4–1.8%.

## What would change the answer

- **More screenable operators.** Unary minus, `!` and the forced-conditional bare ternary are
  value mutants with the same shape. Each would add some never-infected mutants, but not at the
  rate needed. Return-value and statement mutants are out of scope: their "value" is a control
  transfer, and that needs Major-style state comparison, not a value compare.
- **Use it as a report signal, not a skip.** Infection splits survivors into "needs input" and
  "needs assertion" (about 45:55 on Shouldly, Humanizer and Fluid). It's safe as a hint, because a
  wrong label can't change a verdict. It would need three changes:
  - the screened arm moved into a helper method, so frames don't grow;
  - the screen woven only into the coverage build, so mutant runs see the plain weave;
  - a cheaper `Screen` on hot paths: Humanizer's coverage pass +45% is too much for a message.
- **A false-kill detector.** A deadline kill of a never-infected mutant is a false kill. On Fluid,
  that flagged 6 equivalent mutants that mutato kills every run. The same check doesn't need the
  skip either.
- **Determinism.** The DTP miss means a skip is only safe on code whose operand values don't
  depend on scheduling. Mutato can't tell that from the outside.

## Reproduce

The prototype is in commit `734650b0` (PR #991, branch `issue-980-own-runtime-spike`):

- `src/Mutato.CscWrapper/Screen.cs`: the screened weave; `Binary.cs` calls it.
- `src/Mutato.Runtime/MutantContext.cs`, section "Infection screen": `Screening`, `Screen`,
  `ScreenEnter`/`ScreenValue`/`ScreenAssumed`, and the `Infection` table.
- `src/Mutato.Agent/WarmHostLoop.cs` writes `.infect`; `CoverageMap` reads it; `SuiteRoutes` skips.
- `EnvKnobs`: `MUTATO_SCREEN` (`1` or `skip`) and `MUTATO_SCREEN_DUMP`. The instrument cache key
  includes the screen flag.
- `tests/Rewriter.Tests/InfectionScreenTests.cs`.

`experiments/E980_InfectionScreen/` has the run, analysis and costing scripts, the clones' SHAs and
the tables' raw output (`results/`).

## An earlier attempt

An earlier attempt (local branch `infection-screen-spike`) wove `ScreenOn ? Screen(l, r, ids) :
chain`, which copied operands into a call. Its numbers agree:

- never infected as a share of covered: Polly 0/476, Kevlar 26/2,888 (0.9%), Shouldly 60/2,238
  (2.7%), Humanizer 388/11,253 (3.4%);
- 4 never-infected kills, all from the same flaky tests as above.
