# Real-world run: Nerdbank.MessagePack (xUnit v3 / MTP)

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — it carries F# dependencies but ran before the `vstest` host
> existed, so the host leg is absent. It is a default-settings run, so it can still mis-score
> first-touch mutants in either direction. Both caveats, the exposure rule and the per-document
> verdict: [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are
> unaffected either way.**

Date: 2026-07-09. Target: **AArnott/Nerdbank.MessagePack** — a high-performance MessagePack
binary serializer for .NET (Andrew Arnott), built on top of **PolyType** (the shape provider we
tested separately). Full clone at `~/conductor/workspaces/mutation-testing-play/Nerdbank.MessagePack`.

## Target profile — a new domain: a Span/ref-struct binary serializer

- **Library** `src/Nerdbank.MessagePack/Nerdbank.MessagePack.csproj` targets
  `net8.0;net9.0;net472;netstandard2.0` — **note: no net10.0**. `AllowUnsafeBlocks`,
  `ProduceReferenceAssembly=true`, strong-named, `AnalysisLevel=latest` + `EnforceCodeStyleInBuild`,
  a centralized repo-root `obj/` via `BaseIntermediateOutputPath` in `Directory.Build.props`, and
  **Nerdbank.GitVersioning** (`version.json`). ~36k LOC of encode/decode: `MessagePackReader`/
  `Writer`, `MessagePackPrimitives.Readers/Writers`, `Sequence`/`SequenceReader`, `SipHash`,
  hardware-accelerated converters, string interning.
- **Tests** `test/Nerdbank.MessagePack.Tests` target `net8.0;net9.0;net10.0`,
  **xunit.v3.mtp-v2 3.2.2** (+ `Xunit.Combinatorial`, `PolyType.TestCases`, an F#-referencing
  shared-test-case project). `global.json` pins SDK `10.0.301` + `test.runner = Microsoft.Testing.Platform`.
  Pristine suite: **4161 tests green, 570 skipped** (F# delegate cases — "Delegates cannot be
  serialized") in ~2.5 s on net10.
- Firsts: first **binary-serializer** target, first target **built on the PolyType source
  generator** (a heavy incremental generator in the compile), and the **library maxes out below
  the test runtime** (lib net9 max, tests run net10) — a very common asymmetry we hadn't hit head-on.

## Result

Full library, auto-detected TFM (target **net9.0**, tests **net10.0**), host mtp (auto), 11 workers:

| mutants | killed | survived | no-coverage | covered score | overall | baseline | wall |
|---|---|---|---|---|---|---|---|
| 3545 | 2157 | 615 | 773 | **77.8%** | 60.8% | 4161 green | **95.4 s** |

3484 warm / 61 cold(.cctor). Phases: build 35.3 s · coverage 2.1 s · warm 47.1 s · cold +11 s
(overlapped). **No reverts, no false kills, baseline green first try** — only Killed / Survived /
NoCoverage statuses in the report. 3 cooperative-timeout + 11 hard-kill hang mutants (infinite loops
from `Ensure()`/`EnsureMore()` buffer-growth removal and loop-bound `<`→`<=` flips) were all caught
cleanly by the outer timeout + worker respawn (11 respawns, 0 crashes leaking out). Survivors are
genuine, domain-typical mutation signal: `destination.Length < bytesWritten`→`<=` buffer-capacity
checks the tests never undersize, `Assumes.NotNull`/defensive `Ensure` block-removals, and
exception-message string mutants. The engine handled the unsafe / `Span<byte>` / ref-struct-heavy
code and the PolyType generator in the instrument compile without issue.

## Rough edges

### RE-1 (engine/CLI bug — FIXED) — an explicit `--tf` naming the *test* runtime silently mis-derives the target's obj path → warm re-runs fail with "no mutant catalog"

The reproducer that started it: `mutato --tf net10.0 …` (net10.0 = the test suite's runtime, which
is what the `--tf` help text invites — "matched to the test assembly's runtime"). The **library**,
though, only builds `net8.0;net9.0;net472;netstandard2.0`; a net10.0 test project referencing it
compiles it as **net9.0** via MSBuild ProjectReference nearest-TFM negotiation. mutato forces the
target's `Csc` to re-run each pass by **deleting the target's obj-level assembly**, and it derived
that path straight from `--tf`:

```
objDll = <intermediate>/Debug/net10.0/Nerdbank.MessagePack.dll   // phantom — never produced
```

- **First run (cold obj)** worked: the phantom path just wasn't there (`! target obj assembly not
  found …`), and since the real net9.0 Debug obj was also cold, the build compiled it fresh →
  csc-mutato fired → catalog produced.
- **Second (and every warm) run failed hard**: the *real* `Debug/net9.0/…dll` is now up-to-date,
  but mutato only tries to delete the phantom `net10.0` path, so `CoreCompile` is skipped as
  up-to-date, csc-mutato never runs, and the build emits no mutant catalog:
  `single-pass build produced no mutant catalog — the target's compile was skipped as up-to-date`.

So a completely valid, common invocation is a one-shot: it works once from clean and then bricks on
every iterative re-run until a `clean`. (`ProduceReferenceAssembly=true` makes this class of
"delete the impl dll to force a recompile" trick extra fragile, but the root cause here is purely
the TFM mismatch — auto-detect, which routes through `PickTf` and correctly picks net9.0, was fine
throughout.)

**Fix** (`src/Mutato.Cli/BuildTooling.cs` `ResolveTargetTf`, wired into both branches of
`Orchestrator.cs`): an explicit `--tf`/config tf is now honoured only if the **target** genuinely
produces it; otherwise it's clamped to the target's nearest compatible TFM (highest `netN.M` with
major ≤ requested), with a clear note:

```
! target has no net10.0 build; instrumenting its nearest TFM net9.0 (target TFMs: net8.0;net9.0;net472;netstandard2.0)
```

Verified: `--tf net10.0` now maps to net9.0 and succeeds **repeatably** on warm obj (was: run 1 ok,
run 2 "no mutant catalog"). Engine regression harness still 14/14. No engine-fixture change — this
is CLI TFM resolution, not the rewriter; the harness deliberately shells out to the CLI rather than
linking it, so the fix is pinned by the live reproduction rather than a linked unit test.

## Takeaways

- Engine is solid on a genuinely new domain (branch-dense unsafe binary I/O + PolyType generator):
  clean baseline, no reverts/false-kills, hang mutants contained by timeout+respawn, 77.8% covered.
- The one real rough edge is a packaging-shape mismatch, not a rewriter bug: **whenever a library
  targets below its test project's runtime** (extremely common — `netstandard2.0;net8.0;net9.0`
  libs with net10 tests), an explicit `--tf <test-runtime>` used to mis-path the target and brick
  iterative runs. Now clamped. Auto-detect was always correct.
</content>
</invoke>
