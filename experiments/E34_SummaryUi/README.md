# E34 — end-of-run summary redesign (settled: variant "bars")

Two-round design prototype for the CLI's end-of-run summary, replacing the flat
`mutants/score/workers/phases` lines. Round 1 compared three structurally
different shapes (scorecard panel / ledger / tiles) — the **ledger** skeleton
won. Round 2 tried four ledger variants (B1 plain, B2 badge, B3 bars, B4
compact) printed stacked by real runs — **B3 "bars"** won: both outcomes and
phases render as right-scaled bar charts with aligned number columns, phases
carrying their % of wall, so "where did the mutants land" and "where did the
time go" are one-glance reads.

The shipped renderer is `SummaryRenderer` in `src/Mutato.Cli/Presentation/RunSummary.cs`
(per-mutant detail lives in the HTML report, not stdout). This project stays as
a preview harness — it renders that same renderer with sample data (a rough
54.5% hang-heavy run and a clean 92.7% run), so future summary tweaks can be
eyeballed without a full mutation run:

```
dotnet run --project experiments/E34_SummaryUi          # color, both datasets
dotnet run --project experiments/E34_SummaryUi -- plain # plain-mode (piped/CI) rendering
```
