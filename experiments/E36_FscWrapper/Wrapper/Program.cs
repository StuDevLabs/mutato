// E36 spike: fsc-mutato — prove the DotnetFscCompilerPath redirect seam for F#.
// The SDK's Fsc task runs `dotnet "<DotnetFscCompilerPath>" <args>`; overriding that
// property points it here. This wrapper logs the exact argv/rsp the task hands the
// compiler, optionally relocates the source list to a temp dir (with an optional naive
// text mutation standing in for the future FCS rewrite), then forwards to the real fsc
// and mirrors its exit code.
//
// Env:
//   FSC_REAL_DLL        (required) path to the SDK's real fsc.dll
//   FSC_MUTATO_LOG      log file (append; default /tmp/fsc-mutato.log)
//   FSC_MUTATO_MODE     passthrough (default) | relocate | mutate
//   FSC_MUTATO_FROM/TO  mutate mode's text swap (default "a + b" -> "a - b")
//
// The phase-3 FCS rewrite mode that briefly lived here was promoted to
// src/Mutato.FscWrapper (the production fsc-mutato); this spike wrapper keeps only
// the phase-1/2 seam-proof modes.

using System.Diagnostics;
using System.Text;

var logPath = Environment.GetEnvironmentVariable("FSC_MUTATO_LOG")
    ?? Path.Combine(Path.GetTempPath(), "fsc-mutato.log");
var mode = Environment.GetEnvironmentVariable("FSC_MUTATO_MODE") ?? "passthrough";
var realFsc = Environment.GetEnvironmentVariable("FSC_REAL_DLL");
if (realFsc is null || !File.Exists(realFsc))
{
    Console.Error.WriteLine($"fsc-mutato: FSC_REAL_DLL not set or missing ({realFsc})");
    return 2;
}

var log = new StringBuilder();
log.AppendLine($"=== fsc-mutato invocation (mode={mode}) pid={Environment.ProcessId} ===");
log.AppendLine($"cwd: {Environment.CurrentDirectory}");
log.AppendLine($"raw argv ({args.Length}):");
foreach (var a in args)
{
    log.AppendLine($"  {a}");
}

// Expand @response-files (one arg per line, csc-style) so we can see and edit the real
// arg list. Track which rsp each expanded arg came from only for the log.
var expanded = new List<string>();
foreach (var a in args)
{
    if (a.StartsWith('@') && File.Exists(a[1..]))
    {
        log.AppendLine($"rsp {a[1..]}:");
        foreach (var line in File.ReadAllLines(a[1..]))
        {
            if (line.Length == 0)
            {
                continue;
            }
            log.AppendLine($"  {line}");
            expanded.Add(Unquote(line));
        }
    }
    else
    {
        expanded.Add(a);
    }
}

// Source args are the non-dash entries. In relocate/mutate mode, copy each one to a
// temp dir and swap the argv entry in place — order is semantic in F#, so positions
// must not move.
if (mode is "relocate" or "mutate")
{
    var tempRoot = Directory.CreateTempSubdirectory("fsc-mutato-").FullName;
    var from = Environment.GetEnvironmentVariable("FSC_MUTATO_FROM") ?? "a + b";
    var to = Environment.GetEnvironmentVariable("FSC_MUTATO_TO") ?? "a - b";
    for (var i = 0; i < expanded.Count; i++)
    {
        var arg = expanded[i];
        if (arg.StartsWith('-') || !(arg.EndsWith(".fs") || arg.EndsWith(".fsi") || arg.EndsWith(".fsx")))
        {
            continue;
        }
        // Keep the original filename (index goes in a subdir): fsc pairs .fsi/.fs and
        // user code may branch on __SOURCE_FILE__, so only the directory may change.
        var dest = Path.Combine(Directory.CreateDirectory(Path.Combine(tempRoot, i.ToString("D3"))).FullName, Path.GetFileName(arg));
        var text = File.ReadAllText(arg);
        if (mode == "mutate" && text.Contains(from))
        {
            text = text.Replace(from, to);
            log.AppendLine($"mutated: {arg} ('{from}' -> '{to}')");
        }
        File.WriteAllText(dest, text);
        expanded[i] = dest;
        log.AppendLine($"relocated: {arg} -> {dest}");
    }
}

// Forward to the real fsc via the same dotnet host that launched us.
var dotnet = Environment.ProcessPath ?? "dotnet";
var psi = new ProcessStartInfo(dotnet);
psi.ArgumentList.Add(realFsc);
foreach (var a in expanded)
{
    psi.ArgumentList.Add(a);
}
log.AppendLine($"forwarding to: {dotnet} {realFsc} (+{expanded.Count} args)");
File.AppendAllText(logPath, log.ToString());

var proc = Process.Start(psi)!;
proc.WaitForExit();
File.AppendAllText(logPath, $"real fsc exit: {proc.ExitCode}\n\n");
return proc.ExitCode;

static string Unquote(string s) =>
    s.Length >= 2 && s[0] == '"' && s[^1] == '"' ? s[1..^1] : s;
