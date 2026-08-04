module Mutato.FscWrapper.Program

// fsc-mutato: a transparent fsc wrapper (the F# instrumentation front-end, csc-mutato's
// sibling). The SDK's Fsc task launches `dotnet "<DotnetFscCompilerPath>" @rsp`; the CLI
// points that property here, so we receive the exact argv fsc would get, rewrite the
// user sources (RewriteCore), and forward to the real fsc. Env contract mirrors
// csc-mutato: CSC_REAL_HOST + FSC_REAL_DLL locate the real compiler; the CSC_MUT_*
// family (ONLY / CATALOG / LOG / FILTER / NO_BACKSTOP) is shared verbatim so
// BuildTooling drives both wrappers with one env dictionary.

open System
open System.Diagnostics
open System.IO
open System.Text

let private realHost () =
    Environment.GetEnvironmentVariable "CSC_REAL_HOST"
    |> Option.ofObj |> Option.defaultValue "/usr/local/share/dotnet/dotnet"

let private passthrough (argv: string[]) =
    let psi = ProcessStartInfo(realHost ())
    psi.ArgumentList.Add(Environment.GetEnvironmentVariable "FSC_REAL_DLL")
    for a in argv do psi.ArgumentList.Add a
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
    let psi = ProcessStartInfo(realHost (), RedirectStandardOutput = true, RedirectStandardError = true)
    psi.ArgumentList.Add(Environment.GetEnvironmentVariable "FSC_REAL_DLL")
    for a in argv do psi.ArgumentList.Add a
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
    try
        try
            let realDll = Environment.GetEnvironmentVariable "FSC_REAL_DLL"
            if isNull realDll || not (File.Exists realDll) then
                eprintfn $"fsc-mutato: FSC_REAL_DLL not set or missing ({realDll})"
                2
            else

            // Expand @response-files (csc-style, one arg per line) so RewriteCore sees
            // and edits the real arg list; quotes are MSBuild's, strip them per line.
            let unquote (s: string) =
                if s.Length >= 2 && s.[0] = '"' && s.[s.Length - 1] = '"' then s.Substring(1, s.Length - 2) else s
            let expanded =
                [| for a in argv do
                     if a.StartsWith "@" && File.Exists(a.Substring 1) then
                         for line in File.ReadAllLines(a.Substring 1) do
                             if line.Length > 0 then unquote line
                     else a |]

            // Fallback scratch only — the rewrite lands in obj/…/mutants (MutantDirFor);
            // this path is created lazily and only if that directory is unusable.
            let tempRoot = Path.Combine(Path.GetTempPath(), "fscmut", Path.GetRandomFileName())
            let env name = Environment.GetEnvironmentVariable name |> Option.ofObj |> Option.defaultValue ""
            let rewritten =
                RewriteCore.Run(
                    expanded, tempRoot,
                    env "CSC_MUT_CATALOG",
                    realHost (), realDll,
                    env "CSC_MUT_ONLY",
                    env "CSC_MUT_FILTER",
                    (env "CSC_MUT_NO_BACKSTOP" = "1"),
                    Action<string>(fun s -> log.AppendLine s |> ignore))
            // Same derivation Run used (emptyFirst=false: Run already emptied it and the
            // rewritten sources live there now); deterministic refusals land on the same
            // fallback path, so sources and rsp can never split across directories.
            let code, out, err = forwardViaRsp (RewriteCore.MutantDirFor(rewritten, tempRoot, false)) rewritten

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
                log.AppendLine $"[fsc-mutato] mutated compile FAILED (exit {code}) — recompiling the ORIGINAL sources" |> ignore
                log.AppendLine (out + err) |> ignore
                passthrough argv
        with ex ->
            // NEVER break the build: on any wrapper failure, compile the ORIGINAL sources.
            log.AppendLine $"[fsc-mutato] ERROR {ex}" |> ignore
            passthrough argv
    finally
        match Environment.GetEnvironmentVariable "CSC_MUT_LOG" with
        | null -> ()
        | file -> try File.AppendAllText(file, log.ToString()) with _ -> ()
