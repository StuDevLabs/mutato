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

`Storage.CopyTo` is the worked case. OpenMcdf's suite exercises it — every shipped mutant
in the method is killed — and it has never handed it null, nor handed it itself:

```csharp
public void CopyTo(Storage destination)
{
    if (destination is null)
        throw new ArgumentNullException(nameof(destination));      // removal SURVIVES

    if (destination == this)
        throw new ArgumentException("A storage cannot be copied to itself.", …);   // SURVIVES
```

No operator mutato ships today can produce that finding. Shouldly's `Is.Compare` and
`ShouldHaveCount` are the same shape (`if (actual == null)`, sole signal in the method).

## What was run

One run per target with `--guard-removal` **on**, so the removal mutants and the shipped
mutants carry verdicts from the *same* run and can be compared per site and per method.
No second run, no cross-run delta.

| target | commit | pick | mutants | of which removal | kills by timeout |
|---|---|---|---|---:|---:|
| [ironfede/openmcdf](https://github.com/ironfede/openmcdf) | `2c2ad0e` | `OpenMcdf` × `OpenMcdf.Tests`, `--tf net10.0` | 1266 | **131** | 606 / 1070 (**57%**) |
| [shouldly/shouldly](https://github.com/shouldly/shouldly) | `ff69151` | `Shouldly` × `Shouldly.Tests` | 2251 | **250** | 46 / 1424 (3%) |

Picked as the corpus's two most guard-dense targets (#354: **28.9** and **19.5** sites per
kLOC against a 9.90 median), and both with an existing clean run on record
([`REALWORLD-OPENMCDF.md`](../REALWORLD-OPENMCDF.md),
[`REALWORLD-SHOULDLY.md`](../REALWORLD-SHOULDLY.md)). Emission lands where #354 predicted
— 11.5 and 12.5 removal mutants per 100 shipped ones, against its projected 10.2.

**Shouldly is the clean measurement; OpenMcdf is timeout-heavy.** 57% of OpenMcdf's kills
are hard kills, against 3% on Shouldly. A coop-timeout is the one verdict kind that can be
fabricated rather than earned, and OpenMcdf's are concentrated in the FAT/directory chain
walkers (`Fat.cs`, `MiniFat.cs`, `DirectoryTree.cs`) where a broken loop hangs — whereas
its guard clauses sit mostly on the API surface (`Storage`, `RootStorage`). So the shipped
set's survival is deflated *more* than guard removal's, and OpenMcdf's 2.4× ratio should be
read as an upper bound. Shouldly's 1.8× is the trustworthy one. Neither changes the
direction of the verdict.

## V — cleared, on both targets

Every row below is over **covered** removal mutants (131 of 131 on OpenMcdf, 220 of 250 on
Shouldly) — a no-coverage mutant has no verdict to compare against, so it cannot appear on
either side.

| | OpenMcdf | Shouldly |
|---|---:|---:|
| covered removal mutants | 131 | 220 |
| …at sites with **no shipped mutant on the condition at all** | 40 (31%) | 58 (26%) |
| …**survived** | 22 | 79 |
| removal survivors **no shipped mutant flagged at the same site** | **20 / 22** | **39 / 79** |
| removal survivors that are the **only survivor in their method** | **5 / 22** | **18 / 79** |

The last row is the one that matters. On both targets **~a quarter of removal survivors
sit in a method where every other mutant was killed** — a method that reads as fully
tested right up until the guard is deleted. `Storage.CopyTo` carries two of them: nothing
in OpenMcdf's suite copies a storage into itself, and nothing passes it null.

The disjointness prediction also shows up directly. At sites where a shipped mutant *does*
key on the condition and **every one of them was killed**, the removal mutant still
survived **3 times on OpenMcdf and 19 on Shouldly** — the pure marginal case, where the
suite pins the boundary and not the rejection.

**V clears.** It is not a close call, and it does not depend on the frequency numbers.

## N — the floor it fails

Removal survives at roughly **twice the rate of the shipped set on the same run**, on both
targets:

| | OpenMcdf | Shouldly |
|---|---:|---:|
| shipped operators — survival of covered | 7.1% | 19.7% |
| **guard removal — survival of covered** | **16.8%** | **35.9%** |
| `BlockRemoval` on the same run (the rubric's F2 row) | 11.9% | 9.0% |

`BlockRemoval` is already flagged (F2) as the weakest-N row that still ships `default-on`.
Guard removal is noisier than it on both targets and **4× noisier on Shouldly**. Under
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
| **by position** — guard (opening run) | 220 | 68 | 31% |
| **by position** — mid-algorithm early exit | 131 | 33 | 25% |
| **by jump** — `throw` | 143 | 24 | 17% |
| **by jump** — `return` | 208 | 77 | 37% |

Pooled, position barely separates — and per target it **contradicts itself**: OpenMcdf
splits 22% / 5%, Shouldly 38% / 34%. The jump-kind split is bigger pooled but **inverts
between targets** (OpenMcdf `throw` 21% vs `return` 8%; Shouldly `throw` 10% vs `return`
44%), because Shouldly's `throw`s *are* the product and are exhaustively tested while its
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

**A second carve-out, found by review and not by that invariant: the condition must not
declare a variable.** `if (value is not string text) return;` and
`if (!map.TryGetValue(k, out var found)) return;` scope their declaration to the
*enclosing* block — which is exactly why the jump-bodied idiom works, since `text` is
definitely assigned on the fall-through. The schema's wrapper block re-scopes it, and every
later use becomes **CS0103 reported at `Use(text)`, outside the schema**, so the backstop
cannot pin it on a `Sel()` id and reverts the whole file. `BlockRemoval` already refuses
this shape for `M(out var x);`; guard removal now reuses the same `DeclaresVariable` check.
Deliberately conservative — a declaration used only inside the jump would be safe, but
proving that needs a reference walk to buy back a sub-case the corpus barely has.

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

## What the first measurement got wrong

The numbers above are the **second** measurement. The first ran before the
declaring-condition carve-out existed, and it was wrong in a way worth recording because
nothing in the run announced it.

Emitting an invalid mutant did not produce a visible failure. It produced a **silent
whole-file revert**: the backstop saw a CS0103 it could not attribute to any `Sel()` id and
dropped *every* mutant in the file — the guard-removal ones and all the innocent shipped
ones with them. On OpenMcdf that removed **four files and 202 mutants** (`Fat.cs`,
`MiniFat.cs`, `DirectoryTree.cs`, `DirectoryEntries.cs` — 16% of the target's mutants) from
a run that otherwise looked entirely healthy. Shouldly lost one file.

The lesson is not "the backstop failed" — it did exactly its job, which is to keep the
build green. It is that **a run can quietly be measuring a smaller program than you think,
and the mutant count is the only place it shows.** The direction of the error is not
predictable either: the reverted files took shipped mutants and removal mutants with them,
so the V-vs-N comparison was skewed by an unknown amount, not merely scaled down.

Cheap defence, used here: after any emission change, re-run and **diff the per-file mutant
counts**, not the score. The score barely moved (90.8% → 91.8%); the file list moved by four.

Every conclusion survived re-measurement — V clears, N fails, both splits stay falsified —
but no individual number did, and one worked example (`CfbStream.SetLength`) flipped from
Survived to Killed once the chain-walking files it calls into were mutated again.

## Caveats

- **Two targets, both deliberately guard-dense.** The rates here are not corpus medians;
  they are the two places the operator has most to say. A median-density target will emit
  proportionally fewer removal mutants (#354: 9.90/kLOC median vs 28.9 and 19.5 here).
- **The equivalence sample is 16, not 101.** "Roughly 11 of 16 genuine gaps" is a sample
  statement, and it was drawn from the *first* run's survivors — all but one of which are
  still survivors, but it has not been redrawn. It is enough to name the two equivalence
  classes and to place N below `BlockRemoval`; it is not a precise noise figure, and a
  `default-on` promotion would need one. The "only survivor in their method" counts are
  **not** filtered for equivalence either — Shouldly's `ShouldBeSubsetOf` is in that list
  and is one of the fast-path equivalents named above.
- **Hard kills.** OpenMcdf's 57% timeout-kill rate is the biggest single caveat here (see
  the run table). Shouldly's 3% is unremarkable. Both runs also recycled lanes on drift,
  and Shouldly requeued one timed-out mutant. All of these push in the *conservative*
  direction for an N verdict — a fabricated kill removes a survivor — so 16.8% and 35.9%
  are floors, not ceilings.
- **Shouldly's clone is newer than `REALWORLD-SHOULDLY.md`'s run.** Its 1844 → 2251 mutant
  jump is 250 removal mutants plus ~157 from library changes since 2026-07-09; the two
  runs are not directly comparable and nothing here compares them. OpenMcdf is likewise a
  newer commit than `REALWORLD-OPENMCDF.md`'s.
