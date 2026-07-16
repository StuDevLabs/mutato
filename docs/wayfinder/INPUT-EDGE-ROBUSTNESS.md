# Input-edge crash isolation: one bad file/mutator must not kill the whole run

Resolves [#101](https://github.com/slang25/mutato/issues/101) (research), child of the
mutant-emission-hygiene map [#95](https://github.com/slang25/mutato/issues/95).
Date: 2026-07-16.

> **Shipped (2026-07-16, [#111](https://github.com/slang25/mutato/issues/111), G-101):** the
> "Downstream fix" #1 below (per-file rewrite boundary) landed — `Program.cs`'s per-file loop now
> wraps each file in try/catch, rolls back any mutants that file added to the catalog, WARNs
> `rewrite skipped <file>`, and carries on; one bad file becomes one unmutated file, not an
> aborted run. Fixture `InputEdge` + a `CSC_MUT_FAULT_FILE` fault-injection hook, revert-verified.
> Downstream #2 (belt-and-braces on `Backstop.Prune`) and #3 (distinguish "0 mutants after a
> rewrite fault" from "obj up-to-date" in the orchestrator diagnostic) were left as-is —
> narrower than the per-file boundary and not required by the ticket's Done; the top-level catch
> still prevents a `Backstop.Prune` throw from crashing (it degrades to passthrough).

## Question

Can a **single input edge** abort mutato's entire run (non-zero exit, no report) instead of
being contained to one skipped mutant/file with a WARN? The compile backstop covers *compile*
failures, but a crash during the **rewrite/analysis phase** is a different path. Audit for a
per-file / per-operator try-catch boundary (skip + WARN, not abort), and check three C#-14
edges that have killed peer source-rewrite engines outright:

- `(out v) =>` — a lambda param with a **modifier but no explicit type** → `param.Type` null → NRE.
- a local named `field` inside a property accessor — a reserved contextual binding in C# 14 (CS9273).
- interpolated string where a literal is assumed (`new Regex($"...")`) — hard cast to
  `LiteralExpressionSyntax` → `InvalidCastException`.

## TL;DR

- **The three named edges are not-applicable to mutato by construction** (evidence below):
  it has no rename operator and never reads a lambda/parameter's declared `.Type`, never
  injects an identifier named `field`, and has **no `(LiteralExpressionSyntax)` hard cast**
  anywhere. Each is an already-handled/N-A disposition, not a gap.
- **But the audit surfaces one real, structural gap — G-101 — that is broader than any single
  edge:** the rewrite/analysis phase has **no per-file isolation**. The whole csc-wrapper body
  runs under *one* top-level `try/catch` (`Program.cs:22-444`); a throw in **any one file's**
  `SchemataRewriter`/`GuardRewriter` pass — or in `Backstop.Prune` — is caught only at
  whole-project granularity, drops to `Passthrough(argv)` (compile the **original** sources),
  and therefore **never writes the mutant catalog**. The orchestrator treats the resulting
  0-byte catalog as a hard failure and `return 1`s **with no report** (`Orchestrator.cs:162-166`).
  Net: a single unforeseen file shape can abort the entire run with no report — the exact mode
  the ticket feared — even though the wrapper's *build* never crashes.
- The fix is not "add a try/catch" (there is a catch-all); it is **make the catch finer**: wrap
  the per-file rewrite loop body (`Program.cs:287-327`) the way `Generators.Run` already wraps
  its per-analyzer loop — WARN + skip the file, keep the rest. Then a bad file becomes one
  unmutated file, other files still yield a catalog, and the run reports normally.
- **1 confirmed gap (G-101).** No new pre-emission machinery — a targeted per-file boundary,
  plus a small regression fixture. Deferred to the downstream execution map (this map is
  audit-only).

---

## The containment map (rewrite/analysis phase)

Tracing every failure boundary a bad input can hit, cold-to-report:

| Phase | Boundary in code | Granularity | Outcome on failure |
|---|---|---|---|
| Source-generator run | `Generators.Run` outer + **per-analyzer** try/catch (`Generators.cs:39-45,74-78`) | per-analyzer **and** whole-pass | skip generator, continue with original comp — **isolated ✅** |
| **Per-file rewrite** (`SchemataRewriter`/`GuardRewriter`) | **none** — loop at `Program.cs:287-327` has no inner try/catch | — | throw propagates to the **top-level** catch |
| Backstop (compile errors) | attributable→drop mutant; unattributable→revert *that* file; else `break` (`Backstop.cs:8-9,111-150`) | per-mutant → per-file → give-up | keeps **other** files ✅ *(compile-error path — out of ticket scope)* |
| Top-level wrapper | `try/catch(Exception)` at `Program.cs:22-444` → `Passthrough(argv)` | **whole csc invocation (whole project)** | build succeeds exit 0, but **catalog never written** (write is at `:425`, past the throw) |
| Orchestrator | 0-byte catalog check `Orchestrator.cs:162-166` | **whole run** | **`return 1`, no report** |

Two boundaries are exemplary; one is missing:

- **Generators — the good pattern.** A source generator that throws (or is built against a
  newer Roslyn than the wrapper links) is caught per-analyzer *and* at the pass level, degrading
  to "run with the original compilation." A pathological generator can never abort the run.
- **Backstop — good, but a different phase.** Its two-tier revert (drop the responsible mutant;
  else revert just that file; keep the neighbours) contains **compile** failures at file
  granularity. The ticket explicitly scopes this out ("the backstop covers compile failures; a
  crash during rewrite is a different path"), and correctly so — the backstop never runs if the
  rewrite that produces its input threw first.
- **The rewrite loop — the hole.** `Program.cs:287-327` iterates `userSources`, calling
  `rewriter.Visit(tree.GetRoot())` and `new GuardRewriter().Visit(...)`. This is the one place
  that walks **arbitrary user syntax** with hand-written visitors, i.e. the one place an
  unforeseen Roslyn node shape bites — and it has **no boundary of its own**. A throw here
  unwinds straight to `:439`.

## Why the coarse catch becomes a full-run abort, not a graceful degrade

The top-level catch *is* a safety net — for the **build**. Its contract (`Program.cs:441`,
"NEVER break the build: on any wrapper failure, compile the ORIGINAL sources") is honoured: csc
compiles clean, exit 0. But that contract predates the CLI orchestrator, and from the
orchestrator's vantage the degraded output is indistinguishable from *sabotage*:

1. `Orchestrator.cs:133` pre-creates a **0-byte** temp catalog (`Path.GetTempFileName()`).
2. On the passthrough path the catalog write at `Program.cs:425-428` is skipped (the throw at
   `:287-340` jumped past it), so the file stays 0 bytes.
3. `Orchestrator.cs:162` reads `new FileInfo(catFile).Length == 0` → true → `return 1` with
   *"single-pass build produced no mutant catalog — the target's compile was skipped as
   up-to-date …"*. **No Stryker report is produced.**

So a rewrite-phase exception is *contained* (no crash, no build break) but not *isolated*: it
zeroes the whole project's mutation and the orchestrator turns "empty catalog" into a hard,
report-less exit 1. The diagnostic even misattributes the cause ("skipped as up-to-date"),
sending the user to `--tests <dll>` / rerun rather than to the offending file.

**This is not hypothetical.** The `OutVarCall` fixture's own header documents the compile-path
analog that *already shipped once*: an `M(out var x);` removal mutant whose `StmtGuard` block
shrank `x`'s scope produced a CS0103 "far from the schema" that the backstop couldn't attribute,
so it **reverted the whole file and silently dropped every other mutant in it**. That is the
same coarse-granularity failure, one phase later. The rewrite phase has the same exposure with
*none* of the backstop's per-file recovery.

## The three named C#-14 edges vs mutato's actual code

Each edge killed a *peer* engine; none is reachable in mutato:

### 1. `(out v) =>` — modifier-only lambda param → `param.Type` null → NRE — **N/A by construction**

The rewriter never reads a lambda or parameter's declared type. A grep for
`IParameterSymbol` / `RefKind` / `param…​.Type` across `Support.cs` returns **nothing**; lambdas
are visited *only* to weave loop guards on block bodies (`VisitParenthesizedLambdaExpression` /
`VisitSimpleLambdaExpression`, `Support.cs:950-958`), which touch the body, not the parameter
list. The semantic-model `.Type` reads that do exist are all null-guarded (e.g. `ShouldWrap`,
`Support.cs:1116-1121`, is the wrap-mode path and bails on `t is null`). There is no code path
that dereferences a modifier-only lambda parameter's type. The existing `OutVarCall` fixture
already pins the adjacent `out var` *statement*-scope hazard.

### 2. Local named `field` in a property accessor — CS9273 collision — **N/A by construction**

The collision requires the engine to *introduce* an identifier named `field` where C# 14 now
binds it to the backing field. mutato **has no rename operator** (established in the
[context-exclusion audit](CONTEXT-EXCLUSION-AUDIT.md) for [#99](https://github.com/slang25/mutato/issues/99)),
and the only identifiers it ever injects are the guard locals `__mut_loop_N` and `__c`
(`Support.cs:1229,1185`) — double-underscore, collision-proof, and never `field`. It never
relocates or shadows a user identifier, so a user's own `field` local is emitted verbatim and
compiles exactly as it did in the original.

### 3. Interpolated string as literal — `(LiteralExpressionSyntax)` cast → InvalidCastException — **N/A by construction**

There is **no** `(LiteralExpressionSyntax)` hard cast anywhere in `Support.cs`
(grep: zero hits). `VisitLiteralExpression` fires only on `LiteralExpressionSyntax` nodes by the
visitor dispatch itself; an interpolated string is an `InterpolatedStringExpressionSyntax` — a
different node kind that is never visited as a literal and never fed to the numeric/data-table
literal path (`Support.cs:162,172`, which read `node.Token.ValueText` / pattern-match
`node.Token.Value is int v`, both throw-free). `new Regex($"…")` flows through untouched.

**Takeaway:** the specific edges are closed, but they are closed *incidentally* — by mutato's
narrow operator set and null-guarded semantic reads, not by an input-edge boundary. The next
OSS target with a Roslyn shape a visitor mishandles has **no** net under it. That is the gap.

---

## Disposition

**G-101 — confirmed gap (structural).** The rewrite/analysis phase has no per-file crash
isolation; an exception in one file's rewrite (or in `Backstop.Prune`) is caught only at
whole-project granularity, drops to original-source passthrough without writing the catalog, and
the orchestrator converts the empty catalog into a full-run **exit 1, no report**
(`Program.cs:287-327,439-444`; `Orchestrator.cs:162-166`). One bad file can abort the whole run.

The three named C#-14 edges: **already-handled / not-applicable by construction** — no rename
operator, no lambda/param `.Type` deref, no `LiteralExpressionSyntax` hard cast. No per-edge fix
warranted; they are subsumed by the G-101 boundary fix, which nets *any* unforeseen shape.

### Downstream fix (for the execution map — not shipped here)

1. **Per-file rewrite boundary.** Wrap the loop body at `Program.cs:287-327` in try/catch,
   mirroring `Generators.Run`'s per-analyzer isolation: on throw, `Log` a WARN naming the file +
   exception, **skip that file** (leave it unmutated), and continue. Result: a bad file →
   one unmutated file + WARN; other files still populate the catalog; the run reports normally.
2. **Belt-and-braces on the backstop call.** Wrap the `Backstop.Prune` call
   (`Program.cs:334`) so a backstop throw degrades to "keep the pre-backstop mutated trees"
   (or, conservatively, revert the affected file) rather than passthrough-original.
3. **Distinguish "0 mutants after a rewrite fault" from "obj up-to-date."** When per-file
   isolation leaves an empty catalog *because every candidate file was skipped on error*, the
   orchestrator should report a report-less-but-honest "0 mutants (N files skipped, see WARN)"
   rather than the misleading "compile skipped as up-to-date" exit-1 (`Orchestrator.cs:164`).
4. **Regression fixture `InputEdge`.** A fixture project carrying all three named edges
   (`(out v) =>`, a `field` local in an accessor, `new Regex($"…")`) **plus** at least one
   ordinarily-mutable method, and an `Engine.Tests` case asserting: **exit 0**, a report *is*
   produced, the ordinary method's mutants are present, and any declined file surfaces as a WARN
   — never an abort. Complement with a fault-injection test that forces a throw in one file's
   rewrite (e.g. an env-gated sentinel in the wrapper) and asserts a *sibling* file's mutants
   still land — the direct regression test for boundary #1.

No new pre-emission machinery: a localized per-file boundary + one fixture, consistent with the
guards-not-machinery stance across [#96](https://github.com/slang25/mutato/issues/96)–[#100](https://github.com/slang25/mutato/issues/100).
