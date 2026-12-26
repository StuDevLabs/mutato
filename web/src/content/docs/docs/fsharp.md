---
title: F# support
description: How fsc-mutato instruments F# targets, the default-on and opt-in F# operators, carve-outs, and differences from C#.
---

Mutato supports F# targets through **`fsc-mutato`**, a bundled compiler wrapper that parallels `csc-mutato` for C#. Mixed C# and F# solutions work in a single run: both front-ends share the same catalog format, injected runtime state, test hosts, and reports.

## How `fsc-mutato` works

MSBuild's `Fsc` task runs `dotnet "<DotnetFscCompilerPath>" @rsp`. During a single-pass build, Mutato points `DotnetFscCompilerPath` at `fsc-mutato.dll` for target `.fsproj` compilations while every other project in the graph compiles directly with the SDK's `fsc`.

For each in-scope `.fs` file, `fsc-mutato`:

1. **Parses with `FSharp.Compiler.Service`** using the untyped AST (along with project-wide type, record-field, and module-value declarations read across the project's sources). Syntactic screens avoid type-invalid rewrites without depending on a pinned type-checker matching the installed SDK's `fsc`.
2. **Splices schemata textually by AST range** into relocated copies under `obj/mutato/`, wrapping each mutation site in an `if Mutato.MutantContext.IsActive id then … else …` expression. Multi-line branch copies are shifted rightward by the exact column delta of the schema opener so F# offside indentation stays intact. Signature files (`.fsi`) are mirrored verbatim beside relocated `.fs` files so `fsc` keeps each pair together.
3. **Prepends the injected runtime** (`Mutato.MutantContext`) as source ahead of the first source file. Like the C# runtime, all state lives in process-global corlib-typed cells in the `AppDomain` data store, so F# and C# targets inside the same test process alias the exact same state with no extra DLL to deploy.
4. **Runs a three-stage recovery backstop** before forwarding to the real `fsc`:
   - **Parse gate** — re-parses each mutated file in-process with `FSharp.Compiler.Service` and bisects away any arm that breaks offside layout or syntax.
   - **In-process blame front-run** — runs a whole-project check to drop attributable type errors cheaply before invoking an out-of-process compiler.
   - **Real `fsc` backstop** — compiles the mutated sources against the real SDK `fsc` and drops any remaining uncompilable mutant (reverting a file or bailing to the original sources if recovery cannot converge).

`fsc-mutato` also skips parameterless, unannotated generic module values (outside lambdas) to avoid tripping F#'s value restriction (`FS0030`), and caps instrumentation inside huge list or array literals (`8,192` estimated spilled IL locals per file) so debug-info stack spilling cannot overflow the CLR local limit. Any candidates lost to recovery are recorded in `<catalog>.recovery` and reported on the `collected` line of the run summary.

## Default-on F# operators

Every operator below is enabled by default on F# targets.

| Category | Mutation | Notes |
| --- | --- | --- |
| `Arithmetic` | `+` → `-`, `-` → `+`, `*` → `/`, `/` → `*`, `%` → `*` | Skips `string`/`char`, `DateTime`/`DateTimeOffset`/`TimeOnly` subtraction, `TimeSpan` and unit-of-measure mismatches, and custom operators without a same-shaped twin. |
| `Comparison` | `<` → `<=`, `>=`; `<=` → `<`, `>`; `>` → `>=`, `<=`; `>=` → `>`, `<` | Boundary shift and negation, matching C#. |
| `Equality` | `=` → `<>`, `<>` → `=` | Screens out named arguments, optional `?arg = v`, object-initialiser property setters, and query join relations. |
| `Logical` | `&&` → `\|\|`, `\|\|` → `&&` | |
| `LogicalOperand` | `a && b` → `true && b`, `a && true`; `a \|\| b` → `false \|\| b`, `a \|\| false` | Non-literal operands only; tests whether each side is pinned on its own. |
| `Unary` | `not e` → `e` | |
| `Boolean` | `true` ↔ `false` | |
| `String` | `"text"` → `""` | Non-empty literals only; empty strings, `String.Empty`, printf format strings, and diagnostic messages are skipped. |
| `Char` | `'a'` → `'\000'` | Non-null character literals only. |
| `StringConcat` | `a + b` → `b + a` | When operands differ textually and at least one is proven text. |
| `Option` | `Some e` → `None`, `ValueSome e` → `ValueNone` | |
| `Guard` | `when g` → `when true`, `when not (g)` | Applied to `match` guard expressions. |
| `ModuleFn` | Qualified sibling swaps on `List`, `Array`, `Seq`, `Option`, `ValueOption`, and `Result` | `List`/`Array`/`Seq`: `exists`↔`forall`, `head`↔`last`, `tryHead`↔`tryLast`, `find`↔`findBack`, `findIndex`↔`findIndexBack`, `tryFind`↔`tryFindBack`, `tryFindIndex`↔`tryFindIndexBack`, `sort`↔`sortDescending`, `sortBy`↔`sortByDescending`, `max`↔`min`, `maxBy`↔`minBy`, `take`↔`skip`, `takeWhile`↔`skipWhile`, `reduce`↔`reduceBack`. `Option`/`ValueOption`: `exists`↔`forall`, `isSome`↔`isNone`. `Result`: `isOk`↔`isError`. |
| `Pipeline` | `xs \|> List.filter p` → `xs` (removes one endomorphic stage) | `List` and `Array` stages applied to their exact stage arity: `rev`, `sort`, `sortDescending`, `distinct`, `sortBy`, `sortByDescending`, `sortWith`, `distinctBy`, `filter`, `where`, `truncate`, `take`, `skip`, `takeWhile`, `skipWhile`. |
| `Composition` | `f >> g` → `g >> f`, `f << g` → `g << f`, `f >=> g` → `g >=> f`, `f <=< g` → `g <=< f` | `>>`/`<<` require both operands to be proven `A -> A` endomorphisms of the same type; Kleisli `>=>`/`<=<` require a pinned result type and non-constructor operands. |
| `Argument` | Swaps adjacent arguments in tupled calls and `new T(…)` | Emitted for same-class literal pairs (excluding named/optional arguments and diagnostic calls) and 2-argument `.Replace(a, b)` → `.Replace(b, a)`. |
| `Unwrap` | `s.Replace(a, b)` → `s` | 2-argument `.Replace` when the result type is pinned. |
| `BlockRemoval` | Statement head → `()` | Replaces the head of a sequential expression (`do (if … then () else ignore (…))`). Skips diagnostic/print statements, comprehension elements, computation-expression keywords, query bodies, and implicit yields. |
| `StringMethod` | `StartsWith`↔`EndsWith`, `ToUpper`↔`ToLower`, `ToUpperInvariant`↔`ToLowerInvariant`, `TrimStart`↔`TrimEnd`, `PadLeft`↔`PadRight`, `IndexOf`↔`LastIndexOf` | Instance calls. |
| `Math` | `Math.Min`↔`Max`, `Floor`↔`Ceiling`, 1-argument `Round`↔`Truncate` | Static `Math.*` calls. On F#, these are on by default. |
| `DateTime` | `AddDays`↔`AddHours`, `AddMinutes`↔`AddSeconds`, `AddMilliseconds`→`AddSeconds`, `AddYears`↔`AddMonths`, and `TimeSpan.From*` twins | On F#, these are on by default. |
| `Linq` | `First`↔`Last`, `FirstOrDefault`↔`LastOrDefault`, `Single`→`First`, `SingleOrDefault`→`FirstOrDefault`, `Min`↔`Max`, `OrderBy`↔`OrderByDescending`, `ThenBy`↔`ThenByDescending`, `Any`↔`All` (with predicate), `Skip`↔`Take`, `SkipWhile`↔`TakeWhile` | Instance calls. |

## Opt-in F# operators

These operators are off by default because they tend to produce noisier or more coverage-shaped survivors. Enable them with their CLI flags or in `.mutato/config.json` under `"operators"` (see [Operators](/docs/operators/)).

| Flag / config name | Category | Mutation |
| --- | --- | --- |
| `--collection-literals` | `CollectionLiteral` | Removes one element at a time from small list or array literals (up to 8 elements; larger literals are declined as data tables). |
| `--option-defaults` | `OptionDefault` | Replaces option fallbacks with their default value: `Option.defaultValue d x` → `d`, `ValueOption.defaultValue d x` → `d`, `defaultArg x d` → `d`, `defaultValueArg x d` → `d`. |
| `--blank-predicates` | `StringMethod` | Swaps `String.IsNullOrEmpty` ↔ `String.IsNullOrWhiteSpace`. |
| `--force-conditionals` | `ForcedConditional` | Forces non-literal `if` conditions to `true` and `false`. |
| `--pattern-constants` | `PatternConstant` | Mutates non-empty string (`""`) and non-null char (`'\000'`) constants in `match` and `function` patterns (up to 8 constants per `match`). Because F# patterns cannot contain expressions, each mutant duplicates the enclosing `match`. |

:::note
`--numeric-literals`, `--data-detail`, and C#-only gated flags (`--guard-removal`, `--assignment-removal`, `--call-removal`, `--linq-unwrap`, `--math-methods`, `--date-time-units`, `--numeric-unary`, `--for-increments`, `--pattern-bounds`, `--bare-if-conditions`, `--null-handling`) are not honoured by `fsc-mutato`. Mutato prints a warning up front if any of them are enabled against an F# target.
:::

## Carve-outs and generated files

`fsc-mutato` skips generated and diagnostic code at collection time so it neither creates noisy survivors nor forces unnecessary backstop drops:

- **Generated files** — Files under `/obj/` or `/bin/` are never mutated. Source files whose leading comments mark them as generated (`This code was generated by …`, or `<auto-generated>` paired with `generat…` or `do not edit`) are skipped by default; pass `--include-generated` to mutate them anyway.
- **`#line` directives** — Any `.fs` file containing a `#line` directive (such as `fsyacc` or `fslex` output) is always skipped, because `#line` remaps compiler locations and prevents reliable backstop blame.
- **`exclude-files`** — Checked-in generated files without a header (for example `"**/*DbGen.fs"`) can be excluded with `exclude-files` / `--exclude-files` regardless of `files` or `--include-generated`. See [Excluding code](/docs/excluding-code/).
- **`[<ExcludeFromCodeCoverage>]`** — Honoured on modules, types, bindings, and auto-properties.
- **Printf formats and wrappers** — Format arguments to the 13 standard printf functions (`printf`, `printfn`, `sprintf`, `eprintf`, `eprintfn`, `failwithf`, `fprintf`, `fprintfn`, `bprintf`, `kprintf`, `ksprintf`, `kfprintf`, `kbprintf`), any string literal containing a printf conversion specifier (`%s`, `%d`, `%A`, …), and curried printf wrappers discovered within the file have their format literals carved out (emptying them would be a type error).
- **Diagnostic messages and statements** — String literals passed to `failwith`, `failwithf`, `invalidArg`, `invalidOp`, `nullArg`, `ILogger.Log*`, `Debug.Assert`, and `*Exception` constructors are not mutated. Print-only statements (`printf`, `printfn`, `eprintf`, `eprintfn`, `sprintf`, and discovered print-only wrappers) are not removed by `BlockRemoval`.
- **Invariants** — Calls to `Debug.Assert`/`Fail`, `Trace.Assert`/`Fail`, `Argument*Exception.ThrowIf*`, `ObjectDisposedException.ThrowIf*`, and `*.ThrowIfCancellationRequested()` are left unmutated.

## Scoping and differences from C#

Most Mutato features work identically on F# and C#, including `--files`, `--exclude-files`, `--since`, test hosts, warm/cold execution, and reports. Keep these F#-specific differences in mind:

- **Member selectors** — F# members are selected by binding name alone, such as `--filter MyLib.Parse.token`. Parameter-type overload syntax (`Foo(string)`) and documentation IDs (`M:...`) are C#-only. Code inside a class's `let` binding belongs to that `let`. See [Scoping a run](/docs/scoping/).
- **`--since` scope** — `--since` works on F# targets (the CLI filters the catalog to changed lines after instrumentation), though `fsc-mutato` still instruments the whole target assembly before narrowing.
- **Build optimisations** — F# targets always compile with the MSBuild configuration you chose. Unlike C#, Mutato does not force `/optimize+` on F# targets (`--no-optimize` has no effect on F#).
- **Run history layout sensitivity** — Because layout is syntax in F#, a binding's history hash includes line breaks, leading indentation columns, and whether adjacent tokens touch (`a -b` vs `a - b`), in addition to its code tokens. Re-indenting or re-wrapping an F# binding invalidates its cached history, whereas editing comments does not. See [Performance and history](/docs/performance-and-history/).
- **No runtime hazard guards** — The F# injected runtime does not yet weave loop, recursion, or await guards (`--no-await-guard` is C#-only). Infinite loops or stalled tasks in F# mutants are caught by the outer per-mutant timeout.
- **No static type-initialiser routing** — Unlike C#, F# static initialisers and module `do` blocks are not routed to cold runs statically; they rely on the runtime second-baseline first-touch scan (see [Trusting the score](/docs/trusting-the-score/)).
- **C#-only exclusion features** — `ignore-methods`, `exclude-operators`, `// mutation disable` / `// Stryker disable` comments, and the automatic InlineIL.Fody skip are not yet supported on F#. Setting `ignore-methods` or `exclude-operators` on an F# target produces an up-front warning.
