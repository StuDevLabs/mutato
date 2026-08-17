# Real-world run: Swashbuckle.AspNetCore (xunit.v3, WebApplicationFactory) — **streak run 3/4 re-pick #3, TRIPPED**

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — its test closure is C#-only, so the failing `FSharp.Core`
> bind the bug required cannot occur. It is a default-settings run, so it can still mis-score
> first-touch mutants in either direction. Both caveats, the exposure rule and the per-document
> verdict: [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are
> unaffected either way.**

Date: 2026-07-17. Target: **[domaindrivendev/Swashbuckle.AspNetCore](https://github.com/domaindrivendev/Swashbuckle.AspNetCore)**
@ `1928877a` — Swagger/OpenAPI tooling for ASP.NET Core, 5.5k★, active (pushed 2026-07-15),
CI green. Full clone at `~/conductor/workspaces/Swashbuckle-mutation-test`. Wayfinder
[#46 streak](https://github.com/slang25/mutato/issues/46) **run 3/4**, dimension **ASP.NET Core
integration suite** — third re-pick after `JasperFx/alba`
([#87](https://github.com/slang25/mutato/issues/87), worker base-dir + cold-hang), `FastEndpoints`
([#90](https://github.com/slang25/mutato/issues/90), target-owned Debug SOE + banner-digest gap)
and `Carter` ([#92](https://github.com/slang25/mutato/issues/92), worker deps-context).

**Outcome: TRIPPED → consecutive streak stays 0/4.** The run itself completed cleanly first try
(green baseline, 30 mutants, zero respawns/hard-kills, plausible 89.3%) — but **21 of the 27
warm mutants were scored by the [#110](https://github.com/slang25/mutato/issues/110)
passed-count gate's conservative guess, not by an observed test verdict**. Their coverage was
recorded under the runtime's `*` process sentinel ("exercised, but not by any attributable
test"), which the orchestrator scheduled as if it were a test uid; the warm host silently
matched nothing, ran **zero tests**, and the gate scored each mutant Killed with the
"possible test-id drift" note. A score where 70% of the warm verdicts are guesses is not an
honest score. **Fourth worker-fidelity defect exposed by this dimension — fixed inline**
(`Orchestrator`: `*`-covered mutants reroute to the **cold phase**), new `StartupCoverage`
fixture, revert-verified, **harness 42/42**.

## Setup (target-side yak-shaving, streak-neutral)

- `global.json` pins SDK **10.0.302** exactly (`allowPrerelease: false`) with resolver
  `paths: [".dotnet", "$host$"]` — machine had 10.0.301. Installed 10.0.302 into the repo's
  own `.dotnet` via `dotnet-install.sh` (the same path its CI uses). No repo modification.
- `npm install` in `src/Swashbuckle.AspNetCore.SwaggerUI` + `src/Swashbuckle.AspNetCore.ReDoc`
  (the IntegrationTests project embeds swagger-ui-dist / redoc bundles from `node_modules`).
- `dotnet tool restore` (Kiota + NSwag CLI clients for `CodeGenerationTests`) — without it 23
  code-generation tests fail.

## Pre-flight screen (per the #92/#123 standing rule)

- Debug build (`-f net10.0`): clean, 33 projects, 0 warnings.
- Full plain Debug run via the built test exe (`artifacts/bin/.../debug_net10.0`,
  `UseArtifactsOutput` layout): **238/238 green in 55.9s** on macOS after the tool restore.
  Playwright's chromium fixture self-installed without issue.

## Pair and run

- Target: `src/Swashbuckle.AspNetCore.Swagger` (the middleware: `SwaggerMiddleware`,
  options/extensions — 11 files, 440 LOC).
- Tests: `test/Swashbuckle.AspNetCore.IntegrationTests` — the real WebApplicationFactory/
  TestServer suite over `test/WebSites/*`, xunit.v3 3.2.2 (`xunit.v3.mtp-off` +
  `xunit.runner.visualstudio` 3.1.5), multi-TFM net8/9/10 (auto-TF picked net10.0), host
  auto-selected `xunit` (native in-proc).
- Plain first-try invocation, no steering flags.

First-try run: build+instrument 28.8s · baseline green (238) 60.4s · warm 6.5s
(27 covered @ ~588 ms/mutant, 0 coop-timeout / 0 hard-kill / 0 respawn) · cold 1 (+50.6s,
overlapped) · **total 146.3s**. Report: 30 mutants, 25 killed / 3 survived / 2 no-coverage,
**89.3% covered** — plus the tell:

```
note      : 21 would-be survivor(s) re-checked (covering tests under-ran); 21 still short
            → scored Killed, not Survived (possible test-id drift)
```

## The defect: `*`-sentinel coverage scheduled as a test uid

Manual worker probes (spawning `dotnet exec Mutato.Cli.dll --worker` and replaying `RUN`
commands against the instrumented build) pinned it down:

- All 32 *distinct real* covering uids in the coverage map matched discovery uids exactly —
  **no test-id drift at all** (the note's hypothesis was wrong for this suite).
- The 21 under-ran mutants were each covered by the literal uid **`*`** —
  `MutantContext.ResolveTest()`'s process sentinel, returned when
  `TestContext.Current?.TestCase?.UniqueID` is null. That is exactly where ASP.NET
  integration suites execute registration/startup code: `TestSite`/`TestApplication`
  (WebApplicationFactory) build and start hosts whose configure/middleware paths run on
  host/TestServer threads where xunit's ambient context doesn't flow.
- Control experiment: `RUN` with **no mutant active** for a `*`-covered mutant's uid set
  runs **0 tests** (the worker silently skips any uid it can't match — by design, see #110).
  So the scoped warm run could never observe these mutants; pre-#110 they'd have been false
  Survived, post-#110 they were blanket Killed. Both are guesses.

## The fix: `*`-covered mutants are not warm-schedulable → cold phase

`Orchestrator.RunAsync`, after `LoadCoverage`: any warm mutant whose covering set contains
`*` moves to the **cold list** — the same treatment as `.cctor` mutants, for the same reason
(the warm host cannot faithfully re-execute the covering context). The cold phase replays
the **full suite in a fresh process** with `MUTANT_ACTIVE_ID` set, so fixture/startup code
re-executes and the verdict is observed, not inferred — faithful even if startup code runs
once per process. Surfaced in the run summary:

```
N mutant(s) covered outside any test context (fixture/app-startup) → cold full-suite runs
```

New fixture `tests/fixtures/StartupCoverage` (class-fixture-constructed values: one pinned
by a test → must be Killed cold; one unpinned → must be an honest Survivor — pre-fix both
were gate-guessed Killed), revert-verified `StartupCoverageTests`, **harness 42/42**.

## Post-fix re-runs (validate the fix; do NOT count toward the streak)

Three post-fix runs (two plain, one `--timeout 60`), all: baseline green (238), reroute
note fires (**21 → cold**), no drift note, warm 6 + cold 22, total ~305-311s (cold
overlapped; up from 146s — the price of 21 observed full-suite verdicts).

- Plain defaults: **100.0% covered** (28 killed / 0 survived / 2 no-coverage), exit 0.
- `--timeout 60`: **96.4%** (27 / 1 / 2) — the two runs differ only in the
  `remove ThrowIfNull()` mutant, below.
- All three run-1 "survivors" resolved under observation:
  - `remove AddRange()` (PreSerializeFilters copy): its warm run **hangs outright** — zero
    results even at a 57s budget — in every post-fix run. Hard-kill → Killed is the
    *observed* conservative verdict (run 1's completed-Survived for the same mutant was an
    artifact of the pre-fix zero-test scheduling chaos).
  - `new UTF8Encoding(true)` (BOM): `*`-covered → cold; the full suite kills it (the
    code-generation clients choke on a BOM'd swagger.json).
  - `remove ThrowIfNull()`: **genuinely nondeterministic** — Killed by an observed test
    failure in one run (bail 0/1), Survived 21/0 in another. A state-dependent covering
    test in the target suite (SpackleNet-style wobble): streak-neutral, reported honestly
    per-run either way.

## Rough edges that are NOT mutato's

- None in setup: the target needed only documented steps (SDK pin install, npm, tool
  restore). The suite is exemplary — green first try, deterministic on macOS as a suite,
  in-memory hosts tear down cooperatively (zero warm respawn tail).
- One covering test's verdict for `remove ThrowIfNull()` wobbles run-to-run (target-owned
  state dependence, not an engine defect).

## Streak verdict

An engine fix was required → **mutato-introduced friction, streak stays 0/4**. The ASP.NET
Core integration dimension keeps its slot and re-picks a fresh repo
(scouted backup: `serilog/serilog-aspnetcore`). Post-fix Swashbuckle numbers validate the
reroute only. This dimension has now surfaced four distinct worker/scheduling fidelity
defects (base dir #87, cold-hang #89, deps-context #92, sentinel-coverage #123) — exactly
the audit value the streak map intends.
