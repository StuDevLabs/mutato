# Roadmap — .NET mutation testing tool

_Written 2026-07-02, after E29. Supersedes the "Critical path" section of [HANDOFF.md](HANDOFF.md),
which predates the front-end promotion to `src/` and the E28/E29 host work._

## Where we actually are

The **engine is done and proven on real code**. Recapping honestly, because it changes what's next:

- **Source front-end is productized** — `csc-mutato` (`src/Mutato.CscWrapper`) is the only front-end;
  Cecil IL weave is retired. Mutants are valid-by-construction, Release-safe, exact source spans.
- **Runner is done** — coverage-filtered warm-pool, N-worker sharding, adaptive timeouts,
  crash-respawn, loop/recursion/`.cctor` hazard hardening, cooperative time guards.
- **Two hosts, auto-selected** — xUnit v3 worker + framework-agnostic MTP host (xUnit v3 + TUnit),
  full-Polly parity.
- **Reports** — Stryker-schema JSON/HTML, live dashboard/SSE, source-mapped survivor diffs.
- **CLI already takes `.csproj`** for `--project`/`--tests-project`, auto-detects TFM, builds
  incrementally, locates assemblies.
- **Proven** — full Polly.Core (~1008 mutants, ~2–3 min, ~72–73%), matches Stryker's gaps.

So this is **not** a "finish the engine" roadmap. Everything below is what stands between "works on
our machine on Polly" and "a stranger runs it on their repo in CI."

---

## Milestone 1 — Ship it (make a stranger able to run it) — ✅ DONE (2026-07-02)

_Highest leverage. The engine is invisible until this exists._

1. ✅ **`dotnet tool` packaging.** `PackAsTool` on `Mutato.Cli` (`PackageId=dotnet-mutato`,
   command `mutato`). The `csc-mutato` apphost + its `runtimeconfig`/`deps` and `Mutato.Runtime`/
   `Mutato.Testing` travel in `tools/<tfm>/any/` (they land in publish output via the
   ProjectReference, so no custom pack target is needed). Verified: `dotnet tool install` → `mutato`
   builds the target through the bundled wrapper and runs end-to-end. **Gotcha:** the
   `Microsoft.Testing.Platform` reference makes the SDK infer a test app and force `IsPackable=false`
   — overridden explicitly. **Caveat (→ M4):** the `csc-mutato` apphost is native, so a packed tool is
   RID-specific to the machine it was packed on; cross-platform packaging is follow-up.
2. ✅ **Auto-wire the csc hook.** Already handled by the CLI (`CscToolPath`/`CscToolExe` +
   `MUTATO_ONLY` scoping to the target assembly only); zero-config confirmed via the sample and Polly.
3. ✅ **Config file** (`mutation-config.json`, or `--config <file>`): project/tests, filter, workers,
   timeout, host, tf, numeric-literals, json/html, thresholds. CLI flags override it; relative paths
   resolve against the config's directory. (`src/Mutato.Cli/MutationConfig.cs`.) Operator/line
   excludes are deferred to **M3** (mutant control). Thresholds gate the exit code since **M2** item 5.
4. ✅ **First-run UX**: `mutato` with no project/tests args auto-discovers the target+test pair under
   the CWD (test project = `IsTestProject`/test-framework package/name; target = its single non-test
   `ProjectReference`), or lists candidates. (`src/Mutato.Cli/ProjectDiscovery.cs`.)

**Exit criteria — met:** `dotnet tool install`, `cd sample`, `mutato` → discovery → score + HTML/JSON,
no env vars, no hand-built DLL paths.

> **Adoption ergonomics — ✅ shipped 2026-07-03:** [ERGONOMICS.md](ERGONOMICS.md) — `Mutato.Testing`
> hooks package (buildTransitive marker, kills the deps.json patch + CS8002 friction) + RID-split
> `dotnet-mutato` tool (.NET 10 platform-specific tool packages, closes the M1 RID caveat) +
> `mutato init` + `/t:Mutate`. This also closes M1's cross-platform packaging caveat.
> _Later the same day the runtime-delivery concern dissolved entirely: csc-mutato now injects the
> runtime source into the target, and `MutantContext` copies share state via corlib state cells
> (see ERGONOMICS.md's supersession note) — no dll deployment or deps.json involvement at all._

## Milestone 2 — CI-grade ergonomics

_What turns a score into a gate people trust in a pipeline._

5. ✅ **Thresholds → exit codes** (#394). Exit 2 when the score is below `thresholds.break` or
   `--threshold-break` (Stryker's name); survivors alone exit 0, 1 is "no trustworthy result", 130 is
   Ctrl-C. `high` stays config-only — it colours the summary and gates nothing, so it has no flag.
6. **Incremental / diff mode.** Mutate only files changed vs a git ref (`--since main`). This is the
   standard Stryker PR workflow and the difference between "3-minute Polly run" and "usable on every
   PR." Reuse the existing coverage map; scope mutant selection to changed spans.
7. **Baseline / score comparison.** Persist a run and diff the next against it (new survivors,
   score delta) — the reporting half of diff mode.

## Milestone 3 — Mutant control & correctness of scope

8. **Per-operator + file/line excludes**, and inline `// mutate disable [next-line]` comments
   (Roslyn trivia — cheap on the source front-end, and a genuine advantage over the old IL path).
9. **Equivalent-mutant story.** At minimum a suppress-list; ideally flag likely-equivalents
   (the `i=1`→`i=0` class we already know we produce). Reduces survivor-review fatigue.

## Milestone 4 — Breadth

10. **Per-TFM out-of-process workers.** The CLI is `net10.0` (for `Assembly.SetEntryAssembly`) and
    roll-forward-hosts net8/net9 test assemblies — usually fine, but not running tests on their own
    runtime. Make workers separate per-TFM processes so the CLI's TFM stops constraining coverage.
11. ✅ **VSTest adapter host (E33, 2026-07-13)** — supersedes the planned MSTest shim by covering the
    whole VSTest-only population at once (`src/Mutato.Cli/VsTestWorker.cs`, auto-selected LAST via
    `HostSelect.Auto`). Loads the `*.TestAdapter.dll` beside the tests in-process (no
    vstest.console/testhost) and drives `ITestExecutor.RunTests` behind the same COVER/RUN/RES
    protocol: discovery once, cached-TestCase re-runs at 0.5–2 ms, serial execution
    (runsettings) with RecordStart/RecordEnd-bracketed coverage attribution, and a dedicated cold
    one-shot worker mode (a VSTest app's generated `Main` is empty, so `dotnet exec` would score
    every cold mutant Survived). Covers xUnit v2, NUnit (incl. adapter 5.x whose stray
    Microsoft.Testing.Platform.dll must not route to MTP), and classic MSTest. An MTP-mode MSTest
    `FrameworkShim` remains a possible later nicety.

## Milestone 5 — Performance lever (opportunistic) — ✅ DONE (2026-07-02)

12. ✅ **Direct-host (E29) promoted as opt-in `--host tunit-direct`** (`src/Mutato.Cli/TUnitDirectWorker.cs`).
    Drives TUnit's source-generated delegates directly — no per-RUN MTP pipeline — behind the SAME
    COVER/RUN/RES protocol, so the orchestrator (coverage, sharding, adaptive timeout/budget/deadline,
    respawn) is unchanged. Discovery once; we own the loop so coverage attribution is a direct
    `MutantContext.CurrentTest` write. **Correctness-first**: it feature-detects anything it can't host
    faithfully — non-`[Arguments]` data sources, ANY lifecycle hook / property injection / dynamic
    tests / global initializers, non-parameterless test ctors — and falls back to the **MTP host**
    wholesale for that run (deterministic, so the whole pool agrees). **Measured:** sample (fast TUnit
    suite) `81 → 7 ms/mutant` (~11.5×), identical verdicts (22 killed / 100%); Polly.Core TUnit port
    (uses `[MethodDataSource]`) → detected + fell back → correct **78.3%** on RetryHelper (= MTP/xUnit
    verdict; the direct path alone would be 54.5%). Kept opt-in, NOT auto-selected.

13. ✅ **Engine-grade data-source expansion** (the deferred "engine-grade" half — done same day).
    Any TUnit `IDataSourceAttribute` (`[MethodDataSource]`, custom generators) is expanded through
    its OWN `GetDataRowsAsync(DataGeneratorMetadata)` — the same contract TUnit's TestBuilder uses —
    fed a minimal metadata (test-parameter kind + the entry's `MethodMetadata` + a fresh builder
    context). Rows are captured as deferred `Func<Task<object?[]>>` factories and invoked per run
    (fresh args, matching the MTP host's regenerate-under-mutant behaviour → verdict parity).
    **Result: the ENTIRE Polly.Core TUnit port now runs directly, zero fallback** — scoped
    RetryHelper `78.3%` (= MTP; the 5 `[MethodDataSource]` kills recovered) at ~10 ms/mutant vs the
    MTP host's ~279; **full 353-mutant run `76.2%` (= MTP's 76.0%), 65 s vs 82 s**. On Polly-shaped
    async suites the per-mutant win is ~1.9× (test time dominates); on fast unit suites it's ~11×.

    _Remaining follow-up:_ constructor/class-data-source injection, property injection, and lifecycle
    hooks still trigger the wholesale MTP fallback (a suite with ANY incompatible class falls back
    entirely — there's no per-class hybrid). Those are the next expansion targets if needed.

14. ✅ **Bail-on-first-failure in all warm hosts** (2026-07-04). One failing covering test = killed,
    so the rest of the RUN is waste. tunit-direct already bailed (we own the loop); xUnit host now
    cancels its pipeline CTS + poisons the woven deadline on the first `ITestFailed`; MTP host passes
    the shim's fail-fast option (TUnit `--fail-fast`) + the deadline poison. **Measured (slow-suite
    A/B, 22 killed mutants):** xUnit host 277→84 ms/mutant, MTP host 328→~100 ms/mutant (~3.3×);
    verdict parity everywhere. **Correctness trap found + fixed:** a TUnit fail-fast abort can tear
    the session down before the failing result reaches the consumer AND before the exit code reflects
    it → flaky spurious SURVIVED. Guard: a genuine survivor must pass ALL requested covering tests —
    any zero-failure run with `Passed < requested` re-runs once without fail-fast (rare, definitive).
    Packed/multi-mutant runs were assessed and rejected for now: both discover-once (tunit-direct)
    and MTP server mode attack the same fixed cost more cleanly.

## Polish (ongoing)

- Real user-facing README / docs (the current README is a spike log).
- **Close the last open validation:** full-Polly measurement of the time-guard respawn-tail
  reduction (126 timeout/crash → ?), now that the test-project auto-wrap is wired.
- Report quality: survivor-diff precision residue (compound expressions / lowered operators — needs
  the optional Roslyn-alignment pass), dashboard polish.

---

## Recommended order & why

**1 → 2 → 3** is the spine: nobody adopts an unpackaged tool (M1), nobody keeps it without a CI gate
and diff mode (M2), nobody trusts the gate without exclude/suppress control (M3). **M4** widens the
addressable repos once the core loop is adoptable. **M5** (done) is a real speedup but only for
fast-unit-test suites (the discover-once lever); it stays opt-in and falls back to MTP otherwise.

~~Suggested first slice: **Milestone 1**~~ **M1 shipped 2026-07-02** (packaging + config + discovery).
Next slice: **Milestone 2 (thresholds → exit codes, then `--since <ref>` diff mode)** — the config
already carries `thresholds`; wiring the break gate to a non-zero exit is a few lines, and diff mode
is what makes a full run cheap enough for every PR.
