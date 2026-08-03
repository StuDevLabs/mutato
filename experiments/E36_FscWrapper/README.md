# E36 — fsc-wrapper redirect spike (F# support, phase 1)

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

## Not covered here (next phases)

- Windows / desktop-MSBuild shim branch (`FscToolPath`/`FscToolExe`) — we only ever
  build via `dotnet build`, so the `DotnetFscCompilerPath` branch is the one that matters,
  but Windows `dotnet build` should be smoke-tested when the wrapper goes real.
- FCS parse/typecheck, range-based splicing, backstop — phase 2/3
  (`docs/FSHARP-SUPPORT-PLAN.md`).
- The naive text `Replace` here is a stand-in, deliberately: the point was the seam,
  not the rewrite.
