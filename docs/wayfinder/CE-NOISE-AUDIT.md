# CE-noise audit — compile-error mutant rate & HOM-batch poisoning cost

Resolves [#96](https://github.com/slang25/mutato/issues/96) (research), child of the
mutant-emission-hygiene map [#95](https://github.com/slang25/mutato/issues/95).
Date: 2026-07-15.

> **Correction (from [#97](https://github.com/slang25/mutato/issues/97),
> `docs/wayfinder/PRE-EMISSION-GATING.md`):** the constant-slot CS0150 below is attributed
> to a `case` label, but #97 verified against the real csc build that the offender is the
> **`goto case <literal>`** form. The `case` label itself *is* guarded (`InConstantContext`
> covers `CaseSwitchLabelSyntax`); the hole is specifically `goto case`. The cascade,
> collateral, and cost findings are unaffected.

## Question

What fraction of the mutants mutato emits fail to compile and get reverted by the
backstop, and — under schemata/HOM batching — does **one** compile-error (CE) mutant
force the whole batch to recompile/repack (poisoning the batch)?

## TL;DR

- **mutato is not a syntax-only engine.** The peer figure the ticket cites (~70% CE on a
  trivial file) comes from engines that swap tokens blind to type. mutato's operator
  emission is **semantic-model-gated** where it matters, so the measured CE rate on a
  probe deliberately built from the classic non-compiling classes is **~8% by default**
  — and that 8% is *one* default-on operator bug, not a broad tax.
- **Three of the ticket's hypothesised CE classes are never emitted at all** (struct
  ctor→null, `is`→`is not`, `async` return-retype): mutato has no operator for them, so
  they're avoided at *emission*, not merely caught by the backstop.
- **Two genuine confirmed gaps** produce CE that the backstop then reverts:
  1. compound-assignment swap (`s += "x"` → `s -= "x"`, CS0019) is **not** type-gated
     (default-on, cheap to catch); and
  2. literal mutation inside a **constant-required slot** (a `case` label) → CS0150 that
     cascades into method-wide CS0161/CS0163 and **collaterally drops innocent same-method
     mutants** (only under the opt-in `--numeric-literals`).
- **There is no per-batch recompile.** mutato compiles the whole mutant assembly through
  real csc **exactly once**, after an in-process Roslyn backstop. The backstop costs **one
  mandatory diagnostic bind** on a clean batch and **+1 bind per pruning iteration**
  (bounded at 12) — *independent of how many CE mutants there are*. One CE mutant and a
  hundred that all surface in the same pass cost the same single extra bind. The "poisoning"
  is not a recompile explosion; it's (a) a bounded constant of extra in-process binds and
  (b) collateral drop of mutants sharing a CE mutant's blast radius.

## Method

Probe fixture `tests/fixtures/CeProbe` (xunit.v3.core.mtp-v2), one source file per CE
class so drops attribute cleanly to a file/method:

| file | exercises |
| --- | --- |
| `Compound.cs` | compound-assignment swap on string / numeric / `DateTime` operands |
| `ConstContext.cs` | literals in constant-required slots: `case` label, `const` init, attribute arg, default parameter, `goto case`, switch-expression arm patterns |
| `TypeGating.cs` | `==`/`!=` and relational on string & reference operands (ROR/AOR type-gating) |
| `NoOperator.cs` | struct ctor→null, `is`→`is not` on a decl-pattern, `async Task<T>` return-retype |
| `Neighbors.cs` | a clean, mutation-rich control file (the "innocent neighbours") |

Measurement used an env-gated (`CE_AUDIT=1`) diagnostic added to `Backstop.Prune` /
`Program.cs` that logs, per dropped mutant, its category + triggering `CSxxxx` + the
enclosing schema id, plus the backstop's `binds` (full-compilation diagnostic passes) and
wall time. The patch is throwaway audit instrumentation — see [Appendix](#appendix-reproduce)
to reproduce. Runs were `--baseline-only` (the backstop runs during the instrument build,
before baseline) via the single-pass `--tests-project` path.

## (a) CE-revert rate

### Default settings — 25 emitted, 2 dropped = **8.0% CE**

| file | emitted | CE-dropped | CE class | verdict |
| --- | --- | --- | --- | --- |
| `NoOperator.cs` | **0** | 0 | struct ctor→null, `is`→`is not`, async return-retype | **never emitted** — no such operator |
| `TypeGating.cs` | 5 (3 Equality, 2 Comparison) | 0 | ROR/AOR on string/ref | **type-gated at emission** — `name == null` yields only `!=`, no `<`/`>=` |
| `ConstContext.cs` | 5 (String) | 0 | literal in const slot | numeric literals off by default → labels untouched; attribute-arg & switch-expr-pattern strings **not mutated** |
| `Compound.cs` | 5 (3 Assignment, 2 String) | **2** | `s += "x"` → `s -= "x"` (CS0019) | **confirmed gap** — compound swap not type-gated |
| `Neighbors.cs` | 8 | 0 | — (control) | clean |
| **total** | **25** | **2** | | **8.0%** — entirely attributable to one default-on operator |

The whole default-run CE rate is the compound-assignment gap. Everything else the ticket
predicted as a CE source is either type-gated or has no operator.

### With `--numeric-literals` (opt-in, "noisy") — 45 emitted, 6 dropped = **13.3% CE**

Enabling numeric-literal mutation exposes the constant-slot gap. The `case 5:` label at
`ConstContext.Switch` gets `5`→`6` / `5`→`4` mutants; the `Sel(id)==id ? 6 : 5` ternary
is not a compile-time constant → **CS0150 "A constant value is expected"**, which cascades:

```
CS0150 @case label   -> id 13,14  (Literal 5->6, 5->4)      GENUINE invalid
CS0163 fall-through  -> id 12,13,14,15 (whole switch)        method-wide cascade
CS0161 not-all-paths -> id 12,13,14,15 (whole method)        method-wide cascade
CS0019 s -= "x"/"y"  -> id 2,4     (Assignment)              GENUINE invalid
```

The backstop's attribution widens an unpinnable error to the enclosing member, so all four
`Switch`-method schema ids collapse — including **id 12 (`"five"`→`""`) and id 15
(`"other"`→`""`), two String mutants that are individually valid** and only die because they
share the method with the broken case-label literal. That is method-granularity poisoning,
measured: **2 innocent mutants lost to 2 genuinely-invalid neighbours.**

## (b) Batch-poisoning cost

mutato does **not** compile per mutant or per batch. All mutants for a project live in one
schemata-rewritten assembly, compiled once by real csc. Before that, `Backstop.Prune`
validates the assembly in-process and iterates: each iteration is one
`CSharpCompilation.GetDiagnostics()` over the **whole** compilation ("a bind"), it drops the
CE mutants it can attribute (or reverts a whole file it can't), and re-binds until clean
(≤12 iterations).

| batch (probe) | mutants | backstop binds | backstop wall (mean of 2) | dropped |
| --- | --- | --- | --- | --- |
| clean (`--files Neighbors.cs`) | 8 | **1** | ~290 ms | 0 |
| default (all files) | 23 | **2** | ~337 ms | 2 |
| `--numeric-literals` (all files) | 39 | **2** | ~344 ms | 6 |

Reading:

- **The first bind is a mandatory, CE-independent tax** — every run with mutants pays it
  (~290 ms here; on a real project it is roughly a compile-without-emit of the whole
  assembly). It is *not* attributable to CE mutants.
- **CE mutants add binds, not recompiles.** Going from a clean batch to one with CE mutants
  is +1 bind. Going from 2 CE mutants to 6 is **+0** — they surfaced in the same iteration.
  The cost is **per pruning-iteration**, and iterations are bounded at 12. Extra iterations
  happen only when *dropping* a mutant *reveals a new* error (rare); on this probe every CE
  resolved in iteration 0.
- **The real residual cost of a CE mutant is collateral drop**, not wall time:
  - *attributable* CE (the common case) → the mutant, and any schema sharing its
    error's enclosing member, are dropped (method-sized blast radius);
  - *unattributable* CE → the **whole file** is reverted, dropping every mutant in it. The
    extreme is real: Humanizer's `ByteSize.cs` once lost **all 115 valid mutants** to a
    single unattributable CS0103 (an *environmental* generator error, since fixed by
    baseline-error subtraction — `docs/REALWORLD-HUMANIZER.md`). That fix removed the
    environmental trigger; a *genuine* CE mutant that lands unattributable would still take
    its file's neighbours with it.

So the answer to "does one CE mutant poison the batch": **not by recompiling** (there is no
per-batch compile to poison), but **yes by collateral** — one CE mutant silently drops its
method (attributable) or its file (unattributable) worth of otherwise-valid mutants,
depressing the denominator without any visible signal beyond one `backstop reverted …` log
line.

## Dispositions

| # | finding | disposition | downstream |
| --- | --- | --- | --- |
| 1 | Compound-assignment swap (`+=`→`-=` …) not type-gated → CS0019 on string/non-arithmetic operands (default-on) | **confirmed gap** | fix task: gate `CompoundSwap` on numeric operands, mirroring `BinaryCandidates` semantic check. Cheap, low blast (attributable, no collateral). |
| 2 | Literal mutation in constant-required slots (`case` label; and by inspection const init / attribute arg / default param / `goto case` / enum member / array-rank / `stackalloc`) → CS0150 + method-wide cascade dropping innocent neighbours (opt-in `--numeric-literals`) | **confirmed gap** | fix task: pre-emission suppression of any literal/string schema whose ternary would land in a constant-required context. **Overlaps [#99](https://github.com/slang25/mutato/issues/99) (invalid contexts) and feeds [#97](https://github.com/slang25/mutato/issues/97) (pre-emission viability gating)** — this is precisely a class a cheap pre-filter removes without a backstop round-trip. |
| 3 | struct ctor→null, `is`→`is not`, async return-retype | **already-handled (N/A)** — no such operator; 0 mutants emitted on `NoOperator.cs`. The ~70% peer CE figure is a syntax-only-engine artefact and does not transfer. | — |
| 4 | ROR/AOR on string/reference operands (CS0019) | **already-handled** — `BinaryCandidates` type-gates via the semantic model; string `==`/`!=` yields only equality negation. | — |
| 5 | Attribute-argument & switch-expression-pattern string literals | **already-handled** — observed not mutated (0 CE). | — |
| 6 | Per-batch recompile poisoning | **already-handled by architecture** — single real-csc compile; in-process backstop cost is 1 mandatory bind + ≤1 extra per iteration, independent of CE count. | — |

## Confirmed gaps for the downstream execution map

1. **Type-gate compound-assignment swap** (default-on CE, every string/non-arithmetic `+=`).
2. **Suppress literal/string schema in constant-required syntactic slots** (CS0150 class),
   coordinated with #99 and #97 — the highest-value item because its failure mode is
   *silent collateral drop of valid neighbours*, not just wasted compile.

Both are **pre-emission** fixes: they stop the CE mutant being emitted at all, which is
strictly cheaper and safer than emitting-then-reverting (feeds #97's cost comparison).

## Appendix — reproduce

Probe fixture: `tests/fixtures/CeProbe` (kept as the reproducible asset for this audit).

Aggregate drops need no patch — the wrapper already logs `backstop dropped N uncompilable
mutant(s)`; set `CSC_MUT_LOG=/path` to capture the full `[csc-mutato]` log. For the
per-class / per-mutant attribution and `binds`/wall numbers above, apply this throwaway
diagnostic (env-gated on `CE_AUDIT=1`) and rebuild `src/Mutato.Cli`:

- `Backstop.Prune`: for each attributed error, log `iter`, the `CSxxxx`, the resolved
  schema id and its catalog `Category`/`Symbol`/`Replacement`/line; for each reverted file
  log every catalog mutant in it as `REVERT-COLLATERAL`; and log total `binds` at the end.
- `Program.cs` (backstop call site): wrap `Backstop.Prune` in a `Stopwatch` and log
  `backstop wall=<ms> dropped=<n>`.

Run: `mutato --project CeProbe/CeProbe.csproj --tests-project
CeProbe.Tests/CeProbe.Tests.csproj --baseline-only --plain` with `CE_AUDIT=1
CSC_MUT_LOG=/tmp/ce.log`; add `--numeric-literals` for the constant-slot class; add
`--files Neighbors.cs` for the clean-batch cost baseline.
