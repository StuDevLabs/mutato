# Ergonomics: the two-package model

_Written 2026-07-03; **implemented same day** (all five work items — see the annotated list at the
bottom). Explores how a stranger adopts the tool with the least ceremony. Builds on M1
(packaging/config/discovery, see [ROADMAP.md](ROADMAP.md))._

> **Runtime delivery superseded (later the same day):** friction item 3 and work item 2 below
> describe delivering `Mutato.Runtime.dll` beside the tests (package flow + `deps.json`
> copy/patch fallback). That whole concern was since **dissolved**: csc-mutato now injects the
> runtime source into the instrumented target itself, and any coexisting copies of
> `MutantContext` (e.g. the hooks package's dll) alias the same corlib state cells — so nothing
> is copied, patched, or version-pinned anymore (`PatchDepsJson` is gone). The two-package shape,
> strong-naming, discovery marker, RID-split tool, `mutato init`, and `/t:Mutate` all stand
> unchanged; `Mutato.Runtime` remains simply as the hooks package's compile dependency.

## Where the friction is today

M1 made `mutato` runnable, but three rough edges remain, all visible in the Polly validation:

1. **Hooks require a ProjectReference into our repo.** `Polly.Core.Tests` opts into cooperative
   time guards via `<ProjectReference Include="..\..\src\Mutato.Testing\Mutato.Testing.csproj">`
   plus a hand-added `NoWarn CS8002` (our assemblies are unsigned, theirs are strong-named).
   No stranger can do that — the hook library must be a NuGet package.
2. **The packed tool is RID-specific.** `csc-mutato` is a native apphost, so the M1 nupkg only works
   on the OS/arch it was packed on.
3. **Runtime resolution is a hack.** Because nothing in the test project's dependency graph knows
   about `Mutato.Runtime`, the CLI copies the DLL into the test output and patches `deps.json`
   (`Program.cs`, `PatchDepsJson`). Idempotent, but it mutates user build output and is exactly the
   kind of magic that breaks on the first unusual publish/test setup.

## Recommended shape: `Mutato.Testing` (package) + `mutato` (tool)

Two artifacts, mirroring what test-tooling users already know (coverlet.collector + dotnet-coverage,
GitVersion.MsBuild + dotnet-gitversion):

### 1. `Mutato.Testing` — a NuGet package added to test projects

Contents:

- **`lib/net8.0/`**: `Mutato.Testing` + its `Mutato.Runtime` dependency (netstandard2.0). The
  hooks (`MutationTesting.Report/Checkpoint`, `MutationTimeGuard.Wrap`) become one
  `dotnet add package` away, and — the quiet win — **`Mutato.Runtime` lands in the test output +
  `deps.json` through the normal build**, so the CLI's copy-and-patch becomes a fallback for
  projects *without* the package rather than the main path. (The CLI still overwrites the DLL with
  its own build to pin the version — already an idempotent no-op per the existing comment.)
- **Strong-name the shipped assemblies** so strong-named test projects don't need `NoWarn CS8002`.
  We already carry key infrastructure from the backstop's IVT work (csc-wrapper spike).
- **`buildTransitive/Mutato.Testing.props`** — the MSBuild wireup:
  - `<MutatoAttached>true</MutatoAttached>` + a version property. Two consumers:
    `ProjectDiscovery` can *prefer* marked test projects (today's heuristics stay as fallback),
    and the tool can warn on package/tool version skew.
  - Nothing else. The props stay near-empty on purpose — see "what the package deliberately
    does NOT wire" below.
- **(Optional, cheap) `buildTransitive/Mutato.Testing.targets`** with a `Mutate` target that
  shells to the tool (`dotnet mutato --tests-project $(MSBuildProjectFullPath)`), so
  `dotnet build /t:Mutate` works for people who live in MSBuild. Discoverability sugar only; the
  tool remains the real entry point.

### What the package deliberately does NOT wire: the csc hook

The instinct is "the package hooks up the MSBuild wireup" — but the compiler interception
(`CscToolPath`/`CscToolExe` → `csc-mutato`) applies to the **target** project, and a package
referenced by the **test** project cannot reach it: `buildTransitive` flows *up* to consumers,
never *down* into ProjectReferences. Two ways around that were considered and rejected:

- *Put the package on the target project too.* Doubles the ceremony, and ships mutation plumbing
  in the product project's dependency graph (even as a dev-dependency it will scare people).
- *`ProjectReference` `AdditionalProperties` metadata* (test project's targets inject
  `CscToolPath=...` into references when `-p:Mutate=true`). Fragile (distinct global-property
  sets → duplicate builds/cache misses), and still needs the RID-resolved wrapper path.

The existing mechanism is already right: **the tool sets `/p:CscToolPath` as a global property on
its own `dotnet build` of the target** — global properties flow across the whole graph, and
`MUTATO_ONLY` scopes the rewrite to the one assembly. The package's job is hooks + runtime +
marker; the tool's job is the build orchestration. No change to the engine.

### 2. `mutato` — the tool

Already exists and already "shells out to `dotnet ...`" (target build via csc-mutato, incremental
test build, `dotnet exec` workers). The changes are packaging + verbs:

- **RID-split tool packaging (.NET 10).** Set `RuntimeIdentifiers` (win-x64, linux-x64, osx-x64,
  osx-arm64) on `Mutato.Cli`; `dotnet pack` then produces one RID-specific package per RID plus a
  primary manifest package, and `dotnet tool install` picks the right one. The native `csc-mutato`
  apphost rides inside each RID package — the M1 cross-platform caveat disappears without any
  runtime shimming. (Framework-dependent per-RID is enough; no need for self-contained/AOT yet.)
- **Package id `mutato`, command `mutato`.** `dnx mutato` (one-shot, .NET 10) and the installed
  command use one name. (0.9.0–0.9.4 shipped as `dotnet-mutato`, on the belief that the prefix made
  `dotnet mutato` work. The SDK resolves `dotnet <x>` by command name, not package id: from a tool
  manifest `dotnet mutato` works under either id, and from a global install it works under neither,
  so the prefix bought nothing but a second name.)
- **`mutato init`** — the one-command on-ramp:
  1. run discovery (already built) to find the target/test pair, or take `--project/--tests-project`;
  2. (opt-in, `--hooks`) `dotnet add <tests.csproj> package Mutato.Testing` — off by default;
  3. write `mutation-config.json` with the discovered pair + commented defaults;
  4. if no tool manifest exists, offer `dotnet new tool-manifest` + local install so the repo pins
     the tool version for CI (pairs with M2's threshold gate).
- **`mutato` stays the run verb** (bare invocation unchanged — config → discovery → run).

Adoption story end-to-end:

```bash
dotnet tool install -g mutato             # or: dnx mutato init
cd path/to/repo
mutato init                               # writes config (add --hooks to also add the package)
mutato                                    # score + HTML/JSON
```

## Options considered for the entry point

| | Model | Verdict |
|---|---|---|
| A | **Tool-first + optional hooks package** (above) | **Recommended.** Matches the engine's shape: orchestration must live outside the test process (warm pool, respawn, csc-mutato rebuild of the target). |
| B | `dotnet test` integration — MTP extension registering `--mutate` in the test host | Inverted: the orchestrator would run *inside* one test host yet needs to rebuild the target and own a pool of sibling hosts. MTP extensions are for in-run concerns (reports, retry). Revisit only if MTP grows an orchestrator extension point. |
| C | MSBuild-only — package target invokes everything, no tool | Version pinning and CLI UX (flags, config, live dashboard) get much worse; MSBuild as a front-end for a long-running interactive run is hostile. Kept only as the thin `/t:Mutate` sugar in A. |
| D | Tool-only, no package (Stryker's model) | Simplest surface but forfeits the hooks story (cooperative guards are *test-author code* — they need a library reference), keeps the deps.json patch as the primary path, and keeps CS8002 friction. |

## Work items — ✅ all shipped 2026-07-03

1. ✅ `Mutato.Testing` (+ `Mutato.Runtime` as its dependency — two packages, the
   idiomatic NuGet shape) with `buildTransitive` marker props (`MutatoAttached`); both
   assemblies strong-named with the committed `src/mutato.snk`. Validated on a scratch copy of
   the sample via a local feed: package restores, runtime flows into output + `deps.json`.
2. ✅ CLI skips the `deps.json` patch when the test app's manifest already delivers
   `Mutato.Runtime.dll` (matched by runtime ASSET name — the library key is the package id);
   the DLL overwrite stays as the version pin. `ProjectDiscovery` prefers test projects
   referencing the hooks package when several pairs are viable.
3. ✅ RID-split tool packaging: `RuntimeIdentifiers` on `Mutato.Cli` **and `Mutato.CscWrapper`**
   (the RID flows into the ProjectReference, so each of the six RID packages carries a RID-correct
   `csc-mutato` apphost — verified ELF/Mach-O/PE in linux-x64/osx-arm64/win-x64); primary manifest
   package `mutato` maps them. Command `mutato` (`dnx mutato` for one-shot; `dotnet mutato` resolves
   only from a tool manifest — for a global install the SDK looks for `dotnet-mutato` on PATH).
4. ✅ `mutato init` (`InitCommand.cs`): flags-or-discovery pair, `dotnet add package
   Mutato.Testing` pinned to the tool's own version (`--source` for a local feed),
   commented starter `mutation-config.json` (loader skips comments / allows trailing commas),
   tool-manifest CI tip. Idempotent — every step skips with a note when already done.
   **Ambiguous repos (2026-07-27):** discovery used to dead-end here, printing two flat lists of
   paths and exiting 1 — the one shape where the "one-command on-ramp" wasn't. `ProjectDiscovery`
   now also exposes `Analyze()`: the same auto-selection rules, plus a *ranked* shortlist of pairs
   when they don't settle it, each carrying the signals that scored it (hooks package 40, sole
   non-test `ProjectReference` 30, one of several 18, `Foo.Tests`→`Foo` name match 15).
   (Since #390 an exact `Foo.Tests`→`Foo` match is worth 50 and a looser name prefix 15.)
   **Name over sibling (#570, 2026-11-23):** a suite named for a target it reaches only
   *through* its sole reference is paired with the named one:
   `FluentValidation.Tests` references just `FluentValidation.DependencyInjectionExtensions`, which
   references `FluentValidation`, and the sole-reference rule had auto-picked the extensions. When
   the name and the sole reference disagree and nothing links them, init asks, name match first
   (shown as `name match · indirect reference` when it is reachable). `--yes` takes the top-ranked
   pair without a prompt; it decides nothing else (a Stryker config still needs `--from-stryker`).
   `ProjectPicker` renders that shortlist as an inline live pick-list (arrows, type-to-filter,
   enter) and echoes the chosen pair back as the flags that would have skipped the prompt.
   Interactive only: `RunUi.IsPlain(--plain)` *or* redirected stdin falls back to printing the same
   shortlist as pasteable commands, so CI and scripts are unchanged. The bare `mutato` run path
   still calls `Discover()` and its output is byte-identical — a long run shouldn't start behind a
   prompt, and `mutato init` is where setup belongs.
   *Column sizing:* the two name columns are re-fitted **to the rows currently on screen**, every
   frame, then shrunk (widest first) until the row fits `Console.WindowWidth`; anything still too
   long is ellipsized from the **front**, since a dotted .NET project name is distinguished by its
   tail (`…Brighter.MessagingGateway.RMQ.Async` identifies a project, `Paramore.Brighter.Messaging…`
   does not). Sizing once to the whole candidate list is what a first cut did, and Brighter showed
   why it fails: 123 pairs whose names run 6→65 chars, but the top-ranked screenful is nearly all
   `Paramore.Brighter` (17) — so every visible row carried ~30 columns of dead space to accommodate
   names a hundred places down. A percentile over the full list doesn't fix it either (p50 is
   already 35 there); only the visible rows are the right denominator. The cost is that columns
   snap when a much longer name scrolls in — accepted deliberately over a stale-but-stable width.
   *Widget note:* hand-rolled on `Terminal.Live`, not the library's `SelectionPrompt` — that one is
   a dropdown whose popup throws ("only supported in fullscreen apps") inline, and a custom
   `ItemTemplate` on the inline list controls renders nothing. Two gotchas worth keeping: key
   events only reach a **focused** visual (`ctx.App.Focus(body)` on the first frame — a live region
   focuses nothing by default), and `Markup`'s interpolated-string overload **escapes its holes**,
   so markup spliced in from a variable renders literally unless you build the string first.
   **Targets, then suites (ADR 0002, #633):** init now asks with two checklists (`MultiSelect`,
   the same `Terminal.Live` approach): every non-test project a suite reaches, with the targets
   some suite is named for checked (else the top-ranked pair's); then the suites that reach the
   chosen ones, with those named for or directly referencing one checked. Space toggles, `a`/`n`
   check all/none while no filter is typed (`/` opens a filter that starts with either letter),
   enter accepts. A one-entry list, or defaults equal to the pair `Analyze` auto-picks, ask
   nothing; a Stryker `project` naming one target skips only the first checklist, so several
   suites that still qualify are asked for (or printed, exit 1, without a terminal). `--yes` takes the defaults; without a terminal they
   are printed as one pasteable `mutato init --project … --tests-project …` plus the suite →
   target table, exit 1. The pair shortlist above remains the fallback for repos whose suites
   reach no project (a target consumed as a package).
5. ✅ `/t:Mutate` target in the package's `buildTransitive` targets. It invokes
   `mutato --tests-project <this csproj>`; to support that shape the CLI now derives the target
   from the test project's single non-test ProjectReference when `--project` is absent.

Validated end-to-end on a scratch repo: `mutato init` → `mutato` (44 mutants, 100% covered score,
including a cold `.cctor` mutant through the package-delivered `deps.json` entry — the exact path
the patch used to cover), the package-free fallback still patches, and `dotnet build /t:Mutate`
runs a full pass. Remaining follow-ups: CI pack/install validation on a second OS, and porting the
in-repo Polly test projects from ProjectReference to the package (they keep working as-is).
