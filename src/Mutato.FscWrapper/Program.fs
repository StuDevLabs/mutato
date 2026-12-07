module Mutato.FscWrapper.Program

// fsc-mutato: a transparent fsc wrapper (the F# instrumentation front-end, csc-mutato's
// sibling). The SDK's Fsc task launches `dotnet "<DotnetFscCompilerPath>" @rsp`; the CLI
// points that property here, so we receive the exact argv fsc would get, rewrite the
// user sources (RewriteCore), and forward to the real fsc.
//
// Env contract, shared with csc-mutato: MUTATO_DOTNET_HOST + MUTATO_REAL_FSC locate the
// real compiler (MUTATO_REAL_CSC is the C# half), and the instrumentation payload is the
// MUTATO_* family defined ONCE by the CLI's InstrumentationRequest (src/Shared/
// InstrumentationRequest.cs, which this wrapper references: its ToEnvironment is the only
// writer and its FromEnvironment the only reader). Each wrapper honours a DECLARED SUBSET of
// it: this one reads ONLY / CATALOG / FILTER / FILES / GATED / TARGETS, while SINCE_FILES /
// NUMERIC / DATA_DETAIL / INCLUDE_GENERATED are csc-mutato-only — the CLI warns up front when
// a flag the target's front-end ignores is set (UnhonouredBy), so an unread key can never
// report success (the --files-on-F# no-op of REALWORLD-FANTOMAS.md, closed by #230).
// The prefix was `CSC_MUT_` until 2026-08-04, from when csc-mutato was the only front-end;
// it never meant "C#", and the F#-only knob MUTATO_FSHARP_TYPES made the misnomer actively
// misleading. These are internal to the CLI↔wrapper pair, which ship together — not a
// user-facing contract.

open System
open System.Diagnostics
open System.IO
open System.Text
open Mutato

let private realHost () =
    EnvKnobs.DotnetHost.Value
    |> Option.ofObj
    |> Option.defaultValue "/usr/local/share/dotnet/dotnet"

let private passthrough (argv: string[]) =
    let psi = ProcessStartInfo(realHost ())
    psi.ArgumentList.Add(EnvKnobs.RealFsc.Value)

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

    psi.ArgumentList.Add(EnvKnobs.RealFsc.Value)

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
    // Set once this compile is known to be a target's: where a failure's bail record goes.
    let mutable targetCatalog = ""

    try
        try
            let realDll = EnvKnobs.RealFsc.Value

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

                let req =
                    InstrumentationRequest
                        .FromEnvironment(Func<string, string> Environment.GetEnvironmentVariable)
                        .ForCompile
                        outFileName

                if isNull req then
                    passthrough argv
                else

                    targetCatalog <- req.CatalogPath
                    let phase = Stopwatch.StartNew()

                    let rewritten =
                        RewriteCore.Run(
                            expanded,
                            tempRoot,
                            req.CatalogPath,
                            realHost (),
                            realDll,
                            req.OnlyAssembly,
                            string req.TypeFilter,
                            string req.FileGlobs,
                            GatedOperators.Csv req.Gated,
                            (EnvKnobs.NoBackstop.Value = "1"),
                            (EnvKnobs.FSharpTypes.Value = "1"),
                            Action<string>(fun s -> log.AppendLine s |> ignore)
                        )
                    // Same derivation Run used (emptyFirst=false: Run already emptied it and the
                    // rewritten sources live there now); deterministic refusals land on the same
                    // fallback path, so sources and rsp can never split across directories.
                    // MUTATO_FAULT_BAIL=throw is test-only fault injection, as in csc-mutato: the
                    // wrapper fails once the catalog is on disk, which nothing else reaches on demand.
                    if EnvKnobs.FaultBail.Value = "throw" then
                        failwith "injected wrapper fault (MUTATO_FAULT_BAIL)"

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
            // Said as a bail (#853): without a record the CLI saw only a missing catalog, and
            // read it as a compile skipped as up to date.
            RewriteCore.WriteWrapperBail targetCatalog $"wrapper error: {ex.GetType().Name}: {ex.Message}"
            passthrough argv
    finally
        match EnvKnobs.Log.Value with
        | null -> ()
        | file ->
            try
                File.AppendAllText(file, log.ToString())
            with _ ->
                ()

        match EnvKnobs.TraceBuildDir.Value with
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
