module Mutato.Experiments.FscCheckCost

// E37 — what does an FCS type-check pass cost inside an instrumented build?
//
// Two modes in one binary:
//
//   capture   (default)  — behaves like fsc: expand @rsp, dump the exact argv the Fsc
//                          task handed us into $FSC_ARGV_DUMP, then forward to the real
//                          fsc ($FSC_REAL_DLL) so the build still succeeds. This is the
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
//
// Each measure run is its own process so peak working set is attributable.

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open FSharp.Compiler.CodeAnalysis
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
        Environment.GetEnvironmentVariable "CSC_REAL_HOST"
        |> Option.ofObj |> Option.defaultValue "dotnet"
    let realDll = Environment.GetEnvironmentVariable "FSC_REAL_DLL"
    if isNull realDll || not (File.Exists realDll) then
        // Same fail-fast contract as fsc-mutato: without it the build dies on an
        // ArgumentList null instead of saying which env var is missing.
        eprintfn $"E37 probe: FSC_REAL_DLL not set or missing ({realDll})"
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
    let checker =
        if lean then
            FSharpChecker.Create(
                projectCacheSize = 1,
                keepAssemblyContents = false,
                keepAllBackgroundResolutions = false,
                keepAllBackgroundSymbolUses = false,
                enableBackgroundItemKeyStoreAndSemanticClassification = false)
        else FSharpChecker.Create()
    let tag = if lean then "-lean" else ""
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

    | m -> failwithf "unknown measure mode %s" m
    0

[<EntryPoint>]
let main argv =
    if argv.Length >= 3 && argv.[0] = "--measure" then measure argv.[1] argv.[2]
    else capture argv
