# Real-world run: ParsecSharp (TUnit / MTP, Fody-woven)

Date: 2026-07-09. Target: **acple/ParsecSharp** — "the faster monadic parser combinator
library for C#". Full clone at `~/conductor/workspaces/mutation-testing-play/ParsecSharp`.

## Target profile — a clean TUnit suite plus a genuine first: Fody IL-weaving

- **Lib** `ParsecSharp/ParsecSharp.csproj` multi-targets `net10.0;net8.0;netstandard2.1;netstandard2.0`;
  **tests** `UnitTest.ParsecSharp` target `net10.0;net9.0;net8.0`, **plain TUnit 1.24.31**,
  `global.json` pins only `test.runner = Microsoft.Testing.Platform` (no SDK pin).
  Pristine suite: **169 tests green in ~0.9 s** on net10.
- **First Fody post-compile IL-weaver target.** The library runs `Fody 6.9.3` with
  **`AggressiveOptimization.Fody`** and **`TailCall.Fody`** — a `FodyWeavers.xml` weaver pass that
  rewrites the *compiled IL* after csc (`[MethodImpl(AggressiveOptimization)]` on nearly every
  method, `.tail` prefixes on tail calls). Our engine rewrites **source** before csc; nothing had
  ever exercised the interaction with a downstream IL rewriter.
- Second prerelease-SDK box (`11.0.100-preview.5`, Roslyn 5.8) after Humanizer — re-exercises the
  `FindCsc` prerelease-ordering fix. No SDK pin in `global.json`, so newest-installed wins.

Runs use `--tf net10.0` (in-proc host runtime caps at net10; the lib's netstandard TFMs are skipped).

## Results — the tool just worked, and the findings are high quality

Full library, `--tf net10.0`:

| host | mutants | killed | survived | no-coverage | score (covered) | wall | ms/mutant (warm) |
|---|---|---|---|---|---|---|---|
| mtp (auto) | 220 | 114 | 17 | 89 | **87.0%** | 11.9 s | 184 |
| tunit-direct | 220 | 114 | 17 | 89 | **87.0%** | 8.8 s | **35** |

**Per-mutant verdict parity between the two hosts: 0 disagreements across all 220 mutants.**
Baseline green (169 tests) on both. No false kills, no reverted files, no crashes.

Survivors are all genuine, high-value boundary gaps — no equivalent-mutant noise:
- `Text.cs` character-class predicates: `AsciiUpperLetter`'s `(uint)x - 'A' <= 'Z' - 'A'` → `<`
  survives because no test asserts the **upper** boundary letter ('Z') is accepted (7 such
  `<=`→`<` / `-`→`+` survivors across `Ascii*`/`Hex*Digit`).
- `ByteStream`/`TextStream` buffer-refill boundary: `_index < MaxBufferSize - 1` (both the `-1`
  and the `<`) and `buffer.Length == MaxBufferSize` survive — the refill boundary isn't driven.
- `TextPosition`/`LinearPosition` line/column arithmetic (`line + 1` → `line - 1`) survives —
  position tracking isn't asserted precisely.

The **40% no-coverage** (89/220) is legitimate, not a tool defect: it clusters in genuinely
untested surface — `SuspendedResult` (resumable-parse feature, 11 mutants, all uncovered),
`CharConvert` (9/10 uncovered), and stream variants (`EnumerableStream`, `ArrayStream`, …) the
169 tests don't reach. Verified by reading the sources.

## Fody interaction — verified correct

Reflected over the instrumented `ParsecSharp.dll` that the tests actually load:
**968 / 999 methods carry `MethodImplAttributes.AggressiveOptimization`** — i.e. Fody's weavers ran
on the *mutated* assembly. The pipeline is: `csc-mutato` rewrites source and intercepts the `Csc`
task → Fody's `AfterCompile` weave runs normally on the wrapper's output → tests exercise the
**woven + mutated** IL. Baseline-green + byte-identical host parity confirm the schemata dispatch and
the IL weaver compose cleanly. This was the run's biggest open risk and it came back clean.

## Rough edges

### RE-1 (main) — the fast TUnit host is neither auto-selected nor discoverable
Auto-detect picked **mtp** for a plain-`[Test]` TUnit suite. `--host tunit-direct` produced
**identical verdicts (0/220 disagreements) ~5–15× faster per mutant** (35 ms vs 184–525 ms; warm
phase 0.6 s vs 3.2–3.4 s). ParsecSharp is exactly `tunit-direct`'s sweet spot — no custom
data-sources/hooks — yet a user only gets the speedup if they already know the flag exists. The
opt-in default is deliberate (tunit-direct only covers a TUnit feature subset and falls back to
MTP), but the *discoverability* is the gap. **Suggestion:** when the suite auto-detects as TUnit and
`tunit-direct`'s feature-probe passes, either prefer it or emit a one-line hint
("plain TUnit suite detected — `--host tunit-direct` runs ~10× faster per mutant").

### RE-2 (minor / observation) — TFM-conditional default-interface-method code pads no-coverage
`IPosition.NetStandard21.cs` / `ISuspendedResult.NetStandard21.cs` etc. are guarded
`#if NET || NETSTANDARD2_1_OR_GREATER`, so they **do** compile on net10 and get mutated (~10
mutants), but their bodies are *default interface method* implementations that every concrete type
shadows — so they're structurally un-killable regardless of test quality. This is correct behaviour
(it's real, compiled, uncovered code), but the ".NetStandard21" filename pattern reads as "should be
excluded on net10." Not a defect; noted in case a DIM-detection heuristic is ever wanted.

## Takeaway
A near-ideal outcome: a branch-heavy pure-logic library on a test framework (TUnit) and a build
feature (Fody IL-weaving) the engine had never been run against, and it produced correct,
high-quality results first try with zero engine changes. The only actionable item is RE-1
(fast-host discoverability). Engine regression suite untouched (no code changes this run).
