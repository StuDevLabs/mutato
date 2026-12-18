# Mutato Mutator-Scoring Rubric

The explicit test for *"is this mutation operator worth adding, and how should it ship?"* —
and how a verdict maps to a disposition. This is the durable decision record behind
`docs/ROADMAP-MUTATORS.md`: the roadmap ranks candidates, this rubric is the machine that
scores each one.

Provenance: rubric defined via `/grilling` on wayfinder ticket
[#56](https://github.com/slang25/mutato/issues/56); authored + validated against the current
operator set under [#102](https://github.com/slang25/mutato/issues/102). Feeds the roadmap
synthesis [#60](https://github.com/slang25/mutato/issues/60).

> **Curated, not parity.** The goal is a rich *value-per-mutant* set, not a Stryker subset.
> Parity surveys ([#58](https://github.com/slang25/mutato/issues/58) Stryker gap table,
> [#59](https://github.com/slang25/mutato/issues/59) .NET API mining,
> `docs/wayfinder/MUTATOR-SURVEY-ECOSYSTEMS.md`) are *inputs* to the ranking, never the goal.
> A rubric that only rubber-stamps whatever we ship today isn't earning its keep — the
> **apply-and-flag** pass below exists to surface divergences.

---

## Shape — "bars all the way down"

Two stages of pass/fail bars. **Which bar an operator fails sets its disposition.** This is
deliberately *not* a weighted score: a blended number would let a strong dimension buy back a
fatal one — high value rescuing a compile-breaking or noise-flooding operator — which is
exactly wrong.

| An operator that fails… | Disposition |
|---|---|
| a **durable Stage-1 gate** (G1 / G2) | **`rejected`** — reason names the *law* |
| a **`not-yet` trigger** (frequency / unmeasured / needs-machinery) | **`not-yet`** — reason names the *blocker that would flip it* |
| a **Stage-2 floor** (V / N / C) | **`opt-in / gated`** — reason names the *weak dimension* |
| **nothing** — clears every bar | **`default-on`** |

Four dispositions. `rejected` is a closed, principled question. `not-yet` is a signpost to a
future ticket. This split is what keeps the catalogue **durable**: an engine improvement, a new
API idiom, or a fresh corpus flips `not-yet` entries — it never resurrects a `rejected` one.

---

## Stage 1 — Durable gates (fail ⇒ `rejected`)

Law-shaped. These hold regardless of how good the engine gets, so failing one is a permanent
verdict.

- **G1 — Type-validity.** The operator's mutants must be type-valid — they must not change an
  expression's type in a way that breaks the surrounding program. (`Count()`→`LongCount()`
  changes `int`→`long`, breaking every caller of a `var` binding.)

- **G2 — Observability.** Killing a mutant must be *possible*: the mutation must require an
  *observable* behaviour change, not be definitionally equivalent. (`ConfigureAwait(false)`→
  `true` has no observable effect in a test host with no captured `SynchronizationContext`.)

### Carve-outs
A gate can fire as a **carve-out** — excluding one *sub-context* rather than rejecting the whole
operator. Boolean-literal flip is `default-on`, but the argument to `ConfigureAwait(…)` is
carved *out* of it (G2). The operator ships; the poisonous slot doesn't.

### Redundancy is **not** a gate
"Another operator already covers this" is a **V** argument, and it can never be promoted to
a gate. The Stage-1 gates are law-shaped — they *hold regardless of how good the engine
gets*, which is exactly what earns `rejected` its permanence. Redundancy is the opposite
kind of fact: it is a property of **the operator set as it stands today**, and it changes
whenever that set changes. Filing it at gate level takes a contingent claim and freezes it.

Not hypothetical. `docs/ROADMAP-MUTATORS.md` rejected a dedicated guard-clause mutator
because *"BlockRemoval already removes `ThrowIf*`/`Debug.Assert` calls"* — a claim that was
contingent **and false** (BlockRemoval requires a void *invocation*; a `throw` nested in an
`if` is not one, and that idiom outnumbers the covered one 2.9× in the corpus). Because it
sat under `rejected`, which the catalogue promises never to resurrect, it went unexamined
for three months. Re-walked at V it clears comfortably and lands `opt-in` on N
([#357](https://github.com/StuDevLabs/mutato/issues/357),
`docs/wayfinder/GUARD-CLAUSE-REMOVAL.md`).

The V floor already asks the right question — *does killing it prove an assertion the suite
should have had?* If a shipped operator already forces that same assertion, the answer is
no, and the floor is `opt-in`, which is revisitable. **No amendment: the machine was right,
the roadmap used the wrong slot.**

Note the trap this row fell into, because it generalises: **"the site is already reachable"
is not "the mutant is already there."** Two operators at one site can be killed by disjoint
populations of tests, in which case neither is redundant with the other however much their
site counts overlap.

### Attribution is **not** a gate
The backstop's inability to pin a compile error to an `IsActive()` id → whole-file revert is an
**engine** property — the downstream symptom of a *type-invalid* mutant (G1), not an independent
reason. It never changes an operator's disposition, and **no rejection reason should ever cite
it**. The operator property is type-validity; the blast-radius is the engine's problem to
improve. Rejections name the *law* (G1), never "the backstop can't attribute it."

---

## `not-yet` overlay (would pass the gates, but blocked on evidence or machinery)

An operator that clears G1/G2 but trips one of these ships as `not-yet` — valuable, but not now.
Each names the blocker that would flip it.

1. **Frequency floor** — the pattern is near-absent in the real-.NET corpus *today*. Flips when a
   new API/idiom makes it common. **Frequency is an applicability filter, not a graded quality
   dimension** — a rare-but-valuable operator is not *penalised* for rarity, it's *shelved* until
   the corpus justifies the maintenance.
2. **Unmeasured value** — V or N can't be scored with confidence on paper → blocked on a
   `/prototype` spike that measures it against the real-world corpus (the map's per-candidate
   experiment spikes).
3. **Needs new suppression machinery** — valuable, but too noisy *without* a mechanism not yet
   built. The A3 static-data-table collapse is the worked precedent: "mutate each element of a
   large static table" was `not-yet` (needs-machinery) until A3 gave it the collapse HOM.

---

## Stage 2 — Value floors (conjunctive; fail any ⇒ `opt-in / gated`)

Runs only on gate-passers with no `not-yet` blocker. Three floors, **each independent** — fail
*any one* and the operator ships `opt-in`, not `default-on`. **Scoring never rejects**: the
floor of Stage 2 is `opt-in / gated`, never `rejected`.

- **V — value-per-mutant.** If a test kills it, does that prove an assertion the suite *should*
  have had? *(Judged a-priori from operator semantics.)*
- **N — low-noise.** Of the mutants it produces, are survivors predominantly *genuine
  test-gaps* rather than *equivalents*? *(Estimated a-priori; borderline ⇒ `/prototype`.)*
  **The dominant floor in practice** — it is the sole reason numeric-literal is opt-in.
- **C — low-cost.** Implementation complexity + runtime cost (cold `.cctor` blow-up, extra build
  passes, HOM machinery). *(Judged a-priori, engineering.)*

**Floors are qualitative bars backed by cited quantitative evidence**, not fixed numeric cutoffs.
A hard `N < 15%` rule is corpus-dependent → needs constant recalibration → not durable. Each
disposition cites its number as *evidence*, exactly as the engine comments already do
(`ConfigureAwait`: 53/96 survivors were equivalents).

### Measurement model
- **V, C** — a-priori. Value-per-mutant follows from what an assertion killing the mutant would
  have to check; cost follows from the implementation and the runtime shape.
- **N** — estimate a-priori from operator semantics; when the estimate is borderline, the honest
  disposition is `not-yet` (unmeasured-value) pending a `/prototype` spike on the corpus, *not* a
  guess dressed as a floor verdict.

Deliberately **conservative**. A stellar-V, great-C, *middling-N* operator lands `opt-in`, not
`default-on`. `default-on` means "we're confident this earns its keep for *everyone*"; `opt-in`
is the pressure-release valve. A case that *feels* wrongly demoted is a signal to re-examine the
**floor definition**, not to bolt on a compensating fudge factor.

---

## Worked validation — the mandated regression cases

The rubric is **broken** if any of these three lands the wrong way. They are the acceptance test.

| Operator | Walk | Disposition |
|---|---|---|
| Relational shift `<`→`<=` / `>=` | G1 ✅ (bool stays bool, numeric-gated) · G2 ✅ (off-by-one is a real bug) · V/N/C all clear | **default-on** |
| `Count()`→`LongCount()` | **G1 ✗** where the type is forced (`int`→`long` breaks callers) **∧ G2 ✗** where it isn't (equal value → equivalent) | **rejected** — over-determined |
| `ConfigureAwait(false)`→`true` | **G2 ✗** (no observable effect in a test host; 53/96 survivors were this) — fires as a carve-out inside boolean-flip | **rejected** (as a carve-out) |
| Numeric literal `n`→`n±1` | G1 ✅ · G2 ✅ · V ✅ · C ✅ · **N ✗** (magic constants / buffer sizes flood survivors) | **opt-in / gated** |

`Count`→`LongCount` is over-determined — it fails *both* gates depending on binding context — and
the reason is the type-law (G1), never "the whole-file revert can't attribute it." That's the
attribution-is-not-a-gate rule in action.

---

## Apply-and-flag — the current operator set

The rubric walked over mutato's live operator set (`src/Mutato.CscWrapper/Support.cs`,
`SchemataRewriter`). Each of the 13 categories gets a disposition; **any divergence from today's
behaviour is a finding for the roadmap ([#60](https://github.com/slang25/mutato/issues/60)), not
a rubric bug.**

| # | Category | Transformation | G1 | G2 | V / N / C | Rubric disposition | Ships today as |
|---|---|---|---|---|---|---|---|
| 1 | Arithmetic | `+↔-`, `*↔/`, `%→*` (numeric-gated) | ✅ | ✅ | ✅ / ✅ / ✅ | default-on | default-on ✔ |
| 2 | Equality | `==↔!=` | ✅ | ✅ | ✅ / ✅ / ✅ | default-on | default-on ✔ |
| 3 | Logical | `&&↔\|\|`, `&↔\|` | ✅ | ✅ | ✅ / ✅ / ✅ | default-on | default-on ✔ |
| 4 | Comparison | relational boundary + negation, wherever the swapped operator binds (#1000) | ✅* | ✅ | ✅ / ✅ / ✅ | default-on | default-on ✔ |
| 4b | ↳ relational-pattern bound | `is >= C` → `is > C` (`--pattern-bounds`) | ✅* | ✅ | ✅ / **✗** / ✅ | opt-in / gated (N-floor, composition) | opt-in ✔ |
| 5 | Boolean | `true↔false`, **ConfigureAwait arg carved out** | ✅ | ✅* | ✅ / ✅ / ✅ | default-on + G2 carve-out | default-on ✔ |
| 6 | String | `"x"→""`; `""` and `string.Empty`→marker (#528) | ✅ | ✅ | ✅ / **🟡** / ✅ | default-on *(N is the close call — see F1)* | default-on ⚠ |
| 7 | Literal | numeric `n→n±1` (`--numeric-literals`) | ✅ | ✅ | ✅ / **✗** / ✅ | opt-in / gated (N-floor) | opt-in ✔ |
| 8 | DataTable | large static table → 1-entry collapse HOM (A3) | ✅ | ✅ | ✅ / ✅ / 🟡 | default-on *(machinery built)* | default-on ✔ |
| 8b | ↳ per-element detail | `--data-detail`, score-excluded | ✅ | ✅ | ✅ / **✗** / ✗ | opt-in / gated | opt-in ✔ |
| 9 | Unary | `!x→x` | ✅ | ✅ | ✅ / ✅ / ✅ | default-on | default-on ✔ |
| 10 | Linq | Enumerable sibling swaps, **no `Count`→`LongCount`** | ✅* | ✅ | ✅ / ✅ / ✅ | default-on + G1∧G2 carve-out | default-on ✔ |
| 11 | Assignment | compound swap `+=↔-=` …, **numeric-gated** | ✅* | ✅ | ✅ / ✅ / ✅ | default-on + G1 carve-out | default-on ✔ |
| 12 | Update | `++↔--` in every position; `x++↔++x` where the value is read (#527) | ✅* | ✅* | ✅ / ✅ / ✅ | default-on | default-on ✔ |
| 12b | ↳ `for` incrementor | `for (…; …; i++)` → `i--` (`--for-increments`) | ✅ | ✅ | **✗** / ✅ / ✅ | opt-in / gated (V-floor) | opt-in ✔ |
| 13 | BlockRemoval | drop a `void`-returning call statement | ✅ | ✅ | ✅ / **🟡** / ✅ | default-on *(N is the close call — see F2)* | default-on ⚠ |
| 14 | GuardRemoval | delete an else-less `if` whose body is a jump (`--guard-removal`) | ✅* | ✅* | ✅ / **✗** / ✅ | opt-in / gated (N-floor) | opt-in ✔ |
| 15 | AssignmentRemoval | delete a simple assignment statement (`--assignment-removal`) | ✅* | ✅* | ✅ / **🟡** / ✅ | opt-in / gated *(N is the close call — composition, not rate)* | opt-in ✔ |
| 16 | NullHandling | `a ?? b`→`a`/`b`, `x?.M()`→`x.M()`, `??=`→`=` (`--null-handling`) | ✅* | ✅* | ✅ / **✗** / ✅ | opt-in / gated (N-floor, rate and composition) | opt-in ✔ |

`*` = the gate passes *because* an existing carve-out/type-gate already excludes the failing
sub-context (Boolean→ConfigureAwait, Linq→`Count`/arity, Assignment→string/delegate `+=`,
GuardRemoval→`Else: null` + jump-only body, which is what keeps CS0161 out of reach;
Update→no user-defined `++` and no fix swap where the value is discarded;
Comparison→a swap offered only where the replacement operator binds and keeps `bool`, a pattern
bound only where the shifted pattern binds;
AssignmentRemoval→Roslyn's `DefinitelyAssignedOnEntry` for locals and parameters, which is what
keeps CS0165 out of reach; NullHandling→each arm and each `?.` removal bound at the site's type,
and the NRT-flow carve-out for operands nullable analysis proves non-null). Those carve-outs are the rubric's G1/G2 mechanics already embodied in
code — validation that the engine and the rubric agree.

Rows 14 and 15 are the two added by a **measured** walk rather than an a-priori one
([#357](https://github.com/StuDevLabs/mutato/issues/357),
[#361](https://github.com/StuDevLabs/mutato/issues/361)); their G2 asterisks are the carve-outs
the rubric wants and cannot have — *fast-path / dispatch* guards, and writes whose only reader is
a failure message or whose removal only costs work — all semantic, not syntactic, so they price
into N instead of being excluded. Row 15 is the first row whose N verdict turned on **composition
rather than rate**: it survives at the shipped set's own rate (Shouldly 18.4% vs 15.8%, OpenMcdf
2.8% vs 9.2%) but a majority of its cleanest target's survivors are one message-shaping idiom, and
the rubric's conservatism clause, not a number, is what put it at `opt-in`
(`docs/wayfinder/ASSIGNMENT-REMOVAL.md`).

Row 12b fails **V on a measurement**
([#527](https://github.com/StuDevLabs/mutato/issues/527)), as #453's loops-forced-false sub-shape
did before it (coverage-shaped kills). Its N is perfect (0 of 88 covered survived), and that is the
problem: 82% of its kills are an index fault or the loop budget, so a kill says the loop ran, not
that a test checked anything. `docs/wayfinder/EXPRESSION-INCREMENTS.md` splits each kill into fault
and assertion from the report's `statusReason`, which turns "coverage-shaped" into a number any
future V question can reuse. The same split puts row 12's own statement form at 53% faults.

Row 16 is the row whose G2 carve-out was expected to carry N, and measurably doesn't
([#413](https://github.com/StuDevLabs/mutato/issues/413), `docs/wayfinder/NULL-HANDLING.md`). The
NRT-flow carve-out removes every operand nullable analysis proves non-null, yet the rest survive at
48.6% against the shipped 16.3%, and 46.5% on the nullable-enabled targets alone. Two survivors in
three are equivalent by convention rather than by flow (an optional dependency's default the suite
never varies, a null-tolerant extension receiver, a `?? throw` guard, message text), which is the
F1/F2 lesson again: a syntactic or flow carve-out reaches the provable equivalents, and N is decided
by the conventional ones.

### Divergences & findings for #60

The walk mostly *confirms* today's dispositions — which is the reassuring outcome for a set
that's been tuned against 18 real-world runs. Two categories clear `default-on` only on the
**N floor's close call**, and the rubric's "deliberately conservative" clause says a middling-N
operator *should* land opt-in. These are the genuine findings:

- **F1 — String literal (cat 6): N is the weakest floor.** Asserted strings give real value, but
  exception messages, log-message arguments, and format templates are strings that are *never
  asserted* → guaranteed equivalent survivors. A strict N reading demotes String to `opt-in`.
  The **carve-out precedent (ConfigureAwait)** suggests a better answer than demotion: exclude
  strings that are arguments to logging calls / exception constructors from the flip, keeping
  String `default-on` with its noisiest slot carved out. **#60 decides: demote to opt-in, or add
  the message-string carve-out?** (Corpus signal to weigh: Humanizer / Shouldly string-heavy
  runs — how many String survivors were message/format text vs asserted output.)

- **F2 — BlockRemoval (cat 13): N is the weakest floor.** Removing a tested side-effecting call
  is high-value; removing a *pure* one (logging, telemetry, a fire-and-forget with no asserted
  effect) is a guaranteed equivalent. Same shape as F1 — a call-target carve-out (skip removal of
  known no-observable-effect void calls) may keep it `default-on`. **#60 decides: carve-out vs
  opt-in.**

- **F3 — Arithmetic `%→*` asymmetry (cat 1, minor).** Modulo maps only to multiply, and there is
  no `*→%`. Defensible (a `%`-family cross-product is low-value and noise-prone), but it's an
  *unstated* design choice — #60 should either justify it in the roadmap or note it as
  intentional. Not a disposition change.

- **F4 — DataTable illustrates a resolved `not-yet` (cat 8, informational).** "Mutate each
  element of a large static table" was a `not-yet` (needs-machinery); A3 is the machinery, so the
  collapse HOM is now `default-on` and the per-element detail is `opt-in` *and score-excluded*
  (it measures data coverage, not test adequacy — see `docs/DATA-TABLE-MUTANTS.md`). This is the
  template for how a future `not-yet`/needs-machinery candidate graduates. No change.

No category diverges *fatally* (nothing today ships that the rubric would `reject`), and nothing
`rejected` ships. The rubric reproduces every existing carve-out and both principled rejections
(`Count`→`LongCount`, `ConfigureAwait`) from first principles.

---

## How this feeds the roadmap (#60)

Every candidate from the surveys — Stryker gaps ([#58](https://github.com/slang25/mutato/issues/58)),
.NET API families ([#59](https://github.com/slang25/mutato/issues/59)), the ecosystem survey
(`docs/wayfinder/MUTATOR-SURVEY-ECOSYSTEMS.md`) — is walked through this machine in
`docs/ROADMAP-MUTATORS.md`, scored, and assigned one of the four dispositions with a cited reason.
Borderline-value candidates graduate a `/prototype` spike (the `not-yet` unmeasured trigger)
before a final verdict. The findings F1–F3 above are open questions the synthesis must resolve.
