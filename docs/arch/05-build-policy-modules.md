# Arch 5 — Lift the target-framework policy out of BuildTooling

**Status:** implemented 2026-08-07 (see `TfmPolicy.cs`, `SdkVersionComparer.cs`, `PathCanon.cs` + `TfmPolicyTests`/`SdkVersionComparerTests`/`PathCanonTests` in Cli.Tests) · **Strength:** worth exploring · **Category:** in-process
**Evidence verified:** 2026-08-07 against `slang25/edmonton` @ `38abd41`

> Smallest item on this list. Nothing depends on it, and it unblocks part of
> [Arch 4](04-orchestrator-phase-modules.md) step 6.

## Problem

`BuildTooling.cs` is 854 lines holding thirteen concerns whose only common factor is that they
touch `dotnet`:

| Concern | Lines |
|---|---|
| field state + construction | 18–64 |
| MSBuild output-isolation props | 66–141, 196–202 |
| instrument-cache stamp + engine SHA | 143–194 |
| generated-file skip reporting | 210–237 |
| **symlink canonicalization** | **239–274** |
| env-var marshalling | 286–327 |
| instrumented dll+pdb copy | 342–349 |
| catalog deserialization | 361–375, 853–854 |
| process driving (plain + wrapper build) | 378–406, 431–500 |
| failure presentation + `Environment.Exit` | 410–420, 505–539 |
| **TFM negotiation policy** | **542–651** |
| MSBuild property reads | 653–696 |
| SDK/compiler discovery | 700–788 |
| **SDK version ordering** | **795–851** |

The three bold rows are pure policy. **All three have a production incident behind them. None has
a unit test.**

### 1. TFM negotiation — `DetectTfms` :542, `ResolveTargetTf` :577, `PickTf` :613

Pure over `(string[] targetTfms, string? requested, string? testsDll, string? pinned)`. The
comment at `:570–576` records exactly what it exists to prevent:

> Honour the request only if the target genuinely produces it; otherwise fall back to the nearest
> compatible target TFM (never a newer major than requested) so the obj path mutato derives — and
> deletes to force re-instrumentation — matches what MSBuild really builds. Without this, a
> warm-obj re-run derives a phantom `obj/<requested-tf>/` path, can't delete the real assembly,
> and the target's Csc is skipped as up-to-date -> "no mutant catalog".

That's the `--tf`-below-lib-max obj-path brick (Nerdbank.MessagePack). A table-driven test —
target TFMs × requested × expected — is the natural pin, and it doesn't exist.

### 2. SDK version ordering — `SdkVersionComparer` :795

A hand-rolled `IComparer<string>` over SDK folder names. Its own comment (`:790–793`) names the
bug class:

> comparing prerelease ordinals numerically so preview.5 sorts after preview.4 (and after
> preview.10 correctly, unlike an ordinal string compare)

An off-by-one here picks the wrong SDK. Zero tests.

### 3. Path canonicalization — `CanonicalFullPath` :249

Already `public static` and pure. The comment at `:239–248` is a full incident writeup (#23):
symlinked entry paths split NuGet's restore-graph identity, transitive `PackageReference`s stop
flowing, and *"the failure looks impossible."* Affects any target under `/tmp` or `TMPDIR` on
macOS. Covered only indirectly, by the `SymlinkedPathTests` E2E fixture.

### Why they can't be tested where they are

`DetectTfms`, `ResolveTargetTf` and `PickTf` are **instance** methods. Constructing a
`BuildTooling` runs `FindCsc(projectDir)` and `ResolveSdkVersion`, which shell out to `dotnet`
(`:46`, `:768–788`) and resolve real SDK paths on disk. So exercising a pure TFM decision requires
a working SDK layout and a subprocess.

The constructor also takes **eight positional parameters**, six of them bare `bool`/`string`:

```csharp
public BuildTooling(string projectDir, string? wrapperOverride, bool numericLiterals,
    bool dataDetail, string gatedOps, bool includeGenerated, bool plain, bool sharedOutput = false)
```

Called from exactly one place (`Orchestrator.cs:416`), from six merged locals that are *also*
stored as six `RunPlan` fields — two copies of the same settings with no type distinguishing them.
([Arch 2](02-instrumentation-request-type.md) addresses that half.)

## Proposed shape

Three small modules out; the plumbing stays.

```csharp
internal static class TfmPolicy
{
    public static string Resolve(string[] targetTfms, string? requested, string? testsDll, string? pinned = null);
    public static string Pick(string[] tfms, string? testsDll);
}

internal sealed class SdkVersionComparer : IComparer<string>   // move as-is, make it reachable
internal static class PathCanon { public static string Full(string path); }
```

`DetectTfms` stays behind — it reads MSBuild properties, so it's plumbing. It should *return* the
TFM array that `TfmPolicy` then decides over; that split is the whole change.

`BuildTooling` keeps MSBuild invocation, process driving, and the build-failure presentation.

## Work plan

1. Move `CanonicalFullPath` → `PathCanon`. Already `public static`; pure mechanical move.
2. Move `SdkVersionComparer` out of the file, make it reachable from `Cli.Tests`. Add tests.
3. Split `ResolveTargetTf` / `PickTf` from `DetectTfms`: policy becomes static and takes the TFM
   array as a parameter; `BuildTooling` keeps the MSBuild read and calls the policy.
4. Add the table-driven TFM test.

Each step is independently shippable. Step 3 is the only one requiring judgement.

## Tests this unlocks

- **TFM negotiation**, table-driven: `(targetTfms, requested, testsDll, pinned) → expected`.
  Include the regression rows explicitly — request above the target's max, `netstandard2.0`-only
  targets, a pinned TFM, and the never-a-newer-major rule.
- **SDK ordering**: `preview.4 < preview.5 < preview.10 < GA`, mixed majors, malformed folder
  names. Three lines each; the whole class is pinnable in a dozen cases.
- **Path canonicalization**: symlinked components resolve; already-real paths are unchanged;
  non-existent paths don't throw. (A symlink-creating test needs care on Windows CI — see risks.)

## Risks / open questions

- **Low blast radius, but `TfmPolicy` sits on the critical path.** A behaviour change here breaks
  every run. The move should be strictly mechanical; write the tests *against current behaviour
  first*, then move.
- `CanonicalFullPath` swallows exceptions today (`try` at `:252`). Preserve that exactly — the
  fallback path is load-bearing on filesystems where resolution fails.
- Symlink tests on Windows need developer mode or admin for `CreateSymbolicLink`. Either guard
  the test by platform or assert on the non-symlink paths cross-platform and keep the symlink case
  macOS/Linux-only. CI runs macOS; check what the matrix actually covers before assuming.
- Worth confirming nothing outside `BuildTooling` already calls `CanonicalFullPath` in a way that
  depends on it living there (it's `public static`, so it may have callers).

## Done when

- `TfmPolicy`, `SdkVersionComparer` and `PathCanon` are reachable without constructing anything
  that starts a process.
- Each has in-process tests in `Cli.Tests`, including a row per known incident.
- `BuildTooling` holds MSBuild invocation and process driving; it decides no policy.
