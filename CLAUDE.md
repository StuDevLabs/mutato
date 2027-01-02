## Agent skills

### Issue tracker

Issues and PRDs are tracked in the repo's GitHub Issues (`StuDevLabs/mutato`) via the `gh` CLI. See `docs/agents/issue-tracker.md`.

### Mutation operators

Before adding, gating, measuring or shipping a C# mutation operator, read `docs/agents/adding-an-operator.md`.

### Tests

Five TUnit suites: `dotnet test --project tests/<Suite>` (or `dotnet run --project tests/<Suite>`). `Rewriter.Tests`, `Agent.Tests` and `Cli.Tests` take seconds to a minute; run `FscRewriter.Tests` (~1.5 min on 16 cores, ~2.5 on 4; peaks ~8G of fsc processes) and `Engine.Tests` (~8 min) through `job run` (`~/.claude/docs/long-jobs.md`), and tee their output to a file so a missed summary line never costs a rerun. The `--gui` window has its own SDK and suite, run from `gui/` (`gui/README.md`).

### Where code goes, and comments

Before adding code to `src/Mutato.Cli`, find the module that owns it in `ARCHITECTURE.md`. Before writing a code comment, read `CODING_STANDARDS.md` § Comments: no issue numbers or history in `src/`.

### C# formatting

Curb formats C#, F# (through Fantomas) and project/solution XML from `.editorconfig`. Hooks run it for you: before every `git commit` on the staged files (`scripts/format-before-commit.sh`), and at the end of each turn on everything changed (`scripts/format-changed.sh`); CI gates on `dotnet curb check .`. Don't hand-format or reflow code to fit a style, and don't fight the hooks' rewrites. To bump Curb or Fantomas, follow `docs/agents/updating-curb.md`.

### Delegating to parallel agents

Before writing a brief for a child agent, or when you are one of several agents running in parallel on this box, read `docs/agents/delegating.md`.

### Triage labels

The five canonical triage roles map 1:1 to their default label strings. See `docs/agents/triage-labels.md`.

### Sharing mutation reports

Run mutato, then publish the HTML report to a Tailscale URL Stu can open from any device:
`scripts/publish-report.sh`. See `docs/agents/sharing-reports.md`.

### Stryker comparison trials

Before trialling mutato against Stryker on an OSS repo, read `docs/agents/stryker-trial.md`.

### Domain docs

Single-context: `CONTEXT.md` + `docs/adr/` at the repo root. See `docs/agents/domain.md`.
