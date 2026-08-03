# E36 — fsc-wrapper redirect spike (F# support, phase 1)

> **Status (2026-08-03): promoted.** The FCS rewrite core + snippet harness that grew
> here (phase 3) now live at `src/Mutato.FscWrapper` (the production `fsc-mutato`,
> bundled beside the CLI) and `tests/FscRewriter.Tests`; the CLI drives F# targets
> end-to-end (see docs/FSHARP-SUPPORT-PLAN.md §8). This folder keeps the phase-1/2
> seam-proof artifacts: the logging/relocating spike wrapper and the hello fixtures.

**Question:** does the `DotnetFscCompilerPath` seam give us the same clean leaf-compiler
hook for F# that `CscToolPath`/`CscToolExe` gives us for C# (E26)? What exactly does the
Fsc task hand the compiler, and does source relocation + a schemata-shaped splice survive
the real fsc?

**Verdict: yes on all counts.** Proven end-to-end on macOS with the repo-pinned SDK
(10.0.302): redirect → argv capture → temp-dir source relocation → env-gated
if/then schemata splice → real fsc compile → runtime mutant toggle in one binary.

## What was proven

1. **The hook is clean.** `dotnet build -p:DotnetFscCompilerPath=<abs>/fsc-mutato.dll`
   redirects every F# compile in the graph through the wrapper (the SDK default in
   `Microsoft.FSharp.NetSdk.props` is guarded by `Condition="'$(DotnetFscCompilerPath)' == ''"`).
   The Fsc task launches `dotnet <our dll> @<responsefile>` — a single csc-style rsp,
   one arg per line, and it is a complete, faithful description of the compile: `-o:`,
   `--debug:portable`, every `--define:`, every `-r:`, `--target:`, `--optimize∓`,
   and the **ordered** source list. Same inherit-the-whole-compilation-at-the-leaf
   property E26 banked on. Also works under `dotnet build -f <tfm>`.

2. **Paths are relative, cwd = project dir.** `-o:obj/Debug/net10.0/HelloLib.dll`,
   `Library.fs`. The wrapper process runs with the project directory as cwd, so relative
   resolution just works — but the production wrapper must canonicalize before matching
   user files (the Dekaf `CanonicalFullPath` lesson applies here too).

3. **Generated sources lead the list.** `obj/.../<proj>.AssemblyInfo.fs` and
   `.NETCoreApp,…AssemblyAttributes.fs` come before user files. The injected F# runtime
   module can slot anywhere before the first user file; generated files are recognizable
   for exclusion the same way the C# wrapper's world works.

4. **Relocation + splice + real fsc all compose.** The wrapper copied every source to a
   temp dir (swapping argv entries *in place* — order is semantic in F#), replaced
   `a + b` with the actual schemata shape

   ```fsharp
   (if System.Environment.GetEnvironmentVariable "MUT" = "1" then a - b else a + b)
   ```

   and the real fsc compiled it clean. One binary: `add 2 3` prints `5` normally and
   `-1` under `MUT=1` — the whole mutato activation model in miniature.

## Repro

```sh
dotnet build Wrapper/FscWrapper.csproj -c Release
rm -rf Hello*/bin Hello*/obj
env FSC_REAL_DLL=/usr/local/share/dotnet/sdk/10.0.302/FSharp/fsc.dll \
    FSC_MUTATO_MODE=mutate \
    FSC_MUTATO_TO='(if System.Environment.GetEnvironmentVariable "MUT" = "1" then a - b else a + b)' \
    dotnet build HelloCli/HelloCli.fsproj -c Debug -nodeReuse:false \
      -p:DotnetFscCompilerPath=$PWD/Wrapper/bin/Release/net10.0/fsc-mutato.dll
dotnet HelloCli/bin/Debug/net10.0/HelloCli.dll          # add 2 3 = 5
env MUT=1 dotnet HelloCli/bin/Debug/net10.0/HelloCli.dll # add 2 3 = -1
```

`FSC_MUTATO_LOG` (default `/tmp/fsc-mutato.log`) captures raw argv + expanded rsp per
invocation. Modes: `passthrough` (default) | `relocate` | `mutate`.

## Phase 2 — real lib (FsToolkit.ErrorHandling, 2026-08-03)

Ran the wrapper against a real multi-TFM F# library (clone in `.context/`; SDK pin
9.0.100→9.0.306, whose `NetSdk.props` has the identical `DotnetFscCompilerPath` guard).
All green:

1. **fsc is deterministic.** Two plain clean Debug builds of the core lib
   (netstandard2.0 + netstandard2.1 + net9.0) hash byte-identical — so "byte-identical
   pass-through" is a meaningful, mechanizable regression check for the production wrapper.
2. **Pass-through is byte-identical.** Clean build through the wrapper (3 fsc invocations,
   one per TFM) produced hash-identical dlls to the plain build. A net10-runtime wrapper
   forwarding to SDK 9's fsc.dll is fine — the child `dotnet fsc.dll` resolves its own
   runtime from fsc's runtimeconfig.
3. **Full relocation survives a real build + suite.** `relocate` mode shipped all 98
   sources (lib + Expecto test project + generated `obj/` files) through per-file temp
   dirs; build clean, and the suite (Expecto via YoloDev.Expecto.TestSdk → VSTest) passed
   identically to the pre-wrapper baseline: 1453 passed / 0 failed / 8 skipped. No
   sourcelink complaints about the out-of-repo temp paths.

## Phase 3 — FCS RewriteCore (2026-08-03)

`RewriteCore/` (written in F#, per the plan — walking `SynExpr` is pattern matching) is a
first real rewrite engine behind `FSC_MUTATO_MODE=fcs`, scoped by `FSC_MUTATO_ONLY=<-o stem>`:

- **Parse:** FCS (pinned NuGet 43.12.204) untyped AST per source, with the argv's
  `--define:`s. Generated `obj/` sources and `.fsi` skipped.
- **Walk:** reflection-based generic traversal (`FSharpValue.GetUnionFields` over the
  compiler's AST types) enumerates every `SynExpr` without hand-writing the ~60-case
  walker — new FCS constructors can't be silently missed. Deliberate skips: quotation
  bodies, `inline` binding bodies, `[<Literal>]` bindings, attribute arguments.
- **Candidates:** tranche-1 infix operators (arith, comparison, boolean), one
  representative replacement per site, string-concat `+` screened out syntactically.
- **Splice:** `(if Mutato.FSharp.MutantControl.IsActive <id> then <mut> else <orig>)`
  by range, nested candidates duplicated into both branches exactly like the C# engine's
  Roslyn rewrite. Rendering records the FINAL span of every mutated-branch copy.
- **Runtime:** internal F# module (`MUTATO_ACTIVE` env activation), prepended before the
  first source — the minimal seed of the production `MutantContext` port.
- **Parse gate:** each spliced file is re-parsed with FCS (~ms) before any compile.
- **Backstop:** probe compile with the REAL fsc (`-o` to temp, `--warn:0 --warnaserror-`
  appended), errors blamed on the innermost recorded span, drop → re-splice → iterate;
  fails open to pass-through on anything unattributable.

**Results.** HelloLib: 2 mutants, per-id toggling exact. FsToolkit.ErrorHandling:
**11/11 mutants across 6 files survive** (1 probe pass, 0 backstop drops), baseline suite
green with all mutants dormant (1453/0/8 — inactive-behavior preservation), and activated
mutants are killed (two `<`→`>=` while-condition mutants each fail 4 tests in ~1s).

**Findings worth keeping:**

1. **The offside failure mode is real and now characterized.** First run: a multi-line
   operand (`while ok\n && index < xs.Length do`) kept its interior line left of the
   spliced `if` → FS3122/FS0010 parse errors. Fix: collapse multi-line branch copies onto
   one line (newline+indent → single space — token-safe), behind a conservative screen
   (slice must have no `//`, `(*`, multi-line-capable strings, `{}`/`[]`, or
   offside-block keywords). Recovered all affected mutants.
2. **FsToolkit is the inline worst case: 390 `let inline` functions**, so the inline
   carve-out leaves only 11 candidates in the whole library. The carve-out is correct
   (inline bodies land in consumer assemblies where the internal runtime is unreachable)
   but this measures its price; revisiting inline support is a real tranche-2 item, not
   a nice-to-have.
3. **Judging the backstop with the real fsc** (not in-process FCS) costs one probe
   compile (~2-4s here) per iteration and removes the FCS-version-skew misjudgment class
   entirely — the judge IS the emitter.
4. Known v1 noise source (accepted): named-argument/property-initializer `=` parses as
   `op_Equality` in the untyped AST, so `f(x = 3)` can yield odd mutants; the backstop
   kills the uncompilable ones, the rest need the typed pass.

## Phase 3b — snippet harness (2026-08-03)

`RewriteCore.Tests/` is the FCS twin of `tests/Rewriter.Tests`: TUnit, snippet-in →
catalog + pristine/mutated assemblies out, assertions on operator/replacement pairs
(never console text). Two differences from the C# harness, both forced by F#:

- The test host is **C# driving the F# core by project reference** — TUnit's source
  generators don't run on F# projects, and F# has no source-linking trick; a project
  reference to the same assembly the wrapper ships is the equivalent guarantee.
- Snippets are compiled by the **real fsc** (TPA closure as `-r:`s, ~0.7s per compile)
  and each per-mutant activation loads the mutated dll in a **fresh ALC with
  `MUTATO_ACTIVE` set during forced module-init** — every load gets an isolated
  static-state copy, so env-var activation works in-process.

9 tests, ~6.5s: activation grid (baseline parity point-by-point + every catalogued
mutant live when selected — including the nested `a + b * c` duplication and the
collapsed multi-line `while` condition), tranche-1 operator family coverage, all four
carve-outs (inline, quotations, `[<Literal>]`, string-concat `+`), the collapse screen
(commented multi-line operand), and backstop precision (custom type with `+` but no
`-`: exactly the uncompilable mutant drops, its neighbour survives).

**The harness caught a real bug on its first run:** one bad mutant can produce several
diagnostics in a single probe pass; after the first error dropped it, the second error's
span belonged to an already-dropped id, fell through blame, and triggered a spurious
whole-file revert (silently discarding the innocent neighbour mutant — exactly the
Humanizer incident class). Fixed: errors whose containing spans are all already-dropped
are settled by the pending re-splice; only a span-less offset reverts the file.

## Not covered here (next phases)

- Windows / desktop-MSBuild shim branch (`FscToolPath`/`FscToolExe`) — we only ever
  build via `dotnet build`, so the `DotnetFscCompilerPath` branch is the one that matters,
  but Windows `dotnet build` should be smoke-tested when the wrapper goes real.
- FCS parse/typecheck, range-based splicing, backstop — phase 2/3
  (`docs/FSHARP-SUPPORT-PLAN.md`).
- The naive text `Replace` here is a stand-in, deliberately: the point was the seam,
  not the rewrite.
