# Non-void call removal: measured, and opt-in

Ticket [#418](https://github.com/StuDevLabs/mutato/issues/418), roadmap tranche 2 row 9, under
the spec [#407](https://github.com/StuDevLabs/mutato/issues/407). Measured with the corpus A/B
harness ([#408](https://github.com/StuDevLabs/mutato/issues/408), `scripts/corpus-ab`) in flag
mode, from commit `e1094a6` (the gated commit) built once to a frozen directory. Run script,
raw analyses and survivor listings:
[`experiments/E45_CallRemoval`](../../experiments/E45_CallRemoval). Date: 2026-10-30.

> ℹ️ **Reading the survival rates below.** Every rate is *survivors as a share of COVERED
> mutants*, and every comparison is against the **same run's** shipped operators. A score
> difference under about 1 point is noise (#355), so no argument here rests on one.

**Disposition: `opt-in`, behind `--call-removal`. The failing floor is N, on composition.**
Per-file counts of every shipped category are identical with the flag off and on, on all five
targets. Pooled, the new set survives at **9.6%** of covered (30 of 311), against the shipped
set's **17.9%** (1122 of 6253) in the same runs, so the rate passes. The composition does not:
**11 of the 30 survivors are genuine test gaps and 19 are equivalent or nearly so.** Most of the
19 are one class: a call that repeats state another statement already establishes. Examples are
a pool that clears its builder on both `Rent` and `Return`, a JSON reader advanced to a token it
is already on, a stack popped just before its context is discarded, and an `EnsureCapacity`
hint. Nothing in the call's syntax or symbol tells these apart from the genuine ones, so the
carve-out registry can't hold them. This is #361's rule: composition can fail N even when the
rate passes.

## The transform

A call statement whose result is discarded is deleted, under the category `CallRemoval`, with
the symbol `remove <Method>()`. Examples are `list.Remove(x);`, `sb.Append(y);`,
`dict.TryAdd(k, v);` and `Interlocked.Increment(ref n);`. BlockRemoval already does this for
void calls. The schema is the same `StmtGuard` (`{ if (Sel(id) != id) { stmt } }`), and the
replacement is `""`.

`SchemataRewriter.VisitExpressionStatement` in `Mutato.CscWrapper/Support.cs`, directly after
BlockRemoval's rule:

- **It keys on the statement, not the call.** A fluent chain `sb.Append(a).Append(b);` is one
  mutant: the statement's own invocation is the outer `Append`, and the inner one is not a
  statement.
- **It never emits on the same statement as BlockRemoval.** A void call returns as BlockRemoval
  before this rule runs, and the test pins that BlockRemoval's rows are unchanged when the gate
  opens.
- **Refusals** are BlockRemoval's, and each is compiled with the gate open in
  `tests/Rewriter.Tests/CallRemovalTests.cs`:
  - a declaration argument (`d.TryGetValue(k, out var v);`), because the guard block would
    shrink `v`'s scope (CS0103);
  - an `out` write to an outer local that is read later (`int n; int.TryParse(s, out n);`),
    which would leave `n` unassigned (CS0165);
  - the carve-out registry's unobservable removals, such as a logging extension on an
    `ILogger` that happens to return a value. A look-alike `audit.Log(x)` on a user type is
    still removed;
  - shapes that are not call statements: `await M();`, `=> M()` in a member or an expression
    lambda, and `_ = M();`. A call made through `?.` (`x?.M();`) is one, read through to the
    call the chain ends in, for BlockRemoval and this rule alike
    ([#1050](https://github.com/StuDevLabs/mutato/issues/1050),
    [`CONDITIONAL-CALL-REMOVAL.md`](CONDITIONAL-CALL-REMOVAL.md)); it was refused here until then.

## Targets

| target | SHA | scope | why |
|---|---|---|---|
| baynezy/Html2Markdown | `b9f7c50` | full suite (`TestPath` set to the fixtures dir) | the motivating evidence ([`REALWORLD-HTML2MARKDOWN.md`](../REALWORLD-HTML2MARKDOWN.md), Stryker-only table) |
| LunrCore | `499f4aa` | full suite | tuning, as in E44 |
| Shouldly | `ff69151d` | full suite | tuning, as in E41/E44 |
| Cake.Core | `329e253` | full suite, `--tf net10.0` | tuning, as in E44 |
| OpenTelemetry.Api | `454041748` | full suite | **held out**: never looked at while the refusals were chosen |

Each target ran from a private clone under `~/oss/cr418`, so no concurrent job shared its
`obj/`, at `-w 4`, one target after another, in one memory-capped user unit.

## 1. Revert check: no file lost a mutant

| target | A (off) | B (on) | new | per-file counts of shipped categories |
|---|---:|---:|---:|---|
| Html2Markdown | 336 | 362 | 26 | identical |
| LunrCore | 695 | 719 | 24 | identical |
| Shouldly | 2383 | 2475 | 92 | identical |
| OpenTelemetry.Api | 957 | 979 | 22 | identical |
| Cake.Core | 3305 | 3540 | 235 | identical |

None of the 399 new mutants is a compile error that would make the backstop revert its file.

## 2. Survival of covered, new set against the same run's shipped set

| target | new covered | new survived | new % | shipped covered | shipped survived | shipped % |
|---|---:|---:|---:|---:|---:|---:|
| Html2Markdown | 26 | 3 | 11.5% | 326 | 17 | 5.2% |
| LunrCore | 24 | 10 | **41.7%** | 650 | 109 | 16.8% |
| Shouldly | 76 | 2 | 2.6% | 1890 | 328 | 17.4% |
| OpenTelemetry.Api *(held out)* | 14 | 3 | 21.4% | 750 | 160 | 21.3% |
| Cake.Core | 171 | 12 | 7.0% | 2637 | 508 | 19.3% |
| **pooled** | **311** | **30** | **9.6%** | **6253** | **1122** | **17.9%** |

The pooled rate is about half the shipped set's. Per target it is not uniform: LunrCore runs at
2.5× and Html2Markdown at 2.2× their shipped rates, the held-out target matches its shipped rate,
and Shouldly and Cake.Core are far below theirs. The two high targets are small (24 and 26 new
mutants), and what drives them is the composition in section 3, not a sampling accident.

### By call family, pooled

`families.py` groups each target's per-symbol rows by method name, into families defined by
what the method returns:

| family | total | covered | survived | surv % |
|---|---:|---:|---:|---:|
| fluent: returns its receiver (`Append*`, `Clear`, `SetTag`, `SetStatus`, `AddEvent`, builder `Add*`, DI `Singleton`, task `IsDependentOn`) | 275 | 219 | 7 | **3.2%** |
| bool or count result (`Add`, `Remove`, `TryAdd`, `TrySet*`, `Increment`) | 42 | 32 | 8 | 25.0% |
| reader, cursor or stack positioning (`Read`, `AdvanceTo`, `Pop`, `Consume`, `Expect`, `Visit`, `Accept`) | 73 | 58 | 14 | 24.1% |
| other (`EnsureCapacity`, `ContinueWith`, platform calls) | 9 | 2 | 1 | 50.0% |

Two thirds of the operator's mutants are fluent calls, and they are almost all killed. A
`StringBuilder` append whose result nobody reads is still the line the output depends on. The
fluent family is not free of the equivalent class, though. Its 7 survivors are 3 genuine
(Html2Markdown's CRLF `Append`, OpenTelemetry.Api's `SetStatus` and `SetTag`) and 4 equivalent:
the `Clear()` pair, Cake.Core's trailing `AppendLine()`, and the `QuoteAwareStringSplitter`
`Append` the loop repeats. Return type alone does not separate the two. What the fluent family
has is fewer of them: 4 equivalent survivors in 219 covered, against 15 in the other 92.

## 3. Survivor composition: all 30 read at source

**Genuine (11).** A test that exercised the path and checked its outcome would kill each one.

| target | site | why it is a gap |
|---|---|---|
| Html2Markdown | `Converter.StandardiseWhitespace`: `builder.Append(newLine);` (the `\r\n` case) | no test feeds CRLF input; Stryker reports the same survivor |
| Shouldly | `EquivalencyComparison.CompareNodes`: `_activePairs.Remove(pair);` | the active-pair set is shared with nested unordered comparisons; a pair left in it is treated as a cycle later |
| OpenTelemetry.Api | `ActivityExtensions.SetStatus`: `activity.SetStatus(ActivityStatusCode.Error, …)` | no test asserts the Error status this extension sets (fluent, result unused) |
| OpenTelemetry.Api | `ActivityExtensions.SetStatus`: `activity.SetTag(StatusDescriptionKey, …)` | the description tag is never asserted |
| Cake.Core | `ConfigurationParser.ParseKeyAndValue`: `tokens.Expect(Value, "Expected to find value.")` | the malformed-config error path is untested (a guard-removal-shaped gap) |
| Cake.Core | `ScriptAnalyzerContext.Analyze`: `_processedScripts.Add(path);` | a script loaded twice (or cyclically) is never tested |
| Cake.Core | `ScriptProcessor.InstallAddins`: `result.Add(assembly.Path);` | the returned addin reference list is never asserted |
| Cake.Core | `ScriptConventions.GetDefaultAssemblies`: `result.Add(typeof(…).Assembly)` ×3 | the default reference set is never asserted |

**Equivalent or nearly so (19).** Every one of them is a call whose effect another statement
also produces, or one that nothing downstream reads:

| class | count | sites |
|---|---:|---|
| a reset done twice | 2 | Html2Markdown `StringBuilderPool.Rent` and `.Return`: `builder.Clear();`. Each one is redundant given the other, which is the equivalence the H2M report predicted |
| a reader already on the token | 9 | LunrCore: `reader.AdvanceTo(StartObject/StartArray)` ×7 and `AdvanceToToken()` after a `ReadValue` has already moved there (comment tokens only surface under `JsonCommentHandling.Allow`); `reader.Read()` in `IndexJsonConverter.Read`, which the next `AdvanceTo` does anyway |
| a stack popped before it is discarded | 3 | Cake.Core `GlobVisitor`: `context.Pop();` at the end of `VisitRelativeRoot`, `VisitSegment` and `VisitUnixRoot` |
| a read the next loop repeats | 2 | Cake.Core `ConfigurationTokenizer`: `reader.Read();` before `SkipComment`, which skips the `;` itself; `QuoteAwareStringSplitter.Read`: the first `Append((char)reader.Read())`, which the loop body re-reads |
| a performance hint | 1 | Shouldly `StackTraceHelpers`: `builder.EnsureCapacity(n);` |
| a value that is never present | 1 | OpenTelemetry.Api `Baggage.Create`: `baggageCopy.Remove(key)` on a fresh copy, which cannot already hold the key |
| a memo, or whitespace no one asserts | 1 + 1 | LunrCore `Index.Query`: `termFieldCache.Add(termField)`. The `continue` it feeds only skips work that would recompute the same match, so this is probably equivalent. Cake.Core `MethodAliasGenerator`: the trailing `builder.AppendLine();` of generated code |

So 37% of the survivors are genuine. #407's rule wants survivors that are "predominantly
genuine", and that fails. Assignment removal fell short of the same bar by a smaller margin
(#361: a third of Shouldly's survivors and half of OpenMcdf's were genuine).

### Html2Markdown: the motivating case

Stryker's three Stryker-only removals all come back: `builder.Append(newLine);` and
`builder.Clear();` ×2, and nothing else on this target survives. The operator closes the gap the
report named. It also brings in the pair of equivalents the report already flagged. That is the
whole operator in small: one real finding and two that cost the user a read.

## Why opt-in, and what would flip it

- **Revert check:** passes on all five targets.
- **Rate:** passes when pooled (9.6% against 17.9%), though not on every target.
- **Composition:** fails, with 11 genuine survivors against 19 equivalent ones. The equivalent
  class is "this call repeats state that is already established". Proving that would take
  data-flow reasoning about the receiver's state. The registry spells contexts, and this is
  not a context. Only `EnsureCapacity`/`TrimExcess`-style capacity hints are spellable, and the
  corpus shows one of them.

**What would promote it:** not a return-type split on this evidence. The fluent subset (a method
whose return type is its receiver's) clears the rate easily, at 3.2% over 219 covered, but only
3 of its 7 survivors are genuine, so it fails the same composition test. It is the least noisy
place to look: one equivalent survivor per 55 covered mutants, against one per 6 in the other
families. Two routes remain:
- composition on more full-suite targets, as for assignment removal;
- a way to recognise "this call repeats state already established" (a reset paired with
  another reset, a cursor already at its target), which would need receiver data flow and no
  registry context provides.

Flag: `--call-removal`, config key `call-removal`, the third gated row csc-mutato honours
(`GatedOperators.HonouredBy`).
