# E37 — what does an FCS type-check cost inside an instrumented build?

**Question** (wayfinder #185): the F# MVP parses only. Several roadmap rows — the
composition-operand swap and the same-type argument swap above all — are gated on types.
What does a full `CheckFile`/`ParseAndCheckProject` pass per compile cost, and is it
acceptable?

**Verdict (2026-08-03): measured, and the tier is not worth building.** Findings and the
decision are written up in
[`docs/FSHARP-TYPED-TIER-COST.md`](../../docs/FSHARP-TYPED-TIER-COST.md). Headline: a typed
pass costs about one whole `fsc` compile (0.74–1.86×, 7–11× parse-only), while the fsc
backstop already rejects type-invalid swaps — every one blamed on the mutated line, all of
them in a single probe pass.

**Reopened 2026-08-04 by the `warm` mode below** ([`results-warm.tsv`](results-warm.tsv)).
Every number above is one process, cold, one check — so none of them prices the *loop*,
and the "7–11× parse-only" denominator is a bare `ParseFile` loop rather than the
collection phase the engine actually runs. Measured warm: the typed check is **0.5–1.6× the
untyped collect we already pay**, a re-check after a re-splice is **2–30× cheaper than the
fsc probe compile it would replace**, and FCS's diagnostics land on the **same
file/line/column as fsc's** on 41 of 41 errors in mutated `.fs` files. It also surfaced a
production defect (`.fsi` relocation, see below).

## Parts

| file | what it does |
|---|---|
| `Probe/` | one binary, two modes. **capture** — behaves like `fsc` (the `DotnetFscCompilerPath` seam `fsc-mutato` uses), dumps the exact argv the `Fsc` task hands the compiler into `$FSC_ARGV_DUMP`, forwards to the real fsc. **`--measure <dump> <mode>`** — replays one captured compile through FCS and times it (`parse` / `project` / `symbols` / `perfile`, each with a `-lean` variant, plus `warm`). |
| `run.sh` | replays every captured compile through all modes, one process per measurement, plus a real-fsc baseline for the denominator. |
| **`warm` mode** | the loop rather than the one-shot: one `FSharpChecker` checks the original project, splices with the **production** `RewriteCore.Run`, then re-checks the mutated project — first pass, cached pass, and after a re-splice — against a real `fsc` compile of the same mutated argv in the same process. This is what prices the C#-style architecture, where one checker serves both the candidate collector and the blame loop (`Backstop.cs` does exactly that on a `CSharpCompilation`). Recorded in `results-warm.tsv`. |
| `blame.py` | the counter-measurement: swaps the operands at real Giraffe composition sites, compiles with the real fsc, and records **where** the diagnostics land — because a syntactic proxy under the backstop is only viable if the error is attributable to the mutated span. |
| `InlineBlame/` | the one shape that escapes it: a composition inside a generalised binding blames the *call site*, in another file. Two files, built by hand — see the doc. |

## Reproducing

```bash
dotnet build experiments/E37_FscCheckCost/Probe/Probe.fsproj -c Release

# capture production argv (one dump per fsc invocation in the graph)
export MUTATO_REAL_FSC=/usr/local/share/dotnet/sdk/10.0.302/FSharp/fsc.dll
export MUTATO_DOTNET_HOST=$(which dotnet)
export FSC_ARGV_DUMP=$PWD/experiments/E37_FscCheckCost/argv
rm -rf ~/conductor/workspaces/Giraffe/src/Giraffe/{obj,bin}
dotnet build ~/conductor/workspaces/Giraffe/src/Giraffe/Giraffe.fsproj -c Debug -f net9.0 \
  /p:DotnetFscCompilerPath="$PWD/experiments/E37_FscCheckCost/Probe/bin/Release/net10.0/fsc-checkcost.dll"

# Fantomas.Core, for a second (signature-file-bearing, 15K-line) target
rm -rf ~/conductor/workspaces/fantomas/{artifacts/obj,artifacts/bin}/Fantomas.Core
dotnet build ~/conductor/workspaces/fantomas/src/Fantomas.Core/Fantomas.Core.fsproj -c Debug \
  /p:DotnetFscCompilerPath="$PWD/experiments/E37_FscCheckCost/Probe/bin/Release/net10.0/fsc-checkcost.dll"

bash experiments/E37_FscCheckCost/run.sh      # the cost matrix
python3 experiments/E37_FscCheckCost/blame.py # the attribution counter-measurement

# the loop, per target (writes fcs-errors.txt + fsc-output-N.txt into scratch/warm/<t>/)
probe=experiments/E37_FscCheckCost/Probe/bin/Release/net10.0/fsc-checkcost.dll
for t in Giraffe Fantomas.Core; do
  dotnet $probe --measure "$PWD/experiments/E37_FscCheckCost/argv/$t.argv.json" warm
done
```

`argv/` and `scratch/` are generated and gitignored; `results.tsv`,
`results-warm.tsv` and `blame-results.txt` are the recorded output of the runs the docs
report.

## The `.fsi` defect this turned up

`warm` diffs FCS's diagnostics against the real fsc's on the same mutated sources. On
Fantomas.Core fsc reported **10 `FS0240`s that FCS did not**, all on signature files:

```
Fantomas.Core/CodeFormatter.fsi(1,1): error FS0240: The signature file 'CodeFormatter'
does not have a corresponding implementation file.
```

`RewriteCore` relocates only `.fs` into `obj/…/mutants` (`isSourceArg a && a.EndsWith ".fs"`)
and leaves `.fsi` at its original path — and **fsc pairs a signature with its implementation
by directory + basename**. Isolated three ways in `scratch/fsi-isolate`:

| argv | result |
|---|---|
| baseline, original paths | exit 0, no `FS0240` |
| one `.fs` relocated **verbatim**, `.fsi` left in place | exit 1, `FS0240` |
| **both** `.fs` and `.fsi` relocated together | exit 0, no `FS0240` |

Live consequence, building Fantomas.Core through `fsc-mutato` itself: the errors are in
files that hold no mutants, so the backstop takes the unattributable path and
**`BAIL to pass-through — error outside mutated files`** — zero mutants, silently, on any
F# project that uses signature files. The fix is to mirror a relocated `.fs`'s `.fsi`
alongside it and rewrite that argv entry too.
