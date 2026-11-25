# Range tables: a `||` chain of constant ranges, collapsed

Ticket: [#613](https://github.com/StuDevLabs/mutato/issues/613). Date: 2026-11-25. Raw output, the
scanner and the scripts are in [`experiments/E613_RangeTables`](../../experiments/E613_RangeTables)
(`run.sh` holds every command). Design: [`DATA-TABLE-MUTANTS.md`](../DATA-TABLE-MUTANTS.md#range-tables-a-table-spelled-as-a--chain-613).

## Verdict

**Default-on, no flag.** A `||` chain is a range table when every term is a range
(`x >= C1 && x <= C2`, any spelling, one lower and one upper bound) or a point (`x == C`), every
bound is a compile-time constant, every term tests one plain operand, and more than 8 terms are
ranges. It gets two `DataTable` mutants, `range table (N ranges) -> (1 entry)` and
`range table (N ranges) -> true`, instead of a Comparison, Logical and Equality mutant per term.
`--data-detail` brings the per-term mutants back as data coverage.

## Markdig before and after

Markdig `df722d0`, the sweep's `.mutato/config.json`, a first run (no history), 8 workers, on a
shared box under the timing lock (`~/.cache/perf-timing.lock`). Three runs:

| Run | CLI | Mutants | Killed | Survived | No coverage | Wall | CPU (user) |
|---|---|---:|---:|---:|---:|---:|---:|
| sweep r1 (`~/realworld/runs/sweep-1124/markdig-r1.*`) | `1a6e808` | 13,137 | 9,502 | 3,124 | 511 | 18:10 | 9,960 s |
| control, same clone as the PR run | `4a42a5c` (origin/main) | 13,137 | 9,504 | 3,122 | 511 | 18:46 | 10,257 s |
| **this PR** | `edad4a6` | **11,091** | 9,416 | **1,164** | 511 | 19:08 | 10,352 s |

- **Survivors 3,124 → 1,164** (−1,960, −63%); score of covered 75.3% → 89.0%.
- Inside the two tables, 2,052 mutants (2,050 per-term and the two functions' Return mutants)
  become 6: the four collapse mutants and the same two Return mutants. Outside the tables, every
  file's killed / survived / no-coverage counts are identical to the sweep's
  (`results/markdig-sweep-vs-613.txt`). Against the control, one file differs:
  `InlineProcessor.cs`, 2 mutants killed in the control and survived in both the sweep and this
  run, which is run-to-run noise (`results/markdig-base-vs-613.txt`).
- `IsRightToLeft`'s two mutants are **killed**, and by the tests that killed its 89 per-term
  mutants: `-> (1 entry)` by `ExtensionsGlobalization_Example001` (which killed the `|| -> &&`
  mutants), `-> true` by `Example002` (which killed `&& -> ||`, `<= -> >` and `== -> !=`). The
  table-level signal survives the collapse.
- `IsLeftToRight`'s two mutants **survive**. Its 1,891 per-term mutants had survived too,
  `|| -> &&` and `&& -> ||` included: no test asserts that function's result. Two survivors now
  say so, not 1,891.
- **Wall time does not move.** 19:08 against the control's 18:46 (+2%) and CPU +1%, inside the
  noise of a shared box. The 2,046 mutants removed were warm, nearly all survivors, and each ran
  the 2 to 4 fast tests that cover the tables. The gain is the report, not the clock.

## How often the shape occurs

`experiments/E613_RangeTables/scan` is a syntax-only Roslyn scanner. It reports every outermost
`||` chain with at least two range terms, as `exact` (every term a range or a point on one
operand) or `near` (a term that is neither, or a second operand). Two populations:

- **The sweep's targets.** The files each of the 14 sweep targets scored (the keys of its
  `~/realworld/runs/sweep-1124/<t>-r1.json`), joined to that run's verdicts by span.
- **Every C# repo cloned on this box**: 88 distinct origins under `~/repos`, `~/oss`,
  `~/realworld/clones` and the corpus caches, non-test sources only. Occurrence only, no verdicts.
  It adds one target with verdicts: Shouldly, whose `IsRtlChar` was scored by corpus-ab run
  `e553` (Shouldly `ff69151d`).

Every chain found, by its number of ranges (`results/wide-corpus-chains.tsv`; the same file in
several clones is one chain; `exact` and `near` together):

| Ranges | Chains | Where |
|---:|---:|---|
| 2 | 16 | ASCII letter, digit and hex classes (`c >= 'a' && c <= 'z' \|\| c >= 'A' && c <= 'Z'`) |
| 3 | 18 | the same, plus digits or `_` |
| 4–10 | **0** | |
| 11 | 1 | Shouldly `GraphemeClusterHelper.IsRtlChar` (Unicode RTL blocks) |
| 23 | 1 | Markdig `CharHelper.IsRightToLeft` (RFC 3454 D.1) |
| 293 | 1 | Markdig `CharHelper.IsLeftToRight` (RFC 3454 D.2) |

The chains split cleanly. Below 4 ranges, a chain is a character class written as logic. From 11
up, it is a Unicode table.

## What the collapse would hide, at each threshold

The sweep's verdicts for every mutant inside each chain's span (`results/kinds.tsv`). An *edge*
mutant moves one bound by one (`>= -> >`, `<= -> <`): killing it means a test pinned that exact
edge. The *broad* rest (`>= -> <`, `<= -> >`, `&& -> ||`, `|| -> &&`, `== -> !=`) makes the
predicate wrong for a whole run of values.

| Chain | Ranges | Points | Edge killed / survived | Broad killed / survived | No coverage |
|---|---:|---:|---:|---:|---:|
| Markdig `IsLeftToRight` | 293 | 67 | 0 / 586 | 0 / 1,306 | 0 |
| Markdig `IsRightToLeft` | 23 | 11 | 0 / 46 | 89 / 25 | 0 |
| Shouldly `IsRtlChar` (e553) | 11 | 0 | 0 / 19 | 41 / 0 | 6 |
| 14 sweep chains of 2–3 ranges (Cronos, Fluid, NodaTime, Scriban, Superpower, YamlDotNet) | 2–3 | 0–4 | **32** / 39 | 156 / 16 | 2 |

So the threshold choice comes down to this:

- **N ≤ 3** would collapse the 14 small chains, where the tests pin real edges (32 edge kills,
  e.g. YamlDotNet's `IsDigit` 6 of 6). Too low.
- **4 ≤ N ≤ 11** collapses exactly the three tables and nothing else. Inside them, 0 of 651 edge
  mutants were killed. All 130 kills were broad, and every broad kill went one of two ways: the
  table read false for a member (`|| -> &&`), or true for a non-member (`&& -> ||`, `<= -> >`,
  `== -> !=`). Those are the two collapse mutants, `-> (1 entry)` and `-> true`.
- **12 ≤ N ≤ 23** would leave Shouldly's 11-range table per-term: 19 more edge survivors.
- **N > 23** would leave Markdig's `IsRightToLeft` per-term: 71 survivors.

Any N from 4 to 11 fits the data. The collapse reuses the collection tables' bound,
`DataTableMinElements` (a table is more than 8 entries), so one number says where data starts.
Points don't count toward N, so a chain of `c == 'a' || c == 'b' || …` stays per-term: it is a
character set, and nothing in the corpus says it behaves like a table.

## Hidden real survivors elsewhere

None on the 14 sweep targets: their only chains over 8 ranges are Markdig's two. Outside the
sweep, the one other table is Shouldly's `IsRtlChar`. Its 19 survivors are all edge flips of
Unicode block bounds; its 41 kills are broad and stand behind the two collapse mutants.

A catalog A/B confirms the scan on three targets (`spot.sh`: instrument and baseline only, the
control CLI against the PR's, `results/spot-catalogs.txt`):

| Target | Mutants A → B | Cells (file × category) that differ |
|---|---|---|
| Shouldly `ff69151d` | 2,866 → 2,803 | `GraphemeClusterHelper.cs` only: Comparison 98 → 54, Logical 46 → 25, DataTable 0 → 2 (`IsRtlChar`, 11 ranges) |
| YamlDotNet `4f7e6e3` | 4,317 → 4,317 | none |
| Scriban `2c2dc65` | 8,109 → 8,109 | none |

YamlDotNet's baseline was red in this clone (two `ConformsWithYamlSpec` cases find no spec data:
the test-suite data isn't in a plain clone). The catalog is written before the baseline, so the
comparison still stands.

## Not covered

- The **pattern spelling**, `c is >= 'a' and <= 'z' or >= 'A' and <= 'Z'`: the scanner doesn't
  count it and the rewriter doesn't collapse it.
- A chain with **one foreign term** (`IsLatinDigit(ch) || ch >= 'a' && …`): it stays per-term.
  Every such chain found has 2 or 3 ranges.
- **F#**: `RewriteCore.fs` has no collapse HOM for collections either, and says so.
