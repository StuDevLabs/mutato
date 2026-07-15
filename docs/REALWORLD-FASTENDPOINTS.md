# Real-world run: FastEndpoints (xunit.v3 / ASP.NET Core integration) — **streak run 3/4 re-pick, TRIPPED**

Date: 2026-07-15. Target: **[FastEndpoints/FastEndpoints](https://github.com/FastEndpoints/FastEndpoints)**
@ `889a1fc` — "A light-weight REST API framework for ASP.NET" by Đĵ 𝓝𝓲𝓽𝓲𝓷. Full clone at
`~/conductor/workspaces/FastEndpoints`. Wayfinder [#46 streak](https://github.com/slang25/mutato/issues/46)
**run 3/4**, dimension **ASP.NET Core integration suite** — the re-pick after `JasperFx/alba`
([#87](https://github.com/slang25/mutato/issues/87)) tripped and its two mutato defects (in-process
worker base dir, cold-phase host-lifecycle hang [#89](https://github.com/slang25/mutato/issues/89))
were fixed. Ticket [#90](https://github.com/slang25/mutato/issues/90).

**Outcome: TRIPPED — but the trip is NOT a mutato correctness bug.** The target's own **Debug build
stack-overflows uncatchably** in recursive request validation (Release is green), which no host can
catch — so mutato can't score it. The one genuine mutato rough edge it exposed was a **crash-diagnostic
truncation** that hid the exception header; fixed inline (general head+tail stderr digest) + fixture +
revert-verified test, engine harness **31/31**. **Consecutive streak stays 0/4** (an engine fix was
required); the ASP.NET dimension keeps its slot with a fresh re-pick.

## Target profile

- **Library** `Src/Library/FastEndpoints.csproj` → assembly `FastEndpoints` (117 `.cs`, ~13.5k lines):
  the REPR-pattern endpoint framework. Multi-targets **`net8.0;net9.0;net10.0`**, `FrameworkReference
  Microsoft.AspNetCore.App`, `IsAotCompatible=true`, **strong-named** (`FastEndpoints.snk`) with a real
  key + a wall of `[assembly:InternalsVisibleTo("Int.FastEndpoints, PublicKey=…")]` (`Src/Library/Metadata.cs`).
- **Tests** `Tests/IntegrationTests/FastEndpoints/Int.FastEndpoints.csproj` — **plain xunit.v3 3.2.2 +
  `OutputType=Exe`** (native MTP exe, the shape mutato binds first-try), single **`net10.0`**,
  `SignAssembly=true` + same key, FakeItEasy + Shouldly. Boots the `TestHarness/Web` app in-memory via
  `WebApplicationFactory`/`TestServer`; 40 test files, **217 tests**.
- No PR CI on GitHub (only `publish-to-nuget.yml`; they use Azure Pipelines). Baseline verified by hand.
- SDK 11.0.100-preview.5 installed; no `global.json` pin.

## The scouted risk (signing/IVT) was a non-issue

The scout flagged "verify signing/IVT up front." **It just worked**: the single-pass `--tests-project`
build recompiled the instrumented `FastEndpoints.dll` through csc-mutato **preserving the strong name +
every `InternalsVisibleTo` grant** (csc-mutato passes the project's own `/keyfile` + public-sign flags
through untouched), and `Int.FastEndpoints` — itself signed with the same key — bound the mutated
assembly by strong name with no error. Build + instrument were clean: **1347 mutants** (1253 warm, 94
cold `.cctor`) in ~42–51s.

## The trip: an uncatchable StackOverflowException in the target's Debug build

The baseline **coverage pass crashed** — the warm worker died mid-suite. Triage:

| Run | Config | Result |
|---|---|---|
| `dotnet run` (raw suite) | **Release** | **217 passed / 0 failed**, 8.8s — genuinely green |
| `dotnet run` (raw suite) | **Debug** | **SIGABRT (exit 134)** — `Stack overflow.` |
| mutato worker (`--host xunit`) | Debug (mutato's default) | **SIGABRT (exit 134)** — same `Stack overflow.` |

The crash, identical in the raw Debug suite and under mutato:

```
Stack overflow.
   at FastEndpoints.ReflectionExtensions.IsComplexType(System.Type)
   at FastEndpoints.ReflectionExtensions.IsValidatable(System.Type)
   at FastEndpoints.Endpoint`2.<ValidateRequest>g__ValidateRecursively|145_0(object, string, List<ValidationFailure>, HashSet<object>)
   …
```

The common denominator is `FastEndpoints.ReflectionExtensions.IsComplexType`, which recurses without a
depth cap and is reached from more than one call site — the raw-Debug abort came in through recursive
request **validation** (`Endpoint.ValidateRequest.ValidateRecursively`), while the mutato re-validation
aborted through the **test-client URL builder** (`HttpClientExtensions.GetTestUrlFor` →
`GetValueAsString` → `IsComplexType`, from `Web.InventoryTests.DeleteProductSuccess`). Whichever test
runs first overflows. In **Release** the suite passes — the JIT's optimizations (smaller frames, folded
base cases) plus System.Text.Json's own cycle guard (`maxDepth 64`, seen returning handled 500s for the
deliberate `stj-infinite-recursion` endpoint) keep it bounded. In **Debug** the larger, un-optimized
frames overflow the stack on a deeply/self-referentially-nested request DTO, and a
**`StackOverflowException` is uncatchable** — it aborts the whole process. This is **target-owned** (a
latent Debug-only defect in FastEndpoints) and mutato inherits it because it builds Debug (as every
prior clean run has). No per-mutant guard can help: the baseline can't even be established.

**Disposition:** a red/crashing baseline *owned by the target's own suite* is streak-neutral per the map
— *provided mutato reports it comprehensibly*. It did not (see below), so an engine fix was required →
the streak does not advance. Per the "no target-specific build accommodations" principle, mutato does
**not** special-case this (no Release fallback, no SOE detection, no FastEndpoints knowledge): it builds,
the target's suite crashes, and mutato's job is to make the crash **legible**.

## The mutato rough edge (fixed): crash diagnostic truncated the exception header

On a worker crash mutato prints the dead worker's stderr — but it kept only the **last 4000 chars**
(`err[^4000..]`, in two places: `WorkerPool.SpawnAsync` and `Worker.StderrTailAsync`). The crash banner
is **not** at the top of stderr here: the worker redirects the suite's console output to stderr, so the
`Stack overflow.` banner lands in the *middle*, after ~9 KB of ASP.NET request logs. A tail window
showed only a mid-stack slice ending in `AuthenticationMiddleware` / `ExceptionHandlerMiddleware`; a
naive head+tail window elides it too — the **`Stack overflow.` banner + the telling
`FastEndpoints.ReflectionExtensions.IsComplexType` / `ValidateRecursively` frames were dropped**, leaving
an unactionable fragment.

**Fix** (`src/Mutato.Cli/WorkerPool.cs`): `StderrDigest` **anchors on the .NET host's crash banner**
(`Stack overflow` / `Unhandled exception` / `Process terminated` / `Fatal error` — HOST markers, not
knowledge of any exception type) wherever it sits, and keeps the banner + the innermost frames beneath
it (where it actually threw). It falls back to a head+tail window only when no banner is recognized.
Applied to both truncation sites.

- New fixture `tests/fixtures/CoverageCrash` — a tests project whose baseline emits a ~9 KB log-like
  preamble to stderr, then overflows the stack uncatchably in a distinctively-named non-inlined method
  (`RecurseForeverMarker`), exactly the FastEndpoints shape (banner buried mid-stderr). New
  `CoverageCrashDiagnosticTests` asserts both `Stack overflow` and `RecurseForeverMarker` reach mutato's
  crash report. **Revert-verified**: force the head/tail fallback (disable banner anchoring) and the
  banner is elided → the test fails (`Not found: "Stack overflow"`).
- Engine harness **31/31**.

**Validated on the real target:** re-running FastEndpoints `--baseline-only` with the fix, mutato's crash
report now reads:

```
coverage pass crashed — the warm host died running the suite. Worker stderr:
  … [364 lines of pre-crash output omitted] …
Stack overflow.
   at FastEndpoints.ReflectionExtensions.IsComplexType(System.Type)
   at FastEndpoints.HttpClientExtensions.GetValueAsString(System.Object, System.Type)
   at FastEndpoints.HttpClientExtensions.GetTestUrlFor[…](HttpClient, object, bool)
   …
   at Web.InventoryTests.DeleteProductSuccess()
```

— the reader immediately sees it's the target's `IsComplexType` Debug overflow (down to the exact test),
not a mutato failure.

## Verdict

**TRIPPED — consecutive streak stays 0/4.** The ASP.NET Core integration dimension again proved the
thorniest: `alba` (#87) exposed two real mutato host-lifecycle defects (both fixed), and FastEndpoints
exposed a Debug-build **target** defect (uncatchable `StackOverflowException`) that mutato cannot score
around, plus one genuine mutato diagnostic gap (now fixed). No engine correctness bug this time — signing
/ IVT / instrument / the fixed host lifecycle all held. The dimension keeps its slot with a fresh re-pick.

Engine harness **31/31** (30 + the new `CoverageCrashDiagnosticTests`), revert-verified.

## Notes for the re-pick

- FastEndpoints is unrunnable under mutato's Debug default until its recursive validation gets a depth
  cap (their bug) or mutato grows a way to run a target in Release (M-scope; Release mutation testing is
  semantically different and out of this map). A scoped `--test-class`/`--files` run avoiding the
  recursive-validation tests would complete but wouldn't be a representative full-suite score.
- Backup Dim-3 candidate is `ThreeMammals/Ocelot` (real localhost Kestrel ports + HTTPS pfx → port/cert
  flake on macOS under parallel workers; prerelease xunit.v3 4.0). Watch `--concurrency`/`--test-class`.
