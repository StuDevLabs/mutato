# Ergonomics: the two-package model

_Written 2026-07-03; **implemented same day** (all five work items — see the annotated list at the
bottom). Explores how a stranger adopts the tool with the least ceremony. Builds on M1
(packaging/config/discovery, see [ROADMAP.md](ROADMAP.md))._

> **Runtime delivery superseded (later the same day):** friction item 3 and work item 2 below
> describe delivering `Mutator.Runtime.dll` beside the tests (package flow + `deps.json`
> copy/patch fallback). That whole concern was since **dissolved**: csc-mut now injects the
> runtime source into the instrumented target itself, and any coexisting copies of
> `MutantContext` (e.g. the hooks package's dll) alias the same corlib state cells — so nothing
> is copied, patched, or version-pinned anymore (`PatchDepsJson` is gone). The two-package shape,
> strong-naming, discovery marker, RID-split tool, `mutate init`, and `/t:Mutate` all stand
> unchanged; `DotNetMutate.Runtime` remains simply as the hooks package's compile dependency.

## Where the friction is today

M1 made `mutate` runnable, but three rough edges remain, all visible in the Polly validation:

1. **Hooks require a ProjectReference into our repo.** `Polly.Core.Tests` opts into cooperative
   time guards via `<ProjectReference Include="..\..\src\Mutator.Testing\Mutator.Testing.csproj">`
   plus a hand-added `NoWarn CS8002` (our assemblies are unsigned, theirs are strong-named).
   No stranger can do that — the hook library must be a NuGet package.
2. **The packed tool is RID-specific.** `csc-mut` is a native apphost, so the M1 nupkg only works
   on the OS/arch it was packed on.
3. **Runtime resolution is a hack.** Because nothing in the test project's dependency graph knows
   about `Mutator.Runtime`, the CLI copies the DLL into the test output and patches `deps.json`
   (`Program.cs`, `PatchDepsJson`). Idempotent, but it mutates user build output and is exactly the
   kind of magic that breaks on the first unusual publish/test setup.

## Recommended shape: `DotNetMutate.Testing` (package) + `dotnet-mutate` (tool)

Two artifacts, mirroring what test-tooling users already know (coverlet.collector + dotnet-coverage,
GitVersion.MsBuild + dotnet-gitversion):

### 1. `DotNetMutate.Testing` — a NuGet package added to test projects

Contents:

- **`lib/net8.0/`**: `Mutator.Testing` + its `Mutator.Runtime` dependency (netstandard2.0). The
  hooks (`MutationTesting.Report/Checkpoint`, `MutationTimeGuard.Wrap`) become one
  `dotnet add package` away, and — the quiet win — **`Mutator.Runtime` lands in the test output +
  `deps.json` through the normal build**, so the CLI's copy-and-patch becomes a fallback for
  projects *without* the package rather than the main path. (The CLI still overwrites the DLL with
  its own build to pin the version — already an idempotent no-op per the existing comment.)
- **Strong-name the shipped assemblies** so strong-named test projects don't need `NoWarn CS8002`.
  We already carry key infrastructure from the backstop's IVT work (csc-wrapper spike).
- **`buildTransitive/DotNetMutate.Testing.props`** — the MSBuild wireup:
  - `<DotNetMutateAttached>true</DotNetMutateAttached>` + a version property. Two consumers:
    `ProjectDiscovery` can *prefer* marked test projects (today's heuristics stay as fallback),
    and the tool can warn on package/tool version skew.
  - Nothing else. The props stay near-empty on purpose — see "what the package deliberately
    does NOT wire" below.
- **(Optional, cheap) `buildTransitive/DotNetMutate.Testing.targets`** with a `Mutate` target that
  shells to the tool (`dotnet mutate --tests-project $(MSBuildProjectFullPath)`), so
  `dotnet build /t:Mutate` works for people who live in MSBuild. Discoverability sugar only; the
  tool remains the real entry point.

### What the package deliberately does NOT wire: the csc hook

The instinct is "the package hooks up the MSBuild wireup" — but the compiler interception
(`CscToolPath`/`CscToolExe` → `csc-mut`) applies to the **target** project, and a package
referenced by the **test** project cannot reach it: `buildTransitive` flows *up* to consumers,
never *down* into ProjectReferences. Two ways around that were considered and rejected:

- *Put the package on the target project too.* Doubles the ceremony, and ships mutation plumbing
  in the product project's dependency graph (even as a dev-dependency it will scare people).
- *`ProjectReference` `AdditionalProperties` metadata* (test project's targets inject
  `CscToolPath=...` into references when `-p:Mutate=true`). Fragile (distinct global-property
  sets → duplicate builds/cache misses), and still needs the RID-resolved wrapper path.

The existing mechanism is already right: **the tool sets `/p:CscToolPath` as a global property on
its own `dotnet build` of the target** — global properties flow across the whole graph, and
`CSC_MUT_ONLY` scopes the rewrite to the one assembly. The package's job is hooks + runtime +
marker; the tool's job is the build orchestration. No change to the engine.

### 2. `dotnet-mutate` — the tool (rename of `DotNetMutate.Prototype`)

Already exists and already "shells out to `dotnet ...`" (target build via csc-mut, incremental
test build, `dotnet exec` workers). The changes are packaging + verbs:

- **RID-split tool packaging (.NET 10).** Set `RuntimeIdentifiers` (win-x64, linux-x64, osx-x64,
  osx-arm64) on `Mutator.Cli`; `dotnet pack` then produces one RID-specific package per RID plus a
  primary manifest package, and `dotnet tool install` picks the right one. The native `csc-mut`
  apphost rides inside each RID package — the M1 cross-platform caveat disappears without any
  runtime shimming. (Framework-dependent per-RID is enough; no need for self-contained/AOT yet.)
- **Package id `dotnet-mutate`, command stays `mutate`.** The `dotnet-` prefix means `dnx
  dotnet-mutate` (one-shot, .NET 10) and PATH-installed `dotnet mutate` both work.
- **`mutate init`** — the one-command on-ramp:
  1. run discovery (already built) to find the target/test pair, or take `--project/--tests-project`;
  2. `dotnet add <tests.csproj> package DotNetMutate.Testing`;
  3. write `mutation-config.json` with the discovered pair + commented defaults;
  4. if no tool manifest exists, offer `dotnet new tool-manifest` + local install so the repo pins
     the tool version for CI (pairs with M2's threshold gate).
- **`mutate` stays the run verb** (bare invocation unchanged — config → discovery → run).

Adoption story end-to-end:

```bash
dotnet tool install -g dotnet-mutate      # or: dnx dotnet-mutate init
cd path/to/repo
mutate init                               # adds package, writes config
mutate                                    # score + HTML/JSON
```

## Options considered for the entry point

| | Model | Verdict |
|---|---|---|
| A | **Tool-first + optional hooks package** (above) | **Recommended.** Matches the engine's shape: orchestration must live outside the test process (warm pool, respawn, csc-mut rebuild of the target). |
| B | `dotnet test` integration — MTP extension registering `--mutate` in the test host | Inverted: the orchestrator would run *inside* one test host yet needs to rebuild the target and own a pool of sibling hosts. MTP extensions are for in-run concerns (reports, retry). Revisit only if MTP grows an orchestrator extension point. |
| C | MSBuild-only — package target invokes everything, no tool | Version pinning and CLI UX (flags, config, live dashboard) get much worse; MSBuild as a front-end for a long-running interactive run is hostile. Kept only as the thin `/t:Mutate` sugar in A. |
| D | Tool-only, no package (Stryker's model) | Simplest surface but forfeits the hooks story (cooperative guards are *test-author code* — they need a library reference), keeps the deps.json patch as the primary path, and keeps CS8002 friction. |

## Work items — ✅ all shipped 2026-07-03

1. ✅ `DotNetMutate.Testing` (+ `DotNetMutate.Runtime` as its dependency — two packages, the
   idiomatic NuGet shape) with `buildTransitive` marker props (`DotNetMutateAttached`); both
   assemblies strong-named with the committed `src/mutator.snk`. Validated on a scratch copy of
   the sample via a local feed: package restores, runtime flows into output + `deps.json`.
2. ✅ CLI skips the `deps.json` patch when the test app's manifest already delivers
   `Mutator.Runtime.dll` (matched by runtime ASSET name — the library key is the package id);
   the DLL overwrite stays as the version pin. `ProjectDiscovery` prefers test projects
   referencing the hooks package when several pairs are viable.
3. ✅ RID-split tool packaging: `RuntimeIdentifiers` on `Mutator.Cli` **and `Mutator.CscWrapper`**
   (the RID flows into the ProjectReference, so each of the six RID packages carries a RID-correct
   `csc-mut` apphost — verified ELF/Mach-O/PE in linux-x64/osx-arm64/win-x64); primary manifest
   package `dotnet-mutate` maps them. Command stays `mutate` (`dnx dotnet-mutate` for one-shot;
   note `dotnet mutate` does NOT resolve — the prefix rule matches the command name, not the id).
4. ✅ `mutate init` (`InitCommand.cs`): flags-or-discovery pair, `dotnet add package
   DotNetMutate.Testing` pinned to the tool's own version (`--source` for a local feed),
   commented starter `mutation-config.json` (loader skips comments / allows trailing commas),
   tool-manifest CI tip. Idempotent — every step skips with a note when already done.
5. ✅ `/t:Mutate` target in the package's `buildTransitive` targets. It invokes
   `mutate --tests-project <this csproj>`; to support that shape the CLI now derives the target
   from the test project's single non-test ProjectReference when `--project` is absent.

Validated end-to-end on a scratch repo: `mutate init` → `mutate` (44 mutants, 100% covered score,
including a cold `.cctor` mutant through the package-delivered `deps.json` entry — the exact path
the patch used to cover), the package-free fallback still patches, and `dotnet build /t:Mutate`
runs a full pass. Remaining follow-ups: CI pack/install validation on a second OS, and porting the
in-repo Polly test projects from ProjectReference to the package (they keep working as-is).
