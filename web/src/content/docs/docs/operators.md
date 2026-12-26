---
title: Mutation operators
description: Default-on and opt-in C# mutation operators in Mutato, what each mutates, and why opt-in operators are off by default.
---

Mutato rewrites C# source with a full Roslyn semantic model rather than matching syntax or patching IL. Every operator inspects the bound types and conversions at each site, so it only emits mutants that are valid for the operand types — `+` on strings isn't mutated to `-`, `==` on references isn't confused with numeric ordering, and constant contexts or expression trees (`Expression<TDelegate>` and `IQueryable` query clauses) are left alone.

Every operator is measured across real test suites before it ships. An operator is kept **default-on** only if it surfaces genuine test gaps rather than noisy equivalents or coverage-shaped kills (mutants that die from a crash or loop timeout merely because the line ran, rather than from a failed assertion). Operators that fail those noise or value floors still ship, behind opt-in flags.

The **Operator** column below shows the name printed in the report's **Mutator** column. You can pass the same name — in PascalCase or kebab-case (`BlockRemoval` or `block-removal`), in any letter case — to `exclude-operators` or `// mutation disable` comments.

## Default-on C# operators

### Expressions and literals

| Operator | What it mutates | Smart refusals and nuances |
| --- | --- | --- |
| `Arithmetic` | `+` → `-`, `-` → `+`, `*` → `/`, `/` → `*`, `%` → `*` | Numeric operands only — string concatenation `+` is untouched. `%` mutates only to `*` (not `/`). Skips constant expressions that would overflow or divide by zero at compile time, and constants that only convert because they are constant (`byte b = 127 + 1;`). |
| `Comparison` | `<` → `<=`, `>=`<br>`<=` → `<`, `>`<br>`>` → `>=`, `<=`<br>`>=` → `>`, `<` | Emits both a boundary shift and a negation. Works on primitive numerics and wider types whose swapped operator binds and returns `bool`: `DateTime`, `DateTimeOffset`, `TimeSpan`, enums, lifted nullables, pointers, and user-defined comparison operators. Leaves `dynamic` alone. |
| `Equality` | `==` ↔ `!=` | Valid for any type. Skips comparisons whose value decides definite assignment of an `out` variable (such as `map?.TryGetValue(k, out v) == true`). |
| `Logical` | `&&` ↔ `\|\|`; `&` ↔ `\|` on `bool` and user-defined operators | Skips `&&` ↔ `\|\|` when changing short-circuiting would leave an `out` variable unassigned. For user-defined operators, checks that the counterpart operator binds. |
| `Bitwise` | Integral `&` → `\|`, `^`<br>Integral `\|` → `&`<br>Integral `^` → `&`, `\|`<br>`<<` → `>>`, `>>` → `<<`, `>>>` → `<<`<br>Statements: `^=` → `&=`, `\|=`; `<<=` → `>>=`; `>>=` → `<<=`; `>>>=` → `<<=` | `&` ↔ `\|` on integral types and flags enums (nullable or not) is reported as `Bitwise`. `\|` → `^` is omitted because integral `\|` commonly packs disjoint bit fields where `\|` and `^` agree, producing equivalent survivors. |
| `Assignment` | `+=` ↔ `-=`, `*=` ↔ `/=`, `%=` → `*=`, `&=` ↔ `\|=` | Arithmetic swaps require numeric operands on both sides (string and delegate `+=` are skipped). User-defined `&=`/`\|=` require the counterpart to bind. Statements declaring a variable (`total += Read(out var n);`) are skipped. |
| `Unary` | `!x` → `x` | Skips operands that declare a variable or decide definite assignment of an `out` variable. Numeric `-x` ↔ `+x` and `~x` → `x` are opt-in via `--numeric-unary` (also reported as `Unary`). |
| `Update` | `++` ↔ `--` in statements (`x++;`, `++x;`), `for` initializers, void lambda/member expression bodies, and value expressions (`buf[pos++]`, `if (--refs == 0)`); plus `x++` ↔ `++x` where the value is read | In value slots, emits both the direction flip (`x++` → `x--`) and the prefix/postfix swap (`x++` ↔ `++x`). Built-in numeric, `char`, enum, pointer, and nullable operands only (not user-defined `++`/`--` or `dynamic`). `for` loop incrementors (`for (...; ...; i++)`) are opt-in via `--for-increments`. |
| `Boolean` | `true` ↔ `false` | Skips `.ConfigureAwait(true/false)` (unobservable in hosts without a captured `SynchronizationContext`), constant loop conditions (`while (true)`), and literals that decide definite assignment of an `out` variable. |
| `String` | `"x"` → `""`<br>`""` → `"Mutato mutato mutato!"`<br>`string.Empty` → `"Mutato mutato mutato!"` | Covers `string.Empty`, `String.Empty`, and `System.String.Empty` (skipping `nameof` and `ref`/`in` slots). Constant concatenations (`"a" + "b"`) wrap the whole expression so every arm still constant-folds without allocating (up to a 64 KB budget across arms). Interpolated strings (`$"..."`) are not replaced as literals — expressions inside `{...}` holes are mutated normally, and a returned interpolated `string` is covered by `Return`. Diagnostic arguments (log templates, exception messages) are skipped automatically. |

### Control flow, returns, locals, and patterns

| Operator | What it mutates | Smart refusals and nuances |
| --- | --- | --- |
| `Return` | Replaces a returned expression (`return e;`, `=> e`, or a member-assigned lambda `Func<T> F = () => e;`):<br>`bool` → `!(e)`<br>numeric → typed `0` (`0`, `0L`, `0D`, `0M`, `(byte)0`, …)<br>`string` → `""`<br>nullable/oblivious reference → `null` | Handles `async` `Task<T>` and `ValueTask<T>` by mutating the awaited `T` value (never returns a `null` `Task`). Skips `void`, `ref` returns, `GetHashCode()` overrides, non-nullable reference types, `[DoesNotReturn]` calls (for `bool`), expressions that write an `out` parameter, and duplicates another operator already emits (such as `return !x;`, `return a == b;`, `return 0;`, `return "";`, `return "text";`). Fluent `return this;` (and extension receiver) `→ null` survivors are grouped in reports. |
| `InitializerValue` | Replaces a computed local variable initializer (`var ok = Validate(x);`, `var n = s.IndexOf(c);`, `var name = u.Name.Trim();`) with the same `!(e)` / `0` / `""` / `null` table as `Return` | Mutates the result of calls into external code that `Return` can't reach. Covers calls, `await`, operators, and member reads. Skips constants, bare copies of locals/parameters/`this`, `const`/`ref`/`using var` locals, `for` initializers, lambdas, `stackalloc`, collection expressions, interpolated strings, increments/assignments, initializers that write outer variables, non-nullable or nullable-oblivious reference locals (only annotated `T?` gets `null`), and **dead stores** (proven via Roslyn's control-flow graph when every path overwrites or leaves scope before any read). |
| `Pattern` | `x is P` ↔ `x is not P` (including type tests `o is string` → `o is not string` and constant tests `kind is Kind.A` → `kind is not Kind.A`); pattern `and` ↔ `or` in `is`, `switch` expressions, and `case` pattern labels | Skips `or` → `and` between constants (`"a" and "b"` never matches), sites with pattern designations whose flip or duplication breaks definite assignment, redundant `is` ↔ `is not` when `Return` already negates the returned `bool`, and switches with more than 8 mutants of a pattern row. Each switch mutant is speculatively bound to prevent duplicate or subsumed arm errors. Relational pattern bounds (`--pattern-bounds`) and pattern char/string constants (`--pattern-constants`) are opt-in. |
| `ForcedConditional` | Forces a bare `bool` condition to `true` and to `false` in ternaries (`flag ? a : b`) and `if`/`else` statements (`if (flag) ... else ...`) | Default-on **only** for bare `bool` conditions (not comparisons, `!x`, patterns, or compound `&&`/`||`, which already have their own operators). Skips constant conditions and conditions that declare or first assign variables. Else-less `if` statements over a bare `bool` are opt-in via `--bare-if-conditions`; all other conditionals and loops are opt-in via `--force-conditionals`. |
| `BlockRemoval` | Removes void-returning call statements (`cache.Clear();`, `sink?.Flush();`) | Skips calls that declare or first assign variables (`M(out var x);`), declared invariants (`Debug.Assert`, `ThrowIf*`, `Dispose`/`DisposeAsync`, `[Conditional("DEBUG")]`), and pure diagnostic calls (`ILogger`, `[LoggerMessage]`, `Debug.Write*`, `Trace.*`, `GC.SuppressFinalize`). Discarded non-void calls are opt-in via `--call-removal`. |

### BCL method sibling swaps

Both method-swap operators inspect the semantic model to verify that a matching overload exists on the target type before emitting a mutant. One swap is emitted per call (the first matching sibling in the list wins). Discarded calls and calls inside `?.` chains are skipped.

| Operator | Method swaps | Smart refusals and nuances |
| --- | --- | --- |
| `Linq` | `First` → `Last` / `Single` / `FirstOrDefault`<br>`FirstOrDefault` → `LastOrDefault` / `First`<br>`Last` → `First` / `Single` / `LastOrDefault`<br>`LastOrDefault` → `FirstOrDefault` / `Last`<br>`Single` → `First` / `Last`<br>`SingleOrDefault` → `FirstOrDefault` / `LastOrDefault`<br>`Min` ↔ `Max`, `MaxBy` ↔ `MinBy`<br>`Sum` → `Max` / `Min`, `Average` → `Sum`, `Count` → `Sum`<br>`OrderBy` ↔ `OrderByDescending`, `ThenBy` ↔ `ThenByDescending`, `Order` ↔ `OrderDescending`<br>`Any` ↔ `All`<br>`Skip` ↔ `Take`, `SkipWhile` ↔ `TakeWhile`, `SkipLast` ↔ `TakeLast`<br>`Append` ↔ `Prepend`<br>`Union` ↔ `Intersect`, `Concat` ↔ `Except` | `System.Linq.Enumerable` extension methods in reduced form only. Parameterless `Any()` is not swapped to `All()` (arity must match). Extended-table swaps (`MaxBy`/`MinBy`, `Order`/`OrderDescending`, `SkipLast`/`TakeLast`, `Append`/`Prepend`, `Union`/`Intersect`, `Concat`/`Except`, `Count` → `Sum`) are speculatively bound and must keep the exact return type (`Count` → `Sum` therefore only fires on `IEnumerable<int>`). `Count` → `LongCount` is omitted because changing `int` to `long` breaks `var` call sites or creates equivalents. |
| `StringMethod` | `StartsWith` ↔ `EndsWith`<br>`ToUpper` ↔ `ToLower`<br>`ToUpperInvariant` ↔ `ToLowerInvariant`<br>`TrimStart` ↔ `TrimEnd`<br>`PadLeft` ↔ `PadRight`<br>`IndexOf` ↔ `LastIndexOf` | `System.String` instance methods only, requiring an exact same-signature sibling (so `IndexOf(char, StringComparison)` is skipped where `LastIndexOf` has no matching overload). Skips `IndexOf` ↔ `LastIndexOf` on whole-string existence checks (`s.IndexOf(c) != -1`, `>= 0`, `is -1`, `is >= 0`, with no `startIndex`/`count`), where both methods always agree on found vs. not found. |

### Static data tables and range tables (`DataTable`)

Large lookup tables and long range checks are data rather than branching logic. Mutating every entry produces dozens or hundreds of slow (often cold `.cctor`) mutants that measure test-corpus coverage rather than test adequacy, so Mutato collapses them by default under the `DataTable` operator:

- **Collection data tables**: A collection with **more than 8** data entries (literals, `string.Empty`, constant expressions, tuples, data-only `new(...)` records/structs, or dictionary/indexer entries `[k] = v` / `{ k, v }` holding data or static references) in a field or auto-property initializer, a read-only collection target (`ReadOnlySpan<T>`, `ReadOnlyMemory<T>`, `IReadOnlyList<T>`, `IReadOnlyCollection<T>`, `IReadOnlySet<T>`, `ImmutableArray<T>`, `ImmutableList<T>`, `ImmutableHashSet<T>`, `ImmutableSortedSet<T>`, `FrozenSet<T>`), or a single-return/expression-bodied table factory method is collapsed into **one** mutant (`data table (N entries) -> (1 entry)`) keeping only its first entry. Explicitly sized arrays (such as `new string[119] { ... }`) and mutable local variables keep per-element mutation.
- **Range tables**: A `||` chain returning `bool` that tests one plain operand (a name, member chain, or constant-indexed element — never a call) against **more than 8** constant ranges (`x >= C1 && x <= C2`, optionally mixed with `x == C` point checks) is collapsed into **two** mutants: keeping only the first term (`range table (...) -> (1 entry)`) and replacing the chain with `true` (`range table (...) -> true`).

Pass `--data-detail` (or `"data-detail": true` in `.mutato/config.json`) to expand both kinds back into individual per-entry / per-term mutants alongside the collapsed mutant(s). Those expanded mutants are reported in a separate **`data coverage`** bucket that is **excluded from the mutation score**.

:::note
Tables written as repeated call statements (`Map("URL", typeof(Uri), false);` repeated more than 8 times on the same receiver with fixed arguments) are *not* collapsed — every call mutant runs and counts in the score — but reports fold their survivors into a single grouped entry for readability.
:::

## Opt-in C# operators

Enable opt-in operators on the command line with their individual flags, or in `.mutato/config.json` via `"operators"` (except `--data-detail`, which is a top-level boolean key `"data-detail": true`):

```json
{
  "operators": ["guard-removal", "bare-if-conditions", "math-methods"],
  "data-detail": true
}
```

A CLI flag always turns its operator on regardless of what the config lists, and an unrecognised name in `"operators"` prints a warning.

| CLI flag | Config `operators` name | Report / exclude category | What it mutates | Why it is off by default |
| --- | --- | --- | --- | --- |
| `--numeric-literals` | `numeric-literals` | `Literal` (`literal`) | Mutates `int` literals `n` → `n + 1` and `n - 1` (skipping constant-only conversions such as `byte b = 127;`). | Noisy: produces many equivalent and low-value survivors on buffer sizes, capacities, and tuning knobs. |
| `--data-detail` | *(top-level `"data-detail": true`)* | Per-entry operators in `data coverage` | Expands collapsed static data tables and range tables into individual per-entry / per-term mutants (excluded from score). | Expensive (often cold `.cctor`) and measures data-corpus coverage rather than test adequacy. |
| `--bare-if-conditions` | `bare-if-conditions` | `ForcedConditional` (`forced-conditional`) | Forces else-less `if` statements over a bare `bool` (`if (got)`, `if (task.IsCompleted)`) to `true` and `false` (guard-shaped `if (...) return/throw;` omits `false`, which belongs to `--guard-removal`). Subset of `--force-conditionals`. | Survivors run ~1.5× the shipped rate: many are cancellation polls, log/telemetry guards, platform checks, fast paths, or failure-message text. |
| `--force-conditionals` | `force-conditionals` | `ForcedConditional` (`forced-conditional`) | Forces all `if` conditions, ternaries (including comparisons, negations, patterns, compound conditions), and loop conditions (`while`, `do`, `for` — forced `false` only). Includes `--bare-if-conditions`. *(Also applies to F# `if` conditions.)* | Adds ~1/3 to the mutant count, overlaps operators already at the site, and yields coverage-shaped kills or message-text survivors. |
| `--guard-removal` | `guard-removal` | `GuardRemoval` (`guard-removal`) | Deletes else-less guard clauses whose body is a single `throw` or `return` (`if (x is null) throw ...;`). Skips conditions that declare or first assign variables. | Survivors run ~2× the shipped rate, and fast-path guards (where both paths agree by design) are equivalents no carve-out can detect. |
| `--assignment-removal` | `assignment-removal` | `AssignmentRemoval` (`assignment-removal`) | Deletes simple assignment statements (`_x = x;`, `this.Prop = value;`, `items[i] = v;`). Uses Roslyn definite-assignment analysis so locals/parameters are removed only when already definitely assigned on entry. | Many survivors are values re-normalised only for failure messages, or options-object defaults no test reads. |
| `--call-removal` | `call-removal` | `CallRemoval` (`call-removal`) | Deletes call statements whose return value is discarded (`list.Remove(x);`, `sb.Append(y);`, `dict.TryAdd(k, v);`, including `x?.M();`). Skips `await`, variable declarations, and diagnostic carve-outs. | Most survivors repeat state another statement already sets (a pooled builder cleared on both rent and return, redundant seeks or pops). |
| `--linq-unwrap` | `linq-unwrap` | `LinqUnwrap` (`linq-unwrap`) | Unwraps `Enumerable.Where`, `Distinct`, and `Reverse` to their receiver (`xs.Where(p)` → `xs`) where the receiver's static type matches the return type. | Survivors run ~3× the shipped rate; most are defensive filters whose removal no test observes. |
| `--math-methods` | `math-methods` | `Math` (`math`) | Swaps paired `System.Math` and `System.MathF` methods (`Min` ↔ `Max`, `Floor` ↔ `Ceiling`, `Round` ↔ `Truncate`) with exact same-signature twins (skips multi-arg `Round` and rounding already-integral values). | Survivors run well above the shipped rate (~1/3 of covered mutants), often on length bounds or batch caps tests don't drive past. |
| `--date-time-units` | `date-time-units` | `DateTime` (`date-time`) | Swaps `DateTime`/`DateTimeOffset` adders (`AddDays` ↔ `AddHours`, `AddMinutes` ↔ `AddSeconds`, `AddMilliseconds` → `AddSeconds`, `AddYears` ↔ `AddMonths`) and `TimeSpan` factories (`FromDays` ↔ `FromHours`, `FromMinutes` ↔ `FromSeconds`, `FromMilliseconds` → `FromSeconds`). Exact-overload verified; zero amounts skipped. | Most covered mutants survive because they mutate default timeouts, retention periods, or timer intervals no test asserts. |
| `--numeric-unary` | `numeric-unary` | `Unary` (`unary`) | Flips numeric signs (`-x` ↔ `+x`) and drops bitwise complement (`~x` → `x`). Skips unsigned operands, zero, `int.MinValue`/`long.MinValue`, and constant-only conversions. | Mostly mutates `-1` sentinel literals that are overwritten or guarded before being read. |
| `--for-increments` | `for-increments` | `Update` (`update`) | Swaps `++` ↔ `--` in a `for` loop's incrementor (`for (...; ...; i++)` → `i--`). | Fails the value floor: kills are almost always index faults or loop-budget trips rather than failed assertions, proving only that the loop ran. |
| `--pattern-bounds` | `pattern-bounds` | `Comparison` (`comparison`) | Shifts relational pattern bounds onto or off their constant (`is >= 1000` ↔ `is > 1000`, `is <= 10` ↔ `is < 10`). Skips shifts subsumed by an earlier switch arm and switches with more than 8 sites. | Most survivors are equivalent, locale-dependent, or `char`/Unicode range edges rather than rules worth pinning. |
| `--pattern-constants` | `pattern-constants` | `PatternConstant` (`pattern-constant`) | Blanks non-empty `string` (`"b"` → `""`) and non-null `char` (`'b'` → `'\0'`) literals in `is` patterns, `switch` arms, and `case` labels (capped at 8 per switch). *(Also applies to F#.)* | Noisy, and in a `switch` each mutant duplicates the whole switch expression or statement. |
| `--null-handling` | `null-handling` | `NullHandling` (`null-handling`) | Mutates `a ?? b` → `a` and `b`, `x?.M()` → `x.M()` and `x?[i]` → `x[i]` (one mutant per `?` in a chain), and `x ??= y` → `x = y`. Skips operands proven non-null by Roslyn nullable flow analysis, `throw` arms, and `Nullable<T>` receivers on `?.`. | Roughly half of covered mutants survive (~3× the shipped rate); most are conventional null paths (optional dependency defaults, null-tolerant extensions, memoised `??=`, `?? throw` guards, failure text). |

:::tip
Coming from Stryker.NET and want its `if`-condition negation on else-less `if` statements? Enable `--bare-if-conditions` (`"operators": ["bare-if-conditions"]`). See [Migrating from Stryker.NET](/docs/migrating-from-stryker/) for the full operator comparison.
:::

## Turning operators off

You can disable any operator project-wide with `exclude-operators` in `.mutato/config.json`, or silence specific operators on a single statement or block with `// mutation disable` comments. See [Excluding and disabling mutants](/docs/excluding-code/) for the syntax and rules.

## F# operators

F# projects use Mutato's F# compiler wrapper (`fsc-mutato`), which has its own operator set (including F#-specific operators such as pipelines, options, and module functions, plus F#-specific opt-in flags `--collection-literals`, `--option-defaults`, and `--blank-predicates`). See [F# support](/docs/fsharp/) for the complete F# operator catalogue.
