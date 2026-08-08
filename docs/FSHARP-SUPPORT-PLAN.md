# F# support — investigation & plan

**Question:** what would it take to add F# targets to mutato, and how good could the
support realistically get?

**Short answer: the architecture ports cleanly.** Everything downstream of instrumentation
(hosts, coverage-based test resolution, catalog/cache, report, CLI) is language-agnostic —
F# test *projects* already work today (PolyType's suite references F#). The work is a
front-end: an `fsc-mutato` wrapper mirroring `csc-mutato`, with the rewrite built on
FSharp.Compiler.Service (FCS). The MSBuild hook exists and is as clean as the C# one. The
one genuinely hard part is the rewrite itself — FCS has no Roslyn-style lossless
syntax-rewriting API, so the schemata have to be spliced textually by AST range, and F#'s
whitespace sensitivity makes that the risk center. It's mitigable (parens + layout-preserving
splices + the same compile-error backstop pattern), and F# being expression-oriented actually
makes the schemata transform *more* uniform than C# — the whole statement-schema bug class
(dangling-else) doesn't exist.

Nobody else has this: Stryker.NET's F# support has been "experimental" and effectively
parked for years (parses but doesn't usefully mutate). Shipping tranche-1 operators would
make mutato the only maintained mutation tester for F#.

## 1. The hook — verified against the installed SDK

For `dotnet build` (mutato's only build path), `Microsoft.FSharp.NetSdk.props` sets:

```xml
<DotnetFscCompilerPath Condition="'$(DotnetFscCompilerPath)' == ''">"$(MSBuildThisFileDirectory)fsc.dll"</DotnetFscCompilerPath>
```

and the `Fsc` task (FSharp.Build) launches `dotnet "<DotnetFscCompilerPath>" <argv/@rsp>`.
The condition means a command-line `/p:DotnetFscCompilerPath=<abs path>/fsc-mutato.dll`
wins — the exact analogue of today's `/p:CscToolPath` + `/p:CscToolExe` redirect
(`BuildTooling.cs:402`), and arguably cleaner: the wrapper is a plain managed dll run by the
same `dotnet`, no apphost needed. `FscToolPath`/`FscToolExe` exist too (the desktop-MSBuild
shim branch uses them); we never hit that branch because we always build with `dotnet build`.

Like the csc rsp, the fsc argv is a complete, faithful description of the compile: ordered
source list (order is semantic in F#!), `-r:` references, `--define:`, `--keyfile`,
`--targetprofile`, `--nowarn`. We inherit the whole compilation at the leaf call, same as E26.

The real compiler to forward to is `<sdk>/FSharp/fsc.dll`, resolved the same way
`FindCsc` resolves `Roslyn/bincore/csc.dll` (global.json-pinned SDK first) → an
`MUTATO_REAL_FSC` env var beside `MUTATO_REAL_CSC`.

**Bonus finding:** the SDK ships `FSharp.Compiler.Service.dll` *next to* `fsc.dll`
(`<sdk>/FSharp/`) — fsc is a thin driver over FCS. So the parser/checker we need is sitting
in the SDK we're already resolving.

## 2. What ports as-is vs. what's new

| Piece | Status |
| --- | --- |
| MSBuild orchestration, output isolation, instrument cache, `--since` | ports (add fsc hash to the stamp) |
| Hosts: `mtp` (ALC-isolated), `tunit-direct`, `vstest`, bail, watchdog | unchanged — F# assemblies are just IL |
| Coverage-based test resolution, `--audit`/`--recheck` | unchanged (runtime-level) |
| Catalog, HTML report, ledger, Ctrl-C abort | unchanged |
| `ProjectDiscovery` | small: today it enumerates `*.csproj` only (`ProjectDiscovery.cs:82`) — add `*.fsproj` on both target and test sides (mixed matrices: F# lib + C# tests, C# lib + F# tests, F#/F#) |
| Wrapper + rewrite + backstop + injected runtime | **new — the actual work** |

A mixed solution gets both hooks in one instrumented build: `/p:CscToolPath…` and
`/p:DotnetFscCompilerPath…` on the same MSBuild invocation; the existing
target-assembly scoping decides which wrapper actually mutates.

## 3. The rewrite — FCS, ranges, and textual splicing

Roslyn gives us a lossless CST and `CSharpSyntaxRewriter`; FCS does not. Its untyped AST
(`SynExpr` et al.) carries precise **ranges** but not full trivia, and there is no
supported "modify tree → emit source" path that preserves the rest of the file (Fantomas
reprints whole files, which reformats everything and shifts every line — wrong tool for
schemata). So the plan is:

1. `FSharpChecker.ParseFile` per user source (with the argv's `--define`s) → walk the
   untyped AST collecting candidates (operator applications `op_Addition`/`op_LessThan`/
   `op_BooleanAnd`…, `SynConst` literals, well-known function idents `Seq.max`, …).
2. Mutate by **range splice** into the original text:
   `(if Mutato.MutantControl.IsActive <id> then <mutated> else <original>)` — where
   `<mutated>` is the original text with just the operator token swapped, so both branches
   keep the original interior line layout byte-for-byte. Multi-candidate sites get the
   `Sel()`-style dispatch as a `match … with` over a group id. Splices applied
   innermost-first with an offset map.
3. Where a replacement set needs types (is this `+` string concat? is `>` user-overloaded?
   diagnostic-message carve-out), run `ParseAndCheckFileInProject` with
   `FSharpProjectOptions.OtherOptions = the fsc argv` — the argv *is* the exact project
   options, so we get real symbol resolution without any project-graph reconstruction.
   This is the same luxury the csc wrapper exploits, and it's exactly what Stryker never had.

### Why whitespace sensitivity is survivable

- Every schemata insertion is parenthesized; parens relax the offside rule for the interior.
- Branch bodies reuse the original text's own line layout — we only ever *insert* at the
  range edges, never re-indent interior lines.
- Residual offside/`FS0058` trouble: warnings are already demoted (the Dekaf
  warnaserror-passthrough fix applies), and anything that genuinely fails to compile is
  pruned by the backstop rather than failing the build.

### The backstop, F# edition

Same shape as `Backstop.Prune`: compile the mutated set in-process
(`FSharpChecker.Compile(argv)`), attribute each error range back through the splice offset
map to a mutant id, drop it (or revert the file when unattributable), iterate to a clean
compile, then hand the surviving text to the real fsc. Subtract baseline (unmutated) errors
first — F# has no source generators, but it has **type providers**, which are this
pipeline's analogue of the Humanizer generator lesson: if the in-process check can't load a
TP the errors are environmental, not mutation-caused.

### Carve-outs (v1 — deliberate non-goals)

- **Quotations** `<@ … @>` / `[<ReflectedDefinition>]`: consumers analyze the captured
  tree; a schemata inside one changes observed structure even when inactive — the F#
  analogue of C# expression-trees. Skip bodies entirely.
- **`inline` bodies (incl. SRTP):** inlined into *consumer* assemblies, so the schemata's
  call to our internal runtime crosses an assembly boundary and breaks accessibility.
  Skip in v1; revisit with IVT-to-known-consumers later. (Costs real coverage on
  SRTP-heavy libs — FSharpPlus-style code — measure and report, don't hide.)
- **`[<Literal>]` fields, attribute arguments, pattern literals**: not expression contexts.
  Match-*pattern* mutation is a separate, later operator.

## 4. Runtime injection

Port the injected runtime (`MutantContext` cells v2: activation, coverage recording,
guards) to a small **internal F# module**, prepended as the *first* source in the rewritten
argv (F# file order requires it precede all users). Source injection keeps the mutated
assembly self-contained — same reasoning that made inject-mode win for C# (no satellite
dll to ferry into test bins, `--keyfile` signing just works, `internal` avoids the Shouldly
public-API-pollution failure). The state-cell rendezvous is process-global and
cross-language by design, so C#-injected and F#-injected copies interoperate in a mixed
solution.

## 5. Wrapper implementation notes

- New `src/Mutato.FscWrapper` → `fsc-mutato.dll`, bundled beside the CLI like csc-mutato.
  **Recommend writing the rewriter core in F#** — walking `SynExpr` from C# is miserable;
  pattern matching is the whole job. First F# in the repo, tool-side only.
- FCS version strategy: start with a **pinned FCS NuGet** (renovate keeps it fresh). Unlike
  Roslyn-via-ALC in csc-mutato, ALC-loading the SDK's own FCS means binding to a moving API
  surface — not worth it until version skew actually bites (F# ships ~one language version
  a year; unparseable new syntax degrades to the existing per-file WARN + leave-unmutated
  containment, never a bricked build).
- The final compile always uses the **SDK's real fsc**, so emitted code is exactly what the
  user's toolchain produces — the pinned FCS only ever parses/checks.

## 6. Mutator tranches

- **T1 (ports of default-on C# ops):** arithmetic, comparison/boundary, boolean
  (`&&`/`||`/`not`), string & numeric literals, well-known call swaps
  (`Seq.max`↔`Seq.min`, `List.head`↔`List.last`, `sortBy`↔`sortByDescending` — the
  LINQ-mutator analogue over `Seq`/`List`/`Array` modules).
- **T2 (F#-idiomatic):** `when` guard removal on match clauses, `Option.defaultValue`
  /`Result` mutations, pipe-stage elision, record `with`-update field drops.
- Same rubric as `docs/MUTATOR-RUBRIC.md`; T2 goes through the roadmap process, not v1.

## 7. Phased plan

1. **E-spike (1–2 days):** hello-world .fsproj, `/p:DotnetFscCompilerPath` → logging
   wrapper → forward to real fsc. Proves argv/rsp shape, macOS+Windows, `dotnet build -f`.
   **DONE (2026-08-03) → `experiments/E36_FscWrapper`.** All proven on macOS/SDK 10.0.302:
   single csc-style rsp, relative paths (cwd = project dir), generated `obj/` sources lead
   the ordered list, temp-dir relocation + an env-gated if/then schemata splice compile
   clean under the real fsc and toggle at runtime. Windows smoke test deferred to phase 2.
2. **Wrapper skeleton:** argv/rsp parse, `MUTATO_REAL_FSC` resolution, pass-through build of a
   real F# lib (e.g. FsToolkit.ErrorHandling) byte-identical.
   **DONE (2026-08-03), same experiment.** fsc proved deterministic (plain clean rebuilds
   hash-identical), wrapper pass-through byte-identical across all three TFMs, and full
   temp-dir relocation of all 98 sources built clean with the Expecto suite green
   (1453/0/8, identical to baseline). Byte-identical pass-through is now a mechanizable
   regression check for the production wrapper. Windows smoke still outstanding.
3. **RewriteCore.fs + T1 operators + backstop**, with an FCS twin of the in-process
   `Rewriter.Tests` snippet harness (fixture-keyed parallel, same as PR #175's design).
   **CORE PROVEN (2026-08-03), same experiment; snippet harness DONE same day**
   (`RewriteCore.Tests/`, 9 tests ~6.5s: activation grid incl. nested duplication +
   collapsed multi-line, operator families, all four carve-outs, collapse screen,
   backstop precision — C# TUnit host over the F# core since TUnit's generators don't
   run on F#; real-fsc snippet compiles; fresh-ALC-per-activation with forced module
   init. First run caught a real blame bug: multiple diagnostics from one bad mutant
   caused a spurious whole-file revert — fixed). Core details: FCS
   parse + reflection-walked `SynExpr` + range splicing + real-fsc backstop + parse gate,
   end-to-end on FsToolkit.ErrorHandling — 11/11 mutants, baseline suite green dormant,
   activated mutants killed. Key learnings folded back into this plan: multi-line branch
   copies cannot be spliced verbatim (offside break — measured, fixed; collapsed onto one
   line then, RE-INDENTED by a constant delta since M3, see `ROADMAP-MUTATORS-FSHARP.md`);
   FsToolkit's 390 `let inline` fns make the inline carve-out's price near-total there,
   promoting inline support from nice-to-have to a firm tranche-2 item; backstop judged
   by the real fsc (not in-process FCS) removes version-skew misjudgment for one ~2-4s
   probe compile per iteration.
4. **Injected F# runtime** + catalog emission; end-to-end kill run on the sample.
5. **CLI breadth:** `.fsproj` discovery, mixed-language instrumented builds, cache stamp.
6. **Real-world ring:** FsToolkit.ErrorHandling, Thoth.Json, FParsec, Fantomas.Core,
   an Expecto-based suite (via YoloDev.Expecto.TestSdk → vstest host), FSharpPlus as the
   deliberate SRTP stress. Wayfinder-style: each trip fixes engine bugs until a clean streak.

Steps 3–4 are the bulk; going by the C# history (E26 spike → promoted in ~2 weeks, then
hardened by the real-world ring), **2–4 weeks to real-world-ring quality for T1** is the
honest estimate.

## 8. MVP SHIPPED (2026-08-03)

Phases 4 (runtime port) and 5 (CLI breadth) landed as a working MVP on this branch —
`mutato --project X.fsproj --tests-project Y.fsproj` runs the full loop on an F# repo:

- **`src/Mutato.FscWrapper`** (F#, `fsc-mutato.dll` — no apphost; the Fsc task launches
  `dotnet <dll>`): the promoted E36 rewrite core speaking the same `CSC_MUT_*` env
  contract as csc-mutato (ONLY/CATALOG/LOG/FILTER/NO_BACKSTOP + `MUTATO_REAL_FSC`), with
  DeclaringType/MethodName attribution (manual module/type scope walk + binding scopes
  from the generic walk, innermost-range wins) and the CLI's exact WrapMutant catalog
  schema. Fail-open passthrough on any wrapper error, like csc-mutato.
- **Injected runtime** = `InjectedMutantContext.fs`, an F# port of the cells-v2
  rendezvous SUBSET the F# schemata need (Sel/Hit + `MUTANT_ACTIVE_ID` cold seeding):
  same AppDomain key, same corlib cell layout, so the existing hosts drive it through
  their own C# copy unchanged. Guards (LoopStep/GuardStack/deadline) are NOT woven into
  F# yet — runaway mutants fall to the orchestrator's outer timeout (observed working:
  three infinite-loop `&&` mutants hard-killed at 40s, scored Killed).
- **Mutant sources land in `obj/…/mutants/`** (PR #180 parity): mirrored
  project-relative paths beside fsc's intermediate output, the injected runtime and the
  rewritten `mutated.rsp` alongside, backstop probes under a dot-prefixed `.probe/`
  inside it, temp fallback on refusal, `_external`/MAX_PATH hash rules — nothing left
  in /tmp. (No `.editorconfig` chain-cutting needed: fsc has no analyzer pipeline.)
- **CLI**: BuildTooling adds the fsc redirect (`/p:DotnetFscCompilerPath` + env) to
  every wrapper build — inert on C#-only graphs; the real fsc derives from the resolved
  csc's SDK, so both compilers stay pinned together; fsc-mutato's hash joins the
  instrument stamp. ProjectDiscovery enumerates `.fsproj` (+ Expecto markers).
- **`tests/FscRewriter.Tests`**: the harness, upgraded to drive activation through the
  HOST's C# runtime copy — a standing regression test for the cross-language cell
  rendezvous and coverage recording. 12 tests ~7s.
- **E2E on FsToolkit.ErrorHandling**: 11 mutants, baseline green (1453 tests),
  100% score of covered (7 killed / 0 survived / 4 no-cover), HTML report, and
  instrument-cache reuse on re-runs (1.3s up-to-date path).

The E2E also drove a host fix that is not F#-specific: **YoloDev's Expecto VSTest
adapter discovers 0 tests in the isolated AdapterLoadContext** (it `LoadFrom`s the test
assembly into the DEFAULT context, where the isolated context's Expecto attribute types
can never match). `AdapterSet.LoadAndDiscover` now retries with the whole closure in
the Default context (plus a `Resolving` probe into the test dir) when isolated
discovery comes back empty — testhost-equivalent shared identity, only ever reached
when tier 1 found nothing.

Known MVP boundaries (tracked, deliberate):

- **Expecto attribution is batch-level**: the adapter runs the whole tree and reports
  afterwards, so per-test bracketing yields `*` for every hit → each covered mutant
  reroutes to a cold full-suite run (#124 semantics, correct but slow). Per-test
  attribution for Expecto needs an Expecto-side hook — future work; xUnit/TUnit F#
  suites attribute normally through the existing hosts.
- `--since` scoping is not applied by fsc-mutato (`--filter` and, since #230, `--files`
  are); the CLI re-filters the catalog line-level after instrumentation, so `--since` on
  F# is wasted instrumentation work, not a wrong answer.
- Operator breadth is tranche-1 with one replacement per site (no Sel-chain yet);
  inline bodies / quotations / `[<Literal>]` stay carved out.
- No guard weaving in F# schemata (outer timeout covers it, at cold-run cost).
- Windows smoke test still outstanding; FCS adds ~19 MB to the tool payload.

## 9. How good can it get?

- **Ceiling: high.** Expression-orientation means one uniform transform covers what took
  statement *and* expression schemata in C#. Exact typechecking from the argv gives
  type-aware replacement sets. Hosts/perf story carries over wholesale — schemata means the
  slower fsc runs **twice** total (baseline + instrumented), not per-mutant.
- **Expected v1:** T1 operators at near-C# quality on idiomatic F# code; overall mutant
  yield per LOC somewhat below C# because of the quotation/inline/TP carve-outs. The splice
  layout rules will silently drop a tail of awkwardly-shaped candidates via the backstop —
  count and surface that number (the data-detail lesson: measure the gap, don't hide it).
- **Standing risks:** whitespace edge cases (bounded by the backstop), FCS pin skew
  (bounded by per-file containment), type-provider projects (treat as the
  generator-analogue from day one), `inline`-heavy libs (carved out, honestly reported).
