# Qualifying "IL alone loses source context"

In the first investigation I wrote:

> *"to match Stryker's precision you need source-level context that IL alone loses."*

That was **overstated**. This document says precisely what is and isn't lost, what it's based
on (working experiments E6–E8 + the Stryker run), and what the fix looks like — with code.

## The corrected claim

IL-level mutation does **not** lose the thing that matters most: the **accuracy of each
kill/survive verdict**. A mutated `add`→`sub` either makes a test fail or it doesn't, exactly
like a source-level `+`→`-`. The verdict is identical.

What raw IL loses, relative to Roslyn source, is **descriptive and selection** fidelity:

1. **Operator identity under compiler lowering.** C# lowers `>=`,`<=`,`!`,`&&`,`||`,`?:` into
   lower-level shapes. `x >= lo` becomes a `blt` (branch-if-less-than) or `clt;ldc.i4.0;ceq`.
   Reading the opcode literally mislabels the mutant ("`<`→`<=`") and skews the mutant **set**
   away from the clean source-operator set.
2. **Real-vs-synthetic constants.** The `0` in `clt;ldc.i4.0;ceq` is compiler-synthesized; the
   `0` in `n % 15 == 0` is a real source literal. Opcode-only heuristics confuse the two.
3. **Statement/expression structure** for higher-order operators (block/statement removal,
   `??`, `?.`) that have no single opcode.

**Crucially, almost all of that is *recoverable* from metadata the build already emits** (the
portable PDB) plus the source text — it is not truly "lost." The genuine residue is narrow.

## What the experiments show

### E6 — source mapping is fully recoverable (`experiments/E6_SourceMapping`)
Mono.Cecil + the PDB maps every IL offset to `file:line:col` **and** the exact source text:
```
Maths.SumTo:  IL_0009 add  src[42:13] = "total += i;"
Maths.InRange: IL_0002 blt.s src[18:58] = "x >= lo && x <= hi"
```
So "you can't map IL mutants to source lines" is simply false. (Claim component #3 of the
original write-up — *"source mapping not yet wired"* — is an omission, not a limitation.)

### E8 — IL→source enrichment recovers operators & filters synthetics (`experiments/E8_LabelRecovery`)
Keeping the fast IL scan but enriching each candidate with the PDB span + a regex over the
source text + tiny lowering-pattern awareness:
```
IsPositive  cgt  -> source op '>'    (raw IL would say 'cgt')
Classify    clt  -> source op '>='   (raw IL would mislabel as '<')
SumTo       cgt  -> source op '<='   (raw IL would mislabel as '>')
InRange     ldc.i4.0 -> SYNTHETIC (no '0' in "x >= lo && x <= hi")  -> drop
SumTo       ldc.i4.1 -> SYNTHETIC (no '1' in "i++")                 -> drop
```
Result on `SampleLib`: **9/12 operator labels recovered**, **7/7 synthetic constants dropped
principled-ly**, leaving **3 compound-expression operators** flagged for finer analysis. Honest
edge case: `0.9m` decomposes into several `int` constructor args, and naive text-matching is
fooled (the `0` in `0.9m` matches) — Roslyn, which sees one decimal literal node, handles it
cleanly. So text-matching is a strong heuristic, not a complete oracle.

### E7 — source-level selection is clean; line-mapping alone is not enough (`experiments/E7_RoslynHybrid`)
Roslyn enumerates mutations at the source with **correct operators and spans** (Stryker's
approach). Mapping each back to IL by **source line** gives **11 clean 1:1, 28 compound, 1
unmapped**. The compound cases are lines with several operators under one sequence point
(`x >= lo && x <= hi`); the unmapped case is `price * 0.9m`, whose `*` is a
`call System.Decimal::op_Multiply`, **not** an `mul` opcode — here IL is *more* explicit than
source about which concrete operation runs.

## Where the 68-vs-32 mutant gap actually came from

Decomposing the counts (not an IL-vs-source fundamental):

| Cause | Effect on count |
|---|---|
| Our aggressive **Literal +1/-1 on every int constant** (38 mutants) | Stryker barely mutates numeric literals → most of the excess |
| Stryker operators we **don't implement yet** (block removal, negate-expression, string) | Stryker has ~8 we lack — all implementable at IL |
| **Lowering** produces extra/mislabeled comparison mutants | minor count + label drift |

So the gap is dominated by **operator-set tuning**, not by information IL "loses."

## The solution spectrum (with working evidence)

| Level | What | Cost | Recovers |
|---|---|---|---|
| **0 — IL only** *(current engine)* | opcode + occurrence + peephole | cheapest | nothing extra; mislabels, over/under-suppresses |
| **1 — IL + PDB + source text** *(E6/E8)* | map to span, read source, classify real/synthetic, recover single-op labels | ~free (PDB already built) | location, ~75% of operator labels, principled synthetic filtering |
| **2 — Roslyn-assisted alignment** *(E7 + structural matching)* | build expected lowering pattern from the syntax tree, align positionally to the IL of each statement; also enables source-only operators | a parse + alignment pass | the compound-expression residue, decimal/float literals, block/statement removal, perfect labels |

**Recommendation: ship Level 1 as the default, add Level 2 as an opt-in "precision mode."**

- **Level 1** keeps the entire runtime advantage (IL-driven scan + Harmony schemata, no
  recompile) and closes the *reporting* and *most of the labeling/dedup* gap for ~free, because
  the PDB is already emitted. It turns `Maths.SumTo (IL_0003) Comparison > -> <` into
  `Maths.cs:41 i <= n  ->  i < n`.
- **Level 2** is where Stryker-grade *selection* parity lives. Note the key architectural point:
  even in Level 2 you can still **apply** the mutation by IL/Harmony at runtime — Roslyn is used
  only to *choose and label* mutations, the engine still patches IL. The hard part Roslyn solves
  is intra-expression operator pinpointing (the 28 compound cases in E7), which it does by
  knowing the deterministic C# lowering and aligning it to the statement's IL instruction order.
- Independently, the IL scan should learn **operator-method calls** (`op_Addition`,
  `op_Multiply`, `String.Concat`, `string.Equals`) — there IL is *more* precise than source.

## Bottom line

The honest statement is:

> IL-level mutation produces **accurate verdicts** without source. What benefits from source
> context is **mutant selection and labeling** (avoiding lowered-operator mislabels, synthetic
> constants, and equivalent mutants, and matching Stryker's operator set). That context is
> **largely recoverable from the PDB + source text at near-zero cost (Level 1)**; only
> intra-compound-expression operator pinpointing and a few source-only operators genuinely want
> a Roslyn pass (Level 2) — and even then the mutation is still *applied* at the IL level, so the
> runtime-speed advantage is preserved.

The original "IL alone loses it" framing implied an inherent ceiling. There isn't one — there's
a cheap recovery path (PDB) for most of it and a clear, optional hybrid for the rest.
