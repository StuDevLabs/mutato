# E37 — what does an FCS type-check cost inside an instrumented build?

**Question** (wayfinder #185): the F# MVP parses only. Several roadmap rows — the
composition-operand swap and the same-type argument swap above all — are gated on types.
What does a full `CheckFile`/`ParseAndCheckProject` pass per compile cost, and is it
acceptable?

**Verdict: measured, and the tier is not worth building.** Findings and the decision are
written up in [`docs/FSHARP-TYPED-TIER-COST.md`](../../docs/FSHARP-TYPED-TIER-COST.md).
Headline: a typed pass costs about one whole `fsc` compile (0.74–1.86×, 7–11× parse-only),
while the fsc backstop already rejects type-invalid swaps — every one blamed on the
mutated line, all of them in a single probe pass.

## Parts

| file | what it does |
|---|---|
| `Probe/` | one binary, two modes. **capture** — behaves like `fsc` (the `DotnetFscCompilerPath` seam `fsc-mutato` uses), dumps the exact argv the `Fsc` task hands the compiler into `$FSC_ARGV_DUMP`, forwards to the real fsc. **`--measure <dump> <mode>`** — replays one captured compile through FCS and times it (`parse` / `project` / `symbols` / `perfile`, each with a `-lean` variant). |
| `run.sh` | replays every captured compile through all modes, one process per measurement, plus a real-fsc baseline for the denominator. |
| `blame.py` | the counter-measurement: swaps the operands at real Giraffe composition sites, compiles with the real fsc, and records **where** the diagnostics land — because a syntactic proxy under the backstop is only viable if the error is attributable to the mutated span. |
| `InlineBlame/` | the one shape that escapes it: a composition inside a generalised binding blames the *call site*, in another file. Two files, built by hand — see the doc. |

## Reproducing

```bash
dotnet build experiments/E37_FscCheckCost/Probe/Probe.fsproj -c Release

# capture production argv (one dump per fsc invocation in the graph)
export FSC_REAL_DLL=/usr/local/share/dotnet/sdk/10.0.302/FSharp/fsc.dll
export CSC_REAL_HOST=$(which dotnet)
export FSC_ARGV_DUMP=$PWD/experiments/E37_FscCheckCost/argv
rm -rf ~/conductor/workspaces/Giraffe/src/Giraffe/{obj,bin}
dotnet build ~/conductor/workspaces/Giraffe/src/Giraffe/Giraffe.fsproj -c Debug -f net9.0 \
  /p:DotnetFscCompilerPath="$PWD/experiments/E37_FscCheckCost/Probe/bin/Release/net10.0/fsc-checkcost.dll"

bash experiments/E37_FscCheckCost/run.sh      # the cost matrix
python3 experiments/E37_FscCheckCost/blame.py # the attribution counter-measurement
```

`argv/` and `scratch/` are generated and gitignored; `results.tsv` and
`blame-results.txt` are the recorded output of the run the doc reports.
