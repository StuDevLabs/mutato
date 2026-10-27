# Arch 2 — Give the instrumentation request a type

**Status:** implemented 2026-08-07 (see `src/Shared/InstrumentationRequest.cs` + `GatedOperators.cs`, source-linked into Mutato.Cli and Mutato.CscWrapper; F# mirror in `FscWrapper/Program.fs`) · **Strength:** strong · **Category:** local-substitutable
**Evidence verified:** 2026-08-07 against `slang25/edmonton` @ `38abd41`

## Problem

The interface between the CLI and the two compiler front-ends is nine untyped environment-variable
strings. There is no shared type, no interface, no constants class. The payload dictionary is
assembled **twice**, from two different copies of the same settings:

- `BuildTooling.cs:286–327` — from `BuildTooling`'s own fields
- `Orchestrator.cs:527–561` — from `RunPlan`'s fields

Same nine keys, same order, same guards, two sources. A tenth key must be added in both places.

### Half the keys are read by only one front-end

Measured, not inferred (`grep -rl` over each wrapper's source):

| Key | csc-mutato | fsc-mutato |
|---|---|---|
| `MUTATO_CATALOG` | ✅ | ✅ |
| `MUTATO_ONLY` | ✅ | ✅ |
| `MUTATO_FILTER` | ✅ | ✅ |
| `MUTATO_GATED` | ❌ **0 hits** | ✅ |
| `MUTATO_FILES` | ✅ | ❌ **0 hits** |
| `MUTATO_SINCE_FILES` | ✅ | ❌ **0 hits** |
| `MUTATO_NUMERIC` | ✅ | ❌ **0 hits** |
| `MUTATO_DATA_DETAIL` | ✅ | ❌ **0 hits** |
| `MUTATO_INCLUDE_GENERATED` | ✅ | ❌ **0 hits** |

The CLI sets all of them unconditionally regardless of project kind — neither
`BuildTooling.cs:286` nor `Orchestrator.cs:527` branches on `.csproj` vs `.fsproj`.

**This has already shipped as a defect.** `docs/REALWORLD-FANTOMAS.md:175`:

> The CLI sets `MUTATO_FILES` … and prints 883 mutants … in `CodePrinter.fs`, but
> `src/Mutato.FscWrapper` never reads it — the F# collector has no `MUTATO_FILES` case at all.
> **The flag is a no-op that _reports success_.**

`--since` on F# has the same shape (`MUTATO_SINCE_FILES`), masked only because
`Orchestrator.cs:62–70` re-filters line-level CLI-side, so it's silently wasted work rather than
a wrong answer.

### The only written-down version of the interface is wrong

`src/Mutato.FscWrapper/Program.fs:9–11`:

> the `MUTATO_*` family (ONLY / CATALOG / LOG / FILTER / GATED / NO_BACKSTOP / …) is read
> verbatim by **BOTH** wrappers, so `BuildTooling` drives them with one env dictionary.

Per the table above, that is false in both directions.

### One setting, twelve representations

`--include-generated`, end to end:

| # | Representation | Location |
|---|---|---|
| 1 | `Option<bool>` | `CliApp.cs:63` |
| 2 | `MutateOptions.IncludeGenerated` | `MutateOptions.cs:29` |
| 3 | `MutationConfig` `bool?` | `MutationConfig.cs:104` |
| 4 | config key `"include-generated"` | `MutationConfig.cs:271` |
| 5 | same key string, re-typed | `InitCommand.cs:197` |
| 6 | merged local | `Orchestrator.cs:404` |
| 7 | 6th of 8 positional ctor args | `Orchestrator.cs:416` |
| 8 | `BuildTooling` field | `BuildTooling.cs:28` |
| 9 | `RunPlan` field (parallel copy) | `Orchestrator.cs` |
| 10 | cache-stamp substring `generated={…}` | `BuildTooling.cs:173` |
| 11 | env `"1"` — **written twice** | `BuildTooling.cs:324`, `Orchestrator.cs:558` |
| 12 | `!= "1"` | `CscWrapper/Program.cs:141` |
| — | **F#: no reader** | — |

Three hand-typed spellings of one name (`--include-generated`, `include-generated`,
`MUTATO_INCLUDE_GENERATED`) with nothing linking them.

`--collection-literals` is the same story via `MUTATO_GATED`, and worse: the flag name exists as
a bare string literal in four unrelated files — `Orchestrator.cs:398` (builds the CSV),
`MutationConfig.cs:266` (parses the config), `InitCommand.cs:192` (emits the starter config),
`RewriteCore.fs:1570` (consumes it). The repo's own test names the hazard,
`tests/Cli.Tests/MutationConfigTests.cs:78`: *"a key that silently never reached the wrapper
would look exactly like a row that found nothing to mutate."* That test pins the config parse only —
nothing pins the CSV spelling against the F# lookup literal.

### The cache key is a fifth copy

`BuildTooling.cs:173` folds every mutation flag into a newline-joined string that doubles as the
instrument-cache key:

```csharp
$"flags: numeric={numericLiterals} data={dataDetail} gated={gatedOps} generated={includeGenerated}",
```

Cross-run cache correctness depends on this line staying in sync by hand with the env block 150
lines below it, *and* with the duplicate env block in `Orchestrator.cs`. A knob added to the env
but not the stamp silently reuses a stale catalog.

## Proposed shape

```csharp
/// The whole payload the CLI hands a front-end. One definition, one writer.
internal sealed record InstrumentationRequest
{
    public required string CatalogPath { get; init; }
    public required string OnlyAssembly { get; init; }
    public string? TypeFilter { get; init; }
    public string? FileGlob { get; init; }
    public string? SinceFileList { get; init; }
    public bool NumericLiterals { get; init; }
    public bool DataDetail { get; init; }
    public IReadOnlySet<GatedOperator> Gated { get; init; } = ...;
    public bool IncludeGenerated { get; init; }

    public Dictionary<string, string> ToEnvironment();   // the ONLY writer
    public string CacheKey();                            // derived, not retyped
    public static InstrumentationRequest FromEnvironment(IDictionary env);  // both wrappers
}
```

Two properties matter more than the record itself:

1. **`CacheKey()` is derived from the same fields `ToEnvironment()` writes** — they cannot drift.
2. **Each front-end declares what it honours.** A field a wrapper can't act on becomes an
   explicit `Unsupported` diagnostic at the CLI layer, not a silent success. Minimum viable
   version: a `HonouredBy` set per front-end, checked in `BuildTooling` before the build, warning
   the user that `--files` does nothing on F# — rather than reporting 883 mutants as though it worked.

Gated operator names should stop being bare strings. `GatedOperator` as a closed type with one
canonical name lets `MutationConfig`, `InitCommand`, `Orchestrator` and the F# consumer share a
definition instead of four literals. Crossing into F# means the name still lands as a string on
the wire — pin it with a test rather than pretending the type survives.

## Work plan

1. Introduce the record; make `ToEnvironment()` the single writer. Delete the
   `Orchestrator.cs:527–561` block and have it construct a request instead. *Pure de-duplication,
   no behaviour change — ship this alone.*
2. Derive `CacheKey()` from the record; replace the hand-written stamp substring at
   `BuildTooling.cs:173`.
3. Add `FromEnvironment` on the C# side; have `CscWrapper/Program.cs` use it.
4. Mirror it in F# (`Program.fs`) — a small module reading the same keys.
5. Add the honoured-fields declaration and the CLI-side warning. Fix the doc comment at
   `Program.fs:9`.
6. Decide, per unhonoured key, whether the right answer is "warn" or "implement". `MUTATO_FILES`
   on F# is issue #230 territory; `MUTATO_GATED` on C# may be genuinely N/A.

## Tests this unlocks

- `ToEnvironment()` round-trips through `FromEnvironment()` for every field — both languages.
- `CacheKey()` changes when any mutating field changes. Table-driven, one case per field; this is
  the test that would have caught a knob added to env but not the stamp.
- Every declared gated-operator name resolves on the consuming side. Closes the gap
  `MutationConfigTests.cs:78` names but doesn't cover.
- A request with a field the target front-end doesn't honour produces a warning, not a clean run.

## Risks / open questions

- **F# reads the payload as a 10-argument positional tuple** (`RewriteCore.fs:2061`, via
  `Program.fs:99`). Step 4 either threads a record through that signature or stops at the
  `Program.fs` boundary. Stopping at the boundary is fine for this candidate — the deeper
  signature is Arch 6's problem.
- The instrument cache is on disk in users' `obj/mutato`. Changing `CacheKey()`'s *format*
  invalidates every existing stamp — harmless (one extra rebuild) but worth expecting.
- Whether an unhonoured flag should warn or hard-fail is a UX call. Warn is the safe default;
  a run that silently does the wrong thing is the thing being fixed either way.

## Done when

- One record defines the payload; `ToEnvironment()` is the only place env keys are written.
- The cache key is derived from it, not retyped.
- Both front-ends read through a `FromEnvironment` rather than ad-hoc `GetEnvironmentVariable`.
- A flag the target front-end ignores says so.
- `Program.fs:9`'s comment matches reality.
