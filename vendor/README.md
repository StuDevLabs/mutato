# vendor/

Temporary local packages, consumed via the repo-root `NuGet.config`. Nothing here is ours to
maintain — each entry exists only until an upstream release makes it unnecessary.

## `nuget/XenoAtom.MsBuildPipeLogger.1.1.2-e35local.4.nupkg`

Why: the published 1.1.1 **hangs a `dotnet build -f <tfm>` outright**. MSBuild's logger connects on
`Initialize` and disposes on `Shutdown`, once per build *submission*, and that command has two
(restore has to run TFM-agnostic, so it can't share the `TargetFramework` global property).
`NamedPipeLoggerServer` served a single connection, so the second landed unread in the socket
backlog and the child blocked writing into it — with no error and no timeout, because
`PipeLogger` swallows write *exceptions* and a blocked write isn't one. mutato always passes
`-f`, so it hits this every time. Full analysis:
[`experiments/E35_BuildProgress/UPSTREAM-ISSUE.md`](../experiments/E35_BuildProgress/UPSTREAM-ISSUE.md).

Built from commit `fbe5c84` on `slang25/sync-main-with-upstream` in the XenoAtom.MsBuildPipeLogger
fork (based on upstream `bc5bd53`, so it includes the 1.1.1 MSBuild-independent wire format), via:

```sh
dotnet pack src/XenoAtom.MsBuildPipeLogger/XenoAtom.MsBuildPipeLogger.csproj \
  -c Release -o <out> -p:MinVerVersionOverride=1.1.2-e35local.4
```

A prebuilt `.nupkg` rather than vendored source on purpose: the package puts
`XenoAtom.MsBuildPipeLogger.Logger.dll` into an isolated `XenoAtom.MsBuildPipeLogger/` output
subfolder via `contentFiles` + `PackageCopyToOutput`, and `GetLoggerSpecification` resolves exactly
that path off `AppContext.BaseDirectory`. Vendoring source would mean re-implementing that
packaging in `Mutato.Cli.csproj` — the part most likely to break the RID-split tool package
silently.

**Verified before vendoring** (`experiments/E35_BuildProgress`, a plain console app — the library's
own suite runs its child builds from inside `dotnet test`, where inherited MSBuild state makes even
the no-`-f` case time out):

| case | 1.1.1 | vendored |
| --- | --- | --- |
| `dotnet build` (one-file lib) | 0.9s | 0.7s, 1 submission |
| `dotnet build -f net10.0` (same lib) | **hangs forever** | 0.7s, **2 submissions** |
| `dotnet build -f net10.0` (Polly.Core.Tests graph) | **hangs forever** | 3.6s, 2 submissions, 19,256 events |

### Removing this

1. Bump `XenoAtom.MsBuildPipeLogger` in `src/Mutato.Cli/Mutato.Cli.csproj` to the released version.
2. Delete this directory and the repo-root `NuGet.config`.
3. Check `BuildProgress.cs` still compiles — it depends on `StopListening()`,
   `PipeLoggerServer.CreateUniquePipeName`, and `ReadAll()` draining the whole transport, all of
   which are part of the fix and must be in whatever release replaces it.
