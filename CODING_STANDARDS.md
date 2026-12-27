# Coding standards

Read at review time. Formatting is Curb's job (hooks + the `format` workflow) and isn't
reviewed here; `.editorconfig` and the analyzers own everything mechanical. These are the
judgement calls a reviewer should hold a diff to.

## Mutation operators

- **Every mutant compiles.** A new operator or a widened one passes `HostileShapesTests` with its
  flag on, and each shape it refuses has a refusal test (`docs/agents/adding-an-operator.md` §2).
  A review finding of a mutant that fails to compile is fixed **and** added as a row to
  `HostileShapesTests`, so the shape is checked for every operator from then on.
- **C# and F# stay in step.** A change to a C# table, the carve-out registry, a gated
  operator or a runtime cell changes the F# mirror too, or lists the difference in
  `KnownDifferences` in `tests/FscRewriter.Tests/ParityTests.cs`, which fails on any
  difference not listed there.
- **Declarative code gets no mutants** ([ADR 0001](docs/adr/0001-declarative-code-gets-no-mutants.md)).
  A new carve-out of that kind goes in the registry, not in a private skip list in one operator.
- **Evidence comes from a committed build.** Measurement output names the commit it ran and
  pins each target's SHA (`experiments/E<ticket>_<Name>/`).

## Scripts and harnesses

- **A failed step fails the run.** Drivers, A/B loops and ground-truth harnesses carry on past
  a failing target if they must, but exit non-zero and name it; `|| true` and `|| echo` that
  turn a failure into a success are defects.
- **Scratch goes on disk.** Scripts and tests write under a caller-given dir, `TMPDIR`, or
  `~/.cache`, and delete what they create (a `finally` or `IDisposable` in tests). Nothing
  hard-codes `/tmp`, a 14 GB RAM tmpfs shared by every session on the dev box.

## Tests

- A regression test is named after the bug it pins (`Shared_bin_folder_is_copied_per_process`), not its
  issue number.
- A regression lands in the **cheapest** suite that can hold it: a `Rewriter.Tests` snippet
  before an `Engine.Tests` fixture.
- **A rule of the sweep gets a scenario** (`tests/Cli.Tests/Scenarios`) before a fixture: say what each simulated test
  does in which situation, then assert the text the sweep tells of it, a line per run and how each mutant ended. The
  name states the rule (`A_mutant_that_breaks_its_own_worker_is_killed_and_the_next_mutant_gets_another`). A rule
  that is a plain function in `Verdicts` gets its table of cases there too. Write a fixture only for what a
  framework, a process or the compiler does.
- A test that pins line numbers or counts says in a comment what moves them.
- A test of a wait, timeout or timer drives a `FakeTimeProvider` (`SteppedClock` in `Cli.Tests`) instead of
  pausing; real time appears only as a `WaitAsync` hang guard.

## Pull requests

- One `Closes #<n>` line per issue the PR resolves. A number in the title closes nothing.
- User-visible behaviour changes update `web/src/content/docs/` and, when its summary no
  longer holds, the README.

## Design

- **New code lands in the module that owns it** (`ARCHITECTURE.md`). If no module owns it, or the only place it fits
  is `Orchestrator`, restructure first, in its own PR, then fix.
- **Time comes from a `TimeProvider`** in `Mutato.Cli` and `Mutato.Agent`: take it as a `time` parameter, and leave
  `TimeProvider.System` to the composition roots. `src/BannedSymbols.txt` fails the build on the raw clocks, sleeps
  and timers; a `#pragma warning disable RS0030` says why the real clock is right there.

## Comments

The code says what. A comment says why the code is the way it is **now**, in a sentence or two.

- If a comment explains what a block does, rename or extract the block instead.
- Code and tests carry no issue, PR or experiment numbers (`#123`, `E56`), dates, benchmark figures, or the names
  of repos a trial ran on. Those go in the commit message, the issue, or `docs/`.
- No history: not "used to", "before the fix", "after the A/B". Git has it.
- A design note longer than a few lines goes in `CONTEXT.md`, an ADR, or `ARCHITECTURE.md`.
- A review finding is answered in the code or in the review thread, not by adding a comment that defends the code.
