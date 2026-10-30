# Numeric unary and Bitwise: measured

Ticket: [#417](https://github.com/StuDevLabs/mutato/issues/417), a child of
[#407](https://github.com/StuDevLabs/mutato/issues/407). Date: 2026-10-30. Harness:
`scripts/corpus-ab` in flag mode. Raw output and the run script are in
[`experiments/E50_UnaryBitwise`](../../experiments/E50_UnaryBitwise). Targets and pinned SHAs
are in `results/targets.txt`.

The measured builds are this branch **before** it was rebased onto `ad299d1` (main after #460,
#461 and #462): pass 1 ran `0e8ab63`, pass 2 ran `bc003fa`. After the rebase they are
`e780739` and `409a360`. Their rewriter changes are the same, apart from one helper:
main's `IsIntegral` also admits `char`, `nint` and `nuint`, which reaches `~` on those
types. The experiment was numbered E48 while it ran. It is E50 here because main took E48
and E49 first.

## Verdicts

| Row | Category | Disposition | Pooled survival of covered | Same runs' shipped set |
|---|---|---|---:|---:|
| `<<` ↔ `>>`, `>>>` → `<<`, `^` → `&` / `\|`, `&` → `^`, `^=` → `&=` / `\|=`, `<<=` ↔ `>>=`, `>>>=` → `<<=` | `Bitwise` | **default-on**, no flag | **9.8%** (10 / 102) | 18.1% (952 / 5268) |
| `-x` ↔ `+x`, `~x` → `x` | `Unary` (new symbols beside `!x -> x`) | **opt-in**, `--numeric-unary` (N fails on composition) | **18.2%** (6 / 33) | 18.1% |

Per-file counts of every shipped category are identical with the flags off and on, on all five
targets, in both passes. No new mutant reverted a file.

## What was built

- **Bitwise** (new category) on integral operands only: both operands' converted types must be
  one of the eight integral types. `bool` operands are Logical's (Logical already swaps `&` ↔ `|`
  there, and `bool ^ bool` gets nothing), and enums and nullables are left out, as the numeric
  rows leave them out. A shift's count is an `int` whatever the left operand is.
  - `<<` → `>>`, `>>` → `<<`, `>>>` → `<<`. `>>` ↔ `>>>` is not offered: on unsigned operands
    the two agree.
  - `^` → `&` and `^` → `|`; `&` → `^`. On an integral `&` the new `^` joins Logical's
    schema after its `|`, so Logical's row keeps its shape.
  - Compound statements: `^=` → `&=` / `|=`, `<<=` ↔ `>>=`, `>>>=` → `<<=`. Logical/Assignment's
    `&=` ↔ `|=` is unchanged.
- **Numeric unary** (new symbols in `Unary`, behind `--numeric-unary`): `-x` → `+x` and `+x` →
  `-x` on a numeric operand, `~x` → `x` on an integral one.

Refused, each compiled with the operator on in `NumericUnaryTests` / `BitwiseTests`:

- constant contexts: `const`, attribute arguments, enum members, case labels, parameter
  defaults, constant and **relational** patterns (`x is > -1`). `InConstantContext` missed
  relational patterns and fixed-size buffer lengths; both are now constant contexts for every
  operator.
- a constant that converts only because it is constant: `short s = -1;`, `uint u = +5;`,
  `byte b = 1 << 3;`. Inside a `Sel()` ternary it is a plain `int` and no longer converts
  (CS0266). The check climbs to the outermost constant expression, so `(1 << 3) | 1` assigned
  to a byte is refused at the inner shift too.
- unsigned operands for the sign flip: `+u` is a `uint` and `-u` a `long`, so `uint v = +u;`
  would not compile, and `-` on a `ulong` does not exist. `int.MinValue` spelled
  `-2147483648` is this case: its operand is the `uint` 2147483648.
- a zero operand: `-0` is `0`.
- `a[^1]` and `a[^2..]`: index-from-end is a prefix `^` of its own syntax kind, not an
  exclusive-or or a complement.
- expression trees, and operands that declare a variable.

csc lexes the schema's text, not the tree, so a statement with two mutants nests blocks
rather than printing `else if` (which a token-built tree prints as `elseif`), and a bare binary
or prefix operand of a new mutant is parenthesised.

## Targets

| Target | Role | SHA | Arguments |
|---|---|---|---|
| OpenMcdf | bit-heavy | `7897fa6` | `--project OpenMcdf/OpenMcdf.csproj --tests-project OpenMcdf.Tests/OpenMcdf.Tests.csproj --tf net10.0`, `-w 1`, `DOTNET_GCHeapHardLimit=0x140000000` |
| dotnet-aes-extra | bit-heavy | `fc3b394` | `--project AesExtra/AesExtra.csproj --tests-project UnitTests/UnitTests.csproj --tf netstandard2.0` |
| Snappier | bit-heavy | `6a30098` | `--project Snappier/Snappier.csproj --tests-project Snappier.Tests/Snappier.Tests.csproj --tf net8.0` |
| LunrCore | general | `499f4aa` | `--project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj` |
| Shouldly | held out | `ff69151d` | `--project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj` |

The ticket names OpenMcdf and dotnet-aes-extra as the bit-heavy targets, but between them they
offered **11** Bitwise mutants: both lean on `BinaryPrimitives` and `Span` reads rather than
hand-written shifts. Snappier, a Snappy compression port with a CRC32-C, varint coding and tag
bytes, was added after pass 1's first four targets for a sample worth reading. It offers 158.

Run notes (all target-side, none a mutato defect):

- `/tmp` on this machine is a RAM tmpfs shared by every session. OpenMcdf's 2 GB stream tests
  filled it, and a later run died writing its report, so clones, output and `TMPDIR` live under
  `~/.cache/bitwise/`.
- OpenMcdf under the 7 GB unit cap: at 4 workers (and at 2) the unit was OOM-killed. A
  per-process `DOTNET_GCHeapHardLimit` turns a runaway into a worker-local
  `OutOfMemoryException`, but at 2.5 GB OpenMcdf's own `ModifyCommitArray` test fails its
  baseline. Pass 2 ran it with 1 worker at 5 GB.
- dotnet-aes-extra pins SDK `10.0.301` with `rollForward: disable`; it was installed with
  `dotnetup`.

## Pass 1: both rows gated, measured from `0e8ab63`

| Target | Bitwise cov / surv | Unary (new) cov / surv | Shipped cov / surv |
|---|---:|---:|---:|
| OpenMcdf | 2 / 0 | 9 / 0 | 1195 / 99 (8.3%) |
| dotnet-aes-extra | 9 / 0 | 0 / 0 | 512 / 133 (26.0%) |
| Snappier | 106 / 20 | 4 / 2 | 879 / 248 (28.2%) |
| LunrCore | 2 / 0 | 7 / 0 | 674 / 109 (16.2%) |
| Shouldly | 2 / 0 | 13 / 4 | 2008 / 351 (17.5%) |

**`|` → `^` was refused after pass 1.** It survived 10 of 19 covered on Snappier (52.6%), and
nearly every survivor was equivalent by construction. Integral `|` packs disjoint bit fields, and
on disjoint bits `|` and `^` agree:

- `Constants.Literal | (n << 2)` seven times: the literal tag is `0`.
- `output[0] = (byte)(length | b)` in varint coding.
- the rotation `(x >> 15) | (x << 17)` in the CRC mask.

Logical's `|` → `&` stays the site's mutant. `&` → `^` was kept: 3 of 24 survived, and two of
those are a genuine gap (below).

## Pass 2 (final): measured from `bc003fa`

| Target | Bitwise cov / surv | Unary (new) cov / surv | Shipped cov / surv |
|---|---:|---:|---:|
| OpenMcdf | 2 / 0 | 9 / 0 | 1195 / 101 (8.5%) |
| dotnet-aes-extra | 9 / 0 | 0 / 0 | 512 / 133 (26.0%) |
| Snappier | 87 / 10 | 4 / 2 | 879 / 248 (28.2%) |
| LunrCore | 2 / 0 | 7 / 0 | 674 / 109 (16.2%) |
| Shouldly (held out) | 2 / 0 | 13 / 4 | 2008 / 361 (18.0%) |
| **Pooled** | **102 / 10 (9.8%)** | **33 / 6 (18.2%)** | **5268 / 952 (18.1%)** |

Bitwise by symbol, pooled: `>>` → `<<` 32 / 4, `&` → `^` 25 / 3, `<<` → `>>` 21 / 1, `^` → `&`
7 / 1, `^` → `|` 7 / 1, `>>>` → `<<` 3 / 0, `^=` → `&=` and `^=` → `|=` 3 / 0 each, `>>=` → `<<=`
1 / 0. Snappier is 87 of the 102 covered, so the Bitwise reading is mostly Snappier's. Every
other target agrees in direction, with 15 covered and 0 survived between them.

## Composition

### Bitwise: 10 survivors, all on Snappier

| Survivors | Site | Reading |
|---:|---|---|
| 5 | `Crc32CAlgorithm..cctor`, the CRC32-C lookup table (`res = (res & 1) == 1 ? Poly ^ (res >> 1) : (res >> 1)`) | **Machine-dependent.** The table is read only when neither SSE4.2 nor ARM CRC32 is available. This machine has SSE4.2, so the tests never read the table. On a machine without hardware CRC, these are killed by any checksum test. |
| 2 | `Crc32CAlgorithm.ApplyMask`, `(x >> 15) \| (x << 17)` | **Genuine.** The framing format masks every chunk's CRC. The compressor and decompressor both call `ApplyMask`, so a round-trip test cancels the mutation. No test checks a framed stream against known bytes. |
| 2 | `SnappyDecompressor`, `(c & 3) == Constants.Copy4ByteOffset` → `c ^ 3` | **Genuine.** The 4-byte-offset copy tag is never exercised. The compressor never emits it for test-sized inputs, and no test decodes a hand-built stream that has one. |
| 1 | `SnappyCompressor.CompressFragment`, `bytesBetweenHashLookups = skip >> 5` | **Near-equivalent.** It is the match-skipping heuristic: it changes the compression ratio, not the round-trip. It would be killed only by a test that pins a compressed size. |

That is 4 genuine, 5 machine-dependent and 1 near-equivalent: the same make-up as the
return-value family that shipped default-on ([`RETURN-VALUES.md`](RETURN-VALUES.md)). Killed
mutants cover varint encode/decode, the hash-table index shift, tag decoding and the literal
length bytes.

### Numeric unary: every sign flip was a `±1` literal

Over five targets the row offered 37 sign flips and 7 complements. **Every sign flip was a
literal**: 36 were `-1` → `+1`, and one was Shouldly's `return +1;` → `-1`. Not one negated a
variable. The covered ones are killed where the sentinel is
compared or returned (`IndexOf(...) != -1`, `return -1;`, `if (length == -1)`). All 6 survivors
are sentinel initialisers:

| Survivors | Site | Reading |
|---:|---|---|
| 3 | Shouldly `GraphemeClusterHelper.ClusterDisplayWidth`, `lastMeasuredCodepoint = -1` | Read only behind `>= 0` guards. `+1` matters only for a skin-tone modifier or VS16 that follows no measured base character, a malformed cluster. Near-equivalent. |
| 1 | Shouldly `StringDifferenceHighlighter.FindDiffRegions`, `var end = -1` | Equivalent: `start = end = i` assigns it before it is read. |
| 2 | Snappier `SnappyStream`, `bytesReadIteration = -1` | Equivalent: the loop assigns it before the first test. |

The rate passes (18.2% against 18.1%), but the composition fails N. In practice the row is the
numeric-literal operator (`n` → `n ± 1`), which mutato keeps opt-in (`--numeric-literals`) for
exactly this noise, restricted to the literal `-1`. `~x` → `x` was clean (2 covered on Snappier,
both killed; Shouldly's 4 `~signMask` sites are uncovered), but 7 sites are too few to ship on
their own.

## Disposition by #407's rule

- **Bitwise: default-on.**
  - Per-file counts are identical off and on, on all five targets.
  - Survival of covered is 9.8% against the same runs' shipped 18.1%. Snappier alone is 11.5%
    against 28.2%.
  - The survivors are predominantly genuine or machine-dependent, with one near-equivalent.

  The `--bitwise` gate is removed, and `|` → `^` is not part of the row.
- **Numeric unary: opt-in** behind `--numeric-unary`, with the floor N (composition) named in
  the flag description.
  - **What would flip it:** restricting the sign flip to non-constant operands (`-x` on a
    variable), then measuring on a target that negates variables. No corpus target here did.
    `~x` → `x` alone, measured on a target with more covered complements.
