# E26 — csc-wrapper source-rewrite spike

> **Status (2026-07-01): promoted.** The wrapper described here now lives at
> `src/Mutato.CscWrapper` (built + bundled beside the `mutato` CLI automatically), the Cecil IL
> weave it replaced has been deleted, and `--project`/`--tests-project` are the CLI's only
> front-end. Path references to `experiments/E26_CscWrapper/Wrapper` below are historical; the
> other E26 folders (Probe/GuardProbe/Harness) remain as spike artifacts.
>
> **Runtime-mode update (2026-07-03):** below, ref-mode (`CSC_MUT_RUNTIME`) is called the
> "CLI/production path" — that has since flipped. The CLI now uses **inject-mode** (the real
> `MutantContext.cs`, embedded into csc-mutato and injected as source into the target), and state
> sharing across `MutantContext` copies is handled by corlib **state cells** inside the runtime
> itself rather than by assembly identity. `CSC_MUT_RUNTIME` remains only as an escape hatch.

**Question (from the transcript):** rather than mutating IL (painful: invalid `cgt.un`,
`constrained.` prefixes, stack-merge failures — the bugs that blocked the full Polly run),
do **source rewriting**, but learn from Stryker's mistakes. Idea: a **csc wrapper** that
proxies to the real csc inside the MSBuild execution, parses the compiler CLI, and rewrites
the documents to a temp dir before handing them to the real csc.

**Verdict: yes, this works and it's the right direction.** Proven end-to-end on the sample
lib. `experiments/E26_CscWrapper`.

## What was proven

1. **The hook is clean.** MSBuild's `Csc` task honours `CscToolPath`/`CscToolExe`. Point them
   at our wrapper and MSBuild invokes it with the *exact* argv it would pass csc:
   `/noconfig @<responsefile>`. The response file is a complete, faithful description of the
   compile — every `/reference`, `/define`, `/langversion:14.0`, `/nullable`, `/analyzer`,
   source list. We inherit the entire compilation for free. (`/p:UseSharedCompilation=false`
   to bypass the VBCSCompiler server; the override does that implicitly anyway.)

2. **Roslyn parses csc's own command line.** `CSharpCommandLineParser.Default.Parse(argv, baseDir, sdkDir)`
   expands the `@rsp` and yields `SourceFiles`, `MetadataReferences`, `CompilationOptions`,
   `ParseOptions`. We build a real `CSharpCompilation` from that → a **semantic model**. No
   project-graph reconstruction, no MSBuild evaluation, no project copy (this is the Stryker
   pain we skip — we're at the leaf csc call, so analyzers / source generators / multi-target /
   Directory.Build.props are already baked into the rsp).

3. **Type-aware schemata rewrite.** `SchemataRewriter` (a `CSharpSyntaxRewriter`) turns each
   mutable expression into a ternary chain selecting on `MutantContext.ActiveId`, e.g.
   `(a + b)` → `(MC.Sel(2)==2 ? ((MC.Sel(1)==1 ? (a-b) : (a+b))) / 2 : ((MC.Sel(1)==1 ? (a-b) : (a+b))) * 2)`.
   Nested mutation points compose. Coverage recorded via `Sel(groupId)`.

4. **The IL-bug class is structurally impossible.** Because selection uses the semantic model:
   - reference `a != null` → **only** `== ` (never the signed `clt` that gave `InvalidProgramException` and blocked full Polly),
   - string `a + b` → **not mutated** (it's `String.Concat`, not arithmetic),
   - `uint a > b` → `<=` kept as a **valid** mutant (the IL path had to *drop* all `.un` comparisons, losing legit unsigned/float mutants),
   - decimal `price * 0.9m` → `/` correctly (numeric via `op_Multiply`).
   And the real compiler emits the IL, so it is valid by construction — **no ILVerify backstop needed**.

5. **Valid, self-contained, flippable assembly.** The wrapper injects a minimal
   `Mutato.MutantContext` as an extra source file, rewrites the rsp (swap user-source tokens →
   temp mutated copies, append the runtime), and invokes the real csc. A normal `dotnet build`
   then produces an instrumented `SampleLib.dll`. Reflection harness (`Harness/flip.cs`) flips
   `ActiveId` and observes every mutant:

   ```
   Compute(3,4)   baseline=14   id1(+→-)=-2   id2(*→/)=3
   IsPositive(5)  baseline=True id3(>→<=)=False
   InRange(5,1,10)baseline=True id4=False id5=False
   Classify(60)   baseline=pass id6(>=→<)=fail
   Fizz(15)       baseline=0    id8(==→!=)=1
   SumTo(5)       baseline=15   id13(<=→>)=0
   Discount(100,20)baseline=90.0 id14(>→<=)=100 id15(*→/)=111.11…   ← decimal division
   ```

   Baseline (ActiveId=0) is behaviour-preserving; each mutant flips exactly its target.

## Why this beats both prior approaches

- **vs the Cecil IL weave:** no IL bookkeeping at all (exception regions, short/long branch
  sizing, prefix atomicity, stack-type merges) — the exact machinery that produced every
  weave bug. Valid IL is guaranteed. Source-accurate labels/diffs for free (the mutant *is* a
  syntax node, so Stryker-schema reports get exact spans without the PDB-join residue on
  compound/lowered expressions). **Works in Release** too — the mutant is a runtime branch on a
  static field, which the JIT cannot inline away, so the Debug/no-inline constraint disappears.
- **vs Stryker:** Stryker copies the whole project/solution to a temp tree and rebuilds it,
  needing to understand the build. We inherit the real build's exact csc invocation — no copy,
  no build model, works with arbitrary MSBuild complexity.

## It slots into the existing runner unchanged

The output is the *same* schemata assembly the Cecil path produces (flip `ActiveId` per
mutant). So warm workers, coverage filtering, parallel sharding, hazard hardening (loop/recursion
guard would move into the injected runtime / rewriter), and Stryker-schema reporting all stay.
**Only the instrumentation front-end swaps: Cecil IL weave → csc-wrapper source weave.**

## The one real cost, and open questions

- **One target recompile.** We compile the target once with all mutants baked in (schemata),
  plus the wrapper builds a semantic-model compilation. On SampleLib that's ~0.6s over a ~1.5s
  build — one-time, negligible vs test execution (minutes). This trades away the pure-IL path's
  "zero recompile" (~38ms inject for full Polly), but that saving was already ~0.006% of a full
  run, and we buy valid-IL-by-construction + Release + source-accurate everything. **Measure on
  Polly.Core** before committing.
- **Wiring the hook in production.** PoC passes `/p:CscToolPath;CscToolExe` on the CLI. Real tool
  would inject via env / a `Directory.Build.props` and **scope to the target project(s) only**
  (never instrument test/dependency projects). The override disables the compiler server for that
  build.
- **Semantic-model build duplicates parse/bind.** Fine for a one-time instrument; could be
  trimmed (only mutation-point types are needed) for very large projects.
- **Operator port.** PoC does arithmetic/relational/equality. The rest (LINQ sibling swaps,
  boolean literals, null-coalescing, block/statement removal, string ops) are all *easier* at
  source than IL — block removal is a trivial source edit; `First`↔`Last` is a name swap with a
  type check.
- **Coverage granularity.** PoC records group-level coverage; reconcile with the engine's
  per-mutant keying (trivial).

## Recommendation

Pursue it. This is the "Roslyn selects & labels" sweet spot from the precision investigation,
realized cleanly — and letting the **real compiler apply** (rather than an IL weave) is what
removes the entire bug class we kept fighting. The user's stronger option ("rewrite the
documents and replace what csc gets") is the correct one over "collect information for patching".
Next: measure the recompile cost on Polly.Core, port the operator set, and wire the hook +
target-scoping into the `mutato` CLI behind the same instrument→run seam.

## Integration — wired into the `mutato` CLI and validated end-to-end on Polly

The csc-wrapper is now a real alternative instrumentation front-end in the `mutato` CLI
(`--source-project`), and it runs through the **entire existing runner unchanged**.

- **`MutantContext.Sel(id)`** added to `src/Mutato.Runtime` (Hit + return ActiveId in one
  expression) — the source schemata call target.
- **Wrapper upgrades** (`experiments/E26_CscWrapper/Wrapper`): `CSC_MUT_FILTER` (type/namespace
  scoping), `CSC_MUT_RUNTIME` (reference the REAL `Mutato.Runtime.dll` instead of injecting, so
  the built assembly shares `ActiveId`/`Hit` state with the warm runner), `CSC_MUT_CATALOG`
  (rich catalog: declaring type, method incl. **`.cctor` detection** for static-field
  initializers, operator category, source span), change-only file redirect, and boolean-literal
  + logical (`&&`/`||`) operators.
- **Two real-world weave bugs found on Polly and fixed** (invisible on SampleLib):
  1. *Operand duplication breaks declarations* — `maxDelay is TimeSpan v && delay > v`: the
     schemata duplicates operands across ternary branches, redeclaring the `is`-pattern var →
     `DeclaresVariable` guard (skip when an operand contains a designation/`out var`).
  2. *Mutating inside a `const` initializer* — `const double f = 1 / 1.4d` → a `Sel()`-ternary
     isn't constant → `InConstantContext` guard (const/enum/attribute/default-param/case).
- **CLI `--source-project`** (`src/Mutato.Cli`): builds the target project via the wrapper
  (locating the SDK's real csc, referencing the bundled runtime), reads the catalog into the
  `Mutant` POCO, copies the freshly-built instrumented dll over the test dir's `--target`, then
  runs the *identical* coverage → warm → cold → report pipeline.

**Result — `mutato --source-project …/Polly.Core.csproj --tf net8.0 --wrapper … --filter Polly.Retry.RetryHelper -w 4`:**
```
source-rewrite: building Polly.Core.csproj (net8.0) via csc-mutato … instrumented in 6.1s
18 mutants (18 source-mapped) — 17 warm, 1 cold(.cctor), 4 workers
baseline GREEN (47 tests)
killed 18 / survived 0 / no-coverage 0  →  100% (covered),  ~117 ms/mutant,  7.9s wall
valid Stryker-schema JSON (RetryHelper.cs, 18 mutants, real diffs)
```
Baseline green proves the **source rewrite is behaviour-preserving on real async Polly code**, and
the whole warm/coverage/cold/respawn/report stack worked unchanged on the new front-end. The
score differs from Cecil's 69.4% only because the operator set is still narrower — the 11 Cecil
survivors are string / block-removal / condition-negation mutants not yet ported (those mutants
simply aren't generated yet), not a verdict discrepancy. `.cctor` detection correctly routed the
`MaxTimeSpanTicks = … - 1_000` static-field mutant to the cold subprocess.

**Recompile cost (the one real overhead), measured:** SampleLib ~0.6s over ~1.5s; Polly.Core net8
~1.2s over ~3.7s (wrapper semantic-model build + second csc spawn). One-time, negligible vs the
~8s run / minutes of full-suite execution.

**Next:** port the remaining operators (string, block/statement removal, condition negation,
null-coalescing, LINQ swaps — all easier at source) to reach Cecil-parity survivor sets; make
`--source-project` locate the wrapper/TFM automatically; try a full-Polly.Core source run (the
Cecil path needed an ILVerify backstop there — the source path shouldn't, since csc emits valid IL).

## Operator port + compile-error backstop (full catalog at source level)

The rewriter now carries the full operator set, in two schemata shapes:
- **Expression ternary** `(Sel(id)==id ? mutant : orig)` — arithmetic (`+ - * / %`), relational
  (boundary + negation, 2 each), equality (`== !=`), logical (`&& || & |`), unary `!x -> x`,
  boolean-literal flip, string literal `"x" -> ""`, numeric literal (opt-in), LINQ sibling swaps.
- **Statement if-switch / if-guard** — compound assignment (`+= -=` …), `++`/`--`, and void-call
  statement removal (`if (Sel(id)!=id) stmt;`). Needed because a conditional isn't a valid
  statement-expression (CS0201).
Each mutant uses a **distinct coverage id** in its `Sel(id)` so multi-mutant points get correct
per-mutant coverage in the runner.

### Design decisions taken
- **Relational = Stryker-principled** (boundary shift + negation per operator), not the asymmetric
  IL-artifact set — so counts differ from the Cecil path (richer, more precise), by design.
- **No generic `if -> if-not` condition negation** (Stryker doesn't; it's noise — every lowered
  `&&`/null-check is an IL branch). We rely on operator-level mutations. Consequence: the Cecil
  run's one `if-not` survivor isn't reproduced. *(Open for reconsideration.)*
- **Statement removal scoped to void-call statements** (the Cecil "BlockRemoval" analog), not
  Stryker's full block-emptying.
- **Skip expression-tree lambdas** (`Expression<Func<>>` / EF-IQueryable) — a `Sel()` call would
  corrupt query translation. **Skip constant contexts** (const/enum/attribute/default/case).
  **Skip declaration-duplicating operands** (`is T x`, `out var x`) for expression ternaries.
- **Deferred**: for-loop-incrementor `i++`→`i--` (not a statement-expression); unary minus.

### The backstop (`Backstop.cs`) — the load-bearing robustness piece
A source mutant that doesn't compile *breaks the build* (unlike IL, where ilverify just drops it).
So after rewriting, the wrapper builds the **mutated compilation in-process**, and for every
compile error located in a rewritten file it walks out to the enclosing `Sel(id)` schema, drops
that mutant (collapsing the ternary/if back to its original branch), and re-checks — iterating
until it compiles (reverting a whole file if an error can't be attributed). The real csc
invocation that follows is then **guaranteed to succeed**. This caught `Count() -> LongCount()`
automatically (int→long return-type change) on SampleLib, and would have auto-handled the
declaration-dup and const-context bugs too. `CSC_MUT_NO_BACKSTOP=1` disables it.

### Result — expanded run on Polly RetryHelper (source mode, backstop on)
```
23 mutants (23 source-mapped) — 22 warm, 1 cold(.cctor) · baseline GREEN (47 tests)
killed 18 / survived 5 → 78.3%, ~86 ms/mutant, 8.1s wall
```
The 5 survivors are the **same real test gaps the Cecil/Harmony path found**, now as clean source
diffs: `Debug.Assert(ticks >= 0)` → `ticks > 0` (comparison), the `Debug.Assert` message and both
`ArgumentOutOfRangeException` message strings (L107/127/141) → `""`, and statement-removal of the
`Debug.Assert`. Score differs from Cecil's 69.4% because the mutant *set* differs (Stryker-principled
relational + no `if-not` negation), not the verdicts — the surviving gaps agree.

## Loop / recursion guards ported to source (guard-parity with the retired IL weave)

The last hazard-hardening piece the source front-end still leaned on the IL story for — the
loop and recursion guards — is now woven at **source** level, closing the parity gap. These were
never "IL magic"; they were IL only because the mutation was IL. At source they are trivial and
strictly safer (no back-edge branch-sizing, no `Redirect`, no stack-effect bookkeeping).

A **second rewriter pass** (`GuardRewriter` in `Support.cs`) runs after `SchemataRewriter`:
- **Recursion guard** — `MutantContext.GuardStack()` prepended at method entry (expression-bodied
  members are converted to a block first). A mutant that breaks a recursion base case throws a
  *catchable* `InsufficientExecutionStackException` instead of overflowing the stack and killing
  the warm host.
- **Loop guard** — each `for`/`foreach`/`while`/`do` becomes `{ long __c = 0; LOOP }` with
  `MutantContext.LoopStep(++__c)` prepended to the body. Wrapping in a block keeps it valid in any
  statement position (e.g. a brace-less `if` body) and scopes the counter. A mutant that turns the
  loop infinite throws `MutationLoopException` at the 1M-iteration budget instead of hanging.

**Blast-radius parity is the load-bearing detail.** The pass keys off the `MutantContext.Sel(id)`
markers the schemata leaves behind, so a guard is injected **only into a scope that actually
contains a mutation** — exactly the IL weave's "only woven methods" envelope. This is not cosmetic:
the loop budget must never fire on an *un-mutated* legitimate hot loop (>1M iterations), so guards
must not spread to methods that were never mutated. Nested lambdas / local functions are treated as
their own scopes (guarded when visited in their own right), so `HasOwnMutation` stops at nested
scope boundaries. `LoopWrapper` likewise does not descend into nested scopes.

**Honest scope (both backstopped by the orchestrator timeout + respawn, which is the real
non-termination net — it's the only thing that catches uncancellable native timed waits that no
in-proc guard, IL or source, can):** recursion guards are not woven into lambdas (self-recursion via
a captured delegate is exotic; lambdas still get loop guards); goto-based loops have no loop syntax
to wrap. The in-proc guards are a **latency optimization** (turn a slow timeout-kill+respawn into a
fast catchable exception), not a correctness requirement.

The runtime surface already existed for the Cecil path (`LoopStep`/`GuardStack`/`MutationLoopException`
in `src/Mutato.Runtime`), so **ref-mode** (`CSC_MUT_RUNTIME`, the CLI/production path) needed no
change — the guard calls resolve against the real shared runtime. **Inject-mode** (`Injected.cs`,
the standalone spike harness) gained the same members so the self-contained assembly compiles.
Guards are on by default; `CSC_MUT_NO_GUARDS=1` disables them (used to prove inertness).

**Validated (`experiments/E26_CscWrapper/GuardProbe` + `gflip.cs`):**
```
baseline:  CountDown(5)=5  Factorial(5)=120  SumAll([1..4])=10     (behaviour-preserving)
id3  CountDown  -= -> +=   THREW MutationLoopException            <-- LOOP GUARD (infinite while)
id7  Factorial  -  ->  +   THREW InsufficientExecutionStackException  <-- RECURSION GUARD (unbounded)
(all other mutants return a finite wrong value — killed by output, not by a guard)
```
And on SampleLib, the flip output is **byte-identical with guards ON vs `CSC_MUT_NO_GUARDS=1`** —
the guards do not alter any non-infinite mutant's verdict, and baseline stays green.

## Full-assembly validation — all of Polly.Core, baseline green (the decisive test)

Instrumenting the *whole* assembly is exactly where the Cecil path hit its wall (the `cgt.un`
bug → 331 baseline failures needing a manual operator fix + an ILVerify backstop). The source
path clears it:

```
mutato --source-project …/Polly.Core.csproj --tf net8.0 --wrapper … --baseline-only
  → 353 mutants (all types), instrumented in 7.4s, BASELINE GREEN (777 tests)

full scored run (--timeout 6, 11 workers, coverage-filtered):
  → 353 mutants · killed 274 / survived 79 → 77.6% · 71.8s wall · 40 respawns
```
Baseline green across the entire assembly proves **valid IL by construction** — no invalid-IL wall,
no manual operator surgery. vs the Cecil full run (1008 mutants, 72.3%, 3m42s): fewer mutants
(Stryker-aligned, no per-branch IL noise), a healthy score, ~3× faster. The 40 respawns are Polly's
uncancellable timed-wait hangs (`TimeProvider` delays — neither the loop guard nor cancellation
catches these; handled by timeout + respawn, same as the Cecil run).

### Two robustness fixes the full run forced (both improve the design)
The scale surfaced a real bug the scoped runs never hit — and, importantly, one the backstop
*missed*, which pointed at a design gap:
1. **Hazard-guard injection fused with `#if` directives.** The recursion/loop guards
   (`GuardStack()` / `LoopStep()`, injected for parity with the Cecil engine's hardening) were
   inserted with no trailing newline, so `GuardStack();#if NET8_0_OR_GREATER` landed on one line
   (CS1040/CS1028). Fix: injected statements carry a trailing newline.
2. **The backstop now validates the RE-SERIALIZED TEXT, not the in-memory tree.** The tree-based
   check caught semantic errors (LongCount) but *not* text-level breakage (a directive fusing),
   because `CSharpSyntaxTree.Create` doesn't re-lex. The backstop now re-parses each mutated file's
   `ToString()` — exactly what csc will lex — so preprocessor/serialization breakage is caught too,
   and any file it still can't make compile is reverted (dropping only that file's mutants). The
   real csc invocation is now guaranteed to succeed on arbitrary real code.

### Hazard guards ported (recursion + loop)
`GuardRewriter` runs after the mutation pass and, **only in scopes that actually contain a mutation**
(keyed off the `Sel()` markers — matching the IL weave's "only woven methods" blast radius): prepends
`MutantContext.GuardStack()` at method/accessor/ctor entry (recursion → catchable throw, not a host
kill) and wraps each `for/foreach/while/do` body with a per-call `LoopStep(++counter)` (infinite loop
→ throw at budget, not a hang). Nested lambdas/local functions are guarded as their own scopes.

## Files
- `Wrapper/` — the `csc-mutato` wrapper (net10 apphost). `Program.cs` (hook + rsp rebuild),
  `Support.cs` (rsp tokenizer + `SchemataRewriter` + `GuardRewriter`/`LoopWrapper`),
  `Injected.cs` (the injected runtime, incl. the loop/recursion guard surface).
- `Harness/flip.cs` — reflection harness that flips `ActiveId` and prints mutant outputs.
- `Probe/` — the type-awareness proof (reference `!=`, string `+`, `uint >`, enum `==`).
- `GuardProbe/` + `gflip.cs` — the loop/recursion guard proof (infinite loop → `MutationLoopException`,
  unbounded recursion → `InsufficientExecutionStackException`, both caught in-proc).
- `shim/csc-shim.sh` — the discovery shim used to reverse-engineer the csc invocation.

## Repro
```
dotnet publish experiments/E26_CscWrapper/Wrapper -c Release -o experiments/E26_CscWrapper/Wrapper/publish
export CSC_REAL_HOST=/usr/local/share/dotnet/dotnet
export CSC_REAL_DLL=/usr/local/share/dotnet/sdk/10.0.301/Roslyn/bincore/csc.dll
WRAP=$PWD/experiments/E26_CscWrapper/Wrapper/publish
dotnet build sample/SampleLib/SampleLib.csproj -c Debug \
  /p:CscToolPath="$WRAP" /p:CscToolExe=csc-mutato /p:UseSharedCompilation=false --no-incremental
dotnet run experiments/E26_CscWrapper/Harness/flip.cs -- \
  sample/SampleLib/bin/Debug/net10.0/SampleLib.dll
# then restore: dotnet build sample/SampleLib/SampleLib.csproj -c Debug --no-incremental
```

Guard proof (loop + recursion guards firing from source-woven schemata):
```
export CSC_MUT_CATALOG=/tmp/gprobe.mutants.json
dotnet build experiments/E26_CscWrapper/GuardProbe/GuardProbe.csproj -c Debug \
  /p:CscToolPath="$WRAP" /p:CscToolExe=csc-mutato /p:UseSharedCompilation=false --no-incremental
DLL=experiments/E26_CscWrapper/GuardProbe/bin/Debug/net10.0/GuardProbe.dll
cp /tmp/gprobe.mutants.json "$DLL.mutants.json"
dotnet run experiments/E26_CscWrapper/gflip.cs -- "$PWD/$DLL"
```
