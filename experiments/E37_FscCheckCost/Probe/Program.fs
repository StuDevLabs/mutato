module Mutato.Experiments.FscCheckCost

// E37 — what does an FCS type-check pass cost inside an instrumented build?
//
// Two modes in one binary:
//
//   capture   (default)  — behaves like fsc: expand @rsp, dump the exact argv the Fsc
//                          task handed us into $FSC_ARGV_DUMP, then forward to the real
//                          fsc ($MUTATO_REAL_FSC) so the build still succeeds. This is the
//                          same seam fsc-mutato uses (DotnetFscCompilerPath), so the
//                          captured argv IS a production compile's argv.
//
//   --measure <dump.json> <mode>
//                        — replay one captured compile through FCS and time it.
//                          mode = parse   : ParseFile over every user source (what
//                                           RewriteCore does today)
//                          mode = project : GetProjectOptionsFromCommandLineArgs +
//                                           ParseAndCheckProject (whole-project types)
//                          mode = perfile : ParseAndCheckFileInProject over every user
//                                           source in compile order (what a per-file
//                                           typed candidate collector would call)
//                          mode = warm    : the loop, not the one-shot — see below
//
// Each measure run is its own process so peak working set is attributable.
//
// `warm` (added 2026-08-04) answers the question the cold matrix above cannot. Today's
// backstop spends a whole out-of-process `fsc` compile per pass. The alternative under
// consideration is the C# architecture: one FSharpChecker serves BOTH the typed
// candidate collector and the blame loop, with diagnostics read in-process off the same
// checker (`Backstop.cs` does exactly this on a CSharpCompilation). That trade only
// works if a SECOND check, on mutated sources, in a checker that has already checked
// the project once, is cheaper than the fsc probe it replaces. Every number in
// results.tsv is one process, cold, one check — so none of them says anything about it.
//
// The sequence, one process, one checker:
//   p0-collect      check the original project + GetAllUsesOfAllSymbols  (the typed tier)
//   splice          RewriteCore.Run(noBackstop=true) — production mutant sources
//   p1-probe        check the MUTATED project                (replaces probe compile #1)
//   p1b-cached      check it again, untouched                (cache identity sanity)
//   p2-one          rewrite ONE mutant file, re-check        (minimal re-splice)
//   p2-all          rewrite EVERY mutant file, re-check      (what fsc-mutato does today)
//   realfsc-mut     the real fsc on the same mutated argv    (the incumbent, same run)

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text.Json
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.CodeAnalysis.ProjectSnapshot
open FSharp.Compiler.Text

// ---------------- shared: the same source/define filters RewriteCore applies ----------------

let private isSourceArg (a: string) =
    not (a.StartsWith "-") && (a.EndsWith ".fs" || a.EndsWith ".fsi" || a.EndsWith ".fsx")

let private isGenerated (full: string) =
    let p = full.Replace('\\', '/')
    p.Contains "/obj/" || p.Contains "/bin/"

/// The files RewriteCore would actually collect candidates from.
let private userSources (argv: string[]) =
    [ for a in argv do
        if isSourceArg a && a.EndsWith ".fs" then
            let full = Path.GetFullPath a
            if not (isGenerated full) then yield full ]

// ---------------- capture mode ----------------

let private capture (argv: string[]) =
    let unquote (s: string) =
        if s.Length >= 2 && s.[0] = '"' && s.[s.Length - 1] = '"' then s.Substring(1, s.Length - 2) else s
    let expanded =
        [| for a in argv do
             if a.StartsWith "@" && File.Exists(a.Substring 1) then
                 for line in File.ReadAllLines(a.Substring 1) do
                     if line.Length > 0 then unquote line
             else a |]

    match Environment.GetEnvironmentVariable "FSC_ARGV_DUMP" with
    | null | "" -> ()
    | dir ->
        Directory.CreateDirectory dir |> ignore
        let outName =
            expanded
            |> Array.tryPick (fun a -> if a.StartsWith "-o:" then Some(Path.GetFileNameWithoutExtension(a.Substring 3)) else None)
            |> Option.defaultValue "unknown"
        let payload =
            {| cwd = Directory.GetCurrentDirectory()
               output = outName
               argv = expanded |}
        File.WriteAllText(Path.Combine(dir, outName + ".argv.json"),
                          JsonSerializer.Serialize(payload, JsonSerializerOptions(WriteIndented = true)))

    // forward verbatim to the real fsc
    let host =
        Environment.GetEnvironmentVariable "MUTATO_DOTNET_HOST"
        |> Option.ofObj |> Option.defaultValue "dotnet"
    let realDll = Environment.GetEnvironmentVariable "MUTATO_REAL_FSC"
    if isNull realDll || not (File.Exists realDll) then
        // Same fail-fast contract as fsc-mutato: without it the build dies on an
        // ArgumentList null instead of saying which env var is missing.
        eprintfn $"E37 probe: MUTATO_REAL_FSC not set or missing ({realDll})"
        2
    else

    let psi = ProcessStartInfo(host)
    psi.ArgumentList.Add realDll
    for a in argv do psi.ArgumentList.Add a
    use p = Process.Start psi
    p.WaitForExit()
    p.ExitCode

// ---------------- measure mode ----------------

let private report (label: string) (ms: int64) (extra: string) =
    // PeakWorkingSet64 reads 0 on macOS — the honest peak proxy is the GC's committed
    // bytes (managed heap actually held), which is what a parallel build multiplies.
    let committed = GC.GetGCMemoryInfo().TotalCommittedBytes / 1024L / 1024L
    let alloc = GC.GetTotalAllocatedBytes() / 1024L / 1024L
    printfn "RESULT\t%s\t%dms\tcommitted=%dMB\talloc=%dMB\t%s" label ms committed alloc extra

let private measure (dumpFile: string) (mode: string) =
    // Resolved before the cwd moves to the project directory below.
    let dumpFull = Path.GetFullPath dumpFile
    use doc = JsonDocument.Parse(File.ReadAllText dumpFile)
    let root = doc.RootElement
    let cwd = root.GetProperty("cwd").GetString()
    let argv = [| for e in root.GetProperty("argv").EnumerateArray() -> e.GetString() |]
    let output = root.GetProperty("output").GetString()
    Directory.SetCurrentDirectory cwd

    let sources = userSources argv
    let lines = sources |> List.sumBy (fun f -> File.ReadAllLines(f).Length)
    let defines =
        argv |> Array.choose (fun a -> if a.StartsWith "--define:" then Some(a.Substring 9) else None) |> Array.toList

    // "lean" = every tooling-only cache FCS keeps by default turned OFF. A batch
    // candidate collector reads the typed tree once and throws it away; it never needs
    // background resolutions, symbol uses, or the item key store an IDE lives on.
    let lean = mode.EndsWith "-lean"
    let mode = if lean then mode.Substring(0, mode.Length - 5) else mode
    // `warmdoc` serves mutated content at the ORIGINAL paths instead of relocating, so the
    // mutated project IS the checked project and FCS can reuse everything up to the first
    // changed file. The dictionary is filled AFTER p0, so p0 still reads from disk.
    let served = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    let documentSource =
        DocumentSource.Custom(fun path ->
            async {
                match served.TryGetValue(Path.GetFullPath path) with
                | true, text -> return Some(SourceText.ofString text :> ISourceText)
                | _ -> return None
            })

    // E37_CHECKER selects the incremental knobs under test. All three exist on the pinned
    // FCS 43.12.204. `enablePartialTypeChecking` is deliberately NOT offered: it skips full
    // implementation checking where a signature exists, which is exactly where the symbol
    // uses a typed collector needs live — the lean-checker trap wearing a different hat.
    let knob = Environment.GetEnvironmentVariable "E37_CHECKER" |> Option.ofObj |> Option.defaultValue "base"
    let checker =
        if lean then
            FSharpChecker.Create(
                projectCacheSize = 1,
                keepAssemblyContents = false,
                keepAllBackgroundResolutions = false,
                keepAllBackgroundSymbolUses = false,
                enableBackgroundItemKeyStoreAndSemanticClassification = false)
        elif mode = "warmdoc" then FSharpChecker.Create(documentSource = documentSource)
        else
            match knob with
            | "tc" -> FSharpChecker.Create(useTransparentCompiler = true)
            | "prr" -> FSharpChecker.Create(parallelReferenceResolution = true)
            | "tcprr" -> FSharpChecker.Create(useTransparentCompiler = true, parallelReferenceResolution = true)
            | _ -> FSharpChecker.Create()
    let tag =
        if lean then "-lean"
        elif mode = "warmdoc" then ""
        elif knob = "base" then ""
        else "-" + knob
    let sw = Stopwatch.StartNew()

    match mode with
    | "parse" ->
        // Exactly RewriteCore's loop: one ParseFile per user source, parse-only options.
        let mutable errs = 0
        for f in sources do
            let text = File.ReadAllText f
            let popts = { FSharpParsingOptions.Default with SourceFiles = [| f |]; ConditionalDefines = defines }
            let r = checker.ParseFile(f, SourceText.ofString text, popts) |> Async.RunSynchronously
            if r.ParseHadErrors then errs <- errs + 1
        sw.Stop()
        report $"{output}\tparse{tag}" sw.ElapsedMilliseconds $"files={sources.Length}\tlines={lines}\tparseErrFiles={errs}"

    | "project" ->
        let opts: FSharpProjectOptions = checker.GetProjectOptionsFromCommandLineArgs(output + ".fsproj", argv)
        let res = checker.ParseAndCheckProject opts |> Async.RunSynchronously
        sw.Stop()
        let errors = res.Diagnostics |> Array.filter (fun d -> d.Severity = FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error)
        report $"{output}\tproject{tag}" sw.ElapsedMilliseconds
            $"files={sources.Length}\tlines={lines}\tdiags={res.Diagnostics.Length}\terrors={errors.Length}\tcritical={res.HasCriticalErrors}"
        for e in errors |> Array.truncate 5 do
            eprintfn "  ERR %s(%d): %s" (Path.GetFileName e.FileName) e.StartLine e.Message

    | "symbols" ->
        // The shape a typed candidate collector would actually consume: one project
        // check, then every symbol use in the project keyed by range — enough to answer
        // "what is the type of the identifier at this span" without per-file results.
        let opts: FSharpProjectOptions = checker.GetProjectOptionsFromCommandLineArgs(output + ".fsproj", argv)
        let res = checker.ParseAndCheckProject opts |> Async.RunSynchronously
        let uses = res.GetAllUsesOfAllSymbols()
        sw.Stop()
        report $"{output}\tsymbols{tag}" sw.ElapsedMilliseconds
            $"files={sources.Length}\tlines={lines}\tsymbolUses={uses.Length}"

    | "perfile" ->
        let opts: FSharpProjectOptions = checker.GetProjectOptionsFromCommandLineArgs(output + ".fsproj", argv)
        let mutable checkedOk = 0
        let mutable aborted = 0
        for f in sources do
            let text = File.ReadAllText f
            let _, answer = checker.ParseAndCheckFileInProject(f, 0, SourceText.ofString text, opts) |> Async.RunSynchronously
            match answer with
            | FSharpCheckFileAnswer.Succeeded _ -> checkedOk <- checkedOk + 1
            | FSharpCheckFileAnswer.Aborted -> aborted <- aborted + 1
        sw.Stop()
        report $"{output}\tperfile{tag}" sw.ElapsedMilliseconds
            $"files={sources.Length}\tlines={lines}\tchecked={checkedOk}\taborted={aborted}"

    | "warm" ->
        // ---- p0: the typed collection pass ------------------------------------------
        // Cold, and identical to the `symbols` row: this is the tier's entry price and it
        // is paid once whatever happens downstream.
        let opts0: FSharpProjectOptions = checker.GetProjectOptionsFromCommandLineArgs(output + ".fsproj", argv)
        let res0 = checker.ParseAndCheckProject opts0 |> Async.RunSynchronously
        let uses = res0.GetAllUsesOfAllSymbols()
        sw.Stop()
        report $"{output}\twarm-p0-collect" sw.ElapsedMilliseconds
            $"files={sources.Length}\tlines={lines}\tsymbolUses={uses.Length}"

        // ---- splice, with the production rewriter -----------------------------------
        // noBackstop=true: we want the UNFILTERED emission, which is precisely what the
        // first probe pass is handed. -o: is relocated into scratch first, because
        // MutantDirFor derives the mutant tree from the output directory and the target's
        // own obj/ must not be disturbed by a measurement.
        let scratch = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName dumpFull), "scratch", "warm", output)
        if Directory.Exists scratch then Directory.Delete(scratch, true)
        let outDir = Directory.CreateDirectory(Path.Combine(scratch, "out")).FullName
        let relocate (a: string) =
            if a.StartsWith "-o:" then "-o:" + Path.Combine(outDir, Path.GetFileName(a.Substring 3)) else a
        let catalog = Path.Combine(scratch, "catalog.json")
        let fallback = Path.Combine(scratch, "fallback")
        let realDll = Environment.GetEnvironmentVariable "MUTATO_REAL_FSC"
        let realHost =
            Environment.GetEnvironmentVariable "MUTATO_DOTNET_HOST" |> Option.ofObj |> Option.defaultValue "dotnet"

        let log = ResizeArray<string>()
        sw.Restart()
        let mutArgv =
            Mutato.FscWrapper.RewriteCore.Run(
                argv |> Array.map relocate, fallback, catalog, realHost, realDll,
                "", "", true, Action<string>(log.Add))
        sw.Stop()
        for l in log do eprintfn "  %s" l
        let mutants =
            try
                use c = JsonDocument.Parse(File.ReadAllText catalog)
                c.RootElement.GetArrayLength()
            with _ -> -1
        let mutantDir = Mutato.FscWrapper.RewriteCore.MutantDirFor(mutArgv, fallback, false)
        let mutantSources =
            mutArgv
            |> Array.filter (fun a -> isSourceArg a && Path.GetFullPath(a).StartsWith(Path.GetFullPath mutantDir))
            |> Array.map Path.GetFullPath
        report $"{output}\twarm-splice" sw.ElapsedMilliseconds
            $"mutants={mutants}\tmutatedFiles={mutantSources.Length}"

        // ---- the loop, on the checker that already checked p0 -----------------------
        let opts1: FSharpProjectOptions = checker.GetProjectOptionsFromCommandLineArgs(output + ".mut.fsproj", mutArgv)
        let check (label: string) =
            sw.Restart()
            let r = checker.ParseAndCheckProject opts1 |> Async.RunSynchronously
            sw.Stop()
            let errs =
                r.Diagnostics
                |> Array.filter (fun d -> d.Severity = FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error)
            report $"{output}\t{label}" sw.ElapsedMilliseconds
                $"mutants={mutants}\tdiags={r.Diagnostics.Length}\terrors={errs.Length}"
            errs

        let e1 = check "warm-p1-probe"
        for e in e1 |> Array.truncate 5 do
            eprintfn "  ERR %s(%d,%d): %s" (Path.GetFileName e.FileName) e.StartLine e.StartColumn e.Message
        // The blame loop keys on (file, startLine, startCol). An in-process backstop is
        // only sound if FCS puts the diagnostic where fsc puts it, so both sets are
        // written out verbatim for blame-parity.py to diff.
        File.WriteAllLines(
            Path.Combine(scratch, "fcs-errors.txt"),
            e1 |> Array.map (fun e -> $"{Path.GetFullPath e.FileName}({e.StartLine},{e.StartColumn + 1}): {e.ErrorNumberText}"))
        // Identical options, untouched files: if this is not near-zero the checker is not
        // caching what we think it is, and every number below means something else.
        check "warm-p1b-cached" |> ignore

        // ---- the incumbent, same process, same mutated sources ----------------------
        // This is the number the typed loop has to beat: one real fsc probe compile.
        // Run BEFORE the re-splice touches below, so its diagnostics are against exactly
        // the text FCS just checked.
        if not (isNull realDll) && File.Exists realDll then
            for i in 1 .. 2 do
                let psi = ProcessStartInfo(realHost)
                psi.ArgumentList.Add realDll
                for a in mutArgv do psi.ArgumentList.Add a
                psi.RedirectStandardOutput <- true
                psi.RedirectStandardError <- true
                sw.Restart()
                use p = Process.Start psi
                let out = p.StandardOutput.ReadToEnd()
                let err = p.StandardError.ReadToEnd()
                p.WaitForExit()
                sw.Stop()
                File.WriteAllText(Path.Combine(scratch, $"fsc-output-{i}.txt"), out + err)
                report $"{output}\twarm-realfsc-mut-{i}" sw.ElapsedMilliseconds $"exit={p.ExitCode}"

        // A re-splice is a content change on disk at the same paths. One file is the
        // minimal shape (drop one arm, rewrite that file); every file is what
        // RewriteCore does today (`for mf in mutFiles do splice mf`, RewriteCore.fs:930).
        let touch (f: string) = File.AppendAllText(f, "\n// e37 re-splice marker\n")
        if mutantSources.Length > 0 then
            touch (Array.last mutantSources)
            check "warm-p2-one-last" |> ignore
            touch mutantSources.[0]
            check "warm-p2-one-first" |> ignore
            for f in mutantSources do touch f
            check "warm-p2-all" |> ignore

    | "warmdoc" ->
        // The alternative to relocating. RewriteCore writes mutants to new paths, which
        // makes the mutated project a DIFFERENT project to FCS — so p1 above inherits
        // almost nothing from p0 and costs a full check. Serving the mutated text at the
        // ORIGINAL paths keeps the project identity constant, and the first mutated check
        // should then behave like an incremental edit (p2, 45-889ms) rather than a fresh
        // project (p1, 1.8-2.3s).
        //
        // Splice FIRST, so the injected runtime module exists on disk before p0 and can be
        // part of BOTH sets of project options. Adding it later would change OtherOptions,
        // which is exactly the project-identity change this mode exists to avoid.
        let scratch = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName dumpFull), "scratch", "warmdoc", output)
        if Directory.Exists scratch then Directory.Delete(scratch, true)
        let outDir = Directory.CreateDirectory(Path.Combine(scratch, "out")).FullName
        let relocate (a: string) =
            if a.StartsWith "-o:" then "-o:" + Path.Combine(outDir, Path.GetFileName(a.Substring 3)) else a
        let fallback = Path.Combine(scratch, "fallback")
        let log = ResizeArray<string>()
        sw.Restart()
        let mutArgv =
            Mutato.FscWrapper.RewriteCore.Run(
                argv |> Array.map relocate, fallback, Path.Combine(scratch, "catalog.json"),
                "dotnet", "", "", "", true, Action<string>(log.Add))
        sw.Stop()
        for l in log do eprintfn "  %s" l
        let mutantDir = Mutato.FscWrapper.RewriteCore.MutantDirFor(mutArgv, fallback, false)
        let runtimePath = Path.Combine(mutantDir, "MutatoMutantContext.fs")
        report $"{output}\twarmdoc-splice" sw.ElapsedMilliseconds $"runtime={File.Exists runtimePath}"

        // ONE set of project options, used for every check below.
        let argvDoc =
            let items = ResizeArray<string>()
            let mutable injected = false
            for a in argv |> Array.map relocate do
                if isSourceArg a && not injected then
                    items.Add runtimePath
                    injected <- true
                items.Add a
            items.ToArray()
        let optsDoc: FSharpProjectOptions = checker.GetProjectOptionsFromCommandLineArgs(output + ".fsproj", argvDoc)
        let check (label: string) =
            sw.Restart()
            let r = checker.ParseAndCheckProject optsDoc |> Async.RunSynchronously
            sw.Stop()
            let errs =
                r.Diagnostics
                |> Array.filter (fun d -> d.Severity = FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error)
            report $"{output}\t{label}" sw.ElapsedMilliseconds
                $"served={served.Count}\tdiags={r.Diagnostics.Length}\terrors={errs.Length}"
            errs

        // p0: nothing served, so every file reads from disk — the pristine project.
        check "warmdoc-p0-pristine" |> ignore

        // Serve the mutated text at the original paths.
        let baseDir = Directory.GetCurrentDirectory()
        let mutable mutatedCount = 0
        for full in sources do
            let rel = Path.GetRelativePath(baseDir, full)
            let candidate = Path.Combine(mutantDir, rel)
            if File.Exists candidate then
                served.[full] <- File.ReadAllText candidate
                mutatedCount <- mutatedCount + 1
        eprintfn $"  serving {mutatedCount} mutated file(s) at original paths"

        // THE number. If errors here match the relocated run's, the document source was
        // consulted; if it reports the pristine project's zero, FCS answered from a
        // timestamp-keyed cache and never asked — a silent no-op, which is the failure
        // mode this whole family has.
        let e = check "warmdoc-p1-mutated"
        for d in e |> Array.truncate 3 do
            eprintfn "  ERR %s(%d,%d): %s" (Path.GetFileName d.FileName) d.StartLine d.StartColumn d.Message
        check "warmdoc-p1b-cached" |> ignore

        // A re-splice, in this world, is a dictionary write — no disk I/O at all.
        if mutatedCount > 0 then
            let first = sources |> List.find (fun f -> served.ContainsKey f)
            served.[first] <- served.[first] + "\n// e37 re-splice marker\n"
            check "warmdoc-p2-one-first" |> ignore
            for KeyValue(k, v) in Seq.toArray served do
                served.[k] <- v + "\n// e37 re-splice marker 2\n"
            check "warmdoc-p2-all" |> ignore

    | "warmsnap" ->
        // The snapshot API, which is the only correct way to do this. `warmdoc` proved
        // DocumentSource is consulted once per file when the incremental builder first
        // loads it and never again — staleness comes from the file system, so serving new
        // content without touching disk is a SILENT no-op (p1 returned the pristine
        // project's diagnostics in 1ms). FSharpFileSnapshot carries an explicit Version
        // string instead, so invalidation is stated rather than inferred. It is also the
        // only entry point the Transparent Compiler accepts: ParseAndCheckProject on
        // legacy FSharpProjectOptions throws "The input array was empty" under
        // useTransparentCompiler=true.
        let scratch = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName dumpFull), "scratch", "warmsnap", output)
        if Directory.Exists scratch then Directory.Delete(scratch, true)
        let outDir = Directory.CreateDirectory(Path.Combine(scratch, "out")).FullName
        let relocate (a: string) =
            if a.StartsWith "-o:" then "-o:" + Path.Combine(outDir, Path.GetFileName(a.Substring 3)) else a
        let fallback = Path.Combine(scratch, "fallback")
        let log = ResizeArray<string>()
        sw.Restart()
        let mutArgv =
            Mutato.FscWrapper.RewriteCore.Run(
                argv |> Array.map relocate, fallback, Path.Combine(scratch, "catalog.json"),
                "dotnet", "", "", "", true, Action<string>(log.Add))
        sw.Stop()
        for l in log do eprintfn "  %s" l
        let mutantDir = Mutato.FscWrapper.RewriteCore.MutantDirFor(mutArgv, fallback, false)
        let runtimePath = Path.Combine(mutantDir, "MutatoMutantContext.fs")
        report $"{output}\twarmsnap-splice{tag}" sw.ElapsedMilliseconds $"runtime={File.Exists runtimePath}"

        // argv -> the three buckets a snapshot wants. GetProjectOptionsFromCommandLineArgs
        // folds -r: into OtherOptions; a snapshot keeps them apart because reference
        // staleness is tracked by timestamp and source staleness by version.
        let refsOnDisk =
            [ for a in argv do
                if a.StartsWith "-r:" then
                    let path = a.Substring 3
                    if File.Exists path then
                        yield { Path = path; LastModified = File.GetLastWriteTimeUtc path } ]
        let otherOptions = [ for a in argv |> Array.map relocate do if a.StartsWith "-" && not (a.StartsWith "-r:") then yield a ]
        let outputFileName = argv |> Array.tryPick (fun a -> if a.StartsWith "-o:" then Some(Path.Combine(outDir, Path.GetFileName(a.Substring 3))) else None)
        let loadTime = DateTime(2026, 8, 4, 0, 0, 0, DateTimeKind.Utc)

        let mkSnapshot (mutated: Dictionary<string, string>) =
            let files =
                [ let mutable injected = false
                  for a in argv do
                    if isSourceArg a then
                        if not injected then
                            injected <- true
                            yield FSharpFileSnapshot.CreateFromFileSystem runtimePath
                        let full = Path.GetFullPath a
                        match mutated.TryGetValue full with
                        | true, text -> yield FSharpFileSnapshot.CreateFromString(full, text)
                        | _ -> yield FSharpFileSnapshot.CreateFromFileSystem full ]
            FSharpProjectSnapshot.Create(
                projectFileName = output + ".fsproj",
                outputFileName = outputFileName,
                projectId = None,
                sourceFiles = files,
                referencesOnDisk = refsOnDisk,
                otherOptions = otherOptions,
                referencedProjects = [],
                isIncompleteTypeCheckEnvironment = false,
                useScriptResolutionRules = false,
                loadTime = loadTime,
                unresolvedReferences = None,
                originalLoadReferences = [],
                stamp = None)

        let check (label: string) (snap: FSharpProjectSnapshot) =
            sw.Restart()
            let r = checker.ParseAndCheckProject snap |> Async.RunSynchronously
            sw.Stop()
            let errs =
                r.Diagnostics
                |> Array.filter (fun d -> d.Severity = FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error)
            report $"{output}\t{label}{tag}" sw.ElapsedMilliseconds
                $"diags={r.Diagnostics.Length}\terrors={errs.Length}"
            errs

        // E37_SKIP_PRISTINE models the backstop-only design: no typed tier, so no reason
        // to check the pristine project at all — the FIRST check in the process is of the
        // MUTATED sources, cold. That number decides whether an in-process blame loop
        // beats the fsc probes it replaces, and every earlier p1 was measured warm.
        let skipPristine = Environment.GetEnvironmentVariable "E37_SKIP_PRISTINE" = "1"
        let pristine = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        if not skipPristine then
            let snap0 = mkSnapshot pristine
            check "warmsnap-p0-pristine" snap0 |> ignore
            // Symbol uses come off the same result, so the collector is served by this check.
            sw.Restart()
            let r0 = checker.ParseAndCheckProject snap0 |> Async.RunSynchronously
            let uses = r0.GetAllUsesOfAllSymbols()
            sw.Stop()
            report $"{output}\twarmsnap-p0b-symbols{tag}" sw.ElapsedMilliseconds $"symbolUses={uses.Length}"

        let mutated = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        let baseDir = Directory.GetCurrentDirectory()
        for full in sources do
            let candidate = Path.Combine(mutantDir, Path.GetRelativePath(baseDir, full))
            if File.Exists candidate then mutated.[full] <- File.ReadAllText candidate
        eprintfn $"  {mutated.Count} mutated file(s) served by version"

        // THE number: the first check of mutated content, on a checker that has already
        // checked the pristine project, with the project identity unchanged. A non-zero
        // error count is the proof it was actually seen.
        let e = check "warmsnap-p1-mutated" (mkSnapshot mutated)
        for d in e |> Array.truncate 3 do
            eprintfn "  ERR %s(%d,%d): %s" (Path.GetFileName d.FileName) d.StartLine d.StartColumn d.Message
        check "warmsnap-p1b-cached" (mkSnapshot mutated) |> ignore

        if mutated.Count > 0 then
            let first = sources |> List.find mutated.ContainsKey
            mutated.[first] <- mutated.[first] + "\n// e37 re-splice marker\n"
            check "warmsnap-p2-one-first" (mkSnapshot mutated) |> ignore
            for KeyValue(k, v) in Seq.toArray mutated do
                mutated.[k] <- v + "\n// e37 re-splice marker 2\n"
            check "warmsnap-p2-all" (mkSnapshot mutated) |> ignore

    | m -> failwithf "unknown measure mode %s" m
    0

[<EntryPoint>]
let main argv =
    if argv.Length >= 3 && argv.[0] = "--measure" then measure argv.[1] argv.[2]
    else capture argv
