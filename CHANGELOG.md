# Changelog

All notable changes to the packages (`mutato`, `Mutato.Testing`, `Mutato.Runtime`) are
listed here. Versions follow [Semantic Versioning](https://semver.org/). Before 1.0, a minor
version may change the command line, the config file or the report.

## 0.9.16 (2027-01)

```bash
dotnet tool update -g mutato
```

- **Fewer false survivors on xUnit v3 when a test leaves work running.** If a test left a timer or a
  background loop behind, a mutant that work reached could be recorded against that test only, and not
  against the test that checks it. That test was never run, so the mutant read Survived. This affected
  C# and F# projects from 0.9.11 on. (#1160)
- **A rare false survivor on NUnit, MSTest and VSTest suites fixed.** A static initializer that started
  just as one test ended and the next began could lose track of the mutants it reached. (#1160)
- **A kill keeps its test's name when a clean-up blocks.** If a test failed and the clean-up that
  followed got stuck, the worker had to be stopped from outside, and the report lost the name of the test
  that made the kill. (#1160)
- **C# mutants that were dropped, or ran as a different mutant, are now scored.** Swaps next to a sign or
  a pointer, such as `x + -y` and `x * *p`, were written as code that doesn't compile. With `Update`
  excluded, `x + --y` ran as another mutant than the one reported. Constants that must stay constant, such
  as the size in `new int[2 + 1] { … }`, no longer get a mutant that can't compile. (#1159)
- **Very deeply nested C# expressions keep their file's mutants on macOS and Windows.** Threads have a
  smaller stack there, so a file with, say, 1,000 strings joined by `+` was left unmutated. (#1157)
- **Survivor links and annotations work when `GITHUB_WORKSPACE` is a symlink**, as it can be on a
  self-hosted runner. (#1157)

The first run after this update reuses no verdicts from earlier runs.

## 0.9.15 (2026-12)

```bash
dotnet tool update -g mutato
```

- **xUnit v2 and NUnit suites with an older copy of a dependency run again.** When the test folder held
  an older version of an assembly than the project under test was compiled against, the unmutated suite
  failed with a `FileNotFoundException` for it, though `dotnet test` was green. The `xunit2` and `nunit`
  hosts now load the copy in the test folder, as `dotnet test` does, so `--host vstest` is no longer
  needed for this. (#1153, #1152)

The first run after this update reuses no verdicts from earlier runs.

## 0.9.14 (2026-12)

```bash
dotnet tool update -g mutato
```

- **`--exclude-test-class` works on large TUnit suites.** Leaving out one class passed the names of all
  the others on the command line. On a suite the size of Brighter's core tests that was too long for
  Linux, so the run crashed with "Argument list too long" when it reached the cold runs. It now passes
  only the class left out. If a selection is still too long, on TUnit or xUnit v3, the run says so
  before it starts. (#1150, #1149)
- **TUnit classes with special characters in their names are selected correctly.** An F# class named
  ``A|B`` was read as "A or B". (#1150)
- **Less CPU on TUnit suites with background threads.** When one test reached a mutant from a
  background thread, every kill of that mutant was checked again in a fresh worker. Now only kills by
  tests that reached it solely that way are, along with hangs and timeouts. Over two runs each,
  Brighter used about 13% less CPU and Kevlar about 20% less, with no consistent change in verdicts;
  Brighter's runs took as long as before. The summary now says how those checks ended. (#1146)

The first run after this update reuses no verdicts from earlier runs.

## 0.9.13 (2026-12)

```bash
dotnet tool update -g mutato
```

- **Leave out single tests and test categories.** `--exclude-test ParserTests.Reads_a_date` (config
  `exclude-tests`) leaves out one test, with `*` wildcards, and `--exclude-test-category Slow` (config
  `exclude-test-categories`) leaves out every test the framework puts in that category; `Name=Value`
  matches another trait or property. Both work on every host. When the unmutated suite fails, the run
  prints a ready-to-paste `--exclude-test` for the failing tests, and `mutato doctor` suggests
  categories that sound slow. A mutant only those tests catch will then survive, so compare the score
  once with them. (#1130, #1037)
- **Fewer false kills in suites that use fixed ports or temp files.** mutato runs a suite in several
  processes at once, and tests that share a port or file could fail each other. Every test process now
  has its own temp directory, a test that finds its port in use is tried again, and a kill that still
  rests on one is decided again after the sweep. On one GenHTTP file, 8 workers falsely killed 6 of the
  survivors, down from 30. `MUTATO_WORKER_ID` gives each test process a number, from 1, to offset its
  ports by. `MUTATO_SHARED_TEMP=1` goes back to the system's temp directory. (#1133, #1131)
- **GitHub Actions annotations are now off by default.** Set `MUTATO_GITHUB_ANNOTATIONS=1` in the `env`
  of mutato's step to have lines with survivors annotated again. It replaces
  `MUTATO_NO_GITHUB_ANNOTATIONS`, which no longer does anything. The job summary and the report
  artifact are unchanged. (#1138)
- **A mutant is no longer killed by the one before it.** When a worker crashed over something an
  earlier mutant left running, the next mutant could be scored as killed though none of its tests had
  started. It is now read again in a fresh worker. (#1134)
- **More wrong verdicts fixed.** Two audits of how a run settles its mutants found further rare paths
  to a false kill or a false survivor, mostly where a verdict is checked a second time. (#1135, #1137)
- **Faster TUnit runs in CI.** Coloured test output hid the summary of a cold run, so every passing one
  was run twice, and a cold kill lost the name of the test that made it. (#1147, #1144)
- **Your NuGet restore is left as it was.** In a repo that sets `TreatWarningsAsErrors` or
  `WarningsAsErrors`, a run rewrote `project.assets.json`, so your next build had work to do. (#1143)
- Updated Roslyn to 5.13.0 and FSharp.Compiler.Service to 43.14.102. (#1142)

The first run after this update reuses no verdicts from earlier runs.

## 0.9.12 (2026-12)

```bash
dotnet tool update -g mutato
```

- **xUnit v2 suites run much faster.** mutato now drives xUnit v2 in-process and discovers the tests
  once per worker, instead of going through the VSTest adapter for every run. The tests most likely to
  kill a mutant also run first. On Brighter's core (4,094 mutants, three suites), a run went from
  382 s to 226 s with everything in this release. The new `xunit2` host is picked automatically, reads
  `xunit.runner.json`, and doesn't need `xunit.runner.visualstudio`. Suites with a custom
  `[assembly: TestFramework]`, or with another framework's VSTest adapter beside them, stay on
  VSTest, and `--host vstest` goes back to it for any suite that has the adapter. (#1128)
- **Less waiting in runs with several suites.** The second unmutated pass now overlaps with the
  mutants that follow it, as it already did with a single suite, and mutants that need a cold run
  start sooner. (#1128)
- **Hung mutants end sooner.** A worker stuck on a mutant is given 150 ms to unwind before it is
  stopped, down from 500 ms. (#1128)
- **A better estimate of the time left.** Mutants that survive take far longer than ones that are
  killed, and the estimate now prices the two apart. Over 21 recorded runs it was typically 1.6× off,
  down from 3.2×. Suites where kills are unusually quick, such as NUnit's own, can still read high.
  (#1126, #805)
- **The summary shows rechecks on their own row.** Time spent deciding mutants again after the cold
  runs was counted as `cold`. (#1128)
- **No more 60 s stall per build when `TMPDIR` is a long path (macOS and Linux).** Build progress uses
  a shorter pipe name, and is left out if the path is still too long. (#1128)
- **More documentation.** [mutato.dev](https://mutato.dev/docs/) now covers scoping a run, excluding
  code, F#, every operator, test frameworks, the full command line, troubleshooting and moving from
  Stryker.NET. (#1127)

## 0.9.11 (2026-12)

```bash
dotnet tool update -g mutato
```

- **Much faster coverage pass on suites with hot loops.** Recording which test reached a mutant now
  has a fast path, so a test that hits the same code millions of times no longer dominates the run.
  On 90 SharpCompress tests the first coverage pass went from 37 s to 3 s, and a suite that used to
  hang there now finishes. (#1119, #1113)
- **Fewer worker restarts in the warm sweep.** A mutant that leaves a worker in a bad state now costs
  one restart instead of two, and a worker that still passes the clean replay is kept. A full
  ical.net run dropped from 98 s to 79 s. Mutants that need a fresh worker go to one that is
  already fresh, and a held kill's re-run starts with the test that triggered it. (#1107, #1119)
- **Verify before 33.9: `AutoVerify(includeBuildServer: false)` no longer hides kills.** Verify
  accepted the mutant's output as the new snapshot, so the mutant came back Survived and the
  committed `.verified.*` file was overwritten. mutato now runs these suites as a build server, where
  that setting doesn't accept changes. Snapshooter runs in strict mode too. Expect some survivors in
  such suites to become kills. (#1119)
- **Quicker finish for Verify suites.** Survivors are no longer read a second time when Verify is the
  suite's only snapshot library and no `.verified.*` file changed during the run. (#1119)
- **Lane counts allow for child processes (Linux).** The CPU used by tools a suite starts, such as
  `node` or `tsc`, now counts when mutato decides how many workers to run. (#1119, #1112)
- **Set MSBuild properties for mutato's builds.** Pass `-p:Name=Value` (`--msbuild-property`,
  repeatable) or set `msbuild-properties` in the config file; `null` there drops one of mutato's
  defaults or an inherited value. SourceLink and embedding untracked sources are now off by default
  in these builds; `-p:EnableSourceLink=true` turns SourceLink back on. (#1107)
- **No score where a run can't support one, in every output.** When every warm run got stuck in the
  suite's set-up, the Stryker JSON still showed 100% killed. It now lists those mutants as `Ignored`,
  and `results.json` and `status.json` carry a `noScore` reason. The HTML summary no longer says
  "every covered mutant was killed" for such a run, or for an interrupted one. (#1105)
- **F#: a mutated compile that fails stops the run.** It was recorded as "nothing to mutate" with exit
  code 0, and cached. The run now quotes the first compiler error and exits 1. (#1103)
- **A mutant's verdict no longer depends on how fast the second unmutated pass is.** A mutant reached
  both from a type initializer and on first touch could be left unverified in one run and scored in
  the next. It is now treated the same either way. (#1106)
- **Kills by tests that also fail on their own are decided again.** A test that calls a rate-limited
  service, say, fails now and then with no mutant active, and each such failure counted as a kill.
  mutato now recognises those failures, decides the mutants again on other tests, and leaves a kill it
  can't settle unconfirmed, out of the score. The summary names the tests and the
  `--exclude-test-class` flag that leaves them out. (#1124, #1118)
- **Snapshot suites on an old Verify no longer accept a mutant's output.** With `AutoVerify` on and a
  Verify that has no assert-only mode, a mismatch now fails the test. A run also lists any approved
  snapshots that changed while it was on. (#1124, #1117)
- **No false kills from threads with a small stack.** mutato's stack guard could end such a thread
  before it had run out of stack. (#1124, #1116)
- **`xunit.runner.visualstudio` 2.3 suites run.** That adapter needs a target framework in the run
  settings, which mutato now writes; before, the run failed to start. (#1124, #1110)
- **Array tables written `T[] x = { … }` count as data tables**, as `new T[] { … }` already did, so
  they get one mutant instead of a few for every entry. Bogus went from 949 survivors to 514.
  (#1123, #1109)
- **Tables filled by repeated calls take one row in the report.** More than eight calls in a row to the
  same method with fixed values only, such as a constructor full of `Map("URL", typeof(Uri))`, show
  their survivors as one row you can expand. Every mutant still runs and counts in the score. C# only.
  (#1125, #1115)
- **Fewer mutants lost to compile errors.** When a source generator copies a mutated method, only the
  copy's source file goes back to unmutated code, not every file of that partial type. (#1123, #1108)
- **Projects that use InlineIL.Fody build.** Members that call its API are left unmutated. When
  another tool that runs after the compiler rejects a mutated file, the message names the file and the
  `--exclude-files` value that leaves it out. (#1123, #1111)
- **F#: `+` on strings is no longer mutated to `-`** where the source shows the operands are strings,
  and `assert` is left alone, as `Debug.Assert` is. (#1122, #1114)
- **Clearer setup errors.** A crash while loading a native library now says which one is missing and
  what the test output has instead. A `ProjectReference` that differs from the real path only in case
  says so. `doctor` checks the packages of the target framework a run would build. Failure messages no
  longer carry terminal colour codes. (#1122, #1114)
- **`// Stryker disable NullCoalescing` covers `??` mutants**, and `Assignment` covers `??=`.
  `init --from-stryker` follows the same split. (#1104)

## 0.9.10 (2026-12)

```bash
dotnet tool update -g mutato
```

- **`--since auto` scopes pull request runs to their own changes.** It works out the comparison
  base automatically—working with shallow checkouts (`fetch-depth: 2`)—and prints the base commit
  it picked. (#1093)
- **`--since` runs label their score as partial, and excuse one miss on a diff.** Every output
  (console, HTML report, Stryker JSON, GitHub job summary, `status`, `survivors`, MCP) now marks
  diff-scoped scores as changed lines only (or reports when there is nothing to mutate). With a
  break threshold set, a `--since` run exits 2 only if the score would still fall below the break
  with one missed mutant counted as killed. (#1092)
- **Run history is shared across clones and CI checkouts.** History files are now named from the
  normalised `origin` remote rather than the clone's local path, so worktrees and CI runners that
  restore a cache reuse earlier runs. (#1094)
- **`--reuse` checks steady survivors test by test, and never reuses a kill.** Kills are always
  re-run (known killer first) so a stale kill can't raise the score. A steady survivor with
  unchanged covering tests is reused; when only some covering tests changed, it runs just those
  and widens to the full set if anything is inconclusive. (#1095)
- **Held kills the alone pass never read are left out of the score.** After five confirmed kills
  in a row, the remaining held kills were previously counted as Killed; they are now reported
  separately as unconfirmed kills, outside both Killed and Survived. (#1087, #1024)
- **Scoped runs re-check only the tests that reach their mutants.** In a run narrowed by
  `--since`, `--files` or `--filter`, the second unmutated pass now runs just those tests instead
  of the whole suite. (#1091)
- **xUnit v3 4.x runs tests in staged priority order and preserves clean kills on overstay.**
  Known killers and fastest covering tests run first so warm lanes stop early on the first failure,
  and a clean kill whose sibling test lingers past bail is re-decided cleanly instead of
  hard-killed. (#1101)
- **The second unmutated pass overlaps with the warm sweep.** Warm lanes start scoring while the
  unmutated idempotence recheck runs alongside, reconciling any late findings afterward. (#1100)
- **Faster single-pass builds, pre-build probes and cold-cache precompilation.** Compiler wrapping
  is scoped to selected target projects, existing restores are reused, passthrough response files
  skip Roslyn, and pre-build MSBuild probes are batched. Cold-cache `crossgen2` precompilation
  skips small suites and `--baseline-only`, excludes unused test-tooling assemblies, and tunes
  parallelism to CPU count. (#1097, #1099)
- **Faster warm sweeps and HTML reporting.** Fixed false `DriftDetector` recycles, hard-linked
  `.deps.json`-verified binaries in worker output copies, skipped redundant fresh re-reads when the
  first reading already ran fresh, started warm lanes directly at the fitting target, overlapped
  test-code fingerprinting with scoring, and parallelised HTML report rendering. (#1096, #1098)

## 0.9.9 (2026-12)

```bash
dotnet tool update -g mutato
```

- **MSTest and TUnit: class and assembly set-up is credited and budgeted properly.** These hosts run
  `[ClassInitialize]`/`[AssemblyInitialize]` and `[Before(Class)]`/`[Before(Assembly)]` inside the
  first test that needs them. Their code was credited to that one test, so a mutant in set-up came
  back Survived; it now counts for every test of the class (or the whole suite) and is killed. A
  slow set-up also ran on that test's clock and tripped the overstay watchdog, so passing mutants
  scored Killed; the time the set-up takes in the coverage pass is now added to the budgets of the
  tests that may carry it. NUnit and xUnit are unchanged. (#1069, #1066, #995)
- **C#: `x?.M();` is removed like `x.M();`.** Statement removal now reads a `?.` chain through to
  the call it ends in, with the same refusals and carve-outs (logging and `Dispose` stay). This
  adds default mutants where such statements are reached. (#1071, #1050)
- **New opt-in operator: `--null-handling`** (or `"operators": ["null-handling"]`). Mutates
  `a ?? b` to `a` and to `b`, `x?.M()` to `x.M()`, `x?[i]` to `x[i]` and `x ??= y` to `x = y`,
  skipping operands that nullable flow analysis proves non-null. C# only. About half of its
  covered mutants survive on the measured libraries, so it stays off by default. (#1070, #413)
- **Wildcard `ProjectReference`s are followed.** `*`, `**`, `?`, `;` lists and `Exclude` are
  expanded the way MSBuild does, so a target referenced by a glob is found. (#1076, #1072)
- **A target that rebuilds itself no longer stops the run.** When a later suite's build recompiles
  a target with the same framework and mutant catalog, earlier suites are given the latest build
  and the run says so, instead of refusing with "loads another build of ...". (#1076, #1073)
- **Mutants a disable comment took out are listed.** `results.json`, `mutato survivors`, MCP
  `list_survivors`/`run_status` and the GitHub job summary list them as `ignored` with the
  comment's reason, outside the score. (#1083, #1033)
- **Deadline-guard kills count as timeouts** in the progress line, the summary's
  `(N by timeout)`, the step summary and the trace (`guard_kills`). Counts only; verdicts are
  unchanged. (#1082, #1036)
- **The report warns when a suite's second unmutated pass doesn't finish.** The HTML report,
  `results.json`, `survivors` and MCP name the suites whose first-touch check didn't run, so an
  unmarked survivor there isn't read as a test gap. Thanks to @davidjbclark. (#1081, #698)
- **Every run prints the chosen host,** and `mutato setup` accepts `--plain`. Thanks to
  @davidjbclark. (#1077, #1038)

## 0.9.8 (2026-12)

```bash
dotnet tool update -g mutato
```

- **C#: code that only feeds a diagnostic gets no mutants.** Log calls, `Debug`/`Trace` writes and
  exception messages are now sinks: their pure arguments, and locals that only feed them, get no
  mutants, and removing such a call is not a mutant when everything it takes away is pure. An
  argument that calls code not known to be side-effect free keeps its mutants. Purity comes from a
  table of .NET methods and from an author's own `[Pure]` (`System.Diagnostics.Contracts` or
  `JetBrains.Annotations`); other user code is never assumed pure. Invariant calls
  (`Debug.Assert`, `ThrowIf*`) and `ignore-methods` calls still lose the whole call, impure
  arguments included, and now also take the locals that only feed them. On Brighter's core this
  removed 70 mutants, nearly all survivors, uncovered, or killed only by tests that assert a log
  line or message. A run that ends with no mutants counts them under a `diagnostic-only`
  exclusion reason. F# is unchanged. See ADR 0006. (#1061, #1067)
- **C#: calls to `[LoggerMessage]` methods are treated like `ILogger.LogX` calls,** whatever the
  method is named: static, extension and instance forms. (#1061)
- **xUnit v3 class and collection fixtures are credited to the tests that share them.** Code a
  fixture runs while it is built or disposed was recorded as outside any test, so its mutants ran
  cold in a whole-suite run. They now run warm against the fixture's tests, and a warm kill is
  kept. Assembly fixtures, and hosts other than the in-process xUnit v3 one, still record it as
  before. Thanks to @HandyS11. (#1063, #1059)
- **`--since` counts changed `.fs` files.** On an F# project where only `.fs` files changed, it
  printed "nothing to mutate" and exited 0. (#1065, #1062)
- **Each release tag now gets a GitHub Release** with its changelog entry and the merged pull
  requests. (#1064)

## 0.9.7 (2026-12)

```bash
dotnet tool update -g mutato
```

- **`--filter` names members, and a selector that names nothing stops the run.** `--filter` (and
  config `filter`, MCP `start_run`) now takes a member as well as a type or namespace: a bare name
  covers every overload, `Name(string, int)` or a documentation id (`M:Ns.T.Parse(System.String)`)
  picks one, and accessor, operator, constructor, indexer and generic-arity spellings work too.
  Matching ignores case. A `--filter` or `--files` entry that names no type, namespace, member or
  file now stops the run with exit 1 and a "did you mean" suggestion, instead of reporting "no
  mutants in scope" and exiting 0. An entry that names real code another scope then empties (such
  as `--since`) still exits 0 and says what matched. F# members are matched by name only. (#1055,
  #1056, #1057)
- **Line ranges on `--files`.** An entry may end in `:LINE` or `:START-END` (`--files
  "src/Parser.cs:400-420"`) to keep only the mutants whose span overlaps it. `survivors --files` and
  MCP `list_survivors` take ranges too. (#1056)
- **Survivors print a member you can paste back.** `results.json`, `survivors`, `mutant` and MCP
  `list_survivors`/`get_mutant` print `member` as a selector `--filter` accepts and, for C#,
  `signature` (the documentation id) to pick out one overload. (#1057)
- **A config can extend another.** `{ "extends": "config.json", "exclude-operators": [] }` inherits
  every key it doesn't set. A list or scalar replaces the parent's (`[]` clears an inherited list),
  `thresholds` merges key by key, and each file's relative paths resolve from its own folder.
  (#1042)
- **`.mutato/config.jsonc` is read as well as `config.json`,** so comments don't show as errors in
  GitHub's file view. A run with both refuses and asks you to keep one. (#1043)
- **CI credentials are kept out of test processes.** Besides `GITHUB_TOKEN`/`GH_TOKEN`, tests no
  longer inherit the job credentials GitHub Actions (the OIDC request pair), Azure Pipelines,
  GitLab, Bitbucket, CircleCI and Buildkite hand a job. Secrets a workflow sets itself still reach
  them, and the build still sees everything. (#1049)
- **A lone `--threshold-break` reads as a pass when met.** With no high threshold, a score at or
  above break shows green ("at/above break") in the console, job summary and HTML report, which now
  all grade by the run's thresholds (the HTML report used a fixed 80/60). A fork's pull request no
  longer tries to publish to the PR's Artifacts tab or shows the token tip, and a summary shows at
  most one tip. (#1045)
- **Calmer trust notes in the HTML report.** Only notes that put a verdict in doubt keep the red
  box ("Some verdicts here may be wrong"); the rest fold into a closed "N notes on this run". Each
  note is now a title, facts, its effect on the verdicts and an optional fix. (#1047)

## 0.9.6 (2026-12)

```bash
dotnet tool update -g mutato
```

- **Verdict reuse is now opt-in (`--reuse`, or `"reuse": true`).** A reused verdict is scored and
  gated on as if the run had observed it, but its key can't see a change to a helper or caller, a
  file a test reads, or a package version. By default, repeat runs now observe every verdict again
  and keep only the history shortcuts (the remembered unmutated pass, known killers first, a repeat
  kill read once). `--no-reuse` turns those off too and beats `--reuse`. (#1020)
- **Leave mutants out of the score with comments.** C# code can use Stryker.NET's
  `// Stryker disable [once] all|<mutator> [: reason]` / `restore` as Stryker 5.2 reads them, or
  mutato's own `// mutation disable [once] [<op>…] [: reason]` / `restore`. Covered mutants are never
  run or scored; the Stryker JSON reports them as `Ignored` with the reason, the HTML report shows an
  `ignored` badge, and the build summary counts them and warns about comments that did nothing. A
  Stryker `Boolean` covers the `if`/`while` conditions Stryker would negate; `Conditional` covers
  only ternary conditions. A new `"exclude-operators"` config key (C# only) makes no mutants of the
  operators it names, and `mutato init` imports Stryker's `ignore-mutations` into it. (#1001, #1028)
- **Results in GitHub Actions.** A run in Actions appends a job summary (score, counts, surviving
  mutants linked to their lines with the code before and after, score per target and per file),
  writes a `::warning` annotation on each line with surviving mutants (at most ten), and, given an
  `actions/github-script` step that exports the runtime token, uploads the HTML report as a
  browsable artifact linked from the summary. On a pull request with `pull-requests: write` and
  `GITHUB_TOKEN`, the report and summary also go to the PR's **Artifacts** tab. Opt out with
  `MUTATO_NO_GITHUB_SUMMARY`, `MUTATO_NO_GITHUB_ANNOTATIONS`, `MUTATO_NO_ARTIFACT_UPLOAD` or
  `MUTATO_NO_PR_ARTIFACTS`. Test processes no longer inherit `GITHUB_TOKEN` or `GH_TOKEN`. (#994,
  #1021, #1022)
- **Native MSTest host.** MSTest apps on Microsoft.Testing.Platform 2.x (2.3.1+) now run on an
  `mstest` host, so their `testconfig.json` and `.runsettings` apply in every pass, and a kill run
  stops at its first failure. Classic MSTest and `--host vstest` keep the in-process VSTest adapter.
  Thanks to Amaury Levé for the host. (#986, #1023)
- **Comparison mutants beyond plain numbers.** `<`/`<=`/`>`/`>=` boundary swaps are now offered on
  `DateTime`, `DateTimeOffset`, `TimeSpan`, enums, lifted (`int?`) operands and user-defined
  comparison operators, and a returned comparison over a lifted or user type keeps its negation
  mutant. New opt-in `--pattern-bounds` (`"pattern-bounds"`) shifts relational-pattern bounds
  (`is >= 1000` → `is > 1000`), refusing shifts that don't compile or that an earlier switch arm
  already covers. (#1018, #1019)
- **A bare-bool `if`/`else` is forced to `true` and `false` by default**, like the bare-bool ternary.
  An else-less bare-bool `if` gets its own opt-in, `--bare-if-conditions`, so Stryker's
  negate-condition sites can be taken without the rest of `--force-conditionals` (which still
  includes it). (#1026)
- **F#: fewer lost and wrong mutants.**
  - Statement removal no longer turns implicit yields in `seq { }` and other builders into
    statements, or a same-line `a; b` sequence into `unit`. Both made the instrumented code compute
    a different result with no mutant active. (#996, #742)
  - Large list and array literals whose mutants would make fsc's debug stack spills overflow a
    method (`InvalidProgramException`, or a stack overflow forcing a `lazy` table) have their
    mutants declined and logged. (#997)
  - Arithmetic and `>>`/`<<` swaps are offered only where the operand types allow them (strings,
    `TimeSpan`, dates, units of measure, types declaring only some operators, function
    compositions). `let!`/`use!` loops are screened from statement removal, shorthand `_.` lambdas
    swap whole, and four more uncompilable shapes from #998 are no longer collected. (#974, #975,
    #977, #998)
  - The instrument cache now notices `MUTATO_FSHARP_TYPES` and the other wrapper environment knobs,
    so switching them no longer reuses the previous run's instrumented build. (#998)
- **Race fixes in the worker and the injected runtime**, found by fuzzing with
  WoofWare.PawPrint: a deadline swap that could hang a guarded await, lose a timeout count or throw
  `ObjectDisposedException` in the target's code; a straggler of one mutant marking the next as
  reached; F# runtime cell setup that could fail every test; TUnit's running test published outside
  the driver's lock; and a timeout requeued after the lanes ended leaving its mutant unscored.
  Reports now say when a run that wasn't aborted leaves mutants unscored. (#976, #1002, #1003,
  #1004, #1005, #1006, #1007)

## 0.9.5 (2026-12)

```bash
dotnet tool uninstall -g dotnet-mutato
dotnet tool install -g mutato
```

- **The tool's package is now `mutato`, the same name as its command.** Install with `dotnet tool
  install -g mutato`, or run once with `dnx mutato`. Versions up to 0.9.4 were published as
  `dotnet-mutato`, which gets no further releases. The command, config and reports are unchanged.
  In a tool manifest, run `dotnet tool uninstall dotnet-mutato` then `dotnet tool install mutato`;
  `dotnet tool run mutato` and `dotnet mutato` keep working. (#970)
- **An F# compile that fails without naming a file and line no longer reads as clean.** When `fsc`
  crashed or failed with an unlocated error while checking mutants, `fsc-mutato` used to write the
  catalog and forward the mutated sources, breaking the real build. It now bails to the original
  sources, and the build summary explains the `unlocated compile failure`. (#968)
- **The missing-native-library hint recognises a `Bin/` build output on Windows and macOS.** A copy
  under a differently cased `Bin/` folder no longer gets the "rerun after a fresh clone" advice meant
  for a fetched `obj/` copy. (#969)

## 0.9.4 (2026-12)

```bash
dotnet tool update -g dotnet-mutato
```

- **Exclude files by glob, and skip generated F# files automatically.** New `--exclude-files` (and
  `"exclude-files"` in `.mutato/config.json`, `excludeFiles` in MCP `start_run`) keeps matching
  source files out of mutation without narrowing run scope or being overridden by `--files` or
  `--include-generated`. `mutato init` imports `!` exclusions from `stryker-config.json` into
  `exclude-files`. `fsc-mutato` now also detects generated-file headers (`//` and nested `(* *)`
  comments) and honours `--include-generated`. (#949)
- **`--target-framework` (`--tf`) selects a multi-targeted test project's framework too**, not only
  the project under mutation. When a multi-targeted suite doesn't target the requested framework (or
  several suites don't all share it), mutato falls back to its default framework and says why before
  building. (#931)
- **Build summaries and empty runs say what exclusions left out.** `[ExcludeFromCodeCoverage]` types
  and members, `ignore-methods` calls, and `exclude-files` matches are counted and printed in the
  build summary (`not mutated: …`), and a run left with no mutants stops before the baseline and
  names what excluded them instead of printing a bare "nothing to mutate". (#934)
- **Source generators see analyzer config options during instrumentation, and a mutant `csc` rejects
  costs only itself.** `csc-mutato` now passes `.editorconfig` and global analyzer config options
  (including per-file sections) to source generators in the backstop and in the mutated compile. If
  `csc` still rejects a mutant the backstop missed, mutato drops only the offending mutants and
  recompiles instead of bailing the whole target. (#952)
- **The injected runtime no longer adds entries to XML documentation files.** Both `csc-mutato` and
  `fsc-mutato` strip `///` comments from the injected runtime, fixing duplicate XML doc ID failures
  in targets built with `GenerateDocumentationFile` (such as `Microsoft.AspNetCore.OpenApi`
  build-time document generation). (#953)
- **`x is Kind.A` flips to `x is not Kind.A`**, not to a negated check of the constant's type
  (`is not Kind`). This removes false survivors on nullable and `object` operands and restores
  mutants on non-nullable enums and `const` values that previously failed to compile. (#954)
- **Constant string concatenations stay folded when no mutant is active.** String mutants on
  expressions like `"a" + "b"` now wrap the whole concatenation so each arm folds to a compile-time
  constant (`ldstr`), preventing baseline failures in zero-allocation tests. (#939)
- **`--exclude-test-class` matches TUnit classes with constructor data, and nested TUnit classes
  filter cleanly.** Classes reported with constructor arguments (such as
  `SlowTests(SharedFixture)`) now match `--exclude-test-class SlowTests` without a warning (and the
  suffixed spelling from 0.9.3's hint still works). Nested TUnit classes are spelled `Outer+Inner`
  in tree filters, fixing both name collisions between nested classes and cold runs that skipped
  them. (#935, #941)
- **F# screens five uncompilable mutant shapes up front** instead of emitting and dropping them as
  compile-error losses: date/time subtraction (`DateTime`, `DateTimeOffset`, `TimeOnly`), `>> Some`
  and `>> not` (and similar) composition swaps, and `query { }` operators and `join … on` relations.
  (#948)
- **Ctrl-C / `SIGINT` stops builds, precompiling and the coverage pass promptly**, killing child
  processes and exiting 130 instead of waiting for the pass to finish. Mutato also re-enables
  `SIGINT` handling when launched from a shell or tool that left `SIGINT` ignored, fixing
  unresponsive detached cancels. (#942)
- **Test names and messages with lone UTF-16 surrogates no longer crash the worker.** Display names
  such as TUnit `[Arguments("\uD800")]` are escaped where they enter the worker, every worker writer
  uses a non-throwing UTF-8 encoding, test UIDs hash lone surrogates without collisions, and fatal
  worker errors write directly to standard error so they aren't swallowed by a framework's capture
  buffer. (#932)
- **A red baseline on a precompiled suite names ReadyToRun precompiling as a possible cause** and
  lists `--no-precompile` among the next steps, helping catch cases where crossgen2 keeps a boxing
  allocation the JIT folds away. (#933)
- **Detached runs on macOS finish with their final status and exit code.** Reaping the run's process
  group no longer matches macOS's `pid 0` (`kernel_task`), which previously caused the supervisor to
  signal its own group before writing `status.json`. (#930)

The first run after this update reuses no verdicts from earlier runs.

## 0.9.3 (2026-12)

```bash
dotnet tool update -g dotnet-mutato
```

- **Instrumenting is several times faster.** csc-mutato rewrites files in parallel and checks most
  mutant shapes without cloning the compilation: on Scriban (8,124 mutants) the rewrite takes
  1.8 s instead of 15.4 s, for the same mutants. (#921)
- **Slow test classes that reach no mutant are named after the coverage pass**, with the
  `--exclude-test-class` line that leaves them out. They don't show in the warm-time note, yet the
  coverage pass and every cold full-suite run wait for them: on Scriban, following the note took
  the run from 141 s to 87 s. (#924)
- **First-touch survivors stop getting fresh reads in a file that yields no kills from them** (8
  misses and no kill, or 24 in a row since the last one). Those survivors stay unverified, as with
  `MUTATO_FIRST_TOUCH_READ=0`, and one killed in the last run is always read. On Scriban this cut
  first-touch worker time by 28–43%. (#922)
- **NUnit runs cost less per mutant**: mutato drives NUnit's runner directly, on the worker's own
  thread, without building and parsing XML for each run, and a clean kill's replay runs inside the
  same worker instead of a new one. Unknown NUnit versions fall back to the old path. (#923)
- **Less waiting before the build starts**: the MSBuild property reads run in parallel and a
  single-framework target needs one of them, not two (Fences: 3.0 s → 1.4 s). (#925)

Verdicts from 0.9.2 runs are still reused.

## 0.9.2 (2026-12)

```bash
dotnet tool update -g dotnet-mutato
```

- **A red baseline says what you can do about it.** The run still stops on any failing test, in
  any test project, but now names the failing tests (`Class.Method`) and ends with your choices:
  fix them, leave their class out with `--exclude-test-class` (named exactly when every failure
  is in one class), or, in a run of several test projects, name the ones to run with
  `--test-project`. Each target's "instrumentation kept …" warning is also printed once, not once
  per test project that builds it. (#856)
- **`mutato doctor` checks a repo before you set it up.** It reads each test project's packages
  and test code and reports what makes mutation testing slow or noisy: the test framework and its
  version (and the host mutato runs it on), Verify before 33.9.0 (the first with an assert-only
  mode), browser and container libraries,
  `Thread.Sleep` and `Task.Delay`, spin waits, disk and process use, and test categories mutato
  can't select by. `--run` also runs each suite once, unmutated, and reports slow tests (with an
  `exclude-test-classes` line to paste), a suite that mostly waits, and tests that fail a second
  run in the same process. The new [Before getting started](https://mutato.dev/docs/before-getting-started/)
  page explains each finding.
- **Your tests run in their own process.** Each test worker is now your test project's own app
  (`dotnet exec tests.dll`) with mutato's small worker loaded as a .NET startup hook, instead of
  mutato's process with your tests loaded into it. Your tests get the runtime, dependencies,
  settings and folder that `dotnet test` gives them, and none of mutato's own dependencies (Roslyn,
  FSharp.Core, its test-framework packages) is in the process. This fixes, among others: a `net8.0`
  suite running on .NET 10, suites whose own Roslyn or FSharp.Core clashed with mutato's (#565,
  #340), and source-generator tests that saw mutato's assembly list (#766). Tests that target a
  runtime older than .NET 8 (`net6.0`, `netcoreapp3.1`) start on the newest .NET installed, as
  before. (ADR 0003)
- **xUnit v3 3.x suites run on the suite's own xUnit**, like 4.x ones, so a 3.x release newer than
  mutato's is no longer read through an older copy. (#729)
- **A multi-targeted project is no longer capped at .NET 10**: a `net10.0;net11.0` library tested
  by `net11.0` tests is mutation-tested as its `net11.0` build. (#809)
- **A bare `// <auto-generated/>` header no longer hides hand-written source.** Libraries that ship
  their code as a source package (ImTools, DryIoc, FastExpressionCompiler) mark it so consumers'
  analyzers skip it; mutato skipped it too and found nothing to mutate. The header now marks a file
  generated only when the leading comments beside it also say "generat…" or "do not edit/modify"
  ("This code was generated by a tool", "Generated by …", "Do not edit"). A build left with no mutants stops before the baseline and says
  why, and a skip that takes most of a project's source is a warning naming `--include-generated`.
  (#822)
- **Generator output checked into a repo is skipped like other generated code.** A file named
  `*.gen.cs`, or whose header says "This code was generated by …" or "This file is automatically
  generated" with no `<auto-generated>` tag, is now generated, as is Roslyn's older
  `<autogenerated>` tag. AsmArm64 checks in 36 such files, 89% of its mutants. `--include-generated`
  still mutates them. (#827)
- **A static table of constant expressions collapses into one mutant**, like a table of literals:
  entries such as `Kind.Read | Kind.Write` or `1 << 4` no longer each get a cold `.cctor` mutant.
  `--data-detail` brings them back. (#827)
- **A table of tuples collapses into one mutant**, like the same table written as `new Entry(...)`,
  and so does a keyed table whose values are constant collections (`["flex"] = [Id.Grow, Id.Shrink]`).
  Starling's HTML entity table went from 2,231 cold mutants to one. `--data-detail` brings them back.
  (#804)
- **`--files` repeats**, as `--test-class` does: `--files A.cs --files B.cs` is `--files A.cs,B.cs`
  (it used to stop with "expects a single argument"). So does `mutato survivors --files`. (#857)
- **A build that fails on a command it runs shows that command's own error**, not only MSBuild's
  "exited with code 1": GitVersion's "Please ensure that the repository is an unshallow clone" on a
  shallow CI clone, for one. (#857)
- **A hard-killed mutant says why**: the worker crashed (with its signal or exit code), went silent,
  or overran its budget, instead of naming all three. (#857)
- **The Stryker JSON names each mutant's target** in a run with several (a `target` field), and a
  source file linked into several targets says which target each of its rows is in. (#857)
- **`--timeout` below 2 seconds is refused up front** (or `"timeout"` in the config): `--timeout 1`
  passed the baseline and then stopped the run with an exception, as no mutant's budget goes below
  1.5 s. (#857)
- The hint for a build step that reads another project's `bin/<Configuration>/` output now says that
  the plain build it suggests is unmutated: a test that runs that copy runs none of its mutants.
  (#857)
- **A hard kill beside other lanes is read again alone before it counts.** Tests that call their
  own database or container (Testcontainers) slow each other down when several lanes run them at
  once, past the time a warm run allows them, and mutato scored those runs Killed: 26 of 43 on
  memorizer, 11 of them falsely. Such a hard kill, or one that ended before any of the mutant's
  tests started, is now held unscored and re-run on one lane once everything else is done, and
  that run decides it. The summary's `trust` line says how many were held and what came of them.
  A suite of real hangs stops paying once 5 in a row are killed again alone, whether by a hang, a
  failing test or a crash. (#858, #854)
- **A timeout beside other lanes is read again alone too.** Another lane's mutant can make one:
  it can keep a machine-wide lock a test waits on (a `Global\` named mutex), or spin the cores
  every lane shares. The re-score a timeout already got ran beside the same neighbours, so it
  timed out again and the kill stood. Now a timeout whose second reading times out again beside
  other lanes, or a kill a deadline guard ended there, waits for the alone pass like a hard kill
  (not a timeout before any of the mutant's own tests started, which keeps its kill). Mutato also watches each lane: a timeout or hard kill while another
  lane's mutant spun (its worker kept far more cores busy than the suite does by itself, and the
  mutant's own code ran more than 100,000 times a second, for a second) is held whatever the
  worker's exit code, and always read alone. `trust` says how many were re-read and how many
  flipped to survived. (#854)
- **Each test process runs in a copy of the tests' output folder**, so a suite that writes into
  its own folder can't fail another process's tests with a file it left behind or wrote at the same
  time. On MailMerge, 20 of 82 cold kills were false for that reason. A copy is a clone on APFS,
  btrfs and xfs, and costs nothing; the setup notes say when the suite writes into its folder.
  (#880)
- **Set-up time doesn't count against a warm run's budget.** A class fixture that starts a
  database container no longer gets every warm run hard-killed before a test starts, and a sweep
  in which no warm run gets past set-up gives no score and says why. (#820)
- **Old NUnit adapters (3.9 to 3.14) credit coverage to the right test**, and a survivor whose
  mutant ran in none of its covering tests in a fresh worker is decided by a cold full-suite run
  instead of standing as Survived. (#855)
- **A mutant hit while a type is initialized is routed warm first**: a `static readonly` field
  built under whichever test read it first no longer credits only that test. (#825)
- **Calls to `Dispose()`, `Dispose(bool)` and `DisposeAsync()` get no mutants**, like
  `Debug.Assert`: a suite rarely sees a resource released, so these survivors only penalised code
  that follows the dispose pattern.
- **Verify 33.9+ runs assert-only and fail-fast** in every suite process: a kill writes no
  `.received.` file beside your sources, and `AutoVerify` can no longer accept a mutant's output
  as the new snapshot. Older Verify works as before. (#818)
- **Discovery picks better defaults.** With no flags, several suites build for the framework they
  share; a found suite that can't run (one that targets only .NET Framework) is left out before
  anything builds; projects under `samples/`, `fixtures/`, `docs/` and similar folders, `*.Testing`
  helpers, and projects outside a solution that lists tests are harnesses, not targets; a suite
  that takes its target as a package ranks last, and one that references no project is never a
  default; an assertion package alone (`xunit.assert`, `TUnit.Assertions`) is no test framework;
  and ties go to the target the rest of the repo builds on most. (#823, #824, #852)
- **A green baseline that reached no mutant stops the run** instead of scoring 0% with exit 0
  (scoped runs still score it as NoCoverage), and Fixie, whose adapter runs the tests out of
  process, is refused by name before the build. (#821)
- **A red baseline says more about why:** the native library a test couldn't load and where a copy
  is (#850); a path under `bin/<Config>/` the tests read that mutato built into
  `bin/mutato-<Config>/`, and what most of the failures share (#828); and a test that inspected the
  instrumented assembly and found mutato's code in it (#826). The injected runtime also no longer
  uses reflection, which a reflection-free assembly scan flagged.
- **A suite with several VSTest adapters runs each test on its own adapter**: an NUnit suite that
  also referenced MSTest.TestAdapter 1.1 crashed. (#851)
- **NUnit before 3.14 can write to stderr** without its messages echoing back into the capture
  and growing with each round. (#819)
- **Five C# shapes that produced instrumented code that didn't compile** (a swapped `|`/`&` on a
  type that defines only one, `&local` as the only write, `.Result` in an interpolation hole,
  interpolation alignments, `is` against a name that is also a method) no longer lose their
  mutants or revert the file. (#849)
- **F#: a long `||` chain no longer runs fsc-mutato out of memory**, and a wrapper that fails says
  why instead of compiling the original sources silently. (#853)
- Updated Roslyn to 5.12.0 and FSharp.Compiler.Service to 43.13.404.

The first run after this update reuses no verdicts from earlier runs.

## 0.9.1 (2026-12)

```bash
dotnet tool update -g dotnet-mutato
```

- **.NET 11 test projects run.** Test workers now start on the tests' own runtime when it is newer
  than mutato's (.NET 10), so a suite that targets `net11.0` no longer fails with `worker failed to
  start`. Workers also take the tests' runtimeconfig properties (InvariantGlobalization, GC
  settings, TieredPGO and your own `RuntimeHostConfigurationOption`s), as `dotnet test` would. A
  suite that relied on them, such as one built for invariant globalization, no longer has a red
  baseline under mutato. (#803)
- **No more temp-file litter.** Each run keeps its temp files in one directory and deletes it on
  every way out, including a failed build, Ctrl-C, and the next run after a killed one. Before,
  coverage files were left behind on every run, and MSTest under the VSTest host left a
  `Deploy_*` directory per killed mutant. (#806)
- **Shell completions:** `mutato completions script <shell>` writes a tab-completion script for
  bash, zsh, PowerShell, fish or Nushell. See
  [Shell completions](https://mutato.dev/docs/getting-started/#shell-completions).
- Updated System.CommandLine to 3.0.0 and the terminal UI packages.

A multi-targeted test project is still run on its newest framework no newer than .NET 10, so a
`net10.0;net11.0` suite is mutation-tested on `net10.0` only.

Run history from 0.9.0 is not reused: verdicts may differ on suites that set runtime properties,
so the first 0.9.1 run re-scores every mutant.

## 0.9.0 (2026-12)

The first release on nuget.org.

```bash
dotnet tool install -g dotnet-mutato
```

What's in it:

- **C# mutation testing**, with type-aware operators run against Roslyn's semantic model, so every
  mutant compiles. A `csc` wrapper (`csc-mutato`) builds one instrumented assembly that carries
  every mutant, instead of one compile per mutant.
- **F# mutation testing**, an early version, through the `fsc-mutato` wrapper.
- **Warm in-process test hosts** for xUnit v3, TUnit, NUnit 3.14+, MSTest and Microsoft Testing
  Platform suites, with VSTest as the fallback for xUnit v2 and older NUnit. A coverage pass maps
  tests to mutants, and each mutant reruns only the tests that cover it.
- **`mutato init`** picks the target and test projects and writes `.mutato/config.json`. It can
  import an existing `stryker-config.json`.
- **Reports**: a self-contained HTML report with each survivor shown as a source diff, and JSON in
  the Stryker schema (`--json`).
- **`--since <ref>`** mutates only code changed since a git ref, for pull request gates.
- **Run history**: verdicts and killing tests are kept in the user cache, so a repeat run tries
  each mutant's last killer first, and verdicts that flip without a code change are flagged.
- **Trust checks**: a second unmutated pass (recheck), `--audit-percent` sampling, and isolation
  checks report when a suite's shared state makes warm verdicts unreliable.
- **`mutato --gui`** (early): a native window beside the terminal that shows the run as it goes,
  with its phases, a map of every mutant by source file, and each file's source with its mutants
  marked. Each RID's tool package carries its own window; so far it has been checked on macOS
  arm64 only.
- **Agents**: a built-in MCP server (`mutato mcp`) and detached runs
  (`mutato run --detach`, `status`, `survivors`, `mutant`, `recheck`, `cancel`).
- **`Mutato.Testing`**: optional hooks (`MutationTesting.CancellationToken`,
  `DeclareOperationSize`, `MutationTimeGuard.Wrap`) that turn hanging mutants into fast kills.

Known limits: the tool needs the .NET 10 SDK; test projects that target only .NET Framework are
not supported; Windows packages ship but are not yet covered by CI.
