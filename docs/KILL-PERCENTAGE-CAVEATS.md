# How to read a published kill percentage

Written 2026-08-17 for [#303](https://github.com/StuDevLabs/mutato/issues/303), the last ticket
on map [#293](https://github.com/StuDevLabs/mutato/issues/293). Every scored run this repo has
written up is listed below with one verdict: **could the rerun drift have inflated it?** Two
things can move a published percentage away from what the mutants earned, and they push in
**opposite directions** — so "the number is probably a bit high" is not the reading.

This document is a caveat, **not a re-measurement**. Nothing here re-runs a target.

> **Update 2026-08-21 — [#260](https://github.com/StuDevLabs/mutato/issues/260) has now done the
> re-measurement, and three of the four F# rows below are settled.** Giraffe re-scores at
> **67.5%** (against the 80.2–90.0% band recorded across its documents), Fantomas.Core at
> **80.9%** over a corpus #237 grew 2.4× (it was never drifted; the move is the corpus),
> Fantomas.FCS's `LexFilter.fs` is re-read in [`FSHARP-CORPUS.md`](FSHARP-CORPUS.md) §2, and
> **FsToolkit's "candidate" row resolves to _no_** — the bind trace shows one resolved raise per
> worker and no recurring miss, so #298's mechanism never had anything to accumulate on that
> pairing. FsToolkit is the one target that could not be re-scored: it no longer starts a worker
> at all ([#340](https://github.com/StuDevLabs/mutato/issues/340)). The corrected per-row figures
> live in [`ROADMAP-MUTATORS-FSHARP.md`](ROADMAP-MUTATORS-FSHARP.md); **the C# half of the table
> below is untouched and still uncorrected — it is cleared by the exposure rule, not re-run.**

**What is not affected, at all, in either direction:** mutant counts, drop rates, whole-file
reverts, parse-gate and backstop reverts, density (mutants per line), site counts and catalog
diffs. Both problems below move **verdicts**. Every disposition resting on a count stands as
written.

**Wall-clock timings are not on that list.** Direction 1 was itself a clock — cost accumulating
inside the host — so on an exposed run it inflated the wall as well as the verdicts: the same
Giraffe warm phase reads **286 s pre-fix and 3.1–3.4 s post-fix**
([`WARM-HOST-DRIFT.md`](WARM-HOST-DRIFT.md#the-proof-run-2026-08-15)). Treat any timing
published by one of the exposed runs below — Giraffe's; **not FsToolkit's, whose adapter was
measured on 2026-08-21 as not re-entering** — as an upper bound against an engine that no longer
exists. Timings from every
other run stand, cleared by the same exposure rule that clears their percentages, and direction
2 moves no clock at all.

## Direction 1 — the rerun drift inflated *some* runs (fixed 2026-08-12)

A warm worker reusing one process across mutants got ~0.15 s slower on every rerun
([#259](https://github.com/StuDevLabs/mutato/issues/259)). Budgets are sized from the
*unmutated* coverage pass and have no term for it, so past the crossover the host fabricates
`Killed (cooperative timeout)` on mutants doing nothing wrong. On the one target where it was
measured end to end — Giraffe, 449 mutants — the default-settings score read **85.1% against an
honest 67.5%**, and **62 of 449 mutants flipped verdict between two runs of byte-identical
code**.

Two properties of the inflation matter more than its size:

- **It is allocated by dispatch order, not by the mutant.** Per-operator inflation ranged **0 to
  +42.9 points** across the twelve rows of one run, and which rows got hit changed between runs
  (Char read 75% in one run and 100% in the next, against an honest 50%). So **comparing two
  rows inside one affected run is no safer than the absolute figure.**
- **On an exposed target, a slower suite is *less* inflated, not clean.** The `4 × baseline`
  budget just postpones the crossover. (This says nothing about a target the exposure rule below
  clears — Fantomas.Core is slow *and* clean, and was measured so.)

Fixed by [PR #311](https://github.com/StuDevLabs/mutato/pull/311) — the worker's last-chance
assembly resolver now resolves instead of re-failing, so nothing accumulates. A per-worker drift
detector recycles a worker that starts to drift ([PR #318](https://github.com/StuDevLabs/mutato/pull/318)),
and CI fails if the class returns ([PR #322](https://github.com/StuDevLabs/mutato/pull/322)).
Mechanism: [`WARM-HOST-DRIFT-DIAGNOSIS.md`](WARM-HOST-DRIFT-DIAGNOSIS.md); measurement and score
arithmetic: [`WARM-HOST-DRIFT.md`](WARM-HOST-DRIFT.md).

### The exposure rule — which runs could carry it

This is the part that lets a reader stop worrying about most of these documents. The bug needed
**all three** legs ([diagnosis §the chain](WARM-HOST-DRIFT-DIAGNOSIS.md)), and a run missing any
one of them cannot carry it:

1. **`--host vstest`.** The trigger is the TestPlatform ObjectModel's `PortableSymbolReader`,
   which only the in-process VSTest host touches. The native xUnit, MTP and `tunit-direct` hosts
   never load it. **The `vstest` host did not exist before 2026-07-14** (`2adc1a9`,
   [PR #72](https://github.com/StuDevLabs/mutato/pull/72)) — so no run written up before that
   date can carry the drift, whatever it ran on.
2. **An adapter that rebuilds a `DiaSession` per `RunTests`.** xunit.v2's
   `xunit.runner.visualstudio` does. **NUnit3's adapter does not** — which is why Fantomas.Core
   (2,840 NUnit tests over F#) and NSubstitute (780) are flat under the same host.
3. **A test assembly whose references the worker's TPA shadows at a lower version.** In practice
   `FSharp.Core`: mutato's worker ships its own 10.1.0.0 (the F# front-end's) and an F#-typed
   test assembly asks for 11.0.0.0, which a TPA pin cannot satisfy. A C#-only test closure
   resolves against the TPA and never raises the failing bind.

Empirically this held across **24 rerun series over 12 test suites and all four warm hosts**:
only Giraffe under `vstest` drifts ([`WARM-HOST-DRIFT-PER-HOST.md`](WARM-HOST-DRIFT-PER-HOST.md)).

> This supersedes the conservative reading recorded in
> [`WARM-HOST-DRIFT.md`](WARM-HOST-DRIFT.md#why-it-is-a-bias-not-noise--and-why-it-is-not-confined-to-giraffe)
> on 2026-08-11 — *"which targets do is not predictable from the host, so any warm percentage may
> be inflated"*. That was written before the mechanism was known. It **is** predictable now.

## Direction 2 — first-touch mutants are mis-scored at default settings (still live)

Unfixed, opt-in to remedy, and **not** what map #293 was about — it is
[#170](https://github.com/StuDevLabs/mutato/issues/170)'s line, recorded here because it lands on
the same numbers and pushes the other way.

A warm lane drains many mutants through one process with no state reset. Any state the code
under test — or a dependency — caches at **first touch** is frozen by whichever mutant gets
there first: that mutant's mutation takes effect and can falsely kill every equivalent mutant
behind it, while every later one finds the cache already full, goes inert, and is falsely
reported `Survived`. **Both error directions come from this one set**, and it is a property of
default settings, not of any bug this map fixed:

- **Under-count, F#, measured on Giraffe.** The post-fix proof run cold-replayed all 449 mutants:
  17 read warm-`Survived` / cold-`Killed`, every one a module-initializer site the coverage pass
  had already run. **Giraffe's true kill rate is 71.3%, not the 67.5% this repo has been calling
  honest** — the "honest" figure was honest about the drift, not about this.
- **Over-count, C#, measured on the CSLA reproduction.** Default 11-lane runs scored **41.1%**
  with 10 of 200 canaries falsely `Killed`, against **40.0%** with the contamination removed, and
  **19–20 of 1,000 verdicts flipped between two runs** of the same code
  ([`REALWORLD-CSLA-ISOLATION.md`](REALWORLD-CSLA-ISOLATION.md)).
- **F# targets are exposed more than C# ones.** `Orchestrator` routes every mutant whose method
  is `.cctor` to the cold one-shot lane unconditionally, and `csc-mutato` tags static-constructor
  sites with that name — but `fsc-mutato` emits no `.cctor` tag at all, so F# module initializers
  stay in the warm lanes. That is exactly the shape of Giraffe's 17.

**The remedy exists, and since 2026-10-30 it is on by default** (`--no-recheck` turns it off). It
was off when every run below was taken. It runs the unmutated suite a second time,
diffs which mutant ids executed, and reroutes the first-touch set cold. On Giraffe it flagged the
same 17. Whether it should be on by default is #170's decision, not this map's.

## Per-document exposure

Every document in this repo that publishes a kill percentage measured on a **target**.
**"Drift?"** answers direction 1 only — direction 2 applies to every row, because every one of
these is a default-settings run without `--recheck`. The drift investigation's own documents
publish measured percentages too, and are handled after the table.

| document | run date | target lang | host | drift? |
|---|---|---|---|---|
| [`REALWORLD-KEVLAR.md`](REALWORLD-KEVLAR.md) | 2026-09-11 | C# | `mtp` / `tunit-direct` (TUnit 1.66) | No — **postdates the fix** (#311/#318), leg 1 absent; but see ᵈ |
| [`REALWORLD-FUSIONCACHE.md`](REALWORLD-FUSIONCACHE.md) | 2026-08-25 | C# | `mtp` (xunit.v3 4.0.0) | No — **postdates the fix** (#311/#318); but see ᶜ |
| [`REALWORLD-GIRAFFE.md`](REALWORLD-GIRAFFE.md) | 2026-08-03 | F# | `vstest` (xunit.v2) | **YES — all three legs**; re-scored 67.5% |
| [`ROADMAP-MUTATORS-FSHARP.md`](ROADMAP-MUTATORS-FSHARP.md) | 2026-08-03 → 08-11 | F# | `vstest` (xunit.v2) | **YES — Giraffe provenance**; every row re-baselined in place |
| [`FSHARP-CORPUS.md`](FSHARP-CORPUS.md) | 2026-08-03 → 08-11 | F# | mixed | **Giraffe column yes**; Fantomas.Core no; Fantomas.FCS no ᵇ — all re-baselined |
| [`REALWORLD-FSTOOLKIT.md`](REALWORLD-FSTOOLKIT.md) | 2026-08-06 | F# | `vstest` (Expecto) | **No — leg 2 measured absent 2026-08-21** (bind trace, #260) |
| [`REALWORLD-FANTOMAS.md`](REALWORLD-FANTOMAS.md) | 2026-08-06 | F# | `vstest` (NUnit3) | No — leg 2 absent, **and measured flat directly** |
| [`REALWORLD-NSUBSTITUTE.md`](REALWORLD-NSUBSTITUTE.md) | 2026-07-15 | C# | `vstest` (NUnit3) | No — legs 2 and 3 absent, **measured flat** |
| [`REALWORLD-SPACKLENET.md`](REALWORLD-SPACKLENET.md) | 2026-07-15 | C# | `vstest` (NUnit3) | No — legs 2 and 3 absent |
| [`REALWORLD-DOTNET-DEBOUNCE.md`](REALWORLD-DOTNET-DEBOUNCE.md) | 2026-07-15 | C# | `vstest` | No — leg 3 absent |
| [`REALWORLD-DOTNET-AES-EXTRA.md`](REALWORLD-DOTNET-AES-EXTRA.md) | 2026-07-14 | C# | `mtp` / `vstest` | No — leg 3 absent |
| [`REALWORLD-ALBA.md`](REALWORLD-ALBA.md) | 2026-07-15 | C# | `xunit` | No — leg 1 absent |
| [`REALWORLD-CAKE.md`](REALWORLD-CAKE.md) | 2026-07-17 | C# | — | No — leg 3 absent |
| [`REALWORLD-CARTER.md`](REALWORLD-CARTER.md) | 2026-07-17 | C# | — | No — leg 3 absent |
| [`REALWORLD-OPENMCDF.md`](REALWORLD-OPENMCDF.md) | 2026-07-17 | C# | — | No — leg 3 absent |
| [`REALWORLD-RESPITE.md`](REALWORLD-RESPITE.md) | 2026-07-17 | C# | — | No — leg 3 absent |
| [`REALWORLD-SERILOG-ASPNETCORE.md`](REALWORLD-SERILOG-ASPNETCORE.md) | 2026-07-17 | C# | — | No — leg 3 absent |
| [`REALWORLD-SWASHBUCKLE.md`](REALWORLD-SWASHBUCKLE.md) | 2026-07-17 | C# | — | No — leg 3 absent |
| [`REALWORLD-CSLA-ISOLATION.md`](REALWORLD-CSLA-ISOLATION.md) | 2026-07-28 | C# | `xunit` | No — legs 1 and 3 absent |
| [`REALWORLD-POLLY-HOST-HOOK-MATRIX.md`](REALWORLD-POLLY-HOST-HOOK-MATRIX.md) | 2026-07-15 | C# | all four | No — leg 3 absent |
| [`REALWORLD-DEKAF-FULLRUN.md`](REALWORLD-DEKAF-FULLRUN.md) | 2026-07-10 | C# | `mtp` | No — predates the `vstest` host |
| [`REALWORLD-DEKAF.md`](REALWORLD-DEKAF.md) | 2026-07-10 | C# | `mtp` | No — predates the `vstest` host |
| [`REALWORLD-HUMANIZER.md`](REALWORLD-HUMANIZER.md) | 2026-07-09 | C# | — | No — predates the `vstest` host |
| [`REALWORLD-LUNRCORE.md`](REALWORLD-LUNRCORE.md) | 2026-07-08 | C# | — | No — predates the `vstest` host |
| [`DATA-TABLE-MUTANTS.md`](DATA-TABLE-MUTANTS.md) | 2026-07-08 | C# | — | No — predates the `vstest` host |
| [`REALWORLD-SHOULDLY.md`](REALWORLD-SHOULDLY.md) | 2026-07-09 | C# | — | No — predates the `vstest` host |
| [`REALWORLD-SUPERLINQ.md`](REALWORLD-SUPERLINQ.md) | 2026-07-09 | C# | — | No — predates the `vstest` host |
| [`REALWORLD-ZLINQ.md`](REALWORLD-ZLINQ.md) | 2026-07-09 | C# | — | No — predates the `vstest` host |
| [`REALWORLD-POLYTYPE.md`](REALWORLD-POLYTYPE.md) | 2026-07-09 | C# **+ F# deps** ᵃ | `mtp` | No — predates the `vstest` host |
| [`REALWORLD-NERDBANK-MESSAGEPACK.md`](REALWORLD-NERDBANK-MESSAGEPACK.md) | 2026-07-09 | C# **+ F# deps** ᵃ | `mtp` | No — predates the `vstest` host |
| [`REALWORLD-SPLAT.md`](REALWORLD-SPLAT.md) | 2026-07-05 | C# | — | No — predates the `vstest` host |
| [`LOCALSQSSNS-RESULTS.md`](LOCALSQSSNS-RESULTS.md) | 2026-07-12 | C# | — | No — predates the `vstest` host |
| [`POLLY-RESULTS.md`](POLLY-RESULTS.md) | 2026-07-01 → 07-04 | C# | prototype hosts | No — predates the `vstest` host |

ᶜ **The first row whose caveat is not drift.** FusionCache is scored against **one test class of
1566 tests**, so its 27.5% is a verdict on what `DependencyInjectionTests` pins, not on the
target's suite — and unlike every row above it, the score **does not reproduce**: three runs of
byte-identical code read 27.5 / 27.4 / 28.2, because coverage attribution on a 15-lane warm pass
moves between runs. Its mutant count (2525) is stable and every emission figure in that document
rests on counts. Read any score move under ~1 point on that target as noise.

ᵈ **The second, and the first where the noise is verdicts rather than coverage.** Kevlar's three
runs read **72.0 / 70.5 / 69.1%**. Two runs on the *same* host (`mtp`) flip **87 of 2,213**
verdicts, more than the 48 between `tunit-direct` and the second `mtp` run, so the host is not the
variable. Half the flips are in timer-raced hedging code under a 22-process, 12-core sweep. The
suite is also only green with `Optimize=true` (a GC-lifetime test fails in Debug), so the scored
build is not the one mutato produces by default. Mutant count (2,213) is stable. Read any move
under ~2 points overall, ~5 on `Strategies/**`, as noise.

ᵃ **The two rows to watch if either target is ever re-run.** `PolyType.Tests` P2Ps two F#
projects and `Nerdbank.MessagePack`'s suite has F#-referencing cases, so both carry leg 3. They
are clean only because they ran before the `vstest` host existed — and both bind `mtp` anyway.
Re-run either under `--host vstest` on the pre-#311 engine and it would have drifted.

ᵇ **Drift-clean is not the same as stable, and Fantomas.FCS is where that shows.** Its scoped
`LexFilter.fs` scores (68.3%, then 74.7%) run on Fantomas.Core's NUnit3 suite, so leg 2 is
absent and the pairing was measured flat over 30 reruns — yet 84 mutants that are provably
equivalent under that suite were reported `Killed` **10 times in one sitting and 19 in another**,
and two runs flipped 59 shared verdicts. Those kills are fabricated; direction 1 is not what
fabricated them. The candidates are direction 2 and
[#320](https://github.com/StuDevLabs/mutato/issues/320) (cold-lane budgets sized uncontended —
the same NUnit suite routes 72% of its wall cold). Re-measuring is
[#260](https://github.com/StuDevLabs/mutato/issues/260)'s; the evidence is in
[`FSHARP-CORPUS.md`](FSHARP-CORPUS.md) §2.

**The thirty-fourth document is [`WARM-HOST-DRIFT.md`](WARM-HOST-DRIFT.md), and it is the one
exception to both columns** — it publishes measured scores for *all three* states side by side,
because the difference between them is its subject. Read them as labelled and none of them needs
a caveat: the pre-fix Giraffe column (**85.1 / 90.0 / 87.5%**) *is* the drift, the post-fix
column (**67.5%** twice, 449 of 449 verdicts identical, zero timeout-kills) is what the same
mutants earn without it, and the cold replay (**71.3%**) is the only figure in this repo that is
clean in **both** directions — it closes direction 2 as well, which is why the two differ by 17
mutants. Its companions publish per-rerun *timings* rather than scores
([`WARM-HOST-DRIFT-PER-HOST.md`](WARM-HOST-DRIFT-PER-HOST.md),
[`WARM-HOST-DRIFT-DIAGNOSIS.md`](WARM-HOST-DRIFT-DIAGNOSIS.md)).

**Not listed, deliberately:** the spike, design and perf documents that quote a percentage in
passing — `MTP-HOST-DESIGN.md`, `PROPOSAL-ALC-ISOLATED-MTP-HOST.md`, `CSC-WRAPPER-SPIKE.md`,
`CECIL-REWRITE-SPIKE.md`, `DNLIB-VS-CECIL.md`, `FINDINGS-AND-PLAN.md`, `PERF-E2E-POLLY.md`,
`PERFORMANCE-MTP.md`, `GUARD-POLICY-MAX-VS-SUM.md`, `ERGONOMICS.md`, `FSHARP-SUPPORT-PLAN.md`,
`ROADMAP.md`, `HANDOFF.md`, `README.md`. Every one is either a sample-project figure or a
Polly/C# reading, and every one is drift-clean under the same rule — by date, by host, or by leg
3. `MUTATOR-RUBRIC.md` publishes no measured percentage at all (its `N < 15%` is a rule, not a
reading).

## If you need a trustworthy number today

- **Re-run it on the current engine.** The drift is fixed and guarded; the proof run scored
  Giraffe twice at 67.5% with **449 of 449 verdicts identical** and zero timeout-kills, on
  budgets that are demonstrably tight rather than enormous (427 of 449 sat at the untouched 1.5 s
  floor, and the worst mutant used 62% of its budget).
- **Leave the second pass on** (the default since 2026-10-30) if you want direction 2 closed too.
  With `--no-recheck`, a re-run answers the drift question and leaves the first-touch one open.
- **Do not assume a re-run reproduces the published figure**, even on a drift-clean document. The
  operator set, the carve-outs and the drop behaviour have all moved since most of these runs.
