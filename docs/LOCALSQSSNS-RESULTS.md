# Real-world run: LocalSqsSnsMessaging (justeattakeaway)

> ℹ️ **Reading the kill percentages below:** this run **cannot** carry the rerun drift that
> inflated some warm-path scores — it predates the `vstest` host the bug required (2026-07-14).
> It is a default-settings run, so it can still mis-score first-touch mutants in either
> direction. Both caveats, the exposure rule and the per-document verdict:
> [`KILL-PERCENTAGE-CAVEATS.md`](KILL-PERCENTAGE-CAVEATS.md). **Mutant counts are unaffected
> either way.**

Target: <https://github.com/justeattakeaway/LocalSqsSnsMessaging> — an in-memory AWS SQS/SNS
fake. **TUnit 1.58 + Microsoft.Testing.Platform, SDK 10.0.301.** Chosen because it's a real,
non-trivial TUnit/MTP suite with a shape we hadn't hit before (multi-target lib, sources glob'd
in from a sibling project, a large generated-serializer surface, and an ASP.NET-referencing test
project).

Run date: 2026-07-05. Ran `mutato` from source against a fresh clone.

## Result

After the two engine fixes below, the full library runs clean:

```
mutants   : 2108   killed 647   survived 327   no-coverage 1134   (1 cold .cctor)
score     : 66.4% (covered)
workers   : 11 (50 respawn),  warm 973 covered @ ~191 ms/mutant
phases    : build 14.1s · coverage 1.3s · warm 30.7s · total 46.2s
```

Scoped smoke (`--filter LocalSqsSnsMessaging.ApiUsageTracker`): 35 mutants, **84.8%**, 5 real
survivors (all unasserted `OrderBy` → `OrderByDescending` — the tests check contents, never
order). Baseline green, 14.6s. Survivor quality across the full run is good: `ThrowIfNull`
block-removals, `Dispose()` removals, `ActivitySource` name → `""`, error-code strings → `""`,
`QueryStringParser` hex/percent boundary comparisons — all genuine, actionable test gaps.

## Rough edges found

### 1. [FIXED] Worker fails to start on test projects that reference a shared framework

**Symptom:** `worker failed to start`, run aborts. Nothing else.

**Root cause:** the warm host is launched as `dotnet exec Mutato.Cli.dll --worker …`, so it runs under
**mutato's own** `runtimeconfig.json`, which references only `Microsoft.NETCore.App`. This test
project has `<FrameworkReference Include="Microsoft.AspNetCore.App"/>` (for OpenTelemetry test
infra), and its module initializer touches `Microsoft.Extensions.DependencyInjection.Abstractions`
— an assembly that lives in the **ASP.NET Core shared framework** and is therefore *not* copied to
the test output dir. The worker's assembly-resolve handler only probes the test output dir, so it
can't find it → `FileNotFoundException` in `<Module>.cctor` → the worker dies before `READY`.

This is orthogonal to the net8/net10 dimension: retargeting the test project to net10 just changed
the missing version from `8.0.0.0` to `10.0.0.0` — the assembly was never in the probing path
because it's a shared-framework assembly.

**Fix** (`src/Mutato.Cli/Program.cs`, `BuildWorkerRuntimeConfig`): synthesize a worker
`runtimeconfig.json` that keeps mutato's net10 `Microsoft.NETCore.App` but **adds every extra
shared framework the test's runtimeconfig lists** (e.g. `Microsoft.AspNetCore.App`), pinned to the
worker's own runtime version so roll-forward hosts net8 test assemblies too. Passed to the worker
via `dotnet exec --runtimeconfig <merged>`. Inert when the test references no extra framework
(returns null → byte-identical to the old launch), so existing xUnit/TUnit suites are unaffected.
Verified against the **unmodified net8 repo**.

### 2. [FIXED] Opaque "worker failed to start" — worker stderr was swallowed

`Spawn()` discarded the worker's stderr (`_ = Task.Run(() => wp.StandardError.ReadToEnd())`), so a
worker that died before `READY` produced only the generic message. That's what made #1 hard to
diagnose. Now, on a failed spawn, the captured stderr tail is written to our stderr.

### 3. [FIXED] Unhandled `IOException: Broken pipe` aborts the whole sweep

**Symptom:** on the first full run the sweep reached 967/973, then crashed (exit 134) with
`System.IO.IOException: Broken pipe` at the `RUN`-send in the `Drive` loop.

**Root cause:** this suite is timing/async-heavy and produced **~50 hard-kills + respawns**. When a
worker dies mid-flight (a mutant that crashes the host, or a host killed out from under the lane),
the *next* `wp.StandardInput.WriteLineAsync("RUN …")` throws a broken-pipe `IOException` that
wasn't caught → unhandled → the entire run dies, discarding all progress.

**Fix** (`Drive`): wrap the `RUN` send + read in `try/catch (IOException or ObjectDisposedException)`
and route a dead-worker exactly like a non-response — the existing null path hard-kills + respawns.
Re-ran the full library: 50 respawns, zero crash. This is a general robustness fix, not
LocalSqsSnsMessaging-specific; any suite with enough respawns could have hit it.

## Rough edge still open (highest-value next step)

### 4. Generated code is mutated, with no way to exclude it

**91% of the mutants (1921 / 2108) landed in generated `.g.cs` files** (JSON/query serializers and
operation handlers — `SqsJsonSerializers.g.cs`, `SnsQuerySerializers.g.cs`, `*OperationHandler.g.cs`).
They carry **277 of 327 survivors and 1104 of 1134 no-coverage**. The hand-written surface is only
**187 mutants** (50 survived, 30 no-coverage, ~68% covered).

Consequences: ~10× the mutants and wall-time we'd want, a survivor list flooded with serializer
noise, and a headline score that mostly measures generated code. The only filter today is
`--filter <Ns.Or.Type>`, but generated types share the target's namespace, so it can't carve them
out.

Stryker.NET excludes generated code by default (files ending `.g.cs` / `.Generated.cs`, files with
an `// <auto-generated>` header, and members with `[GeneratedCode]`/`[CompilerGenerated]`).
**Proposal:** skip auto-generated files in `SchemataRewriter` by default (`<auto-generated>` header
sniff + `.g.cs`/`.Generated.cs` name convention), plus an opt-in include and a `mutato`/`exclude`
file-glob in `mutation-config.json`. This is the single biggest quality win for real repos.

## Smaller notes

- **Artifacts output layout** (`UseArtifactsOutput`, `artifacts/bin|obj/`): the tool printed a
  benign `target obj assembly not found (…/artifacts/obj/…/debug_net8.0/…)` note, then the
  single-pass build resolved everything correctly. Worth a regression fixture but not broken.
- **Exit code 2** on the full run is *by design* (`survived > 0 → 2`), not a failure.
- **Retargeting the test project is NOT the workaround** — the runtimeconfig merge (#1) is. (En
  route we saw net10 also trips `NU1510` warn-as-error, a repo-side pruning warning, unrelated to us.)

## [RESOLVED 2026-07-12] Generated-code exclusion shipped (#48/#49)

The proposal above is now the default. mutato skips a source file when its name carries a
generated suffix (`.g.cs`/`.g.i.cs`/`.designer.cs`/`.generated.cs`) **or** it opens with an
`<auto-generated>` header comment; `--include-generated` (config `includeGenerated`) opts back
in and composes with `--filter`/`--files`. The run summary prints a one-liner
(`skipped N generated file(s) — --include-generated to mutate them`); the JSON report schema is
unchanged (the headline now means "score of your hand-written code"). Member-level
`[GeneratedCode]` detection is deferred (rare — generators emit separate partial files).

Re-run of the full library on a fresh clone (AWSSDK v4, commit `5240190`) with the fix:

```
mutants   : 657   (was 2108 — the generated serializer surface is gone)
report    : 0 generated files present (was ~1451 generated mutants)
status    : killed 298 · survived 194 · no-coverage 165  (was no-coverage 1134)
score     : 60.6% covered  (a credible, actionable number on owned logic)
```

The survivor list is now all hand-written logic (`InternalSqsClient` policy-JSON keys,
`SqsMoveTaskJob` counter arithmetic, `Dispose()` block-removals) — the serializer noise is gone.
Regression coverage: `tests/fixtures/GeneratedCodeExclusion` + `GeneratedCodeExclusionTests`
(both detection signals, default-skip and `--include-generated`), revert-verified.
