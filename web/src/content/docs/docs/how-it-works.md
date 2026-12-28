---
title: How it works
description: Mutato mutates by rewriting source at compile time in a private build tree, then runs coverage-filtered tests in a pool of warm in-process hosts.
---

Mutato injects mutants by **rewriting source at compile time**, then runs the
tests once per mutant in a pool of warm, coverage-filtered hosts. There is
**one recompile total** — never a recompile per mutant.

> Want to see this visually? Try the [interactive walkthrough](/walkthrough/) to step through injected mutants, coverage-filtered execution, warm lanes vs. cold one-shots, and worker health policing.

## The compile-time rewrite

### `csc` and `fsc` hooks (single-pass build)

MSBuild's `Csc` task honours `CscToolPath` / `CscToolExe` and its `Fsc` task honours `DotnetFscCompilerPath`. Mutato points them at bundled compiler wrappers — **`csc-mutato`** for C# and **`fsc-mutato`** for F# — and builds your test project in a **single pass**:

- MSBuild flows the wrapper properties down the project graph, while Mutato scopes wrapping strictly to the target assembly (or assemblies); every other project in the graph compiles directly with the SDK's compiler.
- MSBuild's own copy-local step lands the instrumented target straight into the test output folder — no second build and no post-build DLL swap.
- `csc-mutato` parses the real compiler response file with Roslyn's own command-line parser and constructs a full `CSharpCompilation` with a semantic model, with no project-graph reconstruction. `fsc-mutato` parses F# sources with `FSharp.Compiler.Service` (see [F# support](/docs/fsharp/)).

### Type-aware schemata rewrite

Each mutation point becomes a runtime selection on `MutantContext.ActiveId` (`IsActive(id) ? mutant : original`). On C#, operators are chosen against Roslyn's semantic model so only **type-valid** mutants are emitted, each with an exact source span and replacement text recorded in the catalog. Every mutant is woven into one instrumented copy of the target assembly, and switching the active mutant is a single static field write (~0 µs). Because the rewrite happens on source with a semantic model, the resulting IL is **valid by construction**.

By default, `csc-mutato` compiles mutated C# targets with `/optimize+` while preserving your configuration's preprocessor defines (such as `DEBUG`, so `Debug.Assert` still runs) and building test projects normally. That keeps instrumented Debug code fast and prevents inflated unoptimised stack frames from overflowing deep-recursion tests (`--no-optimize` disables it).

### Compile-error backstop

The mutated compilation is verified before the real compiler builds the final assembly — on C#, in-process with Roslyn under the real assembly name and strong-name key so `InternalsVisibleTo` still holds; on F#, through a parse gate, an in-process blame front-run, and a real `fsc` probe. Any mutant that fails to compile is dropped before the real compile runs.

### Hazard guards

Mutated code can loop forever, recurse past the stack, or leave a task incomplete. On C#, Mutato weaves guards to unwind those hangs in-process instead of waiting for the outer timeout to kill the worker:

- **Loop and recursion guards** are woven only into scopes that contain a mutation. Infinite loops and broken base cases throw catchable exceptions in-process instead of hanging the run or crashing the worker.
- **Await guard** *(on by default; `--no-await-guard` or `await-guard: false` disables)* routes waits on tasks in target code (`await`, `await …ConfigureAwait(…)`, `.Wait()`, `.Result`, `.GetAwaiter().GetResult()`) through `MutantContext.Guard` / `GuardSync`. When no mutant is active or no deadline is armed, the task passes straight through. When a mutant leaves a task forever incomplete, the guard faults it with `MutationTimeoutException` at the mutant's deadline so the test unwinds in-process without killing and respawning the worker. It adds no mutants and does not change the mutant set.

### Injected runtime

The static surface the instrumented code calls into (`MutantContext`) is **injected as source into each target** (both C# and F#), so every instrumented assembly is self-contained — no extra DLL to deploy, no `deps.json` patching. When several copies of `MutantContext` coexist (for example, the worker's copy alongside multiple C# or F# targets), all mutable state lives in corlib-typed cells acquired through a process-global `AppDomain` rendezvous, so every copy aliases the same state. Multi-target runs assign each instrumented assembly a disjoint ID base so their mutants never collide.

### Private build isolation

Mutato rewrites scratch copies without changing your source files' timestamps, and compiler tool paths are not tracked MSBuild inputs. If an instrumented build wrote into your normal `obj/` and `bin/` directories, MSBuild would consider the mutated assembly up to date, and a subsequent `dotnet pack` or `dotnet publish` could ship mutated code.

To prevent that, Mutato redirects the build graph to a private **`obj/mutato/`** and **`bin/mutato-<config>/`** tree:

- Mutated assemblies never touch your regular build output, and your normal incremental build state stays intact.
- `bin/mutato-<config>/<tfm>` sits at the same directory depth as `bin/<config>/<tfm>`, so tests that walk up relative paths to locate fixtures continue to work.
- Existing NuGet restore outputs are reused when present so private builds avoid unnecessary restores, and stay as they are while they are up to date.

## Running the mutants

### Coverage pass and routing

Mutato runs **one unmutated coverage pass** to verify a green baseline and record which tests execute each mutant. By default (when the coverage pass finishes under a minute), it also runs a second unmutated pass (`--recheck`) in the same process to verify that the suite is idempotent and to detect **first-touch-only** mutants — code in static caches, `Lazy<T>` initialisers, or one-time registrations that only executes on the first run. On C#, mutants inside static constructors and private helpers reachable only from type initialisers are routed cold statically. See [Trusting the score](/docs/trusting-the-score/) for the full set of isolation checks.

### Warm host pool

Covered warm mutants are sharded across *N* long-lived worker processes. For each mutant, a worker flips `ActiveId` and reruns **only its covering tests**, stopping at the first failure.

Each worker is your test project's own app (`dotnet exec tests.dll`), started on the runtime and settings its `runtimeconfig.json` asks for, with Mutato's worker loaded as a .NET startup hook that takes over before `Main`. None of Mutato's own dependencies are loaded into the test process; Mutato adds only its small worker and a framework driver that binds your suite's own copy of xUnit, NUnit, MSTest, TUnit, or MTP (see [Test frameworks](/docs/test-frameworks/)). Test processes run in isolated copies of the test output directory so files written by one lane cannot interfere with another.

### Cold one-shots, adaptive budgets, and crash respawn

- **Cold one-shot subprocesses** run static-constructor and first-touch mutants in a fresh process with `MUTANT_ACTIVE_ID` seeded before any target type initialises.
- **Adaptive budgets** size each mutant's time limit from its covering tests' measured baseline durations (capped by `--timeout`), rather than waiting for a fixed worst-case ceiling on fast tests.
- **Crash respawn and alone re-score** automatically replace any worker that crashes or overstays its budget, re-run a mutant whose worker died before any of its tests started, and re-run timeout kills alone after the sweep to distinguish real hangs from machine contention.

For ReadyToRun precompilation, run history, and incremental verdict reuse, see [Performance and history](/docs/performance-and-history/).

## Reports

Survivors are rendered as exact terminal diffs, a self-contained interactive HTML report, or Stryker-schema JSON — all spliced from the rewriter's own replacement text — and `--gui` streams the run live into a native desktop window. See [Reports and live GUI](/docs/reports-and-gui/).

## Why source rewriting

The approach was proven across three generations: a Harmony runtime-detour prototype, a Mono.Cecil static IL weave, and finally this compiler-wrapper source rewrite — which replaced the IL weave entirely. Rewriting source with a semantic model makes the invalid-IL bug class structurally impossible, maps every mutant to an exact source span, and works for Release builds too.
