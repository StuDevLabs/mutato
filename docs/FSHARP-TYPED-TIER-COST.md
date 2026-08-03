# The F# typed-AST tier: what it costs, and why it isn't being built

**Wayfinder [#182](https://github.com/StuDevLabs/mutato/issues/182), ticket
[M4](https://github.com/StuDevLabs/mutato/issues/185). Measured 2026-08-03, macOS,
SDK 10.0.302, FCS pin 43.12.204 (the pin `src/Mutato.FscWrapper` already carries).
Harness: [`experiments/E37_FscCheckCost`](../experiments/E37_FscCheckCost/README.md).**

`fsc-mutato` parses only. `docs/ROADMAP-MUTATORS-FSHARP.md` gates four things on a typed
tier: the composition-operand swap (`f >> g` → `g >> f`) and the same-type argument swap —
the two highest-value rows in the whole roadmap — plus exact `Some e → None` detection and
BCL overload verification. This is the measurement of what that tier would cost, and the
counter-measurement of what the existing fsc backstop already delivers without it.

**Verdict: don't build it.** A typed pass costs about one entire `fsc` compile per run,
and it buys a guarantee the backstop already provides — with one shape that escapes both,
which a free syntactic guard closes.

---

## 1. The cost

Every measurement replays a **captured production compile**: the probe sits on the same
`DotnetFscCompilerPath` seam `fsc-mutato` uses, so the argv is byte-for-byte what the `Fsc`
task hands the compiler. One process per measurement, cold each time.

| target | files | lines | `parse` | `project` | `symbols` | `perfile` | **real fsc** |
|---|---:|---:|---:|---:|---:|---:|---:|
| Giraffe | 22 | 4,478 | 319ms | 3,446ms | 3,559ms | 4,461ms | 1,852ms |
| FsToolkit.ErrorHandling | 51 | 10,384 | 344ms | 3,509ms | 3,808ms | 5,041ms | 3,667ms |
| Fantomas.Core | 20 | 15,059 | 424ms | 4,226ms | 4,061ms | 5,054ms | 4,173ms |
| Fantomas.FCS | 48 | 55,097 | 1,355ms | 9,142ms | 10,122ms | 10,995ms | 12,278ms |

- `parse` — `ParseFile` per user source: exactly what `RewriteCore` does today.
- `project` — `GetProjectOptionsFromCommandLineArgs` + `ParseAndCheckProject`.
- `symbols` — `project` plus `GetAllUsesOfAllSymbols()`, the shape a typed candidate
  collector would actually consume (every symbol use keyed by range).
- `perfile` — `ParseAndCheckFileInProject` over every source in compile order.

### What the numbers say

1. **A typed pass costs roughly one whole `fsc` compile** — 0.74× (Fantomas.FCS) to 1.86×
   (Giraffe, whose compile is small). Against parse-only it is **7–11×**, and on Giraffe
   that is **+3.1s**. Giraffe's run today is 22.4s wall of which build is 15.2s
   (`docs/REALWORLD-GIRAFFE.md`), so the tier is **+22% on the build phase, +14% on the
   whole run** — for the ~50 mutants (7.5% of the projected corpus) the gated rows add.

2. **It is unavoidably a whole-project cost.** F# type-checks sequentially in compile
   order, so checking the one file you care about checks every file before it. There is no
   "check only the files with candidates", and `--files`/`--since` scoping buys nothing.

3. **Only the target project would pay.** `RewriteCore.Run` returns before it constructs
   the checker when `CSC_MUT_ONLY` doesn't match the output (`RewriteCore.fs:584`), so
   Fantomas.FCS-sized *dependencies* are free. The 55K-line row is a size probe, not a bill.

4. **`project` + `GetAllUsesOfAllSymbols()` is the cheapest usable shape.** It costs
   +0.1–1.0s over the bare check; per-file `ParseAndCheckFileInProject` costs **22–45%
   more** for the same information, because each call redoes incremental bookkeeping.

5. **The "lean checker" is a trap, not an optimisation.** Turning off every tooling-only
   cache (`keepAllBackgroundResolutions`, `keepAllBackgroundSymbolUses`,
   `enableBackgroundItemKeyStoreAndSemanticClassification`, `projectCacheSize=1`) shaved
   ≤5% — inside noise — and made `GetAllUsesOfAllSymbols()` return **0 uses, silently**.
   A typed collector wired that way emits zero typed candidates and reports no error.

6. **Memory:** 111–476MB committed per checker process (111MB Giraffe, 476MB Fantomas.FCS),
   0.8–3.7GB allocated. Multiplied by MSBuild's parallelism, that is the real ceiling —
   though (3) keeps it to one project.

7. **Resolution never failed.** All four targets checked with **zero errors** under the
   pinned FCS, including a `netstandard2.0` target and a 55K-line repackaged compiler. A
   compile's own argv resolves cleanly — which is unsurprising, since `fsc-mutato` is only
   ever handed the argv of a compile that is about to succeed.

---

## 2. The counter-measurement: the backstop already does this

The tier's job is to avoid *emitting* a type-invalid swap. The stated alternative is a
syntactic proxy under the **fsc backstop** — emit blind, let the real compiler reject it,
let the backstop drop the arm. That is only viable if the diagnostic lands **inside the
mutated span**: `RewriteCore` blames the innermost recorded span containing the error's
start position, and an error it cannot attribute reverts the whole file — or, if the error
is in a file with no mutants at all, **bails the entire project to pass-through**
(`RewriteCore.fs:772`).

So: six real Giraffe composition sites, operands swapped, compiled with the real fsc on the
captured production argv, in two shapes — a bare swap, and the `if/elif` Sel-chain
`fsc-mutato` actually emits (whose arms must unify, and whose condition is runtime-opaque
so both arms are genuinely checked).

| site | swap | outcome |
|---|---|---|
| `Core.fs:63` | `Some >> Task.FromResult` → `Task.FromResult >> Some` | error **on the mutated line**, both shapes |
| `EndpointRouting.fs:88` | `int >> box` → `box >> int` | error **on the mutated line**, both shapes |
| `FormatExpressions.fs:42` | `int32 >> box` → `box >> int32` | error **on the mutated line**, both shapes |
| `EndpointRouting.fs:332` | `ce >> f` → `f >> ce` | compiles — endomorphic, a **valid mutant** |
| `EndpointRouting.fs:375` | `configureEndpoint >> ce` → `ce >> configureEndpoint` | compiles — **valid mutant** |
| `EndpointRouting.fs:318` | `httpHandler >=> h` → `h >=> httpHandler` | compiles — **valid mutant** (`applyBefore` vs `applyAfter`) |

**Six of six diagnostics (three sites × two shapes) landed on the mutated line — one error
each, zero off-site.** Three of the six sites turned out type-valid, i.e. real mutants an
untyped emitter gets right anyway.

**And they do not mask each other.** With all six swaps applied simultaneously, **one probe
pass reported all three errors, across three files.** The backstop drops three arms and
converges on pass two — one extra probe compile, ≈1.85s on Giraffe. That is *cheaper than
the 3.4s type-check it would replace*, and it needs no second compiler in the process.

---

## 3. The one shape that escapes — and the guard that closes it

A swap inside a **generalised** binding is generically well-typed. The conflict only
appears where the binding is *instantiated*, so the compiler blames the **call site, in
another file**:

```fsharp
// Lib.fs
let inline compose f g = (if <opaque> then f >> g else g >> f)
// Caller.fs
let boxedInt: string -> obj = Lib.compose int box
```

Every diagnostic lands in `Caller.fs`; none in `Lib.fs`, where the mutation is. For the
backstop that is the catastrophic path: `Caller.fs` holds no span containing the error, so
it is reverted wholesale — or, if it has no mutants, the project bails to pass-through and
loses every mutant it had. **Measured for both `let inline` and a plain generalised `let`**
(`experiments/E37_FscCheckCost/InlineBlame`) — the arms unifying does not save it; it just
narrows the inferred signature, and the narrowing is what the callers trip over.

The `inline` half is already closed: `collectExprsAndBindings` skips `inline` binding
bodies outright (`RewriteCore.fs:206`), for the unrelated reason that they inline into
consumer assemblies where the injected runtime is unreachable. No mutant is ever emitted
there.

The plain-generic half needs one rule, and it is **purely syntactic**:

> Emit an operand/argument swap only where the expression's result type is pinned by
> something other than the swap itself — argument position (pinned by the callee), an
> explicitly annotated binding, or a member with a declared signature. Skip the body
> position of an unannotated `let`-bound function.

A swap can only change an inferred signature when it *is* the thing being inferred. On
Giraffe that rule keeps every site in `EndpointRouting.fs`, `FormatExpressions.fs`,
`Negotiation.fs` and `RequestLimitation.fs` (all argument position) and `Core.fs:63` and the
`HttpStatusCodeHandlers` constants (annotated), and conservatively drops only the handful of
unannotated `let f x = h >=> x` bindings — which are in fact safe, because `>=>` is
`HttpHandler`-concrete and cannot generalise. The loss is small and the rule is sound.

---

## 4. Decision

**No typed tier.** Rows 12–13 ship on the untyped AST, under the backstop, with the
pinned-result-type guard of §3. The other three typed consumers named in the ticket already
had sound syntactic proxies in the roadmap (`Some e → None`, unit-expression detection, BCL
overload swaps) and are unaffected.

What tipped it was not the price alone — +14% on a Giraffe run is payable — but that the
price buys **a guarantee already in hand**. The backstop is the F# front-end's structural
advantage over the C# one, and this is the case it was built for: three type-invalid swaps,
three attributable errors, one pass, one extra compile. Paying a second full type-check to
avoid an extra `fsc` compile that costs half as much is a bad trade in both directions.

**If this is ever revisited**, the reopening conditions are named:

- a target where the backstop's drop rate on rows 12–13 is high enough that the probe loop
  stops converging in two passes (the loop bails after ten);
- a `BAIL to pass-through — error outside mutated files` observed in the wild on a
  composition/argument swap, i.e. the §3 guard proving unsound in a shape not modelled here;
- a row whose G1 bar genuinely cannot be met syntactically *and* cannot be delegated to the
  compiler — none is currently known.

The measurement stands regardless of the decision: **an FCS project check costs about one
`fsc` compile, `symbols` is the shape to buy it in, and a lean checker silently returns
nothing.**
