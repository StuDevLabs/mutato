module Mutato.FscWrapper.Program

// fsc-mutato: a transparent fsc wrapper (the F# instrumentation front-end, csc-mutato's
// sibling). The SDK's Fsc task launches `dotnet "<DotnetFscCompilerPath>" @rsp`; the CLI
// points that property here, so we receive the exact argv fsc would get, rewrite the
// user sources (RewriteCore), and forward to the real fsc.
//
// Env contract, shared with csc-mutato: MUTATO_DOTNET_HOST + MUTATO_REAL_FSC locate the
// real compiler (MUTATO_REAL_CSC is the C# half), and the instrumentation payload is the
// MUTATO_* family defined ONCE by the CLI's InstrumentationRequest (src/Shared/
// InstrumentationRequest.cs — its ToEnvironment is the only writer). Each wrapper honours
// a DECLARED SUBSET of it: this one reads ONLY / CATALOG / FILTER / FILES / GATED, while
// SINCE_FILES / NUMERIC / DATA_DETAIL / INCLUDE_GENERATED are csc-mutato-only — the CLI
// warns up front when a flag the target's front-end ignores is set (UnhonouredBy), so an
// unread key can never report success (the --files-on-F# no-op of REALWORLD-FANTOMAS.md,
// closed by #230).
// The record below mirrors the request field-for-field; InstrumentationContractTests
// (FscRewriter.Tests) round-trips the C# writer through this reader to pin the pairing.
// The prefix was `CSC_MUT_` until 2026-08-04, from when csc-mutato was the only front-end;
// it never meant "C#", and the F#-only knob MUTATO_FSHARP_TYPES made the misnomer actively
// misleading. These are internal to the CLI↔wrapper pair, which ship together — not a
// user-facing contract.

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json

/// The instrumentation payload, mirrored from the C# InstrumentationRequest — one field
/// per MUTATO_* key, unset = "" / false. The C#-only fields are carried too, so this
/// record documents the WHOLE wire contract and a reader can see at a glance what this
/// front-end ignores (only CatalogPath / OnlyAssembly / TypeFilter / FileGlobs / GatedOps
/// reach RewriteCore.Run).
type InstrumentationRequest =
    {
        CatalogPath: string
        OnlyAssembly: string
        /// MUTATO_ONLY_TF (#605): ignored here — fsc-mutato instruments every compile of
        /// OnlyAssembly, whatever its framework.
        OnlyTargetFramework: string
        TypeFilter: string
        FileGlobs: string
        SinceFilesPath: string
        NumericLiterals: bool
        DataDetail: bool
        GatedOps: string
        IncludeGenerated: bool
        IgnoreMethods: string
        /// MUTATO_TARGETS (ADR 0002): the run's target list, a JSON file. When set, a compile takes its own entry's
        /// assembly, framework and catalog (ForCompile), and one the list doesn't name passes through.
        TargetsPath: string
    }

    /// Read the eleven keys through one lookup — the environment in production, any map in
    /// tests (InstrumentationContractTests round-trips the C# ToEnvironment through this).
    static member FromLookup(get: Func<string, string>) =
        let s name =
            match get.Invoke name with
            | null -> ""
            | v -> v

        let b name = s name = "1"

        {
            CatalogPath = s "MUTATO_CATALOG"
            OnlyAssembly = s "MUTATO_ONLY"
            OnlyTargetFramework = s "MUTATO_ONLY_TF"
            TypeFilter = s "MUTATO_FILTER"
            FileGlobs = s "MUTATO_FILES"
            SinceFilesPath = s "MUTATO_SINCE_FILES"
            NumericLiterals = b "MUTATO_NUMERIC"
            DataDetail = b "MUTATO_DATA_DETAIL"
            GatedOps = s "MUTATO_GATED"
            IncludeGenerated = b "MUTATO_INCLUDE_GENERATED"
            IgnoreMethods = s "MUTATO_IGNORE_METHODS"
            TargetsPath = s "MUTATO_TARGETS"
        }

    /// The request the compile of `outputFileName` acts on, InstrumentationRequest.ForCompile's mirror: itself without
    /// a target list; with one, its entry in the single-target fields, or None when the list doesn't name it. An
    /// unreadable list names nothing, so every compile passes through and the CLI, finding no catalog, says so.
    member this.ForCompile(outputFileName: string) : InstrumentationRequest option =
        if this.TargetsPath = "" then
            Some this
        else
            let entries =
                try
                    use doc = JsonDocument.Parse(File.ReadAllText this.TargetsPath)

                    [
                        for t in doc.RootElement.GetProperty("targets").EnumerateArray() do
                            let str (name: string) =
                                match t.GetProperty(name).GetString() with
                                | null -> ""
                                | v -> v

                            str "assembly", str "framework", str "catalog"
                    ]
                with _ ->
                    []

            entries
            |> List.tryFind (fun (assembly, _, _) ->
                String.Equals(assembly, outputFileName, StringComparison.OrdinalIgnoreCase))
            |> Option.map (fun (assembly, framework, catalog) ->
                { this with
                    TargetsPath = ""
                    OnlyAssembly = assembly
                    OnlyTargetFramework = framework
                    CatalogPath = catalog
                })

    static member FromEnvironment() =
        InstrumentationRequest.FromLookup(Func<string, string> Environment.GetEnvironmentVariable)

let private realHost () =
    Environment.GetEnvironmentVariable "MUTATO_DOTNET_HOST"
    |> Option.ofObj
    |> Option.defaultValue "/usr/local/share/dotnet/dotnet"

let private passthrough (argv: string[]) =
    let psi = ProcessStartInfo(realHost ())
    psi.ArgumentList.Add(Environment.GetEnvironmentVariable "MUTATO_REAL_FSC")

    for a in argv do
        psi.ArgumentList.Add a

    use p = Process.Start psi
    p.WaitForExit()
    p.ExitCode

/// The same invocation with the compiler's output CAPTURED rather than inherited.
///
/// Needed only for the mutated compile, and only because of what MSBuild does with it:
/// the `Fsc` task scrapes the tool's output for error-shaped lines, so a mutated compile
/// that fails and is then retried successfully would still fail the build on the
/// diagnostics it printed on the way past. Capture, and replay only on success.
let private runCapturing (argv: string[]) =
    // UseShellExecute is already false by default on .NET, but redirection REQUIRES it —
    // set it explicitly (as the C# wrapper does) so a future default flip can't turn this
    // into a Process.Start throw that only surfaces on the fail-open path.
    let psi =
        ProcessStartInfo(
            realHost (),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )

    psi.ArgumentList.Add(Environment.GetEnvironmentVariable "MUTATO_REAL_FSC")

    for a in argv do
        psi.ArgumentList.Add a

    use p = Process.Start psi
    // Both streams concurrently: fsc can fill either pipe's buffer and block on the other.
    let out = p.StandardOutput.ReadToEndAsync()
    let err = p.StandardError.ReadToEndAsync()
    p.WaitForExit()
    p.ExitCode, out.Result, err.Result

/// Forward an EXPANDED arg list through a fresh response file (the list carries every
/// -r: and can outgrow the Windows command line). The rsp sits in the mutant dir beside
/// the rewritten sources it references — the PR #180 self-containment contract.
///
/// Written one arg per line, VERBATIM: fsc's rsp reader takes a whole line as a single
/// argument and never splits on whitespace, so `-r:C:\Program Files\…` is already safe
/// unquoted. Do NOT re-quote — fsc strips the outer quotes before matching the switch
/// prefix, so a quoted `"-r:…"` reads as a bare assembly on the command line (FS2020).
let private forwardViaRsp (rspDir: string) (args: string[]) =
    let rsp = Path.Combine(rspDir, "mutated.rsp")
    File.WriteAllLines(rsp, args)
    runCapturing [| "@" + rsp |]

[<EntryPoint>]
let main argv =
    let log = StringBuilder()
    // What this compile did, for the run trace (MUTATO_TRACE_BUILD_DIR): the same file csc-mutato writes.
    let traceStarted = DateTime.UtcNow
    let traceClock = Stopwatch.StartNew()
    let mutable rewriteMs = 0L
    let mutable compileMs = 0L
    let mutable instrumented = false

    try
        try
            let realDll = Environment.GetEnvironmentVariable "MUTATO_REAL_FSC"

            if isNull realDll || not (File.Exists realDll) then
                eprintfn $"fsc-mutato: MUTATO_REAL_FSC not set or missing ({realDll})"
                2
            else

                // Expand @response-files (csc-style, one arg per line) so RewriteCore sees
                // and edits the real arg list; quotes are MSBuild's, strip them per line.
                let unquote (s: string) =
                    if s.Length >= 2 && s.[0] = '"' && s.[s.Length - 1] = '"' then
                        s.Substring(1, s.Length - 2)
                    else
                        s

                let expanded =
                    [|
                        for a in argv do
                            if a.StartsWith "@" && File.Exists(a.Substring 1) then
                                for line in File.ReadAllLines(a.Substring 1) do
                                    if line.Length > 0 then
                                        unquote line
                            else
                                a
                    |]

                // Fallback scratch only — the rewrite lands in obj/…/mutants (MutantDirFor);
                // this path is created lazily and only if that directory is unusable.
                let tempRoot = Path.Combine(Path.GetTempPath(), "fscmut", Path.GetRandomFileName())

                let outFileName =
                    expanded
                    |> Array.tryPick (fun a ->
                        if a.StartsWith "-o:" then
                            Some(Path.GetFileName(a.Substring 3))
                        else
                            None)
                    |> Option.defaultValue ""

                let scoped = InstrumentationRequest.FromEnvironment().ForCompile outFileName

                if scoped.IsNone then
                    passthrough argv
                else

                    let req = scoped.Value
                    let phase = Stopwatch.StartNew()

                    let rewritten =
                        RewriteCore.Run(
                            expanded,
                            tempRoot,
                            req.CatalogPath,
                            realHost (),
                            realDll,
                            req.OnlyAssembly,
                            req.TypeFilter,
                            req.FileGlobs,
                            req.GatedOps,
                            (Environment.GetEnvironmentVariable "MUTATO_NO_BACKSTOP" = "1"),
                            (Environment.GetEnvironmentVariable "MUTATO_FSHARP_TYPES" = "1"),
                            Action<string>(fun s -> log.AppendLine s |> ignore)
                        )
                    // Same derivation Run used (emptyFirst=false: Run already emptied it and the
                    // rewritten sources live there now); deterministic refusals land on the same
                    // fallback path, so sources and rsp can never split across directories.
                    rewriteMs <- phase.ElapsedMilliseconds
                    instrumented <- rewritten <> expanded
                    phase.Restart()

                    let code, out, err =
                        forwardViaRsp (RewriteCore.MutantDirFor(rewritten, tempRoot, false)) rewritten

                    compileMs <- phase.ElapsedMilliseconds

                    // The LAST fail-open. Everything upstream — the parse gate, the backstop, the
                    // bail paths — exists to guarantee the forwarded argv compiles, and until now
                    // that guarantee had no net under it: if it was ever wrong, the user's build
                    // simply broke, with no recovery, because the wrapper had already returned.
                    //
                    // A failed mutated compile is now just a slow pass-through. That costs one
                    // wasted compile in the case that used to be fatal, and it is what makes it
                    // safe to judge mutants with anything other than a byte-identical rehearsal of
                    // the forwarded compile.
                    //
                    // Guarded on actually having rewritten something: when RewriteCore bailed, the
                    // forwarded argv IS the original, so a retry would just fail again — the user's
                    // code genuinely does not compile, and their diagnostics must reach them.
                    if code = 0 || rewritten = expanded then
                        Console.Out.Write out
                        Console.Error.Write err
                        code
                    else
                        // The rescued assembly is built from the ORIGINAL sources, so it carries
                        // none of the schemata the catalog Run just wrote — leaving that catalog in
                        // place would make every mutant report as a false survivor. Empty it, the
                        // same honest-outcome signal the CLI reads elsewhere, so it sees "no
                        // mutants" rather than a phantom wall of survivors.
                        let catalog = req.CatalogPath

                        if catalog <> "" then
                            try
                                File.WriteAllText(catalog, "[]")
                            with _ ->
                                ()

                        log.AppendLine
                            $"[fsc-mutato] mutated compile FAILED (exit {code}) — recompiling the ORIGINAL sources"
                        |> ignore

                        log.AppendLine(out + err) |> ignore
                        instrumented <- false
                        passthrough argv
        with ex ->
            // NEVER break the build: on any wrapper failure, compile the ORIGINAL sources.
            log.AppendLine $"[fsc-mutato] ERROR {ex}" |> ignore
            passthrough argv
    finally
        match Environment.GetEnvironmentVariable "MUTATO_LOG" with
        | null -> ()
        | file ->
            try
                File.AppendAllText(file, log.ToString())
            with _ ->
                ()

        match Environment.GetEnvironmentVariable "MUTATO_TRACE_BUILD_DIR" with
        | null
        | "" -> ()
        | dir ->
            try
                let start = traceStarted.ToString("O", Globalization.CultureInfo.InvariantCulture)

                let total =
                    traceClock.Elapsed.TotalMilliseconds.ToString(Globalization.CultureInfo.InvariantCulture)

                let json =
                    "{\"wrapper\":\"fsc\",\"instrumented\":"
                    + (if instrumented then "true" else "false")
                    + $",\"rewrite_ms\":{rewriteMs},\"real_compile_ms\":{compileMs}"
                    + $",\"start_utc\":\"{start}\",\"total_ms\":{total}}}"

                File.WriteAllText(Path.Combine(dir, Guid.NewGuid().ToString "N" + ".json"), json)
            with _ ->
                ()
