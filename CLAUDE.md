## Agent skills

### Issue tracker

Issues and PRDs are tracked in the repo's GitHub Issues (`StuDevLabs/mutato`) via the `gh` CLI. See `docs/agents/issue-tracker.md`.

### Mutation operators

Before adding, gating, measuring or shipping a C# mutation operator, read `docs/agents/adding-an-operator.md`.

### C# formatting

Curb formats C#, F# (through Fantomas) and project/solution XML from `.editorconfig`; a Stop hook runs `scripts/format-changed.sh` on your changed files at the end of each turn, and CI gates on `dotnet curb check .`. Don't hand-format or reflow code to fit a style, and don't fight the hook's rewrites.

### Triage labels

The five canonical triage roles map 1:1 to their default label strings. See `docs/agents/triage-labels.md`.

### Sharing mutation reports

Run mutato, then publish the HTML report to a Tailscale URL Stu can open from any device:
`scripts/publish-report.sh`. See `docs/agents/sharing-reports.md`.

### Stryker comparison trials

Before trialling mutato against Stryker on an OSS repo, read `docs/agents/stryker-trial.md`.

### Domain docs

Single-context: `CONTEXT.md` + `docs/adr/` at the repo root. See `docs/agents/domain.md`.
