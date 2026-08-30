# Guard-clause removal: the V case is proven, the N floor is where it lands

Ticket [#357](https://github.com/StuDevLabs/mutato/issues/357), child of the emission
blind-spot map [#353](https://github.com/StuDevLabs/mutato/issues/353). Reads
[`ASSIGNMENT-SHAPED-CORPUS.md`](ASSIGNMENT-SHAPED-CORPUS.md) (#354) as its site census
and answers the question that census left open.

> ℹ️ **Reading the survival rates below.** Every rate is *survivors as a share of COVERED
> mutants*, and every comparison is against the **same run's** shipped operators — never
> against another target or another day. #355's rule applies: a score diff under ~1 point
> is noise, so nothing here is argued from a delta. What is argued from is the set of
> survivors the operator ADDS, which is a count, not a score.

**Disposition: `opt-in / gated` — N floor. Ships as `--guard-removal`.**

## The question, and why it was not "is this redundant?"

`docs/ROADMAP-MUTATORS.md` rejected a dedicated guard-clause mutator on redundancy
grounds — *"BlockRemoval already removes `ThrowIf*`/`Debug.Assert` calls; a dedicated
operator adds only the noise residual."* #354 falsified the factual half: `BlockRemoval`
fires on an `ExpressionStatement` whose expression is a void invocation
(`Support.cs:481`), which a `throw` nested in an `if` is not, and the idiom the rejection
misses outnumbers the one it covers **2.9× pooled** (11,088 vs 3,800).

But #354 also moved the deciding question, and this is the part worth keeping:
**76.5% of guard clauses are already *reachable*** — not through `BlockRemoval`, but
because mutato flips the `!=` in `if (x != null)`, the `>` in `if (n > 0)`, the `&&` in
`if (a && b)`. So the question became marginal value: **does deleting a guard prove an
assertion that flipping its condition does not?**

## Reach is not value: the two mutants are killed by disjoint tests

This is the whole argument, and it is a-priori before it is measured. Take
`if (value < 0) throw new ArgumentOutOfRangeException(…);` at the top of a method.

- **Flip the condition** (`<` → `>=`, or negate it). The guard now fires on **valid**
  input, so *any* happy-path test through the method kills it. The kill proves the method
  is executed. It is **coverage-shaped** — the exact phrase the roadmap already uses to
  hold **conditional forcing** at the V floor.
- **Remove the guard.** It never fires, so every happy-path test is unaffected. The only
  test that can kill it is one that feeds **invalid** input and asserts the rejection. The
  kill proves the suite pins the precondition. It is **assertion-shaped**.

The two are killed by disjoint populations. A site being "already reachable" therefore
says nothing about whether removal adds value — it says a *different* mutant lives there.
**The 76.5% is a reach number that was being read as a value number.**

`CfbStream.SetLength` is the worked case. OpenMcdf's suite exercises it — every shipped
mutant in the method is killed — and it has never once passed a negative length:

```csharp
public override void SetLength(long value)
{
    if (value < 0)
        throw new ArgumentOutOfRangeException(nameof(value));   // removal SURVIVES
```

No operator mutato ships today can produce that finding.

## What was run

One run per target with `--guard-removal` **on**, so the removal mutants and the shipped
mutants carry verdicts from the *same* run and can be compared per site and per method.
No second run, no cross-run delta.

| target | commit | pick | mutants | of which removal |
|---|---|---|---|---:|
| [ironfede/openmcdf](https://github.com/ironfede/openmcdf) | `2c2ad0e` | `OpenMcdf` × `OpenMcdf.Tests`, `--tf net10.0` | 1064 | **116** |
| [shouldly/shouldly](https://github.com/shouldly/shouldly) | `ff69151` | `Shouldly` × `Shouldly.Tests` | 2258 | **266** |

Picked as the corpus's two most guard-dense targets (#354: **28.9** and **19.5** sites per
kLOC against a 9.90 median), and both with an existing clean run on record
([`REALWORLD-OPENMCDF.md`](../REALWORLD-OPENMCDF.md),
[`REALWORLD-SHOULDLY.md`](../REALWORLD-SHOULDLY.md)). Emission lands where #354 predicted
— 12.2 and 13.4 removal mutants per 100 shipped ones, against its projected 10.2.

## V — cleared, on both targets

| | OpenMcdf | Shouldly |
|---|---:|---:|
| guard sites with **no shipped mutant on the condition at all** | 37 / 116 (32%) | 73 / 236 (31%) |
| removal survivors **no shipped mutant flagged at the same site** | **20 / 22** | **46 / 84** |
| removal survivors that are the **only survivor in their method** | **5 / 22** | **22 / 84** |

The last row is the one that matters. On both targets **~a quarter of removal survivors
sit in a method where every other mutant was killed** — a method that reads as fully
tested right up until the guard is deleted. `Storage.CopyTo` carries two of them: nothing
in OpenMcdf's suite copies a storage into itself, and nothing passes it null.

The disjointness prediction also shows up directly. Of the 79 OpenMcdf sites where a
shipped mutant *does* key on the condition, 71 are "condition killed, removal killed" and
**3 are "condition killed, removal survived"** — the pure marginal case, where the suite
pins the boundary and not the rejection.

**V clears.** It is not a close call, and it does not depend on the frequency numbers.

## N — the floor it fails

Removal survives at roughly **twice the rate of the shipped set on the same run**, on both
targets:

| | OpenMcdf | Shouldly |
|---|---:|---:|
| shipped operators — survival of covered | 7.9% | 20.8% |
| **guard removal — survival of covered** | **19.0%** | **35.6%** |
| `BlockRemoval` on the same run (the rubric's F2 row) | 13.8% | 9.6% |

`BlockRemoval` is already flagged (F2) as the weakest-N row that still ships `default-on`.
Guard removal is noisier than it on both targets and **3.7× noisier on Shouldly**. Under
the rubric's stated conservatism — *"a stellar-V, great-C, middling-N operator lands
`opt-in`, not `default-on`"* — that is the answer.

Reading 16 randomly sampled survivors (8 per target) puts roughly **11 in the genuine-gap
column**, and names **two equivalence classes**, neither of which any syntactic carve-out
can reach:

1. **Fast-path / dispatch guards**, whose design intent is that both paths agree.
   Shouldly's `EqualityComparer<T>.ShouldUseTypedEquatableFastPath` says so in its own
   comment — `if (!t.IsValueType) return false;` exists to avoid boxing, and removing it is
   unobservable by construction. Same shape: `ShouldBeSubsetOf`'s
   `if (actual.Equals(expected)) return;`, where falling through to the `Except` check
   reaches the identical outcome.
2. **A null guard in front of a BCL call that re-throws the same exception type.**
   `RootStorage.SwitchTo` throws `ArgumentNullException(nameof(fileName))`, and the
   `File.Create(fileName)` below it throws `ArgumentNullException` too — so only a test
   that pins `ParamName` can kill the removal. This is the ".NET idiom" version of the
   generic "the code below fails anyway" worry, and it is common.

Both are **semantic** properties of what a guard is *for*, not of how it is spelled. The
carve-out registry the roadmap commissions (never-asserted argument contexts) cannot
express either. That is what keeps this row off `default-on` — and it is a
needs-machinery question, not a corpus one.

### The splits that did NOT survive contact

#354 offered two sub-splits and expected the position one to carry the V case
(*"the V case is much stronger for preconditions than for early exits"*). Measured, it
does not:

| | covered | survived | |
|---|---:|---:|---|
| **by position** — guard (opening run) | 219 | 71 | 32% |
| **by position** — mid-algorithm early exit | 133 | 35 | 26% |
| **by jump** — `throw` | 137 | 25 | 18% |
| **by jump** — `return` | 215 | 81 | 38% |

Pooled, position barely separates — and per target it **contradicts itself**: OpenMcdf
splits 25% / 3%, Shouldly 37% / 34%. The jump-kind split is bigger pooled but **inverts
between targets** (OpenMcdf `throw` 23% vs `return` 9%; Shouldly `throw` 11% vs `return`
43%), because Shouldly's `throw`s *are* the product and are exhaustively tested while its
`return` guards are type dispatch.

**Neither split is a property of the shape; both are properties of the target.** So the
operator covers guard position and mid-algorithm early exits alike, and #357's question
"does it cover both?" is answered **yes, because no evidence supports splitting it**.

## G1 / G2, and the flow-validity blocker that does not apply

**G1 — type-validity: ✅, and CS0161 cannot fire.** The `Jump/return/throw/yield removal`
row is parked behind flow-validity analysis ("not all code paths return"). The constrained
guard shape dodges it *by construction*, not by luck: the schema
(`StmtGuard`, `Support.cs:608`) keeps the original statement and makes it conditional —

```csharp
{ if (Sel(id) != id) { if (value < 0) throw new ArgumentOutOfRangeException(…); } }
```

— so the compiler sees exactly the guard-not-taken fall-through the original `if` already
forced it to accept. Whatever satisfied definite-return after the guard still does.
`Else: null` is load-bearing: removing an `if`/`else` whose arms both return *would*
delete every return on the path, and that shape is excluded. The general row's blocker is
real for an **unconditional** jump (`{ if (Sel!=id) { return 1; } }` genuinely fails to
return) — which is precisely the shape a guard is not.

That argument is compiled rather than believed:
`tests/Rewriter.Tests/GuardRemovalTests.cs` runs the value-returning shapes through the
"never offer an invalid mutant" invariant, including a method whose guard is its **only**
`return`.

**G2 — observability: ✅** for the operator; the fast-path class above is a G2-equivalent
*sub-context*, and would be a carve-out (the ConfigureAwait mechanic) if it were
syntactically identifiable. It is not, so it prices into N instead.

**C — cost: ✅.** One visitor override plus widening `StmtGuard` from
`ExpressionStatementSyntax` to `StatementSyntax`. No new machinery, no extra pass. The
nullable-flow hazard the schema would otherwise create (`Sel()` dispatch defeats Roslyn's
null-state analysis, so a guarded dereference below becomes CS8602) is **already**
neutralised for every operator by the backstop's `/warn:0` stance (`Backstop.cs:22-30`) —
guard removal inherits it and adds nothing new.

## Rubric mechanics: redundancy is not a gate, and cannot become one

#357 carried a live sub-question for the map's fog entry on a rubric amendment. The
guard-clause row was `rejected` for *redundancy*, which is neither G1 nor G2 — so either
the rubric admits a redundancy gate, or such rows belong at the V floor.

**They belong at V, and a redundancy gate would be a defect.** The rubric's Stage-1 gates
are law-shaped: they *"hold regardless of how good the engine gets"*, which is what earns
`rejected` its permanence — an engine improvement or a fresh corpus flips a `not-yet`,
never a `rejected`. Redundancy is the opposite kind of fact: it is a property of the
**current operator set**, and it changes whenever that set changes. Filing it at gate
level takes a contingent claim and makes it permanent.

That is not hypothetical — it is this row's history. "BlockRemoval already covers it" was
contingent *and wrong*, and being filed as a rejection is why it sat unexamined for three
months. The V floor already says the right thing (*"does killing it prove an assertion the
suite should have had?"* — no, if a shipped operator already forces that assertion), and
its floor is `opt-in`, which is revisitable. **No rubric amendment: the machine was
right, the roadmap used the wrong slot.**

## Caveats

- **Two targets, both deliberately guard-dense.** The rates here are not corpus medians;
  they are the two places the operator has most to say. A median-density target will emit
  proportionally fewer removal mutants (#354: 9.90/kLOC median vs 28.9 and 19.5 here).
- **The equivalence sample is 16, not 106.** "Roughly 11 of 16 genuine gaps" is a sample
  statement. It is enough to name the two equivalence classes and to place N below
  `BlockRemoval`; it is not a precise noise figure, and a `default-on` promotion would
  need one.
- **Shouldly's run recycled one lane for drift and recorded 45 hard-kills.** Both push in
  the *conservative* direction for an N verdict (a fabricated kill removes a survivor), so
  the 35.6% is a floor, not a ceiling.
- **Shouldly's clone is newer than `REALWORLD-SHOULDLY.md`'s run.** Its 1844 → 2258 mutant
  jump is 266 removal mutants plus ~148 from library changes since 2026-07-09; the two
  runs are not directly comparable and nothing here compares them.
