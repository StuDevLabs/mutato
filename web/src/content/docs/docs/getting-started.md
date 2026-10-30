---
title: Getting started
description: Install Mutato, point it at your target and test projects, and get your first mutation score.
---

## Install

Mutato ships as a .NET global tool. Because .NET 10 packaging is
platform-specific, the tool is installed per RID behind the `dotnet-mutato`
manifest package:

```bash
dotnet tool install -g dotnet-mutato --prerelease
```

The optional test-side hooks live in a separate package (see
[Cooperative hooks](/docs/hooks)):

```bash
# added for you by `mutato init`, or reference it manually
dotnet add test/YourProject.Tests package Mutato.Testing --prerelease
```

### Build from source

To run against the current source tree instead of a published package:

```bash
git clone https://github.com/StuDevLabs/mutato
cd mutato

dotnet pack src/Mutato.Cli -c Release        # -> artifacts/dotnet-mutato.<rid>.*.nupkg
dotnet pack src/Mutato.Testing -c Release    # -> artifacts/Mutato.Testing.*.nupkg (+ Runtime)
dotnet tool install -g --add-source artifacts dotnet-mutato --prerelease
```

## Run it

From the root of the repository you want to test:

```bash
mutato init      # discover the target/test pair, add the Mutato.Testing hooks,
                 # and write .mutato/config.json
mutato           # your first mutation score
```

`mutato` also works **without** `init` — the hooks package is optional, and
there is nothing to deploy alongside your tests: the runtime is compiled *into*
the instrumented target as injected source.

With no `--project`/`--tests`, Mutato reads `.mutato/config.json` (or a legacy
`./mutation-config.json`) if present, otherwise auto-discovers the target and
test project pair under the current directory (preferring test projects that
reference `Mutato.Testing`).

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
as the `--project`/`--tests-project` flags that would have skipped the prompt.
Piped, in CI, or with `--plain`, the same shortlist prints as ready-to-paste
commands instead.

Moving over from Stryker.NET? If the repo has a `stryker-config.json`, `mutato init`
offers to import it — thresholds, the `since` target, concurrency and more carry
over into `.mutato/config.json`, and whatever has no mutato equivalent is listed.
Pass `--from-stryker` to import without asking (the default without a terminal is
not to), or `--no-stryker` to skip it. The mapping is in
[Configuration](/docs/configuration#coming-from-strykernet).

## Explicit invocation

You can also point Mutato at specific projects and narrow what it mutates:

```bash
mutato \
  --project src/Polly.Core/Polly.Core.csproj \
  --tests-project test/Polly.Core.Tests/Polly.Core.Tests.csproj \
  --filter Polly.Retry.RetryHelper \
  --workers 4 \
  --json report.json \
  --html report.html
```

- `--filter` scopes mutation to a type or namespace prefix — start narrow.
- `--tests-project` builds the test project and locates its assembly; pass a
  prebuilt `--tests <tests.dll>` to skip the build.
- `--json` / `--html` emit a Stryker-schema report you can open in the standard
  viewer.

See [Configuration](/docs/configuration) for the full set of options and the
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
