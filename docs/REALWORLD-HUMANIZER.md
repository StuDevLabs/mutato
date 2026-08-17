# Real-world run: Humanizer (xunit.v3 / MTP)

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — it predates the `vstest` host the bug required (2026-07-14).
> It is a default-settings run, so it can still mis-score first-touch mutants in either
> direction. Both caveats, the exposure rule and the per-document verdict:
> [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are unaffected
> either way.**

Date: 2026-07-09. Target: **Humanizr/Humanizer** (the popular string/number/date humanizing
library). Full clone at `~/conductor/workspaces/mutation-testing-play/humanizer`.

## Target profile — the tool's native path, plus two firsts

- **Lib** `src/Humanizer` multi-targets `net11.0;net10.0;net8.0;net48;netstandard2.0`; **tests**
  `tests/Humanizer.Tests` target `net11.0;net10.0;net8.0`, **plain `xunit.v3.mtp-v2` 3.2.2 +
  Microsoft.Testing.Platform 2.2.1**, `global.json` pins `test.runner = Microsoft.Testing.Platform`.
  Pristine suite: **56,559 tests green in ~9.6 s** on net10.
- **First `global.json` SDK pin to a prerelease** (`11.0.100-preview.3`, rollForward latestFeature +
  allowPrerelease → resolves to preview.5 on this box, Roslyn **5.8**). The wrapper links Roslyn
  **4.14** in-process and shells to the SDK's csc.
- **First heavy incremental-source-generator target**: `Humanizer.SourceGenerators` emits locale
  code (e.g. `LocaleNumberFormattingOverrides`) from ~102 `Locales/*.yml` `AdditionalFiles`; three
  Roslyn-analyzer variants; `EnforceCodeStyleInBuild=true`; **artifacts output layout**
  (`artifacts/bin/...`, not `bin/Debug/<tfm>`); Nerdbank.GitVersioning (needs a non-shallow clone).

Runs use `--tf net10.0` (the in-proc host runtime caps at net10; net11 TFMs are skipped).

## Results (all verdicts sane, no false kills)

| filter | mutants | killed | survived | score | notes |
|---|---|---|---|---|---|
| `Humanizer.RomanNumeralExtensions` | 36 | 31 | 5 | 86.1% | survivors: Debug.Assert msg/removal, ThrowIfNull removal, `\|\|`→`&&`, empty exception msg |
| `Humanizer.ByteSize` | 115 | 106 | 8 | 93.0% | **was silently 0/0% before the backstop fix** |
| `Humanizer.MetricNumeralExtensions` | 157 | 131 | 26 | 83.4% | 44 cold (.cctor) metric-prefix tables; parser boundary gaps |

## Rough edges found — all FIXED this session

### RE-1 — `FindCsc` ignored `global.json`; broken prerelease ordering → CS9057
`BuildTooling.FindCsc()` picked the machine's **newest SDK** by version-sorting `sdk/` dirs, but
`Split('-')[0]` stripped `-preview.N`, so all `11.0.100-preview.*` tied and directory order decided.
MSBuild (honoring `global.json` rollForward) fed **preview.5** codestyle analyzers (5.8) while the
wrapper shelled to **preview.4**'s csc (5.7) → `CS9057: analyzer references compiler 5.8, newer than
running 5.7`. **Fix:** resolve the csc from the SDK the *target dir* selects — `dotnet --version` in
cwd (honors global.json) → `sdk/<that>/Roslyn/bincore/csc.dll`; fall back to a prerelease-aware
newest-installed scan (`SdkVersionComparer`). `BuildTooling.cs`.

### RE-2 — static data-table collapse ignored `--filter`
The four data-table `Visit*` overrides (`SchemataRewriter`) collapsed static all-literal tables via
`IsDataTable`/`IsDataContext` with **no type-filter check**, unlike ordinary mutations
(`ExprMutable → _typeMatches`). A `--filter Humanizer.RomanNumeralExtensions` run leaked cold
`DataTable` mutants from `HeadingExtensions`, `MacedonianNumberToWordsConverter`, … inflating the
cold phase and polluting survivors. **Fix:** gate `IsDataContext` by `_typeMatches(Describe(node).Type)`.
Measured on RomanNumeral: 49→36 mutants, 26→13 cold, 8→5 survivors, 72.7→44.3 s. `Support.cs`.

### RE-3 (root cause) — backstop reverted valid mutants over an *environmental* error
`ByteSize.cs` references `LocaleNumberFormattingOverrides`, generated from `.yml` files. The
wrapper's in-process Roslyn (**4.14**) can't recognize `Humanizer.SourceGenerators` (compiled
against the SDK's **5.x** Roslyn) — `AnalyzerFileReference.GetGenerators` returns **0**, silently
swallowed. So the generated type is absent from the wrapper's analysis compilation → `CS0103` at
`ByteSize.cs:207` → unattributable → the backstop **reverted the whole file, dropping all 115 valid
mutants** → silent `0 mutants / 0% covered`. The real csc (which runs the generator) compiled fine
(exit 0), so the mutants were valid. **Fix:** the backstop now computes the error set of the
**unmutated** compilation and subtracts it (match by `file,id,message`, position-independent) —
only errors *introduced by mutation* are its job. No-op on clean projects. Also: surfaced the
swallowed analyzer-load error to the wrapper log, and wired `parsed.AdditionalFiles` into the
generator driver so `AdditionalTextsProvider`-driven generators can run when they *do* load.
`Backstop.cs`, `Generators.cs`.

### RE-4 (UX, not fixed) — a zero-match `--filter` reports `0 mutants / 0.0%` and exits 0
`--filter Humanizer.Bytes` (folder name ≠ namespace; the types live in `Humanizer`) matched nothing
and printed `score 0.0%` — reads like "fully covered" rather than "your filter matched nothing." A
"filter matched no types" warning (and a `did you mean` hint) would help. Note the filter is a
type/namespace prefix, not a folder.

## Perf note
Cold `.cctor` mutants each spawn a subprocess (~4 s). MetricNumeral's 44 static-table cold mutants
dominated its 209 s wall time. Expected, but a reminder that data-table-heavy types are cold-heavy.

Engine regression suite: 13/13 green after all fixes. Full solution builds clean.
