# Real-world run: lunr-core (xUnit v3)

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — it predates the `vstest` host the bug required (2026-07-14).
> It is a default-settings run, so it can still mis-score first-touch mutants in either
> direction. Both caveats, the exposure rule and the per-document verdict:
> [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are unaffected
> either way.**

Date: 2026-07-08. Target: [`bleroy/lunr-core`](https://github.com/bleroy/lunr-core) — a .NET
port of lunr.js (full-text search: tokenizer, English/Porter stemmer, stop-word filter,
inverted index, BM25-ish scoring, TokenSet automaton, query lexer/parser). Shallow clone at
`~/conductor/workspaces/mutation-testing-play/lunr-core`.

## Target profile — a clean, near-ideal xUnit v3 target

- **`LunrCore`** multi-targets `netstandard2.0;net6.0;net8.0;net10.0`, `LangVersion 10`,
  `Nullable enable`, **`TreatWarningsAsErrors`**, `GeneratePackageOnBuild`.
- **`LunrCoreTests`** targets `net10.0` and uses **plain `xunit.v3` 3.2.2 + `Microsoft.NET.Test.Sdk`
  18.3.0** (the classic VSTest-style layout) — **NOT** the `xunit.v3.mtp-v2` package, and there is
  **no `global.json` MTP-runner config**.
- Pristine suite: **248 tests green in 98 ms** (`dotnet test`). Fast unit suite.

### ✅ Positive: plain `xunit.v3` (no mtp-v2 package) binds the MTP host first try

Going in, the hypothesis was that a test project without the `xunit.v3.mtp-v2` package (or a
`global.json` `"runner": "Microsoft.Testing.Platform"`) would trip the MTP-first warm host. It
**did not** — an `xunit.v3` project is a self-contained executable that carries MTP support
natively, so the warm host bound and ran with zero extra setup. This is the common shape of an
xUnit v3 project in the wild (the migration guide's default), so it's a good compatibility data
point: **mtp-v2 is not required.**

### ✅ Positive: multi-target + TWAE + Nullable handled

`PickTf` selected `net10.0` for the target to match the tests' runtime (out of four TFMs);
`TreatWarningsAsErrors` was absorbed by the existing compile backstop machinery. HTML and JSON
(Stryker schema v1) reports both generated cleanly at 779-mutant / 30-file scale.

## Results

| Scope | Mutants | Score (covered) | Wall | Notes |
|---|---|---|---|---|
| `--filter Lunr.Vector` (scoped) | 39 | 92.3% | 8.3 s | 3 survivors = real binary-search boundary gaps |
| `--filter Lunr` (whole library) | 779 | **70.9%** | 21.7 s | 511 killed / 210 survived / 58 no-coverage; **198 cold (.cctor)**; 0 respawn, 0 timeout |

Verdicts were sane throughout — no correctness bugs. Survivors in real logic (Vector binary
search, Trimmer bounds, TokenSet) are legitimate boundary/off-by-one test gaps.

## Rough edges

### RE-1 (the real one) — FIXED — large static data tables flood the run with low-value cold mutants and dilute the headline score

> **Resolved.** Static literal data tables now collapse to one "table gutted" higher-order mutant
> by default (A3), with an opt-in `--data-detail` per-entry "data coverage" bucket (B1). On this
> run: 779→661 mutants, 198→80 cold, **70.9%→81.8%**, 21.7s→14.8s. Design + measurements in
> [`docs/DATA-TABLE-MUTANTS.md`](DATA-TABLE-MUTANTS.md). Original analysis below.

`EnglishStopWordFilter.cs` is a single `static readonly Set<string>` initialized from an array
of **~119 stop-word string literals** (`"a"`, `"able"`, `"about"`, …). Every literal gets a
String mutation (→ `""`), and because they live in a static initializer **every one is a cold
(.cctor) mutant** (subprocess-per-mutant). Outcome:

- `EnglishStopWordFilter.cs`: **119 mutants, 100 survived (84%)**, all cold.
- Across the whole library, **198 / 779 (25%) of mutants were cold**, dominated by static
  string-data tables (stop-word list + the stemmer's static substitution/regex tables in
  `EnglishStemmer.cs`, 57/91 survived).

Impact:
1. **Score dilution.** The headline 70.9% is dragged down by ~100 "the suite doesn't assert that
   *this specific* stop word is a stop word" survivors — these are not meaningful test gaps, they're
   data-table entries. By contrast the real automaton logic (`TokenSet.cs`) is a healthy **78/89
   killed**. A user reads 70.9% and under-rates a suite that's actually solid on logic.
2. **Cost.** 198 cold subprocess runs (the +11.7 s overlapped cold phase) spent largely on
   string-literal mutations of static data.

**Improvement ideas:** (a) a rewriter heuristic to skip/deprioritize string (and maybe literal)
mutations inside large `static readonly` collection/array initializers — treat them as data, not
logic; (b) a config knob to exclude members/files (Stryker-style `mutate` excludes); (c) at minimum,
**surface "N mutants from static data initializers"** in the summary so users know what's inflating
the cold count and can `--filter` around it. Any of these makes the score more honest and the cold
phase much cheaper on data-heavy libraries.

### RE-2 (minor UX) — auto-discovery candidate list

Running `mutato` from the repo root (no `--project`/`--tests-project`) correctly **declined to
guess** and printed a candidate list — good, safe behavior. Two smaller improvements:

- It offers **benchmark/exe projects as mutate targets**: `LunrCorePerf` and `LunrCoreLmdbPerf`
  are `<OutputType>Exe</OutputType>` BenchmarkDotNet apps, not libraries to mutate. Filtering out
  `OutputType=Exe` (or at least de-ranking them) would tighten the list.
- It presents a **flat** list rather than proposing concrete **pairs**. `LunrCoreTests` references
  exactly one non-test lib (`LunrCore`) — an unambiguous `<Name>Tests → <Name>` pairing the tool
  could rank first. (`LunrCoreLmdbTests` references two projects, so it's genuinely ambiguous — fine
  to leave that one to the user.) Ranking by "test project references exactly one non-test lib"
  would let it propose `LunrCoreTests → LunrCore` as the obvious default.

## Reproduce

```bash
# scoped
dotnet run --project src/Mutato.Cli -c Release -- \
  --project ../lunr-core/LunrCore/LunrCore.csproj \
  --tests-project ../lunr-core/LunrCoreTests/LunrCoreTests.csproj \
  --filter Lunr.Vector --test-class LunrCoreTests.VectorTests --plain

# whole library
dotnet run --project src/Mutato.Cli -c Release -- \
  --project ../lunr-core/LunrCore/LunrCore.csproj \
  --tests-project ../lunr-core/LunrCoreTests/LunrCoreTests.csproj \
  --filter Lunr --workers 6 --json report.json --html report.html --plain
```
