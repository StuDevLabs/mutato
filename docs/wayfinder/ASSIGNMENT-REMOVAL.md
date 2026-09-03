# Assignment removal: the largest blind shape has an operator, and it is not a noise factory

Ticket [#361](https://github.com/StuDevLabs/mutato/issues/361), child of the emission
blind-spot map [#353](https://github.com/StuDevLabs/mutato/issues/353). Reads
[`ASSIGNMENT-SHAPED-CORPUS.md`](ASSIGNMENT-SHAPED-CORPUS.md) (#354) as its census and
[`GUARD-CLAUSE-REMOVAL.md`](GUARD-CLAUSE-REMOVAL.md) (#357) as its method. Date:
2026-09-03.

> ℹ️ **Reading the survival rates below.** Every rate is *survivors as a share of COVERED
> mutants*, and every comparison is against the **same run's** shipped operators — never
> against another target or another day. #355's rule applies: a score diff under ~1 point
> is noise, so nothing here is argued from a delta. What is argued from is the set of
> survivors the operator ADDS, which is a count, and what those survivors are, which is a
> reading.

**Disposition: `opt-in / gated` on a close-call N — ships as `--assignment-removal`.**
The rate clears: on both full-suite targets removal survives at about the shipped set's
own rate (18.4% against 15.8%, 2.8% against 9.2%), nothing like guard removal's 2×. The
*composition* is what holds it back: on Shouldly only about a third of the survivors are
genuine test gaps, and the rest are one idiom — a write whose only reader is a failure
message — that no syntactic carve-out spells. Under the rubric's stated conservatism
(*"a stellar-V, great-C, middling-N operator lands `opt-in`"*) that is `opt-in`, with the
promotion condition named at the end.

## The transform, and its scope

Delete a **simple assignment statement** — `_x = x;`, `this.Prop = value;`,
`items[i] = v;`, `builder.Factory = null;` — through the existing `StmtGuard` schema:

```csharp
{ if (Sel(id) != id) { _size = size; } }      // the write runs UNLESS this mutant is active
```

Emitted for every `ExpressionStatement` whose expression is a `SimpleAssignmentExpression`,
regardless of what is on the right-hand side. #354's *strict* shape (an inert RHS — no
operator, no literal) is a subset; the operator does not restrict to it because the
removal mutant is a different mutant from anything an RHS operator produces, and the
same-site analysis below measures the overlap instead of assuming it away.

**Every mutant carries its target kind and its enclosing member** in the catalog symbol —
`remove ctor field assignment`, `remove setter field assignment`, `remove local
assignment`, `remove property assignment`, `remove indexer assignment`, `remove element
assignment`, `remove parameter assignment`. Not decoration: #361's V hypothesis was about
constructor parameter-to-field writes and its N worry was about never-read options
properties, and the two had to be scorable apart. They are, and the split turned out to
be the finding.

### G1 — CS0165 is answered by the compiler, not by syntax

The general jump-removal row is parked behind CS0161 (*not all code paths return*); an
assignment cannot trip that. It has a hazard of its own: the schema makes the write
**conditional**, so a local that was assigned only here is "use of unassigned local
variable" at every later read. #354 guessed the operator would want scoping *"to field
and property assignments, or to locals with a prior initialiser"*. It wants neither —
definite assignment is a **flow** fact, not a has-an-initialiser fact, and Roslyn already
computes it. For a local or parameter target the operator asks
`SemanticModel.AnalyzeDataFlow(statement).DefinitelyAssignedOnEntry`: a target that is
definitely assigned on entry to the statement stays so after a conditional write, and
anything the analysis cannot decide (`Succeeded == false`) is refused, never assumed.

The refusals, each a compile hazard the schema would otherwise create:

| refused | why |
|---|---|
| local / parameter **not definitely assigned on entry** | CS0165 (local) / CS0177 (`out` parameter) at a later read |
| a declaration anywhere in the statement (`x = M(out var y)`) | re-scoped into the schema's block — the `BlockRemoval` `M(out var x)` case |
| a nested write (`a = b = c`, `x = M(out y)`) | a **second** target goes conditional and the flow check covers only the first |
| `x = ref y` | a ref re-point with its own ref-safety rules |
| `stackalloc` on the RHS, or a ref-like target type | CS8353 / CS9203 — the value would escape the schema's block |
| a struct field / property written **in that struct's own constructor** | CS0171 below C# 11 (every field must be definitely assigned before the ctor returns) |
| a **value-type field** whose receiver is not definitely assigned on entry (`Pair p; p.A = 1; p.B = 2;`, or the same on an `out Pair p`) | CS0170 / CS0177 — field-wise initialisation is the one shape where the write is what assigns the *receiver*, so the same flow question is asked one level out, at the variable the target roots at |
| target not an identifier, member access or element access (`(a, b) = …`, `this = …`) | out of the census's shape |

All of it compiled rather than believed, in `tests/Rewriter.Tests/AssignmentRemovalTests.cs`:
the refused shapes produce no mutant and the emitted ones compile, including a local with
no initialiser that is removable because every prior path assigned it. On the three real
targets below, **per-file shipped mutant counts are byte-identical between the control run
and the flagged run** — no backstop revert anywhere, the check #357 learned to make. That
is also why the value-type receiver row, which review added after those runs, moves no
number in this document: a site it now refuses would have been a compile failure and so a
reverted file, and there were none.

Out of shape, and counted as a reach cost: an expression-bodied member
(`set => _name = value;`) is not a statement, so neither this operator nor #354's counter
sees it.

### Reach

Against #354's `assignStmt` count (every simple-assignment statement in the target):

| target | assignment statements (#354) | removal mutants emitted | reach |
|---|---:|---:|---:|
| FusionCache | 781 | 658 | 84% |
| Shouldly | 293 | 228 | 78% |
| OpenMcdf | 397 | 355 | 89% |

The gap is the refusal table above (mostly locals not yet definitely assigned and `out`
parameters), plus `--filter`-style scoping the counter does not model. The operator adds
**+26%, +12% and +33% mutants** to the three runs.

## What was run

One control run per target with the flag **off** (`--baseline-only`, catalog kept as the
per-file count control) and one scored run with it **on**, so removal mutants and shipped
mutants carry verdicts from the same sweep. `experiments/E41_AssignmentRemoval/run.sh`
and `analyse.py`; the three analyses are committed under `results/`.

| target | commit | pick | mutants (off → on) | of which removal | kills by timeout |
|---|---|---|---:|---:|---:|
| [ZiggyCreatures/FusionCache](https://github.com/ZiggyCreatures/FusionCache) | `cfe6339` | whole lib × `FusionCacheTests.DependencyInjectionTests`, `--host mtp` (the #355 scope) | 2525 → 3183 | **658** | 2 / 261 |
| [shouldly/shouldly](https://github.com/shouldly/shouldly) | `fc3a26d` | `Shouldly` × `Shouldly.Tests` | 1825 → 2053 | **228** | 264 / 1352 (20%) |
| [ironfede/openmcdf](https://github.com/ironfede/openmcdf) | `7897fa6` | `OpenMcdf` × `OpenMcdf.Tests`, `--tf net10.0` | 1078 → 1433 | **355** | 215 / 1204 (18%) |

FusionCache is the map's provenance and #355's baseline; Shouldly and OpenMcdf are the
two targets #357 scored, chosen again so the two removal operators can be read against the
same shipped sets. All three suites were screened green on this machine first.

**FusionCache is a reach measurement, not an N measurement.** Its scope is 47
dependency-injection tests against the whole library (27.5% covered at #355), so a
survivor there says "not exercised by these 47 tests" far more often than "equivalent". It
is kept for what it was chartered on — did the window open? — and excluded from the N
verdict. **Shouldly is the clean N measurement; OpenMcdf is timeout-heavy and was run
under load** (15-minute load average 15–19, coverage phase 360 s, 856 s wall), so its
hard-kill share is a caveat and its survival rates are floors. Shouldly's 264 hard kills
are its budget clamping to 0 ms/test (the suite runs its cases in parallel, so the measured
cases already sum past the wall); its shipped set's 232 survivors sit within 4 of the 236
in `REALWORLD-SHOULDLY.md`, so the verdict pass itself is consistent with the recorded
clean run.

## Did the window open? — FusionCacheOptions.cs

The file that raised #343: 716 lines, 21 mutants, all inside lines 72–108.

| | shipped | `AssignmentRemoval` |
|---|---:|---:|
| mutants | 21 | **38** |
| lines spanned | 72–108 | **64–387** |
| covered | 21 | 34 |
| survived | 20 | 29 |

Yes, for two of the three classes #343 named. The removal mutants land on 38 distinct
lines: the constructor's option defaults (91–128, which is where the sixteen consecutive
`LogLevel.Warning` writes live — #343's enum-constant class, reached as *statements* rather
than as enum swaps), the property setters' backing-field writes (149–229), and the
deprecated forwarding setters (314–387, `set { EnableAutoRecovery = value; }` and friends).

**`Duplicate()` is not among them**, and no claim here should suggest otherwise: its 44
`EnableAutoRecovery = EnableAutoRecovery,` members are initializer members inside
`new FusionCacheOptions { … }`, not `ExpressionStatementSyntax`, so this operator never
sees them — exactly as #343 said when it filed the class. That one still wants the
**initializer-member removal** row (`not-yet`, frequency + needs-machinery, in
`ROADMAP-MUTATORS.md`), whose trigger is file-shaped precisely because of files like this
one. On the whole library **74% of covered removal sites have no shipped mutant inside the
statement at all** (258 of 348); on Shouldly 86%, on OpenMcdf 83%. The operator lands where
the census said it would, minus the class the census already said it would miss.

## V — cleared, and the ctor-field hypothesis is confirmed

Over covered removal mutants, same run:

| | FusionCache | Shouldly | OpenMcdf |
|---|---:|---:|---:|
| covered removal mutants | 348 | 147 | 324 |
| …at sites with **no shipped mutant** in the statement | 258 (74%) | 126 (86%) | 269 (83%) |
| …survived | 233 | 27 | 9 |
| survivors **no shipped survivor at the same site** | 187 / 233 | **26 / 27** | **5 / 9** |
| survivors that are the **only survivor in their method** | 7 / 233 | 6 / 27 | 1 / 9 |

On Shouldly every one of the 26 is a site no shipped mutant touches at all — there is no
"disjoint populations" argument to make here as there was for guards, because there is no
second mutant at the site to be disjoint from. The kill/survive split by target kind is the
sharper reading. #354's audited sample predicted that deleting a constructor
parameter-to-field write would be strong V, and it is:

| label (covered → survived) | FusionCache | Shouldly | OpenMcdf |
|---|---:|---:|---:|
| `ctor field` | 69 → 36 (52%) | 24 → 4 (17%) | 37 → 0 (0%) |
| `ctor property` | 104 → 92 (**88%**) | 55 → 5 (9%) | 29 → 0 (0%) |
| `field` | 19 → 13 | 4 → 1 | 118 → 4 (3%) |
| `property` | 111 → 65 | 3 → 0 | 84 → 3 (4%) |
| `local` | 22 → 9 | 26 → 4 | 28 → 1 |
| `parameter` | 4 → 2 | 26 → **12 (46%)** | 5 → 0 |
| `indexer` / `element` | 14 → 13 | 8 → 0 | 16 → 1 |

A `_cache = distributedCache;` or `_events = new FusionCacheEventsHub(…)` in a
constructor is killed by anything that then uses the object; the four Shouldly `ctor
field` survivors are genuine gaps (`Tolerance`'s `amount` and `mode` are never read on a
tested path; `OnDisposeAction`'s `action` is never disposed in a test). **V clears.**

The one label that does *not* behave is `ctor property` on FusionCache — 88% survival,
and it is the entire "options object" worry the ticket named, so it gets its own section.

## N — the rate clears, the composition is the close call

Removal survives at roughly the **shipped set's own rate** on both full-suite targets, and
well under it on one:

| | Shouldly | OpenMcdf | *(FusionCache, DI scope)* |
|---|---:|---:|---:|
| shipped operators — survival of covered | 15.8% | 9.2% | *72.5%* |
| **assignment removal — survival of covered** | **18.4%** | **2.8%** | *67.0%* |
| `BlockRemoval` on the same run (the rubric's F2 row) | 7.2% | 13.8% | *84.2%* |
| guard removal on the same target ([#357](GUARD-CLAUSE-REMOVAL.md)) | 35.9% | 16.8% | — |

Pooled over the two full suites: **36 survivors of 471 covered (7.6%)** against the shipped
set's 322 of 2443 (13.2%). This is not the guard-removal picture. Guard removal sat at
roughly twice the shipped set on both targets and above `BlockRemoval` on both; assignment
removal sits *at* the shipped set on Shouldly (2.5× `BlockRemoval` there) and at a third of
it on OpenMcdf (0.2× `BlockRemoval` there). Whichever of those two is the "true" ratio, the
rate is not what the N floor is about.

**The composition is.** All 36 full-suite survivors were read, not sampled. Four classes,
and which target they come from matters:

1. **A write whose only reader is a failure message** — *14 of Shouldly's 27.*
   `actualExpression = actualExpression.NormalizeDelegateExpression();` (ten sites across
   the `Should.Throw*` family), `expected = _transform(expected);` in
   `StringDifferenceHighlighter`, and `FileName = actualCodeGetter.FileName;` /
   `LineNumber = …` on the assertion context. Each normalises a value that then appears
   only in the text of an assertion failure. Shouldly asserts its messages exhaustively
   (approval tests) and these *still* survive: the tested inputs need no normalising, so
   the removal is unobservable on the suite's inputs. This is F1's family — text that is
   never asserted — but not F1's slot: it is a parameter re-assigned to a call on itself,
   not an argument to an exception constructor or a logger, so the carve-out registry
   cannot name it syntactically. **It prices into N.** It is also *Shouldly-shaped*: an
   assertion library's product is its messages, and the class is absent on OpenMcdf.
2. **Bookkeeping whose removal only costs work** — *2–5 of OpenMcdf's 9, and FusionCache's
   `Dispose` bodies.* `isDirectoryEntryDirty = false;` after a flush (removal means one
   redundant flush later, not a wrong file); `_mca = null;` / `_events = null;` in
   `Dispose` (observable only by a post-dispose access nobody tests); `Position = …`
   restores around a stream switch. Equivalent by intent, like #357's fast-path guards, and
   like them not syntactic.
3. **Write-only data carriers** — *3 of Shouldly's 27; the FusionCache options case.*
   Properties assigned in a constructor and read by nothing in the tested surface:
   Shouldly's vendored `JetBrainsAnnotations.cs` (53 removal mutants emitted, 3 covered,
   all 3 survived — attribute metadata no code consumes), and every one of
   `FusionCacheOptions`'s 26 and `FusionCacheEntryOptions`'s 28 covered constructor
   defaults under the DI scope. The FusionCache instance is scope-limited (nothing in 47 DI
   tests reads a log-level default), the JetBrains one is permanent.
4. **Environment-conditional normalisation** — *1.* `fileName =
   DeterministicBuildHelpers.ResolveDeterministicPaths(fileName);` is a no-op unless the
   build was path-mapped.

That leaves **roughly 9 of Shouldly's 27 and 4–7 of OpenMcdf's 9 as genuine test gaps**:
the three `e = (e as AggregateException)?.InnerException ?? e;` unwraps (no `Task`-flavoured
test throws an `AggregateException`), the four `Tolerance` / `OnDisposeAction` /
`ExpressionStringBuilder` constructor writes, `Fat[RangeLockSectorId] = EndOfChain;`,
`added = true;` in `TransactedStream.Write`, `max = entry;` in the directory-tree
validator. Real findings, and no shipped operator can produce any of them.

So: **by rate, N clears; by composition, it is a close call** — on the cleanest target,
survivors are predominantly one message-shaping idiom rather than gaps. The rubric is
explicit about what a close-call N gets: *"deliberately conservative — a stellar-V,
great-C, middling-N operator lands `opt-in`, not `default-on`"*, and *"a case that feels
wrongly demoted is a signal to re-examine the floor definition, not to bolt on a
compensating fudge factor"*. `opt-in` it is, and the row is recorded with the number and
the reading, not with a verdict dressed as a floor.

**What promotes it to `default-on`:** survivor composition on a wider slice of the corpus —
five or more full-suite targets — reading predominantly genuine, *or* a spelling for class 1
that the carve-out registry can hold. Both are cheap now: the operator is shipped, the run
script is committed, and every survivor carries its target kind. What does *not* promote
it is a lower rate on more targets; the rate was never the problem.

## The `ctor property` finding, and what it says about options objects

FusionCache's constructor-property writes survived at 88% (92 of 104) under the DI scope.
By right-hand side: **48 are default values** (`FailSafeActivationLogLevel =
LogLevel.Warning;`, `FailSafeMaxDuration = FusionCacheGlobalDefaults.…;`), 34 are
parameter-to-property, 10 other. On the two full suites the same label survived at 9% and
0%. So the "options object is an equivalent-mutant factory" worry the ticket raised is real
**as a property of the scope, not of the shape**: an options class whose defaults are never
*read* by the tests in scope emits a removal mutant per default, and each survives. Under a
full suite that reads them, they die.

That is exactly the [#360](https://github.com/StuDevLabs/mutato/issues/360) question in
concrete form. `FusionCacheOptions.cs` under the DI scope goes from *21 mutants, 20
survivors* to *59 mutants, 49 survivors* with the flag on: the file is now reachable, and
its score is now a truthful statement that these 47 tests assert none of its defaults.
Whether a report should say "this file's survivors are unread defaults" is #360's to
decide; this operator makes the question visible rather than hiding it behind a blind
file.

## G2, C, and what the rubric did not need

**G2 — observability: ✅** for the operator; classes 2–4 above are G2-equivalent
sub-contexts, none syntactically identifiable, so they price into N (the ConfigureAwait
mechanic in reverse, as with #357's fast-path guards).

**C — cost: ✅.** One branch in `VisitExpressionStatement`, one `AnalyzeDataFlow` per
local/parameter write, no new schema, no extra pass. Instrumentation of FusionCache took
7.1 s with the flag against 9.9 s without (noise). The visible cost is mutant volume —
+12% to +33% on these targets — which is a sweep-time cost, not an engine one.

**Frequency: ✅** by #354 (12.38/kLOC median, 38 of 38 targets). Not relitigated.

**The rubric needed no amendment**, which is the second site-shaped row to say so after
#357. The V floor's question — *does killing it prove an assertion the suite should have
had?* — translated directly: a killed `_cache = distributedCache;` proves the suite uses
the object, a surviving `Tolerance.mode = mode;` proves nothing exercises the mode. The N
floor's composition reading is what did the work, exactly as it did for String (F1) and
BlockRemoval (F2). #353's fog entry on a site-shaped amendment stays unfilled by this
ticket too.

## Caveats

- **Two full-suite targets.** The N reading rests on Shouldly and OpenMcdf; FusionCache is
  a reach and V measurement under a 47-test scope and is excluded from the N verdict on
  purpose. A `default-on` promotion needs the wider slice named above.
- **OpenMcdf ran under load** (load average 15–19 for the sweep; coverage 360 s). Its
  hard-kill share (18%) is below #357's run (57%) but the wall is not comparable to any
  recorded OpenMcdf run and nothing here uses it. A fabricated kill removes a survivor, so
  its 2.8% is a floor.
- **Shouldly's budget clamped to zero** (parallel suite) and it hard-killed 264. Its
  shipped survivor count matches the recorded clean run within 4, so the verdict pass is
  consistent, but the same floor caveat applies to its 18.4%.
- **All 36 full-suite survivors were read; FusionCache's 233 were sampled** (7 per label).
  The four classes are named from the full reading; the FusionCache class-3 count is a
  by-type breakdown of the catalog, not a survivor-by-survivor reading.
- **Shouldly and OpenMcdf are newer commits than their `REALWORLD-*.md` runs** and than
  #357's runs (`ff69151` → `fc3a26d`, `2c2ad0e` → `7897fa6`). The shipped-set rates here
  differ from #357's (15.8% vs 19.7%, 9.2% vs 7.1%) for that reason and the load one;
  every comparison in this document is same-run.
- **Vendored source is not generated source.** `JetBrainsAnnotations.cs` contributes 53
  removal mutants and 3 survivors that are noise by construction; the generated-code
  exclusion does not see it because it carries no `<auto-generated>` header. Not an
  operator matter, noted for whichever ticket next looks at what "the target's own code"
  means.
