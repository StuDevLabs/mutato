# The F# typed-AST tier: what it costs, and why it ships off

**Wayfinder [#182](https://github.com/StuDevLabs/mutato/issues/182), tickets
[M4](https://github.com/StuDevLabs/mutato/issues/185) (measurement, 2026-08-03) and
[M6](https://github.com/StuDevLabs/mutato/issues/211) (adoption, 2026-08-04). macOS,
SDK 10.0.302, FCS pin 43.12.204 (the pin `src/Mutato.FscWrapper` already carries).
Harness: [`experiments/E37_FscCheckCost`](../experiments/E37_FscCheckCost/README.md).**

`fsc-mutato` parses only. `docs/ROADMAP-MUTATORS-FSHARP.md` gates four things on a typed
tier: the composition-operand swap (`f >> g` → `g >> f`) and the same-type argument swap —
the two highest-value rows in the whole roadmap — plus exact `Some e → None` detection and
BCL overload verification. This is the measurement of what that tier would cost, and the
counter-measurement of what the existing fsc backstop already delivers without it.

> **Status: built, opt-in (`MUTATO_FSHARP_TYPES=1`), OFF by default.**
>
> This document records a decision that reversed twice in one day, and it keeps all three
> states on purpose — each was right on the evidence available, and the sequence is the
> useful part. §1–3: measured cold, declined. §4: measured *warm*, which showed §1 had
> priced a cold one-shot against a phantom zero baseline and used a bare `ParseFile` loop as
> its denominator — so the tier was adopted and built (§5). §5.3: measured across the whole
> F# corpus, where it changed **no output and no probe-pass count** on any target — so it
> ships disabled.
>
> Every number in every section still holds. What changed each time was which number was
> the relevant one.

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
   the checker when `MUTATO_ONLY` doesn't match the output (`RewriteCore.fs:584`), so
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

## 4. The reversal: pricing the loop instead of the one-shot

Every measurement in §1 is *one process, cold, one check*. The F# front-end does not run one
check — it runs a **loop**: collect, splice, probe, drop, re-splice, probe again. E37 gained
a `warm` mode to price that loop: one `FSharpChecker`, mutant sources produced by the
**production** `RewriteCore.Run` (so the re-checked text is byte-identical to what
`fsc-mutato` hands the real compiler), then re-check. Raw output:
[`experiments/E37_FscCheckCost/results-warm.tsv`](../experiments/E37_FscCheckCost/results-warm.tsv).

| | Giraffe (22 files, 4.5K lines, 244 mutants) | Fantomas.Core (20 files, 15K lines, 839 mutants) |
|---|---:|---:|
| p0 — cold check + `GetAllUsesOfAllSymbols` | 3,215ms | 3,678ms |
| splice — the untyped parse+collect **we already pay** | **1,970ms** | **7,720ms** |
| p1 — check the mutated project, warm | 1,762ms | 2,335ms |
| p1b — same options, files untouched | **2ms** | **1ms** |
| **real `fsc` on the same mutated argv** | **1,389 / 1,357ms** | **2,326 / 2,238ms** |
| p2 — one mutant file re-spliced (late in order) | 85ms | 45ms |
| p2 — one mutant file re-spliced (first in order) | 574ms | 889ms |
| p2 — **every** mutant file re-spliced (today's behaviour) | 580ms | 1,081ms |

### What this overturns

1. **The denominator was wrong.** §1's "7–11× parse-only" compares against a bare
   `ParseFile` loop — 319ms on Giraffe, 424ms on Fantomas.Core. The collection phase
   `RewriteCore` actually runs costs **1,970ms** and **7,720ms**. Against the real
   incumbent, a typed check is **1.6×** (Giraffe) and **0.48×** (Fantomas.Core) — on the
   larger target the full type-check is **less than half** the price of the untyped collect
   it would sit beside. (That collect being 6–18× a bare parse is its own unexamined perf
   finding.)

2. **The baseline was never zero.** `RewriteCore.fs:812` spends a minimum of **one whole
   out-of-process `fsc` compile** per instrumentation, unconditionally. §2 compared a 3.4s
   check against "one extra probe compile, ≈1.85s" as though the first probe were free.

3. **After pass 1, an in-process re-check beats the probe compile it replaces.** Pass 1 is a
   wash (FCS 27% slower on Giraffe, dead even on Fantomas.Core) because the mutated sources
   are a *different project* and inherit little from p0. Every pass after that is **2.2–2.4×**
   cheaper re-splicing every file, and **16–52×** cheaper re-splicing one. An untouched
   re-check costs 1–2ms, so cache identity holds exactly.

4. **FCS blames where `fsc` blames — 41 of 41 errors, identical file, line, column and
   error code**, across both targets. The blame loop at `RewriteCore.fs:880` keys on exactly
   that tuple, so it can read diagnostics in-process, which is what `Backstop.cs` already
   does off a `CSharpCompilation` on the C# side.

5. **But FCS is not a substitute for the final compile.** `fsc` reported **10 `FS0240`s that
   FCS did not** — see §4.1. A typed backstop must *front-run* the real probe, never replace
   it. The "never brick the user's build" invariant is unchanged.

### 4.1 The defect the parity diff found

`fsc` pairs a signature file with its implementation by **directory + basename**.
`RewriteCore` relocates only `.fs` into `obj/…/mutants` (`isSourceArg a && a.EndsWith ".fs"`)
and leaves `.fsi` at its original path. Isolated three ways:

| argv | result |
|---|---|
| baseline, original paths | exit 0, no `FS0240` |
| one `.fs` relocated **verbatim**, `.fsi` left in place | exit 1, `FS0240` |
| **both** `.fs` and `.fsi` relocated together | exit 0, no `FS0240` |

The errors land in files that hold no mutants, so the backstop takes the unattributable
path: **`BAIL to pass-through — error outside mutated files`**, i.e. zero mutants, silently,
on any F# project that uses signature files. Confirmed live by building Fantomas.Core
through `fsc-mutato`. Tracked as [#210](https://github.com/StuDevLabs/mutato/issues/210);
it is a plain bug, independent of the typed question, and it is also the second of §5's
named reopening conditions arriving in the wild.

---

## 5. Decision (2026-08-04): build it — then ship it OFF

> **Final status, same day: the tier is built, and it is OPT-IN (`MUTATO_FSHARP_TYPES=1`),
> off by default.** §5 below is the reasoning that got it built; §5.3 is the corpus
> measurement that decided it should not run. Both are kept, because the argument in §5 is
> still the right argument — it just lost to the numbers.

### 5.0 What §5 got right and wrong

Right: the original M4 measurement priced the wrong thing, the collect phase was the real
cost, and the `.fsi` defect was real. Wrong: the premise that precision would pay. It did
not — see §5.3.

**The typed tier ships.** One `FSharpChecker` in `fsc-mutato` serves both the candidate
collector and — front-running the real `fsc` probe — the blame loop, which is the
architecture the C# front-end has had since day one (`RewriteCore.cs:91` for the semantic
model, `Backstop.cs:59,91` for in-process diagnostics off the same compilation).

Honest accounting, per instrumentation, assuming today's two probe passes and that the
collector reuses the checker's parse trees rather than running its own:

| | today | typed + in-process front-run | delta |
|---|---:|---:|---:|
| Giraffe | ≈4.7s | ≈7.2s | **+2.4s** on a 23.8s run |
| Fantomas.Core | ≈12.4s | ≈14.4s | **+2.0s** |

It is still additive — roughly **half** what §1 implied, and about **+1s** if precise
emission cuts the loop from two passes to one. What tipped it:

- **The price buys precision, not just the four gated rows.** §2's "a guarantee already in
  hand" was measured on three composition swaps in one file. One day later, tranche-1's
  String row gave the first real drop-rate reading — 276 collected, **58 dropped (21%),
  across four whole-file reverts** — and 45 of those came from a *syntactic
  mis-collection* of `=` in named-argument position ([#208](https://github.com/StuDevLabs/mutato/issues/208)),
  8 from `isStringish` not knowing a variable's type, which is a typed question with no
  syntactic answer. #209 screens the instance; types remove the class.
- **On F# the unit of failure is the whole file.** A bad candidate costs every mutant beside
  it, so the value of not emitting one scales with file size, not with the operator.
- **Two front-ends with different capability tiers fork the roadmap permanently.** Every
  future F# operator otherwise has to be re-litigated as "can this be done syntactically?"

### 5.1 M6a as landed (2026-08-04), measured on Giraffe

The typed pass runs before collection and feeds `isStringish`, the first consumer. Same
build, tier on vs off (`MUTATO_FSHARP_TYPES=1`):

| | typed | untyped |
|---|---:|---:|
| typecheck phase | **3,117ms** (8,134 symbol uses, 20 files indexed) | — |
| parse + collect | 2,096ms | 2,404ms |
| backstop (2 probe passes) | 3,254ms | 3,278ms |
| candidates **collected** | **268** | 276 |
| candidates **dropped** | **50** | 58 |
| mutants **kept** | **218** | **218** |

The kept corpus is **identical** — same file, line, column and symbol on all 218. The tier
is a strict refinement: the 8 candidates it removes are exactly the 8 the backstop was
already rejecting with `The type 'string' does not support the operator '-'`, i.e. `+` on
string-typed *variables*, which no syntactic screen can see. They now cost nothing instead
of costing a probe diagnostic and risking their files.

Net **+3.1s** on Giraffe's instrumentation, above the +2.4s projected above: the projection
assumed the collector could reuse the checker's parse trees, and `FSharpCheckProjectResults`
exposes no per-file parse tree, so the `ParseFile` loop stays. It is ~320ms of the 2,096ms
collect, so the gap is mostly elsewhere and worth a second look.

### 5.2 The optimisation sweep (same day) — and the tier stops being additive

Raw numbers in `results-warm.tsv`. Two questions: which FCS incremental knobs help, and
where the collect phase actually goes.

**The collect phase was never about types.** `collectExprsAndBindings` called
`FSharpType.IsUnion/IsRecord/IsTuple` *and* `FSharpValue.GetUnionFields` on every node —
a full reflection lookup per node. Per-`Type` cached, **per-tag lazy** precomputed readers:

| collect | before | after | |
|---|---:|---:|---:|
| Giraffe | 2,096ms | **475ms** | 4.4× |
| Fantomas.Core | 7,720ms | **684ms** | **11.3×** |

Catalogs byte-identical (218, 796). **The obvious version is slower**: precomputing every
case reader per case type is O(cases²), because a union case arrives as its own nested
subtype and `GetUnionCases` still returns the whole union — `SynExpr` has ~70 cases, and
that took Giraffe's collect from 2.1s to **5.8s**. Build per-tag, on demand.

Which changes the trade entirely:

| instrumentation | untyped, pre-optimisation | typed + fixed walk |
|---|---:|---:|
| Giraffe | 5.4s | **6.9s** (+1.5s) |
| Fantomas.Core | 13.3s | **10.0s** — *faster than before the tier existed* |

**The knobs.** `parallelReferenceResolution`: no measurable effect.
`useTransparentCompiler` on legacy `FSharpProjectOptions`: **throws**
(`ArgumentException: The input array was empty`, `TransparentCompiler.fs:1275`) — it accepts
only `FSharpProjectSnapshot`. And the Transparent Compiler is **not** a cold-start win; p0 is
within noise of base. It is the enabler for everything *after* p0.

**In-memory mutated content (§5's "unmeasured upside") — two silent no-ops before it works.**
`DocumentSource.Custom` is consulted once when the incremental builder first loads a file and
never again, since staleness comes from the file system: p1 returned the *pristine* project's
diagnostics in **1ms**. `FSharpFileSnapshot`'s explicit `Version` is then ignored by the
legacy checker, which converts the snapshot back to options and reads disk: also 0ms, also
pristine. **Snapshot + Transparent Compiler is the only working shape** — proved by p1
reporting 24 errors on Giraffe and 7 on Fantomas.Core, matching the relocated runs.

| | snapshot + TC | today's `fsc` probe |
|---|---:|---:|
| Giraffe p1 / p2-one / p2-all | 1,388 / 693 / 570ms | 1,389ms per pass |
| Fantomas.Core p1 / p2-one / p2-all | 1,321 / **52** / 1,125ms | 2,326ms per pass |

That is the M6d mechanism, and it removes relocation — the cause of §4.1.

Also: `GetAllUsesOfAllSymbols()` on an already-checked snapshot costs **6–14ms**. §1.4's
"+0.1–1.0s" was two *cold* checks, not the price of the symbol table.

**Running total: five silent-no-op mechanisms in this area** — the lean checker, type
abbreviations, relative `FileName`, `DocumentSource`, and snapshot-on-the-legacy-checker.
Each returns a plausible answer, fast. Make the harness prove the path was taken.
(A **sixth** landed later, and it is the abbreviation trap's second act: stripping via
`TypeDefinition.AbbreviatedType` loses the instantiation — see §5.5.)

Two things this does **not** yet buy, both queued: the probe loop still runs **two** passes
(every remaining Giraffe drop is the named-argument `=` defect, #208/#209 — once that lands
the loop should converge in one, recovering ~1.4s), and the blame loop still spends a real
`fsc` probe per pass rather than front-running it in-process (M6d). Both landed and neither
paid the way this paragraph assumed: the second pass survived #209 and was closed by M6d
instead, which then cost more than the pass it removed — §5.6.

**The trap that cost the most to find:** `string` and `char` reach FCS as F# type
*abbreviations* (`Microsoft.FSharp.Core.string`), and an abbreviation has no CLR name —
`TryFullName` returns `None`, so matching `Some "System.String"` indexes **nothing** and
reads exactly like a project with no strings in it. Strip abbreviations first. Its sibling:
FCS reports `FileName` as it appeared in argv, which MSBuild writes *relative* to the
project directory, so an index keyed on those and read by full path silently misses every
lookup. Both failure modes are silent no-ops, in the same family as the lean-checker trap
(§1.5) — a typed tier's mistakes do not announce themselves.

### 5.3 The corpus measurement that turned it off

| | collected | dropped | **kept** | probe passes |
|---|---:|---:|---:|---:|
| Giraffe, untyped | 276 | 58 | **218** | 2 |
| Giraffe, typed | 268 | 50 | **218** | 2 |
| Fantomas.Core, untyped | 1061 | 265 | **796** | 2 |
| Fantomas.Core, typed | **1061** | **265** | **796** | **2** |

**Across the corpus the tier changed no output and no pass count.** On Fantomas.Core it
removed zero candidates for 3.6s. On Giraffe it removed 8 the backstop was already
rejecting correctly.

Fantomas.FCS was the one target whose backstop loop ever failed — ten passes, 37.9s, zero
mutants — and it looked like the case for types. It was not: 149 of its 167 `FS0001`s are
the **named-argument defect** (#208), reporting as a type mismatch rather than `FS0039`
because the argument's type is known there. With #209 applied it yields **4,771 / 5,205
mutants in two passes**. A typed operator screen would have prevented **13 of 5,205
candidates (0.25%)** for a 9.4s check.

What kept the tier out is not the price but the principle at the top of `RewriteCore.fs`:
**the judge IS the emitter — no FCS version-skew verdicts.** A mis-parse costs one
unmutated file; a wrong *typed* verdict from a pinned FCS about code a different `fsc` will
compile is silent and unbounded. Backstop mistakes are detectable; typed-tier mistakes are
not, as §5.2's five silent no-ops show.

It stays in the tree, opt-in, for the one row with no syntactic proxy — the string-concat
operand swap (roadmap row 7), which must know an operand is string-typed in order to
*emit*. Delete it if that row is dispositioned away.

### 5.4 Re-measured 2026-08-06: the tier now changes output, and M6c does not

Two readings from §5.3 have expired, and they move in opposite directions.

**The tier is no longer output-neutral.** §5.3's headline — "across the corpus the tier
changed no output" — was true when `isStringish` only ever *screened*. Tranche 1 gave it a
consumer that **emits**: row 7's string-concat operand swap. Re-measured on Giraffe at
`HEAD` (13b71ac):

| | collected | dropped | **kept** | typecheck |
|---|---:|---:|---:|---:|
| Giraffe, untyped | 576 | 27 | **549** | — |
| Giraffe, typed | 576 | **18** | **558** | 3,175 ms |

Nine `+`-on-string-*variable* sites that used to be an Arithmetic candidate the backstop
dropped are now a StringConcat mutant instead. **Nine mutants and nine fewer drops, for
+2.9 s** (3.2 s typecheck, less the 0.25 s the collect phase gives back). That is the tier's
real price and its real yield today, and it is a better trade than §5.3 recorded — but note
what the yield is *made of*: it is one row that cannot be spelled without types, not a
general refinement.

**M6c's headline consumer is worth one mutant.** Row 13's exact same-type test
(`sameTypeByIndex`) ships here and takes Giraffe 558 → **559**. The ticket that reopened M6
priced it at ~150. The full tally, and the blind-emission ceiling that bounds it at 17
against the shipped 15, is in
[`ROADMAP-MUTATORS-FSHARP.md` § M6c](ROADMAP-MUTATORS-FSHARP.md#m6c-what-the-exact-same-type-test-is-actually-worth).
The short version: **an adjacent argument pair is usually two different types, and declining
those is the screen being right, not the screen being weak** — of the pairs the index
resolves on both sides, same-typed to differently-typed runs 1 : 30.

**Where M6c's value actually is.** Removing the syntactic pinned-result-type guard outright
takes Giraffe 559 → **578** (Composition 17 → 39, its whole screened population) at the cost
of one whole-file revert. So the guard over-screens by ~24 mutants, and the **exact
pinned-result-type test** — §3's "the guard becomes exact rather than a syntactic
approximation", listed below under what survives — is the one M6c consumer with a measured
case. Row 13's identifier half is closed; the guard is open.

### 5.5 The exact pinned guard ([#239](https://github.com/StuDevLabs/mutato/issues/239)) — and the sixth silent no-op

§5.4 left the guard as M6c's one open consumer, worth ~+24. It is built, and it costs a
one-line predicate — but only after fixing a defect that had been blinding the whole index to
most idiomatic F#.

**The sixth silent no-op, and the only one where FCS has a correct sibling to the wrong
property.** `stripAbbreviations` walked `t.TypeDefinition.AbbreviatedType`. That property is
the *declaration's* right-hand side, so it carries the declaration's own generic
**parameters** rather than this use's arguments: `HttpContext option` strips to `Option<'T>`,
`canonicalType` declines `'T`, and **every type with a generic abbreviation anywhere inside it
falls out of the index**. On Giraffe that is `HttpHandler` — `HttpFunc -> HttpFunc`, and
`HttpFuncResult` is `Task<HttpContext option>` — so the entire middleware corpus indexed as
unresolved while a bare `string` still resolved and made the tier look like it was working:
`HttpStatusCodeHandlers.fs` held **6** type entries for a 105-line file, four of them
`string` parameters. The fix is the compiler's own `FSharpType.StripAbbreviations()`, which
substitutes. Alone it changes **no output** (Giraffe typed: 555 kept either side) — it is a
precondition, not a yield, which is exactly why nothing had ever caught it.

**The guard, exact.** The escape the syntactic guard exists to prevent is a swap moving the
site's type and with it an unannotated binding's inferred signature. Asked exactly, that is a
question about the **operator**, not the operands: if the operator's two operand positions are
the same *concrete* type, the application's type is fixed whichever operand goes where, and
nothing can move. `TypeIndex.SwapSafeOps` records that per use.

Asking the operator rather than the operands is what makes it answerable at all —
`setStatusCode 200 >=> x` has an *application* on its left, and an application is not a symbol
use, which is the same boundary `sameTypeByIndex` documents. Giraffe's `>=>` is
`HttpHandler -> HttpHandler -> HttpHandler` and admits; `>>` is generic at every use
(`FSharpSymbolUse` carries no instantiation) and stays declined, which is the fail-closed
direction — a `>>` whose operands happen to share a type costs one mutant, never a file.

| Giraffe | collected | dropped | **kept** | Composition |
|---|---:|---:|---:|---:|
| untyped (the default) | 572 | 27 | **545** | 17 |
| typed, syntactic guard | 573 | 18 | **555** | 17 |
| typed, exact guard | 595 | **18** | **577** | **39** |

**+22, zero whole-file reverts, and the drop count does not move** — the 18 are the same 18.
All 22 are `HttpStatusCodeHandlers.fs`'s `let ok x = setStatusCode 200 >=> x` family;
`Middleware.fs`'s `let func = Some >> Task.FromResult` — the one site of the 23 whose emission
costs a file — is still screened. That is #211's guard-off measurement (17 → 39) reproduced
*without* its revert.

**Row 11's `Seq` half lands with it, and admits nothing on Giraffe — because the screen is
right.** `Seq.filter p` is `seq<'a> -> seq<'a>` like its `List`/`Array` siblings, but the pipe
SOURCE need not be a `seq`: F# coerces into the call, so the stage-less arm keeps the source's
own type and the two arms of a whole-span row come out different. `TypeIndex.Sequences`
answers *is the source already a `seq`?* Giraffe's four `Seq` stages: two are
`data |> Seq.filter …` where `data: IDictionary<string, StringValues>` — **removal really
would be a type change** — and two have an application on the left, declined for want of a
per-expression type. Fixtured in both directions instead (`TypedGuardTests`).

### 5.6 M6d ([#240](https://github.com/StuDevLabs/mutato/issues/240)) — the blame front-run ships, and it is a wall LOSS on both corpus targets

The mechanism is exactly what §5.2 priced: a second `FSharpChecker` built with
`useTransparentCompiler = true`, a `FSharpProjectSnapshot` whose mutated files are served by
`FSharpFileSnapshot.CreateFromString` **at their original paths**, and a blame loop that drops
attributable arms in-process before any `fsc` probe is spent. One real probe survives as the
final gate — FCS is not a substitute for the compiler that will build the project (§4.1:
`fsc` reports `FS0240`s FCS does not).

It works, and the output is byte-identical. `--baseline-only`, one tree, catalogs compared
with `cmp`:

| | kept / collected | probe passes | in-process | backstop phase | **Δ wall** |
|---|---:|---:|---:|---:|---:|
| Giraffe, front-run | **545 / 572** | **1** | 3,518ms (2 checks, 27 arms) | 2,013ms | |
| Giraffe, off | **545 / 572** | 2 | — | 3,401ms | **+2.1s** |
| Fantomas.Core, front-run | **873 / 2,076** | 2 | 2,932ms (1 check, handover) | 6,099ms | |
| Fantomas.Core, off | **873 / 2,076** | 2 | — | 5,983ms | **+3.0s** |

**Every drop Giraffe's probe loop used to make is now made in-process, and the loop converges
in one pass — and it still costs 2.1s more than it saved.** A cold whole-project check inside
the wrapper process is ~2.9s against a `fsc` probe's ~1.7s, so on a target that converges in
two passes there is no arrangement of the two that wins: probe-first, front-run-first or
one-check-then-probe all pay the cold check once and save at most one probe. §5.2's table
under-priced the check because it was measured in a process that had already run one.

Fantomas.Core pays and gets nothing at all, by design: its first error is unattributable
(`ASTTransformer.fs`, `FS0193` blamed on a consumer), the front-run is **all-or-nothing**, so
it discards the 4 drops it had made and hands the untouched candidate set to today's probe
loop. That is the version-skew answer as well as the caution: §2's forward-skew experiment
produces diagnostics rather than a throw, everywhere at once, and everywhere-at-once is
precisely what lands in the handover branch — so a skewed pin degrades to today's behaviour
rather than to a quietly smaller corpus. The front-run only ever *removes* arms and the
emitted set still faces the real `fsc`, so it can never ship a wrong mutant; its whole hazard
is the bounded one of losing a right one.

**So the yield of this ticket, measured on its own, is negative — and that is the finding.**
(§5.7 decomposes the cold check and moves the typed-tier arrangement to break-even; §5.8
retires the confirmation pass and flips typed-on Giraffe to a win.)
Its consumer is [#237](https://github.com/StuDevLabs/mutato/issues/237), the backstop bisect,
where a narrowing pass costs 52–1,125ms in-process against 2,326ms per probe. Fantomas.Core's
handover diagnostic *is* that bisect's input. This is the map's own machinery law arriving a
second time (M3 measured at zero yield): sequence machinery ahead of the thing that needs it,
and state the price rather than the projection. It ships on by default so #237 is budgeted
against a live mechanism instead of a table, with `MUTATO_FSHARP_NO_FRONTRUN=1` as the A/B and
the escape. **If #237 is abandoned, this comes out with it** — 2–3s per instrumentation buys
nothing on its own.

### 5.7 The shared checker (2026-08-09) — the cold check decomposed, and the tier pays the warm-up once

§5.6 priced the cold check at ~2.9s and stopped there. Decomposed, almost none of it is
checking:

| the same whole-project check, one process | ms |
|---|---:|
| pass 1, cold process | 2,672 |
| fresh checker, same process, after one check | 846 |
| same checker, unchanged snapshot | 1 |

So ~1.8s of the first check is **one-time process warm-up** — JIT of the type-checker plus
first reference import — and the wrapper is born cold every instrumentation because MSBuild
spawns it per compile. The probe never pays this: the SDK's fsc runs a 45.8MB **ReadyToRun**
FSharp.Compiler.Service, where the wrapper's NuGet FCS is IL-only. Proof by inversion: the
identical probe compile under `DOTNET_ReadyToRun=0` goes 1.7s → 3.2s. And the obvious fix
fails: `PublishReadyToRun=true` on the wrapper recovers only ~0.3s, because the
type-checker is heavily generic over value types and crossgen cannot precompile those
instantiations — they JIT regardless (and R2R code is *slower* than tier-1 JIT on the warm
passes).

What does work is paying the warm-up once. The typed tier and the front-run now share ONE
TransparentCompiler checker and one project identity — same file list (runtime header
included in the pristine snapshot), same options, same load time — so the tier's check of
the pristine sources leaves the front-run's first check of the mutated text incremental.
The tier's check moved off the legacy incremental builder to do it, and that alone is
20–25% cheaper (Giraffe 3,332 → ~2,550ms; Fantomas.Core 4,459 → ~3,330ms), so a typed run
is faster after the swap whatever the front-run does. Catalogs byte-identical in all four
arrangements on both targets.

| tier ON, `--baseline-only` | front-run | typecheck | in-process | backstop | Δ wall (fron) |
|---|---:|---:|---:|---:|---:|
| Giraffe, before | 2,221ms | 3,332ms | 2 checks | 2,299ms | +0.33s |
| Giraffe, after | **1,617–1,863ms** | **~2,550ms** | 2 checks | ~2,300ms | **+0.1–0.4s** |
| Fantomas.Core, before | 2,206ms | 4,459ms | handover | 6,470ms | — |
| Fantomas.Core, after | 2,296–2,429ms | **~3,330ms** | handover | ~6,400ms | +2.2s |

What sharing cannot shrink is the re-check itself: a mutated snapshot touches MOST files
(20 of 24 on Giraffe, 16 of 27 on Fantomas.Core, the earliest early in compile order), and
F# checks in dependency order, so "incremental" still re-checks nearly the whole project.
Fantomas.Core's residual +2.2s is that plus all-or-nothing: its handover discards the check
it paid for. Untyped (the default) nothing changes — the front-run is still §5.6's cold
+2.1s, and the escape hatches are unchanged. The arithmetic bound also stands: a ≤2-pass
target's maximum saving is one probe, so the front-run cannot be *profitable* there — the
profit still arrives with #237's many-pass bisect, whose warm re-checks this arrangement
prices at 1–1,200ms each.

### 5.8 The confirmation pass retired (2026-08-09) — the probe is the confirmation, and Giraffe flips to a win

§5.7 left the front-run at break-even on Giraffe, and its remaining cost was visible in the
pass split: after the first check dropped every attributable arm, a second in-process check
(800–1,100ms) ran only to confirm 0 errors remained — immediately before the final `fsc`
probe, which is the confirmation anyway. So the converge-until-clean loop is retired: the
front-run is now **one check** — attribute, drop, re-splice, probe. An error layer UNMASKED
by the drops surfaces at the probe and is handled by the probe loop at exactly the price it
would have cost with no front-run at all; the all-or-nothing handover and the
unattributable-error discipline are untouched, and on the handover path (Fantomas.Core)
nothing changes because no confirmation ever ran there.

| tier ON, `--baseline-only` | front-run | probe passes | Δ wall (fron vs froff) |
|---|---:|---:|---:|
| Giraffe, §5.7 | 1,617–1,863ms (2 checks) | 1 | +0.1–0.4s |
| Giraffe, now | **1,018–1,170ms (1 check)** | 1 | **−0.3 to −0.6s** |
| Fantomas.Core, now | ~2,550ms (1 check, handover) | 2 | +2.2s |

Catalogs byte-identical in every arrangement on both targets, including untyped. Untyped
(the default) the single cold check takes Giraffe's loss from +2.1s to **+1.5s** — still a
loss, §5.6's structural bound in miniature: a cold check (~2.7s) cannot beat the ~1.7s
probe it removes, and only the tier's warm-up sharing (§5.7) gets the check under that bar.
So the honest ledger today: **typed on + attributable errors = win; typed on + handover =
+2.2s; untyped = +1.5s**; and the #237 bisect still prices its passes at the warm re-check
rate either way.

### 5.9 The confirmation pass un-retired (2026-08-09, [#237](https://github.com/StuDevLabs/mutato/issues/237)) — and §5.8 was the most expensive 800ms this front-end ever saved

§5.8 retired the front-run's second check on the argument that the `fsc` probe is the
confirmation anyway. The argument holds for what that check *found* and misses what the
loop it removed was *for*. Restoring convergence — attribute every arm the check can pin,
re-splice, re-check — is worth **+1,190 mutants on Fantomas.Core**, and it is not a bisect,
a type test or a new operator. It is one line of control flow.

The mechanism is diagnostic ORDER. #240's loop walked one check's diagnostics and set
`handover` on the first one it could not pin on a live arm; every later diagnostic in that
same list was then skipped by an `if handover = ""` guard, and the all-or-nothing rollback
threw away the drops already made. Fantomas.Core's handover diagnostic —
`ASTTransformer.fs(679,174)`, an `FS0193` no span covers — is a **consequence** of arms
twelve diagnostics further down that list. Drop those and re-check and it is not there.

| Fantomas.Core, `--baseline-only`, same tree | collected | dropped | kept | whole-file reverts | probe passes | instrumented |
|---|---:|---:|---:|---:|---:|---:|
| one check (§5.8) | 2,076 | 1,203 | 873 | 3 | 2 | 32.7s |
| converged (#237) | 2,076 | **13** | **2,063** | **0** | 1 | **29.8s** |

Two readings the table carries:

- **The wall goes DOWN, not up.** The second in-process check costs ~1s; the backstop
  phase goes 6.4s → 4.8s because a run that no longer reverts also no longer spends the
  probe passes that followed each revert. §5.8's ledger — *typed on + handover = +2.2s* —
  was pricing a handover that no longer happens on this target.
- **97% of the "unattributable" population never was.** #204 priced this path at 1,195
  collateral drops against 8 attributable arm drops (99.3% collateral) and #237's own
  ticket quoted the live handover as *"40 errors, of which only 4 were attributable"*. Both
  are statements about ONE check. Twelve arms attribute across two, and the other 28 errors
  are their shadows.

The bisect #237 was written to build fires on **neither** Fantomas.Core diagnostic, because
after convergence there is no unattributable residual left. It fires on Giraffe with row 13
emitting blind, where a real culprit at `EndpointRouting.fs(293,24)` sits under no span:

| Giraffe, row 13 blind, `--baseline-only` | collected | dropped | kept | probe passes | reverts |
|---|---:|---:|---:|---:|---:|
| bisect off (= [#211](https://github.com/StuDevLabs/mutato/issues/211)'s reading) | 707 | 239 | 468 | 4 | 2 whole files |
| bisect on | 707 | 163 | **544** | **1** | **0** |

**+76 mutants and three probe passes**, for one narrowing of 10 passes / 1,057ms — ~105ms
per pass, which is the warm re-check rate §5.6 predicted rather than the 2.4s cold-check
rate, because a file-scoped bisect varies ONE file's text and the rest of the snapshot is
constant across passes. That is what makes the mechanism affordable: §5.8's structural
bound (*break-even needs ≥ 2 saved passes*) is cleared by a narrowing that saves three.

### 5.10 The third target ([#285](https://github.com/StuDevLabs/mutato/issues/285)) — a check that never returns, and a bound that cannot convict

§5.6–5.9's price table is built on Giraffe and Fantomas.Core. FSharp.Stats (30,202 lines,
111 files, **7,999 candidates**) is the third, and it did not appear in it because on
2026-08-09 it did not finish: **2h19m in the in-process check** on the default engine, then
**9h58m in one `fsc` probe** under `NO_FRONTRUN=1`, both with no output at all.

**It is one file, not the library.** Scoped with `--files`, the spliced project checks and
compiles at ordinary cost — the whole of it, in every combination, except
`Fitting/NonLinearRegression.fs`:

| spliced scope | files with mutants | front-run | backstop | wall |
|---|---:|---:|---:|---:|
| `Ops.fs` | 1 | 7.0s (1 check) | 8.9s | 25s |
| compile-list 1–24 | 23 | 16.0s | 11.0s | 39s |
| compile-list 1–56 | 54 | 19.1s | 12.8s | 47s |
| compile-list 84–90 | 7 | 8.6s | 9.6s | 28s |
| **everything except `Fitting/NonLinearRegression.fs`** | **99** | **52.1s** (11 checks, 1 bisect) | **15.5s** | **87s** |
| `Fitting/NonLinearRegression.fs` **alone** | 1 | *never returns* | — | killed at 180s |
| everything | 100 | *never returns* | — | killed at 600s |

So a **whole-project check of this library is ~4.7s** (52.1s over 11 checks) and its probe
compile is **15.5s** — 3× and 9× Fantomas.Core's, exactly the ordinary scaling of a target
2× its size. The ratio the ticket was written about is not the library's, it is one file's:
**≥ 1,600× and unbounded**, against healthy checks of the same project that span **4.7–9.1s**,
a factor of two. Nothing in between has ever been observed.

**And the file is not what the mechanism story predicted.** `NonLinearRegression.fs` declares
**zero `let inline` and zero `^T`** — it *opens* `FsMath`, whose operators carry the trait
constraints, and the Sel-chain then hands the solver N+1 copies of a constraint set the file
never declared. `let inline` in the file under the schema is therefore the wrong screen (and
`docs/FSHARP-CORPUS.md` §3's entry screen is corrected accordingly): FsToolkit declares 390
of them in 10,455 lines and instruments in seconds, FSharp.Stats declares 227 and 110 of its
111 files splice at the rates above.

#### The bound, and why it is a watchdog rather than a budget

Two gates had none: `checkLive` (`ParseAndCheckProject`, in-process) and the `fsc` probe.
Both are bounded now — **120s** and **15 min** respectively, `MUTATO_FSHARP_CHECK_BOUND_MS`
and `MUTATO_FSHARP_PROBE_BOUND_MS`, `0` on either restoring the unbounded gate. Neither can
convict an arm: an expired check stands the front-run down to the probe with every in-process
drop discarded (the handover this loop already had), and an expired probe **bails the run to
pass-through**. So no value of either bound changes which mutants exist on any machine, which
is how they clear [#241](https://github.com/StuDevLabs/mutato/issues/241)'s standing
objection — *a budget makes the mutant set a function of machine speed* — while the three
orders of magnitude between the healthy band and the pathological one mean no value between
30s and an hour would decide anything differently anyway.

The worst a check bound can cost, then, is **wall**: a machine slow enough to push a healthy
check past 120s loses the front-run's early answer and pays the probe passes it was there to
save — the pre-#240 engine, with the same catalog out the other end.
`CheckBoundTests.A_check_that_will_not_answer_stands_the_front_run_down_and_costs_no_mutant`
asserts that equality directly rather than leaving it as an argument.

**The stand-down is not a choice, it is the measurement.** The obvious move on a timed-out
check is to narrow it — a bisect needs one non-answering check per level and would have found
the file in ~7. It cannot be done in this process: **FCS's cancellation stops the caller, not
the work.** Two minutes after the token fired, `dotnet-stack` still showed one thread 98.9%
busy inside `ConstraintSolver.AddMemberConstraint` → `ListModule.Exists` — the same frame the
hang itself sits in. Run as a bisect over one file's 1,476 arms with a 20s bound, the phase
accumulated **five such threads and 3.2 GB** and had not converged at 20 minutes, because the
abandoned solvers slow the healthy checks the bound is judged against. An in-process check is
**bounded but not abandonable**: it may be bounded once, and then it must be left alone.

The probe's bound is a different kind of promise, and that asymmetry is the whole design: an
out-of-process compile is **killable**, so its bound really does reclaim the work.

**What FSharp.Stats does today**: front-run stands down at 120s, probe killed at its bound,
run bails to pass-through in **1,069s (17m49s), exit code 1** — naming the phase, the elapsed
time and the switch, and then *"7,999 candidate(s) across 100 file(s) were collected and none
survived; the target built UNMUTATED, so there is nothing to score"* ([#238](https://github.com/StuDevLabs/mutato/issues/238)'s
record doing its job). Against 12h07m of silence. Recovering its other 82% (6,494 mutants at
87s, the row above) is [#287](https://github.com/StuDevLabs/mutato/issues/287), and it needs a
mechanism this section rules out on the cheap side: any narrowing that resolves it has to be
killable, which means out-of-process, which means `fsc`-probe-priced at 15.5s a pass.

> **Measuring this at all has a trap in it.** `dotnet build src/Mutato.FscWrapper` does not
> refresh the copy of `fsc-mutato.dll` the CLI hands to `DotnetFscCompilerPath`, so an A/B run
> through the CLI after a wrapper-only build compares the OLD engine with itself — and comes
> back identical, which reads exactly like the result you were hoping for. It cost this section
> one whole round of corpus measurements. Build the solution, or hash the two dlls.

### 5.11 The third target ships ([#287](https://github.com/StuDevLabs/mutato/issues/287), 2026-08-22) — a non-answer is a measurement, and it narrows

§5.10 bounded both gates and bailed when the probe's bound fired, on the reading that *"a
compile that will not finish is not a diagnostic, so there is nothing to blame and nothing to
narrow"*. **The first half stands; the second was wrong.** There is nothing to *blame* — no
arm is named and none can be — but a non-answer is still a measurement, and it is the one
measurement this engine can safely repeat: an out-of-process compile is killable, so its bound
really does reclaim the work. So the probe's expiry now **narrows to files** instead of
bailing, and FSharp.Stats instruments at default settings.

| | #285 engine | #287 engine |
|---|---:|---:|
| wall | 1,069 s (17 m 49 s) | **506 s (8 m 26 s)** |
| exit | 1, bail to pass-through | **0** |
| mutants shipped | **0** | **6,493 across 99 files** |

6,493 is one mutant off §5.10's hand-scoped `--files` reading of the same 99 files (6,494),
which is the point: the engine now finds unaided what a human found by halving a file list.

#### It is not the arm count, it is the NESTING — and the quantity is bytes

§5.10 priced the blow-up as *"an N-replacement site hands the solver N+1 copies of the
constraint set"*. Measured, the guilty file has **1,442 sites and 1,423 of them carry exactly
one arm**, so that story prices it at 2×. It renders at **88×**: 74 KB of source becomes
**6.5 MB**. The mechanism is **containment** — the Sel-chain copies a site's whole slice per
arm, so a site nested *d* deep appears 2^*d* times, and this file nests **12 deep**:

| enclosing sites | 0 | 1 | 2 | 3 | 4 | 5 | 6 | 7 | 8 | 9 | 10 | 11 | 12 |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| sites | 295 | 176 | 197 | 218 | 190 | 127 | 93 | 62 | 40 | 24 | 12 | 7 | 1 |

Across the library the median file renders at **2.00×** and the whole of it at 7.8× — **2.5×
with this one file removed**. And the separator is **absolute bytes, not the ratio**:
`SpecialFunctions/Erf.fs` renders at **54.7×** and compiles perfectly well, because 54.7× of
5.4 KB is 293 KB. 6.5 MB has no neighbour within 22×.

That measurement is **the bisect's prior and nothing more**. A byte cap at collection time
would be cheaper and faster — and it would be a number deciding which mutants exist, which is
exactly [#241](https://github.com/StuDevLabs/mutato/issues/241)'s objection to budgets, with
Erf.fs standing there as the counter-example to any threshold anyone picks. Ordering the
files by rendered size costs depth if it is wrong and accuracy never (#204), and on this
target it was right on the **first pass**: the narrowing spent **2 passes**, not the ~14 a
blind bisect over 111 files would have.

#### The bound is derived, so it measures the machine rather than naming a number

Two new bounds, both relative to a **reference compile** — the same project with *nothing*
spliced, which is what the user's own build does:

| | value | why |
|---|---|---|
| reference compile | bounded by the switch's **default** (15 min), not by the switch | it is not a mutated compile, so the switch that bounds pathological mutated compiles is the wrong ceiling; an unmutated compile that cannot finish in 15 min is the user's build |
| probe pass, after a check has stood down | `max(60 s, 8 × reference)` — **109 s** here, from a 13.7 s reference | waiting out a 15-minute ceiling produces no information, and a project that has already refused a whole-project check is the one shape where the ceiling gets paid in full |
| narrowing pass | the same, **clamped to the probe bound** | `Bisect` is sound only on the premise that the whole set is bad, and the only evidence for that premise is the pass that just expired. A narrowing pass allowed to run LONGER could find the whole set clean — at which point the bisect's "the caller proved `keep @ [one]` broken" shortcut convicts a file nothing ever measured. The clamp keeps the premise true by construction. |

`MUTATO_FSHARP_NO_NARROW=1` restores the #285 bail; `MUTATO_FSHARP_NARROW_BOUND_MS` replaces
the derived per-pass bound (it can only tighten, for the reason above). Neither the reference
nor the derivation runs on a target whose gates answer, so the healthy corpus never reaches
this code.

#### The front-run runs TWICE, and the second run is worth 521 mutants

A front-run that stands down **discards every drop it made** — it has no standing to keep the
half of the answer it liked — so after the narrowing the backstop would be blaming the whole
project alone, and its floor is a whole-file revert. Measured, that is not a rounding error:

| | mutants | files | backstop whole-file reverts |
|---|---:|---:|---:|
| narrowing only | 5,972 | 93 | **6** |
| narrowing + front-run re-run | **6,493** | **99** | **0** |

So the check that could not answer with the fat file spliced is asked again once it is gone,
and it answers in **34.4 s — 11 checks, 1 bisect**, reproducing §5.10's own figure for this
scope because it is the same phase on the same artefact. This is
[#237](https://github.com/StuDevLabs/mutato/issues/237)'s lesson one target further on: the
**collateral** of a maximal move is worth more than the move saves.

It also bounds the one thing §5.10 warned about. `runFrontRun` is called **at most twice**, so
at most **two** abandoned FCS solvers exist at any point — against the five that a log₂-deep
in-process narrowing accumulated before it stopped converging. An in-process check is still
bounded-but-not-abandonable; what changed is that the narrowing that acts on the bound is
somewhere else entirely.

#### The healthy corpus never reaches any of it

Neither the reference compile nor the derivation nor the narrowing runs on a target whose
gates answer, so the code path is identical by construction — and, as in §5.10, the A/B is
what proves it rather than the argument. Same tree, same day, `--baseline-only`, `obj/mutato`
deleted between runs so the instrumentation cache cannot serve either side:

| | mutants | catalog | recovery sidecar | wall (#287 / base) |
|---|---:|---|---|---|
| Giraffe | 545 | `cmp`-clean | `cmp`-clean | 19 s / 16 s |
| Fantomas.Core | 2,104 | `cmp`-clean | `cmp`-clean | 52 s / 52 s |
| FsToolkit.ErrorHandling | 114 | `cmp`-clean | `cmp`-clean | 31 s / 29 s |
| FSharp.SystemTextJson | 677 | `cmp`-clean | `cmp`-clean | 19 s / 18 s |

No log on any of the four contains a `splice narrowing` or `probe bound derived` line.

#### What this leaves open

The guilty file's own 1,474 mutants are still lost, and the per-row histogram says how they
could come back: **84% of them are single binary-operator substitutions** (1,193 Arithmetic,
36 Comparison, 6 Logical, 5 Equality of 1,474). That is exactly the population **single-token
operator substitution** serves — `a + b` → `a +@$ b` with a per-site `inline` operator, which
emits no copy at all — so #287's option 5 is available on this file's shape rather than ruled
out by it. It stays unbuilt: it cannot serve `&&`/`||`, it needs proving on SRTP operands, and
it would change the spliced text of every target in the corpus to recover one file.

### What survives from the original measurement

Unchanged and still load-bearing:

- `ParseAndCheckProject` + `GetAllUsesOfAllSymbols()` is the shape to buy a check in;
  per-file `ParseAndCheckFileInProject` costs **22–45% more** for the same data.
- **A "lean" checker is a trap**: it saves ≤5% and makes `GetAllUsesOfAllSymbols()` return
  **0 uses, silently**. Do not construct one.
- The check is **whole-project and sequential**, so `--files`/`--since` scoping buys nothing;
  only the target project pays (`RewriteCore.fs:584`).
- 111–476MB committed per checker process, multiplied by MSBuild's parallelism.
- The **generalised-binding blame hole** (§3) is real whether or not there is a typed tier —
  with types the guard becomes exact rather than a syntactic approximation.

### ~~Unmeasured upside~~ — measured, and it was half right

> p1's poor cache reuse is an artifact of writing mutants to *new paths*. FCS supports
> in-memory source overrides at the original paths; if the mutated project can be checked
> without relocating sources, pass 1 becomes incremental too and the +2s goes close to zero.
> That is worth measuring before the loop is finalised — and it interacts with §4.1, since
> not relocating is also the other way to fix the `.fsi` pairing.

Right about the mechanism, wrong about where the cost was. Serving mutated text at the
original paths does work (§5.2), does keep signature files beside their implementations, and
does make every check *after* the first 2–36× cheaper. What it cannot make incremental is the
**first** check in the process, which is the one an instrumentation actually pays — §5.6
measures it at ~2.9s cold inside the wrapper, against the ~1.7s `fsc` probe it was meant to
replace. "The +2s goes close to zero" was a statement about pass 2 onward, read as one about
pass 1.
