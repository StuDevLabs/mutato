# .NET Mutation Testing (prototype)

A prototype .NET mutation-testing engine that injects mutants by **rewriting source at compile
time**: a transparent `csc` wrapper (`csc-mutato`) intercepts the real compiler invocation inside the
normal MSBuild build, applies a **type-aware Roslyn schemata rewrite** to the sources, and hands
them to the real csc — so every mutant is woven into one instrumented copy of the target assembly,
the IL is **valid by construction**, and the active mutant is flipped by writing a single static
field. One recompile total, no recompilation per mutant. **MTP-first**, with xUnit v3 and TUnit
warm hosts. Suites run through Microsoft.Testing.Platform (TUnit, xUnit v3 on
`xunit.v3.core.mtp-v2`), xUnit v3's native runner, or — as the last-resort fallback — an
**in-process VSTest adapter host** (E33) that covers **VSTest-only** projects (xUnit v2, NUnit,
classic MSTest) by loading the `*.TestAdapter.dll` beside the tests directly: no vstest.console,
no testhost, 0.5–2 ms per scoped re-run, serial execution for exact coverage attribution. A
project deploying no runner at all is rejected up front with a message naming the framework and
the cheapest runner to add.

> **History:** the approach was proven in three generations — a Harmony runtime-detour prototype
> (E1–E14), then a Mono.Cecil static IL weave (E15–E25), and finally the csc-wrapper source
> rewrite (E26+), which replaced the IL weave entirely: the semantic model makes the invalid-IL
> bug class structurally impossible, mutants map to exact source spans, and Release builds work
> too. See [`docs/CSC-WRAPPER-SPIKE.md`](docs/CSC-WRAPPER-SPIKE.md) for that migration.

👉 [`docs/CSC-WRAPPER-SPIKE.md`](docs/CSC-WRAPPER-SPIKE.md) — the source-rewrite front-end: the
csc hook, the schemata rewriter, the compile-error backstop, guard parity, full-Polly validation.
👉 [`docs/CECIL-REWRITE-SPIKE.md`](docs/CECIL-REWRITE-SPIKE.md) — the retired Cecil IL engine
(kept as the record of why source rewriting won).
👉 [`docs/FINDINGS-AND-PLAN.md`](docs/FINDINGS-AND-PLAN.md) — the original writeup, Stryker comparison, plan.
👉 [`docs/PRECISION-IL-VS-SOURCE.md`](docs/PRECISION-IL-VS-SOURCE.md) — how much source context IL
loses (the investigation that motivated the source front-end).
👉 [`docs/POLLY-RESULTS.md`](docs/POLLY-RESULTS.md) — running against **real Polly.Core + its xUnit tests**.

## Quick start

The `mutato` CLI (`src/Mutato.Cli`) is the productized runner — build the target project through
the bundled `csc-mutato` wrapper, then run its tests once per mutant in a pool of warm,
coverage-filtered, in-process hosts (with a cold subprocess for static-ctor mutants and
crash-respawn). The wrapper, target framework and output paths are all resolved automatically.

### As a `dotnet tool`

```bash
dotnet pack src/Mutato.Cli -c Release                 # -> artifacts/dotnet-mutato.<rid>.*.nupkg (all RIDs)
dotnet pack src/Mutato.Testing -c Release             # -> artifacts/Mutato.Testing.*.nupkg (+ Runtime)
dotnet tool install -g --add-source artifacts dotnet-mutato --prerelease

cd path/to/your/repo
mutato init      # discover the target/test pair, write mutation-config.json
                 # (add --hooks to also reference the optional Mutato.Testing package)
mutato           # first score
```

With no `--project`/`--tests`, `mutato` reads `./mutation-config.json` if present, otherwise
auto-discovers the target + test project pair under the current directory (preferring test projects
that reference `Mutato.Testing`). In a repo with several plausible pairs, `mutato init` on a
terminal offers them as a ranked pick-list (arrow keys, type-to-filter, enter), each row annotated
with the signals that put it there; piped or in CI — or with `--plain` — it prints the same
shortlist as ready-to-paste commands instead. `mutato` also works without `init` — the hooks package is
optional, and either way there is nothing to deploy beside the tests: the runtime
(`MutantContext`) is compiled **into** the instrumented target as injected source. The tool uses
.NET 10 platform-specific packaging: one framework-dependent package per RID
(win/linux/osx × x64/arm64), each carrying a RID-correct `csc-mutato` apphost, behind a primary
`dotnet-mutato` manifest package. `dotnet build /t:Mutate` on a test project referencing the hooks
package runs a pass too (sugar shipped in the package's `buildTransitive` targets).

### Config file (`mutation-config.json`)

```jsonc
{
  "project":      "src/Polly.Core/Polly.Core.csproj",
  "testsProject": "test/Polly.Core.Tests/Polly.Core.Tests.csproj",
  "filter":       "Polly.Retry.RetryHelper",   // type / namespace prefix to mutate
  "files":        "Retry/*.cs",                 // OR scope by source-file glob (comma-separated);
                                                // use this for libraries that put everything in one
                                                // partial type, where a type filter can't sub-scope
  "since":        "origin/main",                // incremental: only mutate code changed since this git
                                                // ref (merge-base semantics, uncommitted edits included)
  "workers":      4,
  "timeout":      10,
  "audit":        25,                           // isolation audit: re-decide 25% of the warm mutants in a
                                                // second pass with different lane composition and report any
                                                // whose verdict changed (0 = off). See docs/REALWORLD-CSLA-ISOLATION.md
  "recheck":      true,                         // run the unmutated suite twice at baseline: check the suite is
                                                // idempotent in-process, and reroute first-touch-only mutants cold
  "json":         "report.json",
  "html":         "report.html",               // HTML report location; written to ./mutation-report.html
                                                // even without this (pass --no-html to skip)
  "includeGenerated": false,                    // default: skip generated files (.g.cs/.designer.cs/
                                                // .generated.cs or an <auto-generated> header). Set
                                                // true (or pass --include-generated) to mutate them
  "sharedOutput": false,                        // default: build mutants into a private obj/mutato +
                                                // bin/mutato tree. Set true (or --shared-output) only
                                                // as an escape hatch — it puts MUTATED assemblies in
                                                // your real build output (see below)
  "thresholds":   { "high": 80, "break": 60 }   // displayed now; exit-code gating is roadmap M2
}
```

Any CLI flag overrides the matching config value; relative paths resolve against the config file's
directory. Point at a different file with `--config <file>`.

**Generated code is skipped by default.** A source file counts as generated when its name ends
`.g.cs`/`.g.i.cs`/`.designer.cs`/`.generated.cs` (case-insensitive) or it opens with an
`<auto-generated>` header comment — the same signals Roslyn and Stryker key off. Generated code is
third-party-like (its intricacies belong to its generator's own suite), so mutating it drowns the
score in a signal nobody acts on. The run summary reports the skip count; `--include-generated`
(config `includeGenerated`) mutates them anyway and composes with `--filter`/`--files`.

**Mutants never touch your real build output.** A mutato build is redirected into a private
`obj/mutato` + `bin/mutato` tree (per project, inside the directories your `.gitignore` already
covers). This is not tidiness: mutato rewrites sources into a scratch copy, so your `.cs` timestamps
never move, and `CscToolPath` is not a tracked compile input — so a mutated assembly left in `obj/Debug`
is indistinguishable from a normal build, the next `dotnet build` is a legitimate no-op, and a later
**Debug** `pack`/`publish` ships the mutants. (`publish`/`pack` default to Release, which is why
this mostly bites Debug pipelines, cached CI `obj/`, and local dev.) The mutants are inert — mutant
ids start at 1, and id 0 means "original" — but they carry a ~2.5× size increase, a selector call at
every mutation point, and an environment variable that switches them on. Isolation also means a
mutato run no longer invalidates your incremental build. `--shared-output` (config `sharedOutput`)
restores the old in-place behaviour if a target's build fights the redirect.

**Want to see exactly what got compiled?** The rewritten sources are right there in the same tree:
`obj/mutato/<config>/<tfm>/mutants/`, mirroring each file's path in your project, alongside the
injected runtime (`__MutantContext.g.cs`), the analyzer config, and the rewritten csc response file
(`mutated.rsp`). Your own `.cs` files are never edited — mutato only ever compiles copies. The
directory is rewritten from scratch on every instrumenting compile, so it never holds stale files.

### Incremental runs (`--since <git-ref>`)

`mutato --since origin/main` mutates only the code you changed: the working tree — uncommitted and
staged edits included — is diffed against `merge-base(<ref>, HEAD)`, exactly the lines a PR review
would show. Mutants whose span misses the changed lines never run, unchanged files are never even
rewritten, and the report/score/exit-gate cover only the diff — what a PR gate wants. An empty diff
(docs-only PR) prints why and exits 0.

Refs can be a branch (`main`, `origin/main`), tag, full commit hash, or `HEAD`, each with optional
`~N`/`^N` (e.g. `main~2`). Git is read with a fully managed reader — no `git` binary or native
library is needed at run time. Two v1 trade-offs vs `git diff`: renamed files come back whole-file
in scope (no rename detection — over-inclusive, never missing), and fancier rev expressions
(`@{u}`, dates) aren't supported. In CI, fetch enough history for the merge-base
(`actions/checkout` with `fetch-depth: 0`, or `git fetch --unshallow`).

Two things to know about what it saves: the baseline/coverage suite run still executes in full
(that phase was already a single suite pass), so the savings are in instrumentation and — above
all — the per-mutant sweeps. And `--since` is pure *scoping*, not verdict caching: it doesn't
store or merge results from previous runs, so a changed test file doesn't (and doesn't need to)
re-trigger anything. Details: `docs/SINCE-SCOPE.md`.

### Fast TUnit host (`--host tunit-direct`, opt-in)

For **TUnit** suites, `--host tunit-direct` drives the source-generated test delegates directly and
skips the per-RUN Microsoft.Testing.Platform pipeline (~85 ms/RUN → sub-ms), behind the same
warm-pool/coverage/timeout machinery. It's a large win on **fast unit suites** (sample: 81 → 6
ms/mutant, ~11×, identical verdicts) and a smaller one on slow/async suites where test time dominates
(full Polly.Core TUnit port: 82 → 65 s). It handles parameterless + `[Arguments]` tests **and any
TUnit data source** — `[MethodDataSource]` / custom generators are expanded through TUnit's own
`GetDataRowsAsync`, so the whole Polly.Core port runs directly (353 mutants, **76.2%**, matching the
MTP host's 76.0%; scoped RetryHelper **78.3%**). For anything it still can't host faithfully
(constructor/property injection, lifecycle hooks) it **falls back to the MTP host** for that run, so
verdicts are never wrong.

Because it's opt-in, a TUnit suite that would benefit never learns it exists. So when a run
auto-selects the MTP host for a TUnit suite that is **actually eligible** (mutato probes the same
feature-detection on the coverage worker), the summary prints a one-line `tip:` suggesting
`--host tunit-direct`. It stays a hint, never an auto-switch: the direct host can hang async-heavy
suites, so surfacing-not-switching keeps every run safe. Passing an explicit `--host` suppresses it.

### VSTest adapter host (`--host vstest`, auto-selected last)

**VSTest-only suites — xUnit v2, NUnit, classic MSTest — run through an in-process VSTest adapter
host** (E33). Host preference is strict: xUnit v3's native runner, then the MTP host for frameworks
its shims bind (xunit.v3.mtp-v*, TUnit), and only then vstest — it's the fallback for suites the
first two can't touch. No `vstest.console`, no `testhost`: the `*.TestAdapter.dll` beside the tests
implements `ITestDiscoverer`/`ITestExecutor` from the stable ObjectModel ABI, so the worker loads it
in-process and drives `RunTests` directly — tests execute in the worker, which is what mutant
activation and coverage recording require. Discovery happens once per worker; per-mutant re-runs
pass the cached `TestCase` subset (0.5–2 ms, on par with the xUnit v3 host, ~15× under the MTP
floor). Execution is forced **serial** via runsettings (`DisableParallelization` +
`NumberOfTestWorkers=0`) because coverage attribution brackets `RecordStart`/`RecordEnd` — xUnit v2
has no ambient test context to resolve from. Cold `.cctor` mutants get a dedicated one-shot worker
mode: a VSTest app's auto-generated `Main` is empty, so the usual cold `dotnet exec tests.dll`
would run nothing and exit 0, scoring every cold mutant Survived.

### Second unmutated pass (`--recheck`, opt-in)

Run the unmutated suite **twice** at baseline and diff the two passes. Two signals fall out, and they
are the cheapest honest answers mutato has to "can I trust this score at all?".

**1. Is the suite idempotent in-process?** If a second unmutated run fails, state accumulates between
runs, so every warm lane is drifting on its own — mutants or not — and no verdict in the run is
reproducible:

```
! --recheck: the suite is NOT idempotent in-process — a second unmutated run scored 858 passed, 4 failed
```

**2. Which mutants only execute on first touch?** A mutant covered in pass 1 and absent in pass 2
lives in code that runs once per process — behind a static memo, a `Lazy<T>`, one-time registration.
Those are the *poisoners*: whichever one a warm lane reaches first freezes a mutated cache and then
falsely kills every equivalent mutant sharing that lane, while every later one finds the cache full,
goes inert, and is falsely reported Survived. They are rerouted to cold one-shot runs, where each one
is the first toucher and its verdict is observed:

```
--recheck: 218 mutant(s) only execute on first touch (static cache / Lazy / one-time init)
           → 218 rerouted to cold full-suite runs
```

This generalises the `.cctor` cold-reroute from a *name check* to a *measurement*, so it also catches
`Lazy<T>`, singletons, `[ModuleInitializer]` and keyed reflection memos. On the CSLA reproduction it
takes the false-kill count to **0/200** while keeping the affected mutants in the score's denominator
with correct verdicts — and `--audit` independently goes clean afterwards.

The diff **over-approximates** on purpose. Pass-2 coverage recording has its own variance, so the set
is a little noisy run to run (218 then 210 on that 1000-mutant catalog, against ~200 genuinely
first-touch lines). A false positive costs only wall time — the mutant goes cold, and a cold verdict is
honest either way — so the routing wobbles while the output does not: those two runs produced identical
verdicts for all 1000 mutants.

Costs one extra full suite run, so it scales with your suite, not your catalog (7% of wall on a fast
suite, ~84% on a 117s one). Rerouting is capped by an estimated wall budget; anything over the cap is
left warm and reported rather than silently dropped. Not implemented on `--host tunit-direct`, which
says so and carries on. A failed idempotence check blocks rerouting — a pass-2 failure makes the
coverage diff unsound, so acting on it would be acting on noise.

### Isolation audit (`--audit <percent>`, opt-in)

A warm lane is one process draining many mutants with no state reset between them, so anything the
code under test — or, more often, one of its **dependencies** — caches at first touch is frozen by
whichever mutant reaches it first. Every later mutant in that lane then runs against the leftovers,
which fabricates verdicts in **both** directions: an equivalent mutant inheriting a broken cache is
reported Killed, and a killable mutant whose mutation sits in already-cached code is reported
Survived. mutato cannot detect the hazard by inspection — the state is usually in a dependency, out
of reach of source analysis and coverage alike — so `--audit` measures the *symptom* instead.

`--audit 25` re-decides a deterministic quarter of the warm mutants in a second pass with a
different lane composition and reports any whose verdict changed:

```
  isolation ⚠ 6 of 250 re-decided mutants changed verdict on execution order alone —
            not reproducible; see the note below
```

Only the execution order changed, so a divergence proves the verdict is **not reproducible** — but it
does not prove *why*. Three causes are known in the wild: state that outlives one mutant (mutato's to
fix), genuinely concurrent code whose outcome races, and a randomized test input (both properties of
the suite). The report lists the candidates rather than asserting a mechanism it cannot see. Verdicts
mutato *inferred* rather than observed — a hang past its budget, a cooperative timeout, an under-run
covering set — flip between any two runs by construction, so their flips are reported separately as
`N flipped on timing, not isolation` and never counted as evidence.

Agreement is weaker evidence: the second pass shares the warm model, so it can miss contamination both
passes reproduce identically. The reported verdicts are always the first pass's; the audit observes, it
never re-scores. Costs roughly its percentage of the warm phase again, and needs ≥2 lanes (at
`--workers 1` there is only one process, so the second pass would agree for the wrong reason — it
declines and says so).

See [`docs/REALWORLD-CSLA-ISOLATION.md`](docs/REALWORLD-CSLA-ISOLATION.md) for the CSLA reproduction
this was built against, and [#170](https://github.com/StuDevLabs/mutato/issues/170) for the
mitigations still open.

### Explicit invocation (or from source)

```bash
dotnet run --project src/Mutato.Cli -c Debug -- \
  --project ../Polly/src/Polly.Core/Polly.Core.csproj \
  --tests-project ../Polly/test/Polly.Core.Tests/Polly.Core.Tests.csproj \
  --filter Polly.Retry.RetryHelper --test-class Polly.Core.Tests.Retry.RetryHelperTests \
  --workers 4 --json report.json
#   -> baseline green, mutation score, survivors in ./mutation-report.html
#      (self-contained; --html <file> to relocate, --no-html for stdout
#      source diffs instead) + Stryker-schema JSON.
#      Ctrl-C aborts gracefully: in-flight mutants finish, the partial
#      results are reported (and the HTML written), exit code 130.
```

`--tests-project` builds the test project (plain, incremental) and locates the test assembly;
pass a prebuilt `--tests <tests.dll>` to skip the build.

### Cooperative hooks (opt-in, test-author-owned)

Some mutants don't fail — they hang (inflated delays, broken completion conditions). The engine's
outer timeout + respawn always catches those, but a test author can convert many of them into
fast in-process kills by referencing the **optional `Mutato.Testing` package** (the
`Mutato.Testing` library — what `mutato init --hooks` adds) and wiring hooks where the tests already
control time or waiting. The library is inert under a normal test run, and both shipped assemblies
are strong-named so strong-named test projects don't need `NoWarn CS8002`.

- `MutationTesting.Report(magnitude)` — report the size of an operation about to start (a delay
  in ms, a retry count, …). The baseline pass learns each test's legit maximum; a mutant whose
  report exceeds its ceiling throws a catchable exception at the request site.
- `MutationTesting.Checkpoint()` — wall-clock deadline check for hand-rolled wait/poll loops.
- `MutationTesting.IsActive` / `IsMutantActive` — gate hooks so they only engage under the runner.
- `MutationTimeGuard.Wrap(timeProvider)` — a ready-made delegating `TimeProvider` adapter.

The Polly validation uses exactly this: `Polly.Core.Tests` adds a ~10-line
`GuardedFakeTimeProvider : FakeTimeProvider` that reports each timer request, and its
`new FakeTimeProvider()` sites construct that subclass instead — every `.Advance()` call and
identity assertion keeps working because it *is* a `FakeTimeProvider`. Not a silver bullet
(mutants that break a test's completion condition still ride the timeout), but it's the
extensibility point where suite-specific knowledge plugs in.

## How it works

- **csc hook** (`src/Mutato.CscWrapper` → `csc-mutato`) — MSBuild's `Csc` task honours
  `CscToolPath`/`CscToolExe`; the CLI points them at the bundled wrapper, which receives the exact
  argv the real csc would get, parses the response file with Roslyn's own command-line parser, and
  builds a real `CSharpCompilation` (semantic model) from it — no project-graph reconstruction.
- **Type-aware schemata rewrite** (`SchemataRewriter`) — each mutation point becomes a runtime
  selection on `MutantContext.ActiveId` (`Sel(id)==id ? mutant : original`); operators are chosen
  against the semantic model so only type-valid mutants are emitted, with exact source spans and
  replacement text in the catalog. Flip the active mutant by writing one static field (~0 µs).
- **Compile-error backstop** (`Backstop`) — the mutated compilation is verified in-process (under
  the real assembly name + strong-name key, so `InternalsVisibleTo` holds); any mutant that
  doesn't compile is dropped before the real csc ever runs.
- **Hazard guards** (`GuardRewriter`) — loop + recursion guards woven only into scopes that
  contain a mutation; infinite loops and broken base cases throw catchable exceptions in-process.
- **Cooperative budget guard** (`Mutato.Testing`, opt-in) — test-authored hooks call the
  domain-free `MutantContext.Report`/`Checkpoint` seams (via the `MutationTesting` facade); the
  baseline pass learns each test's legit magnitudes, and a mutant exceeding its ceiling dies at
  the request site.
- **Injected, state-cells runtime** (`Mutato.Runtime`) — the static surface (`MutantContext`)
  the instrumented code calls into. csc-mutato **injects its source into the target** (embedded from
  the one canonical `MutantContext.cs`), so the instrumented assembly is self-contained — no dll
  to deploy, no `deps.json` patching. Copies of the type may coexist (the injected one, the hooks'
  `Mutato.Runtime.dll`, the host's own): all state lives in **corlib-typed cells** shared through
  a process-global rendezvous, so every copy aliases the same state and they behave as one.
- **Isolated build output** (`BuildTooling.IsolationProps`) — a mutato build emits *mutants*, so it
  never writes into your real `obj/`/`bin/`: the whole graph is redirected to a private
  `obj/mutato` + `bin/mutato` tree. This matters because nothing downstream could otherwise tell a
  mutated assembly apart — sources are rewritten into a scratch copy so their timestamps never move, and
  `CscToolPath` isn't a tracked compile input, so the next `dotnet build` is a legitimate no-op and
  the mutants persist. A later **Debug** `pack`/`publish` would then ship them. Isolation also
  leaves your incremental state intact, so a mutato run no longer forces a full rebuild afterwards.
  `--shared-output` opts back out (legacy; it leaves mutants in your real build output).
- **Warm host pool** (`XunitV3Worker` / `MtpWorker`) — one coverage pass → covering-test map;
  shard covered mutants across N long-lived worker processes; flip + run only covering tests;
  adaptive per-mutant timeouts; respawn on crash.
- **Reports** — `MutantPresenter` (exact text/HTML diffs spliced from the rewriter's replacement
  text), `ReportSchema` + `LiveDashboard` + `DashboardClient` drive Stryker's own viewer/dashboard
  via the standard schema.

## Engine tests

Two suites, layered by what they exercise (both TUnit, both run in CI on macOS + Linux):

- `tests/Rewriter.Tests` — `dotnet run --project tests/Rewriter.Tests`. The fine-grained tier:
  drives the REAL rewrite core (`Support.cs`/`Backstop.cs`/`RewriteCore.cs` are source-linked, not
  reimplemented) over in-memory snippet compilations. Per snippet it asserts the mutant catalog,
  that every offered mutant COMPILES (emit with the backstop off — the "never offer an invalid
  mutant" invariant, with the diagnostic named on failure), baseline behavioural parity
  (instrumented, no active mutant == pristine), and per-mutant activation (selecting an id flips
  observable behaviour; selecting another doesn't). Whole suite runs in seconds; new operator edge
  cases belong here first.
- `tests/Engine.Tests` — `dotnet run --project tests/Engine.Tests`. The E2E ring: full `mutato`
  runs over `tests/fixtures/`. It pins the two invariants real-world runs proved we cannot assume:
  **baseline parity** (an instrumented assembly with no active mutant is observationally identical
  to pristine — checked both standalone via `dotnet exec` and through the warm host's
  `--baseline-only` path) and **known verdicts** (`tests/fixtures/KnownVerdicts` forces the fate of
  every mutation point; the run must reproduce `expected-mutants.tsv` exactly, by file/line/
  mutator/replacement/status — regenerate with `UPDATE_EXPECTED_MUTANTS=1` only for intentional
  operator changes and review the diff). Every fixture is distilled from a real incident
  (generator-backed partials, warnaserror+nullable reverts, runner.json fidelity, theory-row
  counting, cold-mutant class filters, guard gating, coverage-recording overhead) — see
  `docs/ENGINE-REGRESSION-HARNESS.md` for the catalog and the layering policy; don't "clean up"
  fixture code, the weirdness is the point.

## Layout

- `src/Mutato.CscWrapper/` — the `csc-mutato` compiler wrapper: csc hook, `SchemataRewriter`,
  `GuardRewriter`, `TimeProviderWrapper` (auto-wrap), `Backstop`.
- `src/Mutato/` — reporting/presentation: `Mutant`, `MutantPresenter`, `ReportSchema`,
  `LiveDashboard`, `DashboardClient`.
- `src/Mutato.Cli/` — the `mutato` CLI: parameterized orchestrator (instrument → coverage →
  parallel warm + cold `.cctor` + respawn) with xUnit v3 and framework-agnostic MTP warm hosts.
- `src/Mutato.Runtime/` — the dependency-free runtime (`MutantContext`, state-cells design);
  its source is embedded into `csc-mutato` and injected into targets; also packs as
  `Mutato.Runtime` (the hooks package's dependency).
- `src/Mutato.Testing/` — the optional test-side hook library (`MutationTesting`,
  `MutationTimeGuard`); packs as `Mutato.Testing` (what `mutato init --hooks` adds to test
  projects) with a `buildTransitive` discovery marker + `/t:Mutate` target.
- `sample/` — `SampleLib` (code under test) + `SampleLib.Tests` (TUnit/MTP).
- `tests/` — `Rewriter.Tests` (in-process rewrite-core suite) + `Engine.Tests` (the E2E engine
  regression suite) + `fixtures/` (one minimal target/test project pair per pinned incident) +
  `Cli.Tests` (CLI unit tests); see "Engine tests" above.
- `experiments/` — historical, kept as the proof record: E1–E14 Harmony era, E15–E25 Cecil/dnlib
  era, `E26_CscWrapper` (the source-rewrite spike this engine grew from), `E27_TimeGuard`
  (`validate_real.cs` still runs against the shipped assemblies), `E28_MtpHook`. They are not part
  of the solution build.
- `docs/` — findings, the Cecil migration, the csc-wrapper spike, precision investigation, Polly results.
