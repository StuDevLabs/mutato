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

## Complexity

- **The ratchet only turns down.** `scripts/complexity-gate.sh` (the `quality` workflow) fails a
  change that adds a method over cyclomatic complexity 25 (CA1502), a member under
  maintainability index 10 (CA1505), a coupling hotspot (CA1506) or a `src/` file over 1,000
  lines, or that makes a baselined one worse. Split the code instead of raising
  `build/complexity-baseline.txt`; when a change improves an entry, run `--update` and commit
  the smaller baseline.

## Tests

- A regression lands in the **cheapest** suite that can hold it: a `Rewriter.Tests` snippet
  before an `Engine.Tests` fixture.
- A test that pins line numbers or counts says in a comment what moves them.

## Pull requests

- One `Closes #<n>` line per issue the PR resolves. A number in the title closes nothing.
- User-visible behaviour changes update `web/src/content/docs/` and, when its summary no
  longer holds, the README.
- Comments explain **why**; the code says what.
