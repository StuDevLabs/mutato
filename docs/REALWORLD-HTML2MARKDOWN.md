# Real-world run: Html2Markdown — adopting mutato on a repo that gates CI on Stryker

Date: 2026-10-29. Target: **[baynezy/Html2Markdown](https://github.com/baynezy/Html2Markdown)** @
`b9f7c50` (320★, HTML→Markdown on AngleSharp). Clones under `~/oss/` (`h2m-stryker`, `h2m-mutato`,
`h2m-m3`). mutato @ `0ffedd7`, Release build. **No target modifications, no engine changes.**

The question: if this repo swapped Stryker for mutato, (1) where are the rough edges, (2) how do
the run times compare, and (3) do the two tools report the same findings?

## Target profile

- **Library** `src/Html2Markdown` (~1.5 kLOC), multi-targets `net8.0;net9.0;net10.0`, strong-named.
- **Tests** `test/Html2Markdown.Test`, **net8.0**, xUnit v2 on VSTest (`xunit.runner.visualstudio`
  4.0.1), FluentAssertions 8, **Verify.Xunit 31** snapshot tests. 215 tests, ~0.3 s. Reads fixture
  files through a `TestPath` environment variable (CI sets it; set it locally too).
- **Existing Stryker setup**: `stryker-config.json` (solution + project, thresholds
  high 95 / low 85 / **break 80**, `since.target: develop` with `ignore-changes-in` for md/yml/json),
  and `step-mutation-testing.yml`, which runs `dotnet stryker --since:$COMPARISON` with **Stryker
  4.16.0** on every branch workflow.

## Head-to-head: full library, 8-way concurrency on both

Stryker ran with the repo's config minus `since`, plus `concurrency: 8`. mutato ran with `-w 8`.
The box is shared with other sessions, so wall times are noisy; medians are the fair read.

| | Stryker 4.16.0 | mutato (default) | mutato `--recheck` |
|---|---:|---:|---:|
| Wall time (runs) | 42.1 / 61.7 / 43.9 s | 9.8 / 10.4 / 11.0 s | 9.5 s |
| **Median wall** | **43.9 s** | **10.4 s** (~4.2× faster) | 9.5 s |
| Peak RSS | 415–429 MB | 211 MB | 202 MB |
| CPU time | ~287 s | ~35 s | — |
| Mutants generated | 604 | 336 | 336 |
| …compile errors / ignored | 79 / 82 | 0 / 0 | 0 / 0 |
| Tested (covered) | 433 | 326 | 326 |
| Killed (+timeout) | 397 + 9 | 307 | 309 |
| Survived | 27 | 19 | 17 |
| No coverage | 10 | 10 | 10 |
| **Score, no-cov in denominator** | **91.65%** | 91.4% | **92.0%** |
| Score, covered only | 93.8% | 94.2% | 94.8% |

The phases: Stryker ≈ 5 s build, ~4 s initial test run and mutant generation, ~30 s mutant testing.
mutato ≈ 6.5 s build (71%), 0.7 s coverage, **2.0 s** for 321 warm mutants (~35 ms each), and 5
cold `.cctor` mutants overlapped with that.

**The headline scores agree within half a point** (91.65% against 92.0%) once both use the same
denominator. Stryker headlines killed/(all valid mutants) and mutato headlines a covered score, so
the raw numbers on screen differ (91.65% and 94.2%). A user comparing the two tools' output
directly will see a 2.5-point gap that is only a difference of definition.

Stryker produces 268 more mutants, but 161 of them never run: 79 fail to compile and 82 are
dropped by its "block already covered" filter. Most of the compile errors come from name-based Linq
operators applied to non-Linq methods: `StringBuilder.Append`→`Prepend` (25) and `List.Count`→`Sum`
(20). mutato's operators are type-checked, so it emits none of these.

## Since mode (what their CI actually runs)

| Range | Stryker `--since` | mutato `--since` |
|---|---|---|
| PR #825 (one-line `new StringBuilder(markdown.Length)` change + Dependabot bumps) | **all 433 mutants retested, 42.7 s.** "Non-CSharp files in test project were changed" (a `.csproj` bump) | 0 of 42 mutants on changed lines, **7.0 s**, nothing to mutate |
| `b0d778d..HEAD` (#811–#825, 22 files) | **all 433 mutants retested, 42.8 s** (same reason) | **50 mutants, 8.2 s**, 89.8% |

Stryker's since mode is file-granular. Any change to a non-C# file in the test project (every
Dependabot bump of a test package) makes it retest everything. In this repo's history, most
commits to `src/` and `test/` are Dependabot bumps, so the CI job is effectively a full run
every time. mutato's since mode is line-granular and ignores project-file churn.

## Do the findings match?

Survivors were matched by file and line (`~/oss/scripts/cmp.py`).

**Shared (12 mutato survivors on lines where Stryker's equivalent mutant also survived):**
Converter `i + 1 < html.Length` arithmetic; `ActivityConfig` source name; four blockquote
`MarkdownFormatting.Wrap` strings; `AbstractListRenderer` 26/46/50 (string, `&&`→`||`,
`Any`→`All`); and the three `StringBuilderPool` mutants (the pool is a perf-only cache, so
these are equivalent). The two tools found the same weak spots.

**mutato-only (7):**

- **2 false survivors.** `MarkdownRenderer.cs:49` (`"table"`→`""`) and `:52` (`return null`) are
  inside `BuildDefaults`, which runs **only from a `static readonly` field initializer**. mutato
  counts the mutants as warm, but the initializer has already run once (unmutated) by the time a
  warm mutant is active, so the mutants never execute. **Stryker kills the shared one.**
  `--recheck` detects both ("2 mutant(s) only execute on first touch") and reroutes them to cold
  runs, where both are killed, at no measurable cost (9.5 s). The default run gives no hint that
  this happened. In the since run over #811–#825, these 2 are **2 of the 5 reported survivors**,
  on exactly the PR (#813, "pre-build default tag renderer maps") that a reviewer would be
  looking at.
- **4 `FirstOrDefault`↔`LastOrDefault` swaps** (blockquote `<p>`, table caption, `thead` rows,
  `<pre><code>`). Stryker applies `FirstOrDefault`→`First` at the same sites, which tests kill.
  These are genuine gaps: no test has two matching children.
- **1 arithmetic** at `MarkdownTableTagRenderer.cs:64` (`columnCount - alignments.Count`→`+`).
  Stryker's mutant at the same site failed to compile, so it never tested it.

**Stryker-only (15 survivors with no surviving mutato counterpart):**

| Shape | Count | Example | mutato status |
|---|---:|---|---|
| String constants inside C# patterns | 7 | `IElement {LocalName: "strong" or "b"}`, `is "ul" or "ol"` → `""` | ~~No operator.~~ **Since 2026-10-30, `--pattern-constants` (#454, opt-in) reaches all 7**; see [`PATTERN-OPERATORS.md`](wayfinder/PATTERN-OPERATORS.md) |
| Ternary condition forced false | 3 | `context.IsInList ? content : …` (Paragraph, list renderer ×2) | No mutant on a bare-bool ternary condition at the time. **Since #453 a bare-bool ternary is forced by default**; the two `IsInList` sites now survive as `ForcedConditional` (the third is a comparison condition, opt-in under `--force-conditionals`) |
| Removing a statement that calls a non-void method | 3 | `builder.Append(newLine);`, `builder.Clear();` ×2 | Opt-in `--call-removal` (#418) reproduces all three ([`CALL-REMOVAL.md`](wayfinder/CALL-REMOVAL.md)). The two `Clear()` removals are equivalent, because `Rent` and `Return` both clear |
| Other | 2 | `i++` removal (Converter:80); `<`→`>` (Converter:78) | mutato's `i--` and its comparison mutant at the same sites are killed |

The pattern-constant group is the most valuable thing mutato misses here. The blockquote renderer
matches `"em" or "i"` and `"strong" or "b"`, but the tests only use `<em>`/`<strong>`, so the `<i>`
and `<b>` branches are untested. Stryker finds that and mutato cannot.

**Net:** on overlapping code the findings match closely. mutato adds 5 genuine Linq/arithmetic gaps
and 2 false positives (with default settings). Stryker adds about a dozen genuine gaps, mostly from
three operator families that mutato does not ship by default.

## Adoption rough edges

1. **False survivors from static-initializer-only code without `--recheck`.** This is the
   correctness issue in the list above. A first-time adopter gets a wrong answer with no warning.
   It should be on by default, or the default run should detect "covered only during the
   baseline" and say so.
2. **Exit code 2 on any survivor, and thresholds are ignored** (#394, open). This repo gates on
   `break: 80`. Swapping in mutato as-is would **fail every CI run** (score 94%, but 19 survivors).
   `thresholds` in `.mutato/config.json` only change the colour of the summary.
3. **The first run picks the wrong TFM for its label and cache key.** From a clean checkout the first
   run prints `instrumented Html2Markdown.dll (net10.0)`, and later runs print `(net8.0)`.
   `TfmPolicy.Pick` matches the test assembly's `runtimeconfig.json`, which does not exist before
   the first build, so it falls back to the newest TFM, even though the tests project's TFM
   (`testsTf`, net8.0) is already known at that point. It was harmless here: the build actually
   compiled the net8.0 target and verdicts matched across runs. But the cache key and the
   obj-assembly path that is deleted to force the compile are derived from the wrong TFM, which is
   the shape that broke on #78. The fix is to fall back to `testsTf`'s major before falling back to
   "newest".
4. **`mutato init` ignores the existing `stryker-config.json`.** It discovers the project pair
   cleanly, but it does not carry over thresholds (95/85/80) or the since target (`develop`).
   It also prints a tip to `dotnet tool install dotnet-mutato`, which is not on nuget.org yet.
5. **No `--since` file-level ignore list.** Stryker users have `ignore-changes-in`. mutato doesn't
   need it here (line-granular diffing already ignores project files), but a migrating user will
   look for it.

What went smoothly: auto-discovery, auto-selection of the VSTest host for xUnit v2, the strong-named
multi-target library, the `Verify` snapshot quirk (handled automatically), and the
`TestPath` env-var fixture loading. There were no hangs, no timeouts and no respawns, and the run
was green first time.

## Reports

- mutato (`--recheck`): https://stu-devbox.mongoose-escalator.ts.net/2026-10-29-2320-html2markdown-mutato-recheck.html
- Stryker 4.16.0: https://stu-devbox.mongoose-escalator.ts.net/2026-10-29-2320-html2markdown-stryker-4-16.html

## Follow-up (2026-10-30): the rough edges, fixed

| # | Rough edge | Fix |
|---|---|---|
| 1 | False survivors without `--recheck` | Static-init-only helpers are now **routed cold at rewrite time** (below), so even `--no-recheck` kills both. The second baseline pass is also **on by default**. It stands down, and says so, only when the coverage pass alone exceeds 60 s (`--recheck` forces it, `--no-recheck` skips it). |
| 2 | Exit 2 on any survivor (#394) | 0 = completed, 1 = no trustworthy result, **2 = score below `thresholds.break`** (or `--threshold-break`), 130 = Ctrl-C. |
| 3 | Wrong TFM on the first single-pass run | `TfmPolicy` falls back to the tests project's TFM when no test build exists yet. The first run now instruments net8.0, and the second run reuses the build (1.0 s) instead of rebuilding. |
| 4 | `init` ignores `stryker-config.json` | `mutato init` detects it and offers to import it (`--from-stryker [path]` / `--no-stryker`). Every key it doesn't carry over is listed with the reason. |

What the second pass costs by default, measured with and without it on six targets (warm build cache, `-w 8`):

| Target | First-touch mutants rerouted cold | Score | Wall |
|---|---:|---|---|
| Html2Markdown | 2 | +0.6 pts | +0.3 s |
| Cake.Core | 6–7 | within noise | 86 s → 86 s |
| LunrCore | 0–5 | unchanged | ~9 s, unchanged |
| FusionCache (DI tests) | 3 | +0.6 pts | unchanged |
| SpackleNet | 0 (idempotent) | unchanged | unchanged |
| Shouldly | 80 | **+2.0 pts** (+39 kills) | **67 s → 108 s** |

The second pass itself is cheap. The cost is the cold full-suite run for each rerouted mutant,
which `FirstTouchScan` already caps to the cold budget. The rerouted count varies between
identical runs (LunrCore read 0, 5 and 1), but no score moved with it.

Adopter path, end to end, on a fresh clone: `mutato init --from-stryker` imports `since: develop`
and `thresholds` 95/80. `mutato` on `develop` reports nothing to mutate and exits 0. A feature
branch exits 0 at 80.0% and exits 2 at 66.7% ("below break (80%) · exit 2").

One semantic difference remains for imported thresholds. mutato's `break` compares against its
**covered** score, while Stryker counts no-coverage mutants in the denominator. The same `break`
is therefore slightly easier to clear under mutato (here 94.8% covered, against Stryker's
91.65%).

### Static-init-only routing (2026-10-30)

Recheck fixed rough edge 1 by measurement, which leaves two gaps: it stands down when the coverage
pass alone takes over 60 s, and its reroute count is nondeterministic. csc-mutato now settles
this shape statically. It computes, per compilation, the private functions reached only from
static initializers and static constructors (`StaticInitReach`) and routes their mutants cold
like `.cctor` mutants. `BuildDefaults` qualifies: it is private and its only callers are the two
`static readonly` initializers. See
[`DATA-TABLE-MUTANTS.md`](DATA-TABLE-MUTANTS.md#helpers-that-build-a-static-table-static-init-only-routing)
for the rule and what it refuses.

Measured on `b9f7c50`, Release builds, `-w 4`, three runs each, warm build cache, `TestPath`
set. "Before" is `0f839a6` (the base of this change).

| | before, `--no-recheck` | after, `--no-recheck` | after, default |
|---|---:|---:|---:|
| Cold runs | 5 | 7 | 7 |
| `MarkdownRenderer.cs:49` (`"table"`→`""`) | Survived | **Killed** | Killed |
| `MarkdownRenderer.cs:52` (`return null`) | Survived | **Killed** | Killed |
| Killed / Survived / NoCoverage | 307 / 19 / 10 | 309 / 17 / 10 | 309 / 17 / 10 |
| Wall (3 runs) | 5.62 / 5.53 / 5.39 s | 6.57 / 5.64 / 5.76 s | 5.82 / 5.97 / 5.83 s |
| **Median wall** | **5.53 s** | **5.76 s** (+0.23 s) | 5.83 s |

- **`--no-recheck` now gives the default run's answer.** All 336 verdicts are identical between
  every pair of the three `--no-recheck` runs and the three default runs. The only changes from
  before are the two false survivors becoming Killed.
- **Recheck has nothing left to find here.** The default run's second pass now reports "no
  first-touch-only mutants", where it used to reroute these two.
- **Cost:** two more cold full-suite runs (~2 s each, overlapped with the warm phase), about
  +0.2 s median wall, which is within this box's run-to-run noise.
