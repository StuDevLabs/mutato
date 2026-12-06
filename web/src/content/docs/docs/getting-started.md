---
title: Getting started
description: Install Mutato, point it at your target and test projects, and get your first mutation score.
---

## Install

Mutato needs the [.NET 10 SDK](https://dotnet.microsoft.com/download) and ships
as a .NET global tool:

```bash
dotnet tool install -g dotnet-mutato
```

Or run it once without installing anything:

```bash
dnx dotnet-mutato
```

To pin the version for CI, install it into a tool manifest instead:

```bash
dotnet new tool-manifest      # if the repo has no .config/dotnet-tools.json yet
dotnet tool install dotnet-mutato
dotnet tool run mutato
```

The optional test-side hooks live in a separate package (see
[Cooperative hooks](/docs/hooks/)). `mutato init --hooks` adds it for you, or
reference it yourself:

```bash
dotnet add test/YourProject.Tests package Mutato.Testing
```

### Build from source

To run the current source tree instead of a published release:

```bash
git clone https://github.com/StuDevLabs/mutato
cd mutato

# A new version for every build: NuGet caches a package by id and version, so reusing one
# would install the previous build. 0.0.0-local also never mixes it up with a published release.
v=0.0.0-local.$(date +%Y%m%d%H%M%S)

dotnet pack src/Mutato.Runtime -c Release -p:Version=$v
dotnet pack src/Mutato.Testing -c Release -p:Version=$v
dotnet pack src/Mutato.Cli -c Release -p:Version=$v
dotnet tool install -g --add-source artifacts dotnet-mutato --version $v --allow-downgrade
```

`mutato init --hooks` then adds `Mutato.Testing` at that same local version, which
only the `artifacts` folder has. Before running it, add the folder as a package
source next to your existing ones, for example with
`dotnet nuget add source /path/to/mutato/artifacts --name mutato-local`.
Don't use `init --source` for this: it replaces the other sources for that
restore ([#774](https://github.com/StuDevLabs/mutato/issues/774)).

### Shell completions

`mutato completions script <shell>` prints a tab-completion script for the
commands and flags, for `bash`, `zsh`, `pwsh`, `fish` or `nushell`. Leave the
shell out and Mutato picks yours from `$SHELL` (PowerShell on Windows). The
script lists the flags of the version that wrote it, so write it again after
upgrading Mutato.

**bash**, with the `bash-completion` package (most Linux distributions have
it; on macOS, `brew install bash-completion@2`), which loads the file the first
time you press Tab after `mutato`:

```bash
mkdir -p ~/.local/share/bash-completion/completions
mutato completions script bash > ~/.local/share/bash-completion/completions/mutato
```

Without `bash-completion`, add `source <(mutato completions script bash)` to
`~/.bashrc` instead.

**zsh**: save it as `_mutato` in a folder on your `fpath`:

```zsh
mkdir -p ~/.zfunc
mutato completions script zsh > ~/.zfunc/_mutato
```

Then in `~/.zshrc`, add the folder before `compinit` runs (with Oh My Zsh,
before `source $ZSH/oh-my-zsh.sh`):

```zsh
fpath=(~/.zfunc $fpath)
autoload -Uz compinit && compinit
```

**fish** loads it from its completions folder the first time you press Tab after `mutato`:

```fish
mutato completions script fish > ~/.config/fish/completions/mutato.fish
```

**PowerShell** 7 or later (the script doesn't run on Windows PowerShell 5.1).
Save it as a `.ps1` file next to your profile and dot-source it from there. Don't
append it to the profile itself: it starts with `using` statements, which
PowerShell only accepts at the top of a file.

```powershell
New-Item -ItemType Directory -Force (Split-Path $PROFILE) | Out-Null
$file = Join-Path (Split-Path $PROFILE) mutato-completions.ps1
mutato completions script pwsh > $file
Add-Content $PROFILE ". '$file'"
```

**Nushell**: save it in your config folder and source it from `config.nu`:

```nu
mkdir ($nu.default-config-dir | path join completions)
mutato completions script nushell | save -f ($nu.default-config-dir | path join completions mutato.nu)
```

```nu
# in config.nu
source ($nu.default-config-dir | path join completions mutato.nu)
```

The Nushell script asks `mutato` itself for each completion, so every Tab press
starts the tool, which makes Nushell slower to complete than the other shells.

## Run it

From the root of the repository you want to test:

```bash
mutato doctor    # optional: check the test projects first (--run also times them)
mutato init      # pick the target and test projects, write .mutato/config.json
                 # (--hooks also adds the Mutato.Testing package)
mutato           # your first mutation score
```

`mutato doctor` reports what would make mutation testing slow or noisy in your
suite: the test framework and its version, fixed waits, slow tests and more. See
[Before getting started](/docs/before-getting-started/) for what it checks and
how to fix what it finds.

`mutato` also works **without** `init` — the hooks package is optional, and
there is nothing to deploy alongside your tests: the runtime is compiled *into*
the instrumented target as injected source.

With no `--project`/`--test-project`, Mutato reads `.mutato/config.json` if present,
otherwise auto-discovers the target and test project pair under the current
directory (preferring test projects that reference `Mutato.Testing`).

If your repo has several plausible pairs, `mutato init` doesn't give up — on a
terminal it offers them as a ranked pick-list, each row showing why it's a
candidate ("sole reference · name match") and the full paths of the highlighted
one:

```
mutato · which project should I mutate?
  5 plausible pairs here — none stood out, so take your pick

     mutate              using tests
     Polly               Polly.Specs               sole reference · name match
   ❯ Polly.Core          Polly.Core.Tests          sole reference · name match
     Polly.RateLimiting  Polly.RateLimiting.Tests  referenced · name match

     mutate src/Polly.Core/Polly.Core.csproj
     tests  test/Polly.Core.Tests/Polly.Core.Tests.csproj

  ↑↓ move · type to filter · enter select · esc cancel
```

Arrow keys move, typing filters, enter picks — and the chosen pair is echoed back
as the `--project`/`--test-project` flags that would have skipped the prompt.
Piped, in CI, or with `--plain`, the same shortlist prints as ready-to-paste
commands instead.

Moving over from Stryker.NET? If the repo has a `stryker-config.json`, `mutato init`
offers to import it — thresholds, the `since` target, concurrency and more carry
over into `.mutato/config.json`, and whatever has no mutato equivalent is listed.
Pass `--from-stryker` to import without asking (the default without a terminal is
not to), or `--no-stryker` to skip it. The mapping is in
[Configuration](/docs/configuration/#coming-from-strykernet).

## Explicit invocation

You can also point Mutato at specific projects and narrow what it mutates:

```bash
mutato \
  --project src/Polly.Core/Polly.Core.csproj \
  --test-project test/Polly.Core.Tests/Polly.Core.Tests.csproj \
  --filter Polly.Retry.RetryHelper \
  --workers 4 \
  --json report.json \
  --html report.html
```

- `--filter` scopes mutation to a type or namespace prefix — start narrow.
- `--test-project` builds the test project and locates its assembly; pass a
  prebuilt `--test-assembly <tests.dll>` to skip the build.
- `--json` / `--html` emit a Stryker-schema report you can open in the standard
  viewer.

See [Configuration](/docs/configuration/) for the full set of options and the
`.mutato/config.json` file format.

## When Mutato won't run your suite

If Mutato refuses a suite, or a run stops with "baseline ran NO tests", ask the
suite's own runner what it can see:

```bash
mutato probe test/YourProject.Tests/bin/Debug/net10.0/YourProject.Tests.dll
```

```
probing YourProject.Tests.dll over Microsoft.Testing.Platform server mode (discovery only — no tests are run)
  platform:      test-anywhere 2.4.0
  protocol:      1.0.0
  multi-request: not advertised
  tests:         412 discovered in 0.6s
```

`probe` launches the test assembly over Microsoft Testing Platform **server
mode** — discovery only, no test is run and nothing is mutated. It talks JSON
over a socket rather than loading platform types, so it runs against your
suite's *own* platform version. A healthy result means the suite is fine and the
problem is how Mutato hosts it, which is worth saying in a bug report. Mutato
runs the same probe for you behind both of those failures.

## From MSBuild

If your test project references the `Mutato.Testing` package, a run is also
available as an MSBuild target:

```bash
dotnet build test/YourProject.Tests /t:Mutate
```
