# Upstream bug report — XenoAtom.MsBuildPipeLogger

> **STATUS: all three findings fixed and RELEASED** in XenoAtom.MsBuildPipeLogger **2.0.0** on
> nuget.org, which is what mutato consumes. (A locally-built package of the fork branch stood in
> from 2026-07-26 until the release landed on 2026-08-03; `vendor/` and the repo-root
> `NuGet.config` that pointed at it were deleted then.) This file is kept as the problem statement,
> and because the reasoning explains why `BuildProgress` is shaped the way it is.
>
> What the fix provides, verified from a plain console app (0.7s and **2 submissions observed** on
> the `-f` repro below, which previously hung forever — re-verified on 2.0.0: 2
> `PipeBuildFinishedEventArgs`, 3,070 events, no hang):
> - the server keeps serving after each client leaves, reusing the listener (no window with nothing
>   listening — which is why a consumer-side re-listen could never be safe)
> - `StopListening()` — finish reading losslessly, unlike `Dispose()`
> - `ReadAll()` drains the whole transport instead of stopping at the first `BuildFinished`
> - `PipeLoggerServer.CreateUniquePipeName(prefix)` / `GetMaximumPipeNameLength()` for finding #3
>
> One caveat found while testing it: the library's own `DotNetBuildMultiSubmissionTests` time out on
> macOS **for both variants, including the no-`-f` case that demonstrably works** from a plain
> console app. Those tests spawn `dotnet build` from inside `dotnet test`, so the child inherits the
> host's MSBuild environment; that looks like the thing to scrub, not the fix.

Ready-to-file issue for [XenoAtom/XenoAtom.MsBuildPipeLogger](https://github.com/XenoAtom/XenoAtom.MsBuildPipeLogger).
Written as a handoff: everything below was reproduced locally, and the repro does not depend on
mutato. Background on why we care: [`README.md`](README.md) and StuDevLabs/mutato#158.

There are three findings. **#1 is the blocker**; #2 and #3 are independent and much smaller.

---

## Title

`NamedPipeLoggerServer` accepts only one connection, so attaching the logger to `dotnet build -f <tfm>` hangs the build forever

## TL;DR

`dotnet build -f <tfm>` runs **two** MSBuild submissions (restore, then build). `PipeLogger`
connects on `Initialize` and disposes on `Shutdown`, so it connects **once per submission** — two
connections from one child process. `NamedPipeLoggerServer` creates its
`NamedPipeServerStream` with `maxNumberOfServerInstances` defaulted to **1**, so the second
connection is never served. It lands in the socket backlog, the client blocks writing into a
buffer nobody drains, and the build hangs with **no error, no timeout, and no diagnostic**.

Without `-f` the same build completes normally, because it is a single submission.

## Environment

- XenoAtom.MsBuildPipeLogger **1.1.1** (from nuget.org)
- .NET SDK 10.0.302, macOS 15 (Darwin 25.5.0), arm64
- Also expected on Windows/Linux: nothing in the mechanism is platform-specific. The *symptom*
  (block vs throw) may differ, since it depends on whether the platform's pipe accepts a second
  connection into a backlog. Only macOS was tested.

## Minimal repro

A one-file, single-TFM class library is enough — no multi-targeting, no project references.

**`TinyLib/TinyLib.csproj`**
```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
</Project>
```

**`TinyLib/C.cs`**
```csharp
public class C { public int Add(int a, int b) => a + b; }
```

**Receiver** (`net10.0` console app, `<PackageReference Include="XenoAtom.MsBuildPipeLogger" Version="1.1.1" />`)
```csharp
using System.Diagnostics;
using XenoAtom.MsBuildPipeLogger;

var proj = args[0];
var useTf = args.Contains("--tf");

// Keep the name SHORT — see finding #3. 16 chars is comfortably inside the macOS limit.
var pipeName = $"repro-{Guid.NewGuid():N}"[..16];
using var server = new NamedPipeLoggerServer(pipeName);

var events = 0;
server.AnyEventRaised += _ => Interlocked.Increment(ref events);

var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false };
psi.ArgumentList.Add("build");
psi.ArgumentList.Add(proj);
psi.ArgumentList.Add("-c");
psi.ArgumentList.Add("Debug");
if (useTf)
{
    psi.ArgumentList.Add("-f");
    psi.ArgumentList.Add("net10.0");     // <-- the only difference between pass and hang
}
psi.ArgumentList.Add($"/logger:{PipeLoggerServer.GetLoggerSpecification($"name={pipeName}")}");

var read = Task.Run(server.ReadAll);
var sw = Stopwatch.StartNew();
var p = Process.Start(psi)!;
p.WaitForExit();                          // never returns when useTf is true
Console.WriteLine($"exited in {sw.Elapsed.TotalSeconds:F1}s after {Volatile.Read(ref events)} events");
```

### Result

| command | outcome |
| --- | --- |
| `receiver TinyLib.csproj` | **exits in 0.9s**, 3,011 events |
| `receiver TinyLib.csproj --tf` | **hangs indefinitely** (killed at 150s) |

While hung, the child MSBuild process sits at ~1% CPU — blocked, not spinning — and the socket
file is still present at `$TMPDIR/CoreFxPipe_<name>`.

Reproduced identically on a real multi-project graph (Polly): 4.4s without `-f`, hang with it.

## Root cause

Three pieces combine:

1. **`PipeLogger` connects once per submission.** `Initialize` calls `InitializePipeWriter()`
   (`PipeLogger.cs`), and `Shutdown` does `Pipe?.Dispose()`. MSBuild runs that lifecycle per build
   submission, and `dotnet build -f <tfm>` is two submissions: restore has to run TFM-agnostic, so
   it cannot share the `TargetFramework` global property with the build pass. Two
   `Initialize`/`Shutdown` cycles ⇒ two sequential `NamedPipeClientStream.Connect` calls.

2. **The server accepts exactly one.** `NamedPipeLoggerServer.CreatePipe` returns
   `new NamedPipeServerStream(pipeName, PipeDirection.In)` — that overload defaults
   `maxNumberOfServerInstances` to 1, and `Connect()` does a single `WaitForConnection()`.

3. **Nothing surfaces the failure.** `PipeLogger.OnAnyEventRaised` deliberately swallows write
   exceptions ("Logging failures must not tear down the build"). That is the right call for a
   *failed* write — but a **blocked** write is not an exception, so the guard does not help, and the
   build simply stops making progress. `NamedPipeWriter` has a 30s `Connect` timeout, which also
   never fires, because on macOS the second connect *succeeds* into the listener backlog.

Instrumenting the receiver shows the stream ending mid-build:

```
read=RanToCompletion  last=PipeBuildFinishedEventArgs  events=6622   <- restore's BuildFinished
… and the child build then never exits
```

### Note: switching away from `ReadAll()` does not fix it

Replacing `ReadAll()` with a drain loop (`while (server.Read() is not null) { }`) is *necessary*
(see finding #2) but not *sufficient*. `Read()` also returns null here, because submission 1's
`Shutdown` disposed the writer and the transport genuinely reached EOF. Either way there is no
reader for submission 2.

### Note: recreating the server in userland is racy, not a workaround

The obvious consumer-side fix — dispose the finished server and construct a new
`NamedPipeLoggerServer` on the same name — **fails under load**:

```
re-listen failed: All pipe instances are busy.
```

The OS still holds the previous instance for the path, so the fresh listener throws, leaving no
reader and reproducing the hang. Measured on our test suite (51 fixtures built in parallel):
**22/51 passed with this workaround (18m)** vs **51/51 with the logger disabled (5m34s)**. Six
deliberately parallel builds reproduced it 3 times out of 6. Backoff-and-retry would narrow the
window but the penalty for eventually losing the race is a hung build, so we abandoned the
approach and reverted our integration.

## Suggested fix

The consumer cannot fix this safely, because any userland re-listen has a window in which nothing
is listening. It needs to be handled inside the server, where the listener never has to be torn
down. Two parts:

1. Allow more than one instance:
   ```csharp
   // NamedPipeLoggerServer.CreatePipe
   return new NamedPipeServerStream(
       pipeName,
       PipeDirection.In,
       maxNumberOfServerInstances: NamedPipeServerStream.MaxAllowedServerInstances);
   ```
2. After a client disconnects, accept again **on the same stream** rather than creating a new one —
   `PipeStream.Disconnect()` followed by `WaitForConnection()` — so there is no gap. That is what
   makes it race-free, and it is exactly what a userland workaround cannot do.

I have **not** verified that `Disconnect()` + `WaitForConnection()` behaves correctly on the Unix
(domain-socket) implementation of `NamedPipeServerStream`, so please treat step 2 as a direction
rather than a tested patch.

Shape-wise this probably wants to be opt-in or at least observable, since "the stream ended" and
"this submission ended" stop being the same event. Something like an
`acceptMultipleConnections: true` option plus a `ConnectionClosed`/`SubmissionFinished` signal
would let a consumer render per-submission progress without guessing.

If a code change isn't wanted, the **documentation** should say that the receiver serves exactly one
connection, and therefore that consumers must guarantee a single MSBuild submission — i.e. use
`dotnet msbuild`, or `dotnet build --no-restore` with restore driven separately. The user guide's
examples all use `dotnet msbuild` and happen to sidestep this; `dotnet build` is the more natural
thing to reach for and quietly does not work with a TFM selector.

---

## Finding #2 — `ReadAll()` stops at the first `BuildFinishedEventArgs`

```csharp
public void ReadAll()
{
    var args = Read();
    while (args is not null)
    {
        if (args is BuildFinishedEventArgs)
        {
            return;                     // <-- assumes one submission per connection
        }
        args = Read();
    }
}
```

`BuildFinished` marks the end of a *submission*, not of the transport. Any build with more than one
submission makes `ReadAll` return early, and a consumer following the README (`Task.Run(server.ReadAll)`)
then silently stops draining while the build is still running — the direct cause of the hang above,
independently of finding #1.

Suggestion: stop on the transport closing (`Read()` returning null) rather than on an in-band
marker, or keep `ReadAll` as-is and add a `ReadUntilClosed()` for the multi-submission case. The
current name reads as "read everything", which is what a caller will assume it does.

## Finding #3 — generated pipe names can exceed the Unix socket-path limit

On Unix a named pipe is a domain socket at `$TMPDIR/CoreFxPipe_<name>`, and the **whole path is
capped at 104 characters**. macOS's per-user `TMPDIR` is long:

```
/var/folders/w2/cgg8mtk97gb9_bvg4y108wz00000gn/T/   49
CoreFxPipe_                                        11
                                             = 60 chars of fixed overhead
```

That leaves ~44 characters for the name, so the very natural `$"myapp-{Guid.NewGuid():N}"` (38) is
fine but `$"myapp-build-{Guid.NewGuid():N}"` (45) throws:

```
System.ArgumentOutOfRangeException: The path '…/CoreFxPipe_myapp-build-<guid>' is of an invalid
length for use with domain sockets on this platform. The length must be between 1 and 104
characters, inclusive. (Parameter 'path')
   at System.Net.Sockets.UnixDomainSocketEndPoint..ctor(String path, String boundFileName)
   …
   at XenoAtom.MsBuildPipeLogger.NamedPipeLoggerServer.CreatePipe(String pipeName)
```

Our spike's name came to 103 and fit **by one character**; the first production name was 105 and
did not — which is why the spike appeared to work and the real integration didn't.

This is a .NET platform constraint rather than a library bug, but the library is where the name
becomes a socket path, so it's the natural place to help. Either a helper that mints a
guaranteed-safe unique name, or a note in the user guide next to the named-pipe example, would
save the next person the same afternoon.

---

## Appendix — this is otherwise a great fit

For the record, so the report doesn't read as a complaint: performance was a non-issue, which is
why we pursued it this far. Alternating logger-off/logger-on builds, comparing min-vs-min:

| target | events | off (min) | on (min) | delta |
| --- | --- | --- | --- | --- |
| Polly.Core.Tests (4 projects) | 31,403 | 4.5s | 4.4s | −0.1s (−2.7%) |
| Polly.slnx (whole solution, 6 reps) | 150,017 | 20.5s | 20.7s | **+0.3s (+1.2%)** |

The off arm alone spanned 20.5–34.4s across reps, so the delta is inside run-to-run noise even at
150k events. The "no Microsoft.Build dependency / no Locator / no version matching" property is
exactly what made this attractive versus a binlog reader.

**Possibly worth a look (unverified):** `PipeLogger.InitializeEnvironmentVariables()` sets
`MSBUILDTARGETOUTPUTLOGGING=true` and `MSBUILDLOGIMPORTS=1` via `Environment.SetEnvironmentVariable`
inside the MSBuild process. With MSBuild node reuse those persist in reused worker nodes after the
build ends, so they may raise event volume for *subsequent, unrelated* builds on the same nodes. I
did not measure this and it may well be intentional — flagging only in case it isn't.
