# ++/-- outside statement position: measured

Ticket: [#527](https://github.com/StuDevLabs/mutato/issues/527). Date: 2026-11-16. Harness:
`scripts/corpus-ab` in flag mode, plus a syntax counter over the #354 corpus. Raw output, the
counter and the run script are in
[`experiments/E527_ExprIncrement`](../../experiments/E527_ExprIncrement).

The roadmap shelved expression-position `++x↔x++` as `not-yet` (frequency + needs-care:
"Rare in expression position"), and the Stryker gap table called it a narrow sub-gap. Neither
cited a count. The Update row mutated `x++;` only as an `ExpressionStatementSyntax`, which
also left out every `for` incrementor. A Stryker-vs-mutato bench on Dekaf (2026-11-15) found
32 Stryker `x++→x--` mutants in two protocol files that mutato did not make: 10 inside
expressions (`span[pos++] = (byte)value;`) and 22 in `for` incrementors.

## Verdicts

| Sub-shape | Mutants | Disposition | Pooled survival of covered | Kills that were a runtime fault |
|---|---|---|---:|---:|
| **value slot**: indexer argument `buf[pos++]`, comparison operand `--refs == 0`, any other value `var id = _next++` | flip `x++→x--`, swap `x++→++x` | **default-on** | **2.4%** (4 / 164) | 19% |
| **statement slot**: `for` initializer, body of a void lambda or member (`void Inc() => _n++;`) | flip | **default-on**, as the shipped statement row in another spelling | 0 / 2 | — |
| **`for` incrementor**: `for (…; …; i++)` | flip | **opt-in**, `--for-increments` (floor **V**) | **0.0%** (0 / 88) | **82%** |
| *(same runs)* shipped set | | | 17.7% (1085 / 6114) | 14% |
| *(same runs)* shipped statement `x++;` | | | 24.6% (14 / 57) | 54% |

Per-file counts of every shipped category are identical with the flag off and on, on all six
targets. No mutant timed out.

## Frequency: the "rare" premise, counted

`experiments/E527_ExprIncrement/Program.cs` classifies every `++`/`--` in the #354 corpus (38
targets, the roots `experiments/E38_SiteHistogram/run.sh` scored, file selection and line
denominator copied from that counter). The #354 clones lived in `/tmp` and were gone, so
`clone.sh` re-clones each target at its last commit on or before 2026-08-24, #354's date
(`shas.tsv`). 31 of 38 targets reproduce #354's line count exactly. #354 recorded no SHAs,
and the other 7 differ: by 1–3% for StackExchange.Redis, Nerdbank.MessagePack and Quartz, and
by more for four workspace checkouts (Humanizer, LocalSqsSnsMessaging, Shouldly,
EnumerableAsyncProcessor).

| shape | sites / kLOC (median of 38) | mean / kLOC | corpus total | targets with ≥ 1 | per 100 emitted mutants (median of 20) |
|---|---:|---:|---:|---:|---:|
| statement `x++;` (shipped) | 0.55 | 0.81 | 850 | 30 | 1.00 |
| **`for` incrementor** | **0.95** | **1.45** | **1,519** | **34** | **0.99** |
| inside an expression | 0.13 | 0.49 | 515 | 26 | 0.15 |
| ↳ of which indexer arguments | 0.01 | 0.33 | 351 | 20 | 0.00 |
| lambda or member expression body, `for` initializer (syntax cannot tell a void body from a value) | 0.00 | 0.00 | 6 | 4 | — |

- **`for` incrementors are not rare.** They are the most common `++` slot in the corpus, 1.8×
  the statement row that ships.
- **Inside an expression, the median is low but the mass is concentrated.** 515 sites is 61%
  of the statement row's 850, but they sit in buffer, parser and collection code:
  StackExchange.Redis has 156 indexer sites (2.2 per kLOC), the OpenTelemetry SDK 46 (most of
  them in one encoder), Dekaf 45; ZLinq and SuperLinq have 29 and 34 expression sites in all.
  Two thirds are indexer arguments, the
  cursor idiom `buf[pos++]`. `expr-sites.csv` lists every one.

The median for the inside-expression shape (0.13 per kLOC) is below the 0.79 of the
initializer-member row that frequency shelved (`ASSIGNMENT-SHAPED-CORPUS.md`). It does not
shelve this one, for a reason the rubric gives: frequency is "shelved until the corpus
justifies the maintenance", and that floor is aimed at a new operator. This is not one. It
lifts a positional restriction from the shipped Update row, in the same category, with the
same transformation, and the code costs nothing where no site exists. Against the operator it
extends, the expression slot is the same order of magnitude (515 sites against 850).

## Value semantics (the needs-care half)

| Mutant | What changes | Where it bites |
|---|---|---|
| postfix flip `x++ → x--` | the value read is the same; the variable moves the other way | `buf[pos++]`: this read or write hits the right slot and the *next* one is two slots off, or falls off the front (an index fault) |
| prefix flip `++x → --x` | value and final state both move by 2 | `if (--refs == 0)` never reaches zero, so the release never happens |
| fix swap `x++ ↔ ++x` | the final state is the same; only the value read moves by 1 | `buf[pos++] = b → buf[++pos] = b` writes one slot late and leaves a hole; `var id = _next++ → ++_next` shifts every id by one, which is equivalent wherever only distinctness matters |
| any mutant in a statement slot | the value is discarded | the swap is definitionally equivalent there (G2), so it is not offered; the flip is the shipped statement mutant |
| a flipped `for` incrementor | the loop walks backwards from its start | the second pass reads `a[-1]` (an index fault), or the counter runs until the loop budget trips; only a loop that never runs twice survives |

The schema is a ternary, `(Sel(n)==n ? x-- : x++)`, so exactly one arm runs and the operand's
side effects (an indexer argument `a[F()]++`, a property getter and setter, a `ref` local) run
once, as they did. A `checked` context stays around both arms, so a flip that crosses the type's
other boundary throws `OverflowException`, a real difference a test can see.

A statement-expression slot cannot hold a ternary (CS0201), so it gets the discard schema
`_ = (Sel(n)==n ? i-- : i++)`. The slots are a `for` incrementor or initializer, and the
expression body of a lambda or member that returns no value (void, or async with no result).

Refused, each compiled with the operator on in `ExpressionIncrementTests` and
`HostileShapesTests`:

- **a user-defined `++`**: its type need not define `--`, so the flip may not exist (G1);
- **`dynamic`**: the operator is bound at run time;
- **an operand that declares a variable** (`a[Read(out var k) - k]++`, `a[o is int k ? k : 0]--`):
  both arms would declare it (CS0128);
- **a discard slot with a symbol named `_` in scope** (`xs.ForEach(_ => n++)`): the assignment
  would bind to that parameter instead of discarding.

`Interlocked.Increment(ref x)` is a call, not `++`, and is out of scope. It would be a sibling
swap (`Increment↔Decrement`) in the Linq-style table, not this row.

Not refused, and pinned in `HostileShapesTests` ("increments through indexers, properties, refs
and checked"): span and ref-returning indexers, `ref int r = ref a[i++]`, nullable and enum
operands, `checked(b++)`, interpolation holes, a lambda whose natural type is `Func<int>`, and
`Task.Run(() => n++)`, whose overload resolution picks `Func<int>` before and after.

## What was built

`SchemataRewriter.ExpressionIncrement` (`src/Mutato.CscWrapper/Support.cs`), reached from
`VisitPostfixUnaryExpression` and `VisitPrefixUnaryExpression` for every `++`/`--` that is not an
expression statement. `IncrementSlot` names the slot, and the symbol carries it, so the catalog
splits by sub-shape: `++ -> -- (index)`, `x++ -> ++x (value)`, `-- -> ++ (cond)`,
`++ -> -- (stmt)`, `++ -> -- (for)`. The labels match the counter's.

## Targets

| target | scope | why |
|---|---|---|
| `dekaf-protocol` | `KafkaProtocolReader.cs`, `KafkaProtocolWriter.cs` against the protocol test project, Release | the motivating bench scope; buffer cursors |
| `otel-sdk` | `SelfDiagnosticsEventListener.cs` and its test class | 41 `buffer[pos++]` writes in one encoder |
| `superlinq` | the 13 files with `++` in value slots | counters in value position: `yield return (index++, item)`, `if (i++ > 0)`, `var size = Count++` |
| `lunr`, `shouldly` | whole project | `for`-heavy (Shouldly's difference highlighters) |
| `cake` | Cake.Core, whole project | **held out**: not looked at while building or refusing |

The three new rows are in `targets.tsv` with their quirks: a Release catalog is
`mutants.Release.json`, which `run.sh` now finds; OTel's full suite OOM-kills a 12G unit; SuperLinq
builds with the box's .NET 11 SDK.

## Results

`results/summary.txt`, from each target's `analyse.py` output in `results/<target>.txt`:

| target | A | B | new | revert | new surv / cov | shipped surv / cov |
|---|---:|---:|---:|---|---:|---:|
| dekaf-protocol | 719 | 761 | 42 | PASS | 0 / 30 | 95 / 477 (19.9%) |
| otel-sdk | 140 | 223 | 83 | PASS | 0 / 83 | 21 / 137 (15.3%) |
| superlinq | 448 | 511 | 63 | PASS | 4 / 57 (7.0%) | 83 / 403 (20.6%) |
| lunr | 730 | 750 | 20 | PASS | 0 / 20 | 109 / 678 (16.1%) |
| shouldly | 2523 | 2572 | 49 | PASS | 0 / 43 | 388 / 1996 (19.4%) |
| cake (held out) | 3057 | 3079 | 22 | PASS | 0 / 21 | 389 / 2423 (16.1%) |

**Dekaf reproduces the Stryker gap exactly.** The 22 `for` flips split 10 killed and 12 with no
coverage, the 10 index flips are all killed (Stryker: 20 killed, 12 no coverage, 0 survived),
and the 10 index swaps Stryker does not offer are killed too.

**The revert check caught one bug, and it was fixed before the numbers above.** At the first
gated commit `for (i--; i >= 0; i--)` gave its initializer a bare ternary, CS0201, and the
backstop reverted SuperLinq's `ScanRight.cs` whole (`results/superlinq.at-1fd0ed8.txt`). A `for`
initializer is a statement slot; `c2ccabd` gives it the discard schema, and it has a hostile
row. It is the corpus's only `for`-initializer `++`, and the other five targets passed the
revert check at the first commit, so only SuperLinq was re-run.

### How the mutants die (the V evidence)

`kills.py` reads each kill's `statusReason` and calls it a **fault** when any exception it names
is a runtime fault the mutant caused by itself: index or argument out of range, the loop
budget, the deadline, overflow, a null dereference, a read past the end of a buffer. A test
that expected an assertion and got a fault names both ("should throw ShouldAssertException but
threw IndexOutOfRangeException"), so any fault named counts. Otherwise a kill is an **assert**
(an assertion library's exception) or **other** (a domain exception). Pooled over the six
targets (`results/kills.txt`):

| set | covered | survived | killed | fault | assert | other |
|---|---:|---:|---:|---:|---:|---:|
| shipped (same runs) | 6114 | 1085 | 5029 | 683 (14%) | 3512 | 834 |
| shipped statement `x++;` | 57 | 14 | 43 | 23 (53%) | 18 | 2 |
| `for` flip | 88 | 0 | 88 | **72 (82%)** | 14 | 2 |
| index flip | 58 | 0 | 58 | 16 (28%) | 40 | 2 |
| index swap | 58 | 1 | 57 | 10 (18%) | 46 | 1 |
| cond flip + swap | 24 | 1 | 23 | 3 | 19 | 1 |
| value flip + swap | 24 | 2 | 22 | 2 | 15 | 5 |

(One `stmt` flip on SuperLinq was killed by a fault; lunr's `void Backup() => _pos--;`, labelled
`body` at the first commit, by a domain exception.)

A second V measure, as #361 used: of the value-slot sites, **37 of 86 have no shipped mutant on
their line**. The cursor or counter was the only thing there to mutate. Of the `for` sites,
**0 of 105** do: the loop condition's Comparison mutants are always on the same line.

### Composition: the four survivors, all value slots on SuperLinq

| survivor | verdict |
|---|---|
| `AssertCount`: `if (++c > count) break;` → `c++` | **genuine**: the element after `count` is yielded before the count assertion throws; no test checks that nothing past `count` comes out |
| `Heapify`: `nodes[index] = nodes[--Count];` → `Count--` | **genuine**: removing a duplicate copies a stale slot past the end; no test heapifies a queue with a duplicate whose last node matters |
| `Buffer`: `if (i++ % skip == 0)` → `i--` | **equivalent**: `-k % skip == 0` exactly when `k % skip == 0` |
| `PartialSortBy`: `(keySelector(item), index++)` → `++index` | **equivalent**: the index is only a stability tie-breaker, so starting it at 1 changes no order. This is the id-counter class the value-semantics table predicts for the swap |

Two equivalents in 164 covered value-slot mutants is 1.2%.

## Disposition by the rubric

- **Value slots (flip and swap): default-on.**
  - G1: refusals compiled; per-file counts identical on six targets after the initializer fix.
  - G2: the swap is offered only where the value is read.
  - V: three in four kills are a failed assertion on the value the cursor or counter produced,
    and 43% of the sites carried no other mutant.
  - N: 2.4% survival of covered against the same runs' 17.7%; the survivors split two genuine,
    two equivalent.
  - C: no timeouts, no new machinery, one visitor in an existing category.
- **Statement slots (flip): default-on.** `void Inc() => _n++;` and `for (i--; …)` are
  `_n++;` in another spelling. Leaving them out would make the shipped row depend on how a
  statement is written.
- **`for` incrementor (flip): opt-in, `--for-increments`, floor V.** It clears G1, G2, the
  frequency floor (the most common slot), N (no survivors) and C (no timeouts). It fails V:
  82% of its kills were an index fault or the loop budget, against 14% for the shipped set. Not
  one of 88 covered mutants survived, and none sat on a line without another mutant. Killing it
  proves the loop ran at least twice, which coverage already says, and it would add mutants
  that always die: 105 of the 279 new mutants here, 43 of Shouldly's 49. #453 put loops
  forced false behind a flag on the same floor, for the same reason
  (`FORCE-CONDITIONALS.md`).
  - **What would flip it:** survivors on a `for`-heavy target whose kills are assertions rather
    than faults. That would be loops whose body tolerates any index, such as early-exit
    searches or loops over a fixed-size table.

### An observation about the shipped row

The shipped statement row is fault-shaped too: 53% of its kills were faults. It survives at
24.6% here, against 17.7% for the shipped set, and at 10 of 16 on SuperLinq (version counters
such as `_version++;` that nothing reads). That is the rubric walk's row 12 (V/N/C all ✅,
a-priori) meeting a measurement for the first time. It is recorded here, not acted on: this
ticket's measurement was not designed to judge that row.
