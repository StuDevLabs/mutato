# Code that only feeds diagnostics gets no mutants

**Status:** accepted, Dec 17 2026; all three slices built (#1061). Extends ADR 0001 from the diagnostic call itself to
the code that only exists to feed it. The rule: if deleting a diagnostic sink would let you delete other code too,
the way an IDE greys out a local nothing reads any more, then that code gets no mutants either.

## Context

ADR 0001 carves diagnostic text: a log template, an exception message, a `Debug.WriteLine` string. The registry
(`src/Mutato.CscWrapper/CarveOuts.cs`) puts each call it recognises in one of three contexts:

| Context | Calls | What is carved | What keeps its mutants |
|---|---|---|---|
| `Invariant` | `Debug.Assert`, `ThrowIf*`, disposal, `[Conditional("DEBUG")]` | the whole call, arguments included | nothing |
| `Call` | `ILogger.LogX`, `[LoggerMessage]` methods (#1061), `Debug`/`Trace` writes | string literals passed directly; removing the call, if receiver and arguments are side-effect free | every other operator inside the arguments |
| `Message` | `new *Exception(…)`, `.LogX` on a non-logger | string literals passed directly | everything else |

`ignore-methods` works like `Invariant`: a matched call keeps no mutants at all.

Real log calls rarely pass a bare name. They format something first, and that work keeps its mutants:

```csharp
var names = string.Join(", ", items.Select(i => i.Name));                 // (a) a local only the log reads
_log.LogInformation("Sent {Names} to {Peer}", names, peer ?? "unknown");  // (b) the call, (c) the `??`
```

- **(a)** Every operator in `names`'s initializer is mutated, though the log is the only place its value goes.
- **(b)** Removing the call is kept. `IsSideEffectFree` is syntactic and counts any call as work, so it keeps the
  removal mutant for `string.Join`, `DateTime.UtcNow.ToString("o")` and `x?.GetType().Name` alike.
- **(c)** Operator mutants inside the arguments (`??` → left, ternary arms, `+`) are kept. Only String literals ask
  the registry.

On Brighter core with #1061, 69 log-call mutants were kept for these reasons. They were calls whose arguments call
something, and the mutants nested inside those arguments. Most of them survive, and the rest are killed only by tests
that assert log text.

The PIE model names the condition: a mutant is killed only if the test **executes** it, it **infects** the state, and
that state **propagates** to something the test checks. A value whose only destination is a diagnostic sink can't
propagate, unless the test reads the sink. The `Call` carve already accepts that exception for the call itself.

### Prior art

No tool we found skips a mutant because its value reaches only logging through pure code. The closest come at it
syntactically or by heuristic:

| Tool | What it skips | Purity | Data flow |
|---|---|---|---|
| Stryker.NET `ignore-methods` ([filter](https://github.com/stryker-mutator/stryker-net/blob/master/src/Stryker.Core/Stryker.Core/MutantFilters/IgnoredMethodMutantFilter.cs)) | every mutant inside the call's arguments, lambdas included, and a statement made only of ignored calls; no default list | none: `Log(x, Increment())` loses real mutants | none: its docs say a value passed through a variable "won't [be skipped] because we cannot currently detect this" |
| PIT `avoidCallsTo` | every line that calls a listed package; logging packages by default | none | none |
| Google's "arid nodes" ([ICSE-SEIP 2018](https://research.google/pubs/state-of-mutation-testing-at-google/), [TSE 2021](https://homes.cs.washington.edu/~rjust/publ/practical_mutation_testing_tse_2021.pdf)) | nodes developers found unproductive, logging the canonical case | heuristic | heuristic |
| Kintis & Malevris, MEDIC (2014–15) | equivalent mutants found by data-flow patterns (Java) | n/a | yes, but not sink-aware |
| Trivial Compiler Equivalence (Papadakis et al., ICSE 2015) | mutants that compile to the same binary | n/a | can't see "only a sink reads this" |

Purity in .NET has no authoritative source:

| Source | What it is | Fit |
|---|---|---|
| `System.Diagnostics.Contracts.PureAttribute` | The BCL stopped applying it: Immutable dropped it in 2020 ([dotnet/runtime#35118](https://github.com/dotnet/runtime/pull/35118)), "We agreed to stop using Pure" ([#28488](https://github.com/dotnet/runtime/issues/28488)), requests to add it closed ([#33414](https://github.com/dotnet/runtime/issues/33414), [#24659](https://github.com/dotnet/runtime/issues/24659)). The suggested way forward is an "adjacent text file listing the types/members" ([#34098](https://github.com/dotnet/runtime/issues/34098)). Today's runtime applies it almost only to `Contract.*`. CA1806 still reads it on user code. | honoured on user code; no BCL data |
| JetBrains [ExternalAnnotations](https://github.com/JetBrains/ExternalAnnotations) (MIT, active) | XML per assembly, keyed by DocId (what Roslyn's `GetDocumentationCommentId()` returns), about 3,900 `[Pure]` entries across 45 .NET Core assemblies: about 1,060 in CoreLib, 1,000 in System.Runtime and 410 in System.Linq. Thin on modern .NET: few Span members, `string.Join(string, IEnumerable<string>)` missing, no `Chunk`/`CountBy`/`Order`. | the seed for our table |
| `JetBrains.Annotations.PureAttribute` | The same claim, made by the author in their own code | honoured on user code |
| [ymassad/PurityAnalyzer](https://github.com/ymassad/PurityAnalyzer) (MIT, dormant since 2022) | Lists ~390 pure BCL methods, in tiers. One tier is formatting that is pure only under an invariant `IFormatProvider`. | ideas only |
| CA1806 ([`DoNotIgnoreMethodResults`](https://github.com/dotnet/sdk/blob/main/src/Microsoft.CodeAnalysis.NetAnalyzers/src/Microsoft.CodeAnalysis.NetAnalyzers/Microsoft.CodeQuality.Analyzers/Maintainability/DoNotIgnoreMethodResults.cs)) | `[Pure]` plus about 20 string method names, LINQ and `TryParse` | too small |
| Roslyn | no public purity API; the internal `IsSideEffectFree` helpers accept locals, parameters, fields and member chains, and treat any call as a side effect, as ours does today | none |
| Checker Framework `@SideEffectFree` / `@Deterministic` / `@Pure` | Java vocabulary. Side-effect free means no visible writes (writes to newly created objects allowed); deterministic means the same result every time; pure means both. Throwing is not counted as a side effect. | vocabulary |

## Decision

### Terms

- **Diagnostic sink**: code that exists only for a person to read, and that tests aren't meant to measure. It
  comes in two forms:
  - **Sink calls**, deleted with their whole statement: registry `Call` calls (`ILogger.LogX`, `[LoggerMessage]`
    methods, `Debug`/`Trace` writes), `Invariant` calls (`Debug.Assert`, `ThrowIf*`, …), and calls the project lists
    in `ignore-methods`. The project lists those calls to say they are out of the suite's scope, the same claim the
    registry makes.
  - **Sink arguments**, deleted as a single argument: the message of `new *Exception(…)`, and `Message`-context calls.
    The exception itself is thrown, so only the text that goes into it is a sink.
- **Pure expression**: in the Checker Framework's terms, a *side-effect-free* expression, not necessarily a
  *deterministic* one. Evaluating it changes no state that outlives it. It writes no field, element or captured
  variable (writes to objects it created itself are allowed), does no I/O, and calls only pure methods. It may
  throw. It may be nondeterministic: `DateTime.UtcNow`, `Guid.NewGuid()` and culture-dependent `ToString()` are pure
  here, because a value nobody reads can't be told apart from another one.
- **Diagnostic-only code**: what an IDE would let you delete once the sinks were gone, without changing what the
  program does. It is defined in §1.

### 1. The rule: delete the sinks, then whatever they leave unused

Picture deleting every diagnostic sink in a member. Some locals now have no reads, and the IDE greys them out
(IDE0059, "unnecessary assignment"). Delete them, and keep going until nothing changes. Everything deleted is
**diagnostic-only code**:

> No mutant is generated inside diagnostic-only code. Removing a sink call is no mutant when everything that
> removal takes away is diagnostic-only.

Deleting is only allowed where it changes nothing a test can see, which is why purity is needed:

- **A pure expression is deleted.** An impure one is kept, as the IDE's own fix keeps it: unused `var x = Next();`
  becomes `_ = Next();`. A kept expression keeps its mutants, and so does everything it reads.
- **A local is deleted** only when it has no reads left and every value written to it is pure. If the local is also
  returned, compared, stored in a field, passed to an impure call, passed by `ref`/`out`, or captured by a lambda
  that isn't itself deleted, it has a read outside the sinks. Then nothing that feeds it is deleted, and its
  mutants stay.
- **A sink call's own arguments** follow its context, as today. For `Invariant` calls and `ignore-methods`, the
  whole call goes, impure arguments included, which is Stryker.NET's `ignore-methods` behaviour. For `Call`, the
  pure parts of the arguments are deleted and an impure part is kept: `_log.LogInformation("{N}", Next())` keeps
  `Next()` and its mutants, and keeps the mutant that removes the call.

```csharp
var names = string.Join(", ", items.Select(i => i.Name));   // deleted: names's only read was the log call
var total = items.Sum(i => i.Price);                         // kept: total is returned
_log.LogInformation("Sent {Names} ({Total}) to {Peer}",      // deleted, `peer ?? "unknown"` included
    names, total, peer ?? "unknown");
return total;
```

Mutants in `names`'s initializer, in `peer ?? "unknown"`, and the removal of the log call all go. `total`'s
mutants stay, because `return total` would still read it.

### 2. How it is computed

The rule is one gate in front of mutant emission. Every operator asks it, not only String, and `IsCarvedArgument`
becomes a special case of it. For each member that contains a sink, the gate computes the diagnostic-only set once:

1. Mark the sinks, then mark the pure parts of each sink's arguments, per §1.
2. For each local, find its reads and writes from Roslyn's symbol references inside the member. A local whose every
   read is marked, and whose every write's value is pure, is marked along with its declaration and its writes.
3. Repeat step 2 until nothing new is marked. Chains of locals are followed to any depth.

This is the fixed point that IDE0059 reaches. It stays inside one member: parameters, fields and properties are
never deleted, because code outside the member can read them.

Statements other than local declarations and assignments are not deleted, even when they become dead. A loop that
only fills a `StringBuilder` for a log message keeps its mutants (see **Considered and rejected**).

### 3. Purity: where the knowledge comes from

Purity is decided on the resolved `IOperation` tree, never by name. An expression is pure when it is built only from
the following:

| Kind | Pure when |
|---|---|
| literals, locals, parameters, `this`/`base`, field reads, `nameof`, `typeof`, `default` | always |
| built-in operators on primitives, strings and enums; `??`, `?:`, `?.`, casts, interpolation | always (a user-defined operator or conversion is a call, see below) |
| property and indexer reads | always, by the convention today's `IsSideEffectFree` already follows |
| array creation, collection expressions, `new` of a type whose constructor is listed | the object is new, so filling it is not a side effect |
| lambdas | the body is pure and writes no captured variable |
| a method call | its receiver and arguments are pure, **and** the method is pure by one of the sources below |

A method is pure by one of three sources, checked in order:

1. **mutato's table**: a checked-in list of DocIds, in the same form as `GetDocumentationCommentId()`, matched on the
   resolved method's `OriginalDefinition`. It is seeded once from JetBrains ExternalAnnotations' `[Pure]` entries for
   the assemblies mutated code calls into: CoreLib, System.Runtime, System.Linq, System.Collections and
   System.Text.*. The import is a script run by hand against a pinned commit, with MIT attribution beside the table.
   The build never fetches anything. Gaps for modern .NET (`string.Join` over `IEnumerable<string>`, Span members,
   newer LINQ) are added by hand. Every hand entry carries a test.
2. **The author's own attribute** on the resolved method: `System.Diagnostics.Contracts.PureAttribute` or
   `JetBrains.Annotations.PureAttribute`, each matched by its full name, as `[LoggerMessage]` is. An author who wrote
   `[Pure]` has made the claim themselves, as with `[ExcludeFromCodeCoverage]`.
3. Otherwise, **not pure**. This includes a delegate invocation, and a virtual or interface call whose resolved member
   isn't listed. Overrides are not followed.

User code is never inferred to be pure. Being wrong costs real mutants silently, while being cautious costs only noise.

### 4. C# first

The rule lives in the C# wrapper. F# keeps today's behaviour, and `ParityTests` records the difference as a
`C# behaviour` entry. This is the same scoping as the `[LoggerMessage]` carve.

## Considered and rejected

- **Carve every operator inside a `Call` sink's arguments, pure or not**, as `ignore-methods` does. That would be
  simpler. But `_log.LogInformation("{N}", Next())` would hide `Next()`'s mutants, and `Next()` changes state a test
  can see. Deleting the call would leave `_ = Next();` behind, so `Next()` is not diagnostic-only.
  `ignore-methods` and `Invariant` calls keep their whole-call carve, because there the project or the registry has
  declared the entire call out of scope.
- **Infer purity for user code** with whole-program analysis. A wrong "pure" hides real mutants without anyone
  noticing, and an inferred verdict can change with an unrelated edit. Kept to declared and listed knowledge, see §3.
- **Leave it to `ignore-methods`.** Users would have to list every formatting helper, and listing a call doesn't
  carve a local whose only reader is that call. With this ADR, an `ignore-methods` call becomes a sink like any
  other, so it gains that.
- **Delete dead statements beyond locals** (deferred, not rejected): a `foreach` that only fills a
  `StringBuilder` for a log message, or an `if (log.IsEnabled(…))` block. Writes to a new object are pure, so the
  rule extends to them naturally. But deleting control flow needs reachability, not just symbol references. If the
  Brighter measurements show such loops are common, a later slice can take them on.
- **Read ExternalAnnotations or a `JetBrains.Annotations` package at build time.** That needs a network or a package
  dependency, its entries would change under us between versions, and it would still need our own entries. A pinned
  import into our own table keeps every entry reviewable and every change visible in a diff.
- **Use the roslyn-analyzers dataflow framework** (PointsTo, ValueContent). Its package has been frozen at 2.9.6
  since 2019, and it has no purity summaries. Tracing a value up to a sink within one member needs only `IOperation`
  and symbol references.
- **Seed from CA1806's list or PurityAnalyzer's.** About 20 names and about 390 entries; ExternalAnnotations covers
  both.
- **Treat thrown exceptions as an effect, so that only total expressions count as pure.** Almost nothing that formats
  is total: `string.Join` throws on null, and `items[0]` throws on an empty list. A mutant that makes a log argument
  throw is killed by any test that reaches it. Skipping it drops a kill that pads the score, the same trade ADR 0001
  makes for invariants. It hides no survivor.

## Consequences

- `ignore-methods` now reaches further than Stryker.NET's: locals that only feed an ignored call lose their
  mutants too. A repo migrated from Stryker sees fewer mutants, never more.
- Tests that assert log text lose the mutants that built that text. On Brighter, 25 log-call mutants were killed that
  way before #1061. This is the trade the `Call` carve already makes, extended from the call to its arguments.
- A method wrongly listed as pure hides its call sites' mutants without any sign. The list is narrow and
  reviewed, and every entry carries a test.
- Mutants are only removed, so `scripts/corpus-ab` is not needed. Each slice bumps the verdict epoch, because
  dropping a mutant can renumber the keys of identical mutants later in the same member.
- The build summary counts the new exclusions under a new `Exclusions` reason (`diagnostic-only`), so a run that
  drops many mutants can say why.

## Slices

1. **The purity oracle**: the import script, the DocId table and the `[Pure]` attributes. It replaces
   `IsSideEffectFree` for `Call` removal, which picks up most of the 69 on Brighter.
2. **Inside sink arguments**: the gate in front of emission, marking only the sinks and the pure parts of their
   arguments (§2, step 1).
3. **Unused locals**: §2, steps 2–3, for every kind of sink, `ignore-methods` included.

Each slice is measured on Brighter core: `--baseline-only` counts before and after, plus a groundtruth check that
every removed mutant was a survivor, a no-coverage mutant, or killed only by a log-asserting test.

## As built

- The gate sits in front of the rewriter's walk (`DiagnosticOnly.cs`, called from `SchemataRewriter.Visit`), so every
  operator is covered without asking it. A diagnostic-only node is returned unrewritten, as an `ignore-methods`
  call is. The String operator's own `IsCarvedArgument` check stays, because it is the rule the F# front-end mirrors.
- A `Message` sink's text is any argument passed a string literal or typed `string`. Another argument of an
  exception, such as an error code, keeps its mutants.
- `Task<T>.Result` is not pure: the rewriter guards a blocking read against a mutant that never completes the task.
- A lambda with an effect is kept whole. The pure parts inside it aren't looked for. So is a `?:`, `&&`, `||`, `??`,
  `?.` or `switch` with an impure part: the operand that decides whether the effect runs is read by it.
- A call that writes through a `ref` or `out` argument is not pure, whatever the table says.
- The import (`scripts/import-pure-annotations.py`, ExternalAnnotations `cd6279f9`) lists 1,279 methods. The
  assemblies are CoreLib, System.Runtime, System.Runtime.Extensions, System.Linq, System.Collections and
  System.Text.RegularExpressions, less `Queryable` and `Expressions`, whose work a provider does. 31 entries are added by hand: `string.Join` over a sequence, the primitives'
  parameterless `ToString`, and `Guid.NewGuid`.

Brighter core, all three slices at once, against #1061's first two commits (same clone, `--tf net10.0`): 3,774 → 3,704
mutants. The before run's verdicts for the 70 that went:

| Status | Count | |
|---|---|---|
| Survived | 33 | |
| NoCoverage | 22 | |
| Killed | 15 | 11 by tests that assert a log line, 4 by tests that assert an exception's message |

By operator: 31 String, 23 BlockRemoval, 10 InitializerValue, 4 ForcedConditional, 2 Comparison. 15 log-call
removals remain. Each passes user code (`TraceWrapPipeline(…)`, a user type's `ToString()`) or
`JsonSerializer.Serialize`, so it is kept by design.
