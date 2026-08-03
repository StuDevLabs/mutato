# E35 — live build-phase feedback via XenoAtom.MsBuildPipeLogger (#158)

**Verdict: SHIPPED, on XenoAtom.MsBuildPipeLogger 2.0.0.**

The idea works and costs nothing measurable. It was blocked for a while by one fact: `dotnet build
-f <tfm>` makes the MSBuild logger connect **twice**, and 1.1.1's `NamedPipeLoggerServer` serves
**one** connection — which hangs the user's build with no error and no timeout. That is fixed in
2.0.0 (server keeps serving, plus `StopListening()` to finish cleanly), which is what we consume
from nuget.org. A locally-built package under `vendor/` stood in until that release landed;
both it and the repo-root `NuGet.config` that pointed at it are gone.

It is **interactive-only**: one line, redrawn in place, on a terminal. A plain run (piped, `CI`,
`NO_COLOR`, `--plain`) attaches no logger at all — so non-interactive runs build exactly as they did
before, with no pipe server in the picture. Progress is a terminal affordance, not a log format.

Live output today — a XenoAtom.Terminal.UI live region: spinner, bar, count, elapsed, current
project (successive frames of the same line, on a cold 2-project graph):

```
  ⠋ restoring [░░░░░░░░░░░░░░░░░░░░░░]               0.1s
  ⠦ restoring [░░░░░░░░░░░░░░░░░░░░░░]   2 projects   0.6s
  ⠧ building  [░░░░░░░░░░░░░░░░░░░░░░]   0/2         1.3s
  ⠸ building  [██████░░░░░░░░░░░░░░░░]   0/2         2.1s  Paramore.Brighter
  ⠴ building  [███████████░░░░░░░░░░░]   1/2         4.6s  Paramore.Brighter.ServiceActivator
  ⠋ building  [██████████████████████]   2/2         7.0s  Paramore.Brighter.ServiceActivator
```

…then the region is removed and `built + instrumented in 7.2s -> …dll` prints as normal. The
`restoring → building` transition comes from the `ProjectStarted.TargetNames` heuristic below; the
bar's denominator is the restore-pass project-file count (see "The denominator").

Gates: Polly.Core unchanged at 90.0%/762 tests; engine harness 51/51. **Note the harness does not
cover this code** now that it is interactive-only — its runs are piped, so `BuildProgress.Start`
returns null. The gates that do exercise it are this spike (`watch`, `denom`) and driving mutato
under a real PTY (see [`tools/`](tools/) — note macOS `script` gives a **0×0** window, which makes
any width-aware TUI render nothing). The harness still earned its place: at 22/51 in 18m it is what
caught the pre-fix hang.

The rest of this file is the investigation that got here; it is worth keeping because the failure
mode is subtle and the measurements still stand.

## Why we wanted it

Every MSBuild invocation in mutato funnels through `BuildTooling` (`Build` / `BuildViaWrapper`),
and both buffer the child's stdout and discard it on success. Between
`source-rewrite: building X …` and `built + instrumented in 42.3s` the CLI is silent for however
long a cold graph takes — the phase most likely to read as a hang.

## What was measured

`bench` alternates logger-off / logger-on builds (alternating, not all-off-then-all-on, so a
warming disk cache doesn't land entirely on one arm) and compares min-vs-min.

| target | events | off (min) | on (min) | delta |
| --- | --- | --- | --- | --- |
| Polly.Core.Tests (4 projects) | 31,403 | 4.5s | 4.4s | −0.1s (−2.7%) |
| Polly.slnx (whole solution, 6 reps) | 150,017 | 20.5s | 20.7s | **+0.3s (+1.2%)** |

**Central-logger overhead is noise.** The off arm alone spanned 20.5–34.4s across reps, so +0.3s
is well inside run-to-run variance. The pre-registered concern (MSBuild wraps a `/logger:` in a
central *forwarding* logger that marshals every event from every node to node 0) is real in volume
— ~150k events for a 21s build, ~80% of them `PipeBuildMessageEventArgs` — but cheap in time.

**Verbosity is not a lever.** `-v:q`, `-v:m` and `-v:n` all deliver the same ~31.4k events for the
same build. A custom central logger gets everything regardless of what the console logger asked
for. If volume ever does matter, the escape hatch is `-distributedlogger:` with a forwarding half
that filters — not `-verbosity`.

## What arrives, and what's worth drawing

- `ProjectStarted` fires once per **pass × TFM**, not per project: Polly.Core.Tests reports 172 of
  them for 4 project files. The unit that lines up 1:1 with a compile is
  **(project file, `TargetFramework` global property)**.
- `ProjectStarted.TargetNames` identifies the pass — `Restore`,
  `_GenerateRestoreGraphProjectEntry`, `_IsProjectRestoreSupported`, … vs `Build` / `Rebuild` /
  `GetTargetFrameworks` / empty. That is what lets the UI say "restoring" before "building".
- `TargetStarted` where `TargetName == "CoreCompile"` is the long pole and the only target worth
  naming (mutato forces `UseSharedCompilation=false`, so each is a fresh csc-mutato process).
- ~~**There is no honest denominator.**~~ **Superseded — see "The denominator" below.** Started
  (file × TFM) units are not one: they include restore-pass instances and TFMs this build will
  never compile, so a 4-project graph reports 17 units and compiles 8, and a bar reading `1/17`
  that stops at `8/17` is worse than a plain count. But that was one candidate, tested alone.

A working prototype rendered exactly what was wanted:

```
  … build: compiling Polly.Core  (5s)
  … build: compiling Polly.Core.Tests (3 done)  (10s)
  built + instrumented in 12.3s -> Polly.Core.Tests.dll
```

## The denominator

> Added after shipping, when the one-line UI was reworked onto XenoAtom.Terminal.UI (spinner + bar).
> The `denom` mode exists to answer exactly this question and can be re-run on any project.

The original "no denominator" conclusion generalised from a single candidate. Measuring the others
against ground truth — how many CoreCompiles actually ran — finds one that is **exact**: the count
of **distinct project FILES seen during the restore pass**.

```
$ dotnet run --project experiments/E35_BuildProgress -- denom <proj> --tf net10.0

  ACTUAL compiles: 7 units over 7 files
  candidate denominators (final value / when it was first correct):
    restore files                   7  (target   7, EXACT; stops growing at 1.7s of 12.4s)
    restore units (file×tfm)       33  (target   7, over by 26; …)
    build-pass files                7  (target   7, EXACT; stops growing at 12.2s of 12.4s)
    build-pass units (file×tfm)    32  (target   7, over by 25; …)
```

| target | files | restore-files denominator | settled |
| --- | --- | --- | --- |
| Polly.Core.Tests (`-f net10.0`) | 4 | 4, exact | 0.9s of a 10.4s build |
| Paramore.Brighter.Core.Tests (`-f net10.0`) | 7 | 7, exact | 1.7s of a 12.4s build |

Why restore and not the build pass. Both land on the right number, but restore lands on it **first**:
it is a separate submission that completes before the first compile starts, so the denominator is
frozen by the time anything can be measured against it. Build-pass files only settle as the last
project starts — a denominator still growing while the bar moves makes the bar jump backwards.

Two properties make it safe rather than merely lucky:

- Restore walks a **superset** of what the build compiles (same graph, plus anything restored for
  another TFM), so the fraction can fall short of full but can never overshoot.
- `CoreCompile` raises `TargetStarted`/`TargetFinished` even when the project is up to date and the
  compile is skipped, so an incremental build still fills the bar instead of stalling at zero.

The numerator is **finished** compiles, not started ones. Counting starts pins a single-project
graph (Polly.Core, Dekaf: one project, one ~10s compile) at 100% for the whole build — exactly
backwards. Finished-only leaves that same graph at 0% for the whole build, so the in-flight compile
counts as **half**: the minimum-error estimate under a flat prior, and the thing that makes a
one-project bar say "halfway" instead of "nothing" or "done". The count beside the bar stays
discrete and reports only what has genuinely finished.

## The blocker

`PipeLogger` connects in `Initialize` and disposes in `Shutdown`, and MSBuild runs that cycle
**once per build submission**. `dotnet build -f <tfm>` has two submissions — restore must run
TFM-agnostic, so it cannot share the `TargetFramework` global property with the build — hence two
sequential connections from one child process. `NamedPipeLoggerServer` wraps a
`NamedPipeServerStream` with `maxNumberOfServerInstances = 1`.

Minimal repro — a **one-file, single-TFM class library** is enough; only the flag differs:

```
E35_BuildProgress watch TinyLib.csproj              # 0.9s, one BuildFinished, 3,011 events
E35_BuildProgress watch TinyLib.csproj --tf net10.0 # hangs forever (~1% CPU: blocked, not spinning)
```

Same on a real graph (Polly.Core.Tests): 4.4s vs hang. A standalone repro that does not depend on
this spike, plus the full analysis and a suggested patch, is written up as a ready-to-file upstream
report in [`UPSTREAM-ISSUE.md`](UPSTREAM-ISSUE.md).

**The safety invariant: a live pipe server must always have an active reader.** A server we
*disposed* only costs events — the client's write fails and `PipeLogger.OnAnyEventRaised` swallows
it ("logging failures must not tear down the build"). A server left listening but **unread** is the
opposite: the second connection lands in the socket backlog, the client blocks writing into a full
buffer, and the build hangs with no error and no timeout.

Two ways that invariant was violated, both found the hard way:

1. `ReadAll()` returns on the first `BuildFinishedEventArgs` — the same one-submission assumption
   in a second guise. It stopped at the end of *restore*. Fixed by draining with `Read()` until the
   transport closes, which is the only stop condition that is actually true.
2. Re-listening on the same pipe name after disposing the previous server **is racy**:
   `new NamedPipeLoggerServer(name)` throws `IOException: All pipe instances are busy` because the
   OS still holds the old instance. Under load this is not rare — it is the common case.

That second one is fatal to the approach. Measured on the engine regression harness (51 fixtures,
run in parallel):

| | result | duration |
| --- | --- | --- |
| feature on | **22/51 passed** | 18m |
| `MUTATO_NO_BUILD_PROGRESS=1` | 51/51 passed | 5m34s |

Six deliberately-parallel mutato runs reproduced it directly: 3 of 6 logged
`re-listen failed: All pipe instances are busy.` and then hung. Retrying the re-listen with backoff
would paper over it, but the cost of eventually losing the race is *the user's build hangs* — not
an acceptable trade for a progress line.

## Options, if this is picked back up

1. **Upstream fix (preferred).** Have `NamedPipeLoggerServer` accept multiple sequential
   connections — `maxNumberOfServerInstances > 1` plus `Disconnect()`/`WaitForConnection()` on the
   *same* listener, so there is no window in which nothing is listening. That last part is why it
   has to happen upstream: a consumer recreating the server always has a gap. Removes the whole
   class of problem and helps anyone attaching the logger to `dotnet build` rather than
   `dotnet msbuild`. Written up ready to file in [`UPSTREAM-ISSUE.md`](UPSTREAM-ISSUE.md).
2. **Split restore from build**: `dotnet restore` (no logger), then `dotnet build --no-restore -f X`
   (logger) → one submission, one connection, no race. Costs an extra process launch and changes
   mutato's build invocation, which is load-bearing and battle-tested across ~20 real-world targets.
   Restructuring it for a progress bar is the tail wagging the dog.
3. **Anonymous pipe** does not help: `Shutdown` disposes the writer, so submission 2 gets a closed
   handle. Same two-submission problem, failing differently.

## Also found

**macOS socket-path limit.** On Unix a named pipe is a domain socket at `$TMPDIR/CoreFxPipe_<name>`
and the whole path is capped at 104 chars. macOS's per-user `TMPDIR`
(`/var/folders/xx/<28-char hash>/T/`) plus the `CoreFxPipe_` prefix already eats ~60, so
`mutato-build-{guid:N}` (45) is 105 and throws `ArgumentOutOfRangeException`. This spike's own name
`mutato-e35-{guid:N}` (43) came to 103 and fit **by one character** — which is why the spike worked
and the first production wiring did not. Keep generated pipe names short.

## Running it

```
dotnet build experiments/E35_BuildProgress
./bin/Debug/net10.0/E35_BuildProgress bench <proj|sln> [--reps N] [--tf X] [--v L]
./bin/Debug/net10.0/E35_BuildProgress watch <proj|sln> [--tf X] [--v L] [--extra "args"] [--incremental]
```

`watch` prints a live line plus an event histogram, the distinct compile units, and the set of
`ProjectStarted.TargetNames` passes. `--extra` was added to bisect which of mutato's build flags
interacted badly with the logger (answer: none of them — it was `-f`).
