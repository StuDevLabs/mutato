---
title: Running in CI
description: Mutation-test pull requests in GitHub Actions, with the reports on the pull request's Artifacts tab and the score in the job summary.
---

Mutato needs nothing set to run in CI. In GitHub Actions it notices where it
is and puts its results where a reviewer looks, as far as the workflow lets it:

| What you get | What the workflow needs |
| --- | --- |
| The score and the survivors in the **job summary** | Nothing |
| The HTML report as an **artifact of the run**, linked from the summary | One `actions/github-script` step |
| The report and the summary on the **pull request's Artifacts tab** | `pull-requests: write` and the workflow's token in mutato's step |

Each one works without the others: a run skips what its workflow doesn't
allow, and its summary says how to add the token or the step it is missing.

:::note[Pull request artifacts are in public preview]
Mutato publishes to the pull request's **Artifacts** tab without anyone turning
anything on. While the tab is in preview, each person who wants to see it turns
on **Pull Request Artifacts** under **Feature preview** in their GitHub profile
menu. Everyone else still has the job summary and the run's copy of the report,
which is why the workflow below keeps both.
:::

## GitHub Actions

This workflow mutation-tests the code each pull request changes and turns on
all three:

```yaml
name: Mutation tests

on:
  pull_request:

permissions:
  contents: read
  pull-requests: write # the reports on the pull request's Artifacts tab

jobs:
  mutato:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v7
        with:
          fetch-depth: 0 # --since needs the base branch's history

      - uses: actions/setup-dotnet@v6
        with:
          dotnet-version: 10.0.x

      - run: dotnet tool restore

      # The report as an artifact of the run.
      - name: Enable automated report artifact upload
        uses: actions/github-script@v9
        with:
          script: |
            core.exportVariable('ACTIONS_RUNTIME_TOKEN', process.env.ACTIONS_RUNTIME_TOKEN);
            core.exportVariable('ACTIONS_RESULTS_URL', process.env.ACTIONS_RESULTS_URL);

      - name: Mutation test
        run: dotnet tool run mutato --since origin/${{ github.base_ref }} --plain
        env:
          GITHUB_TOKEN: ${{ github.token }} # the reports on the pull request
```

It runs the mutato version pinned in the repo's tool manifest (see
[Getting started](/docs/getting-started/#install)). `--since` limits the run to
the lines the pull request changes; drop it to test everything. `--plain` keeps
the log readable.

### The reports on the pull request

On a pull request, with the workflow's token in its step, mutato publishes two
[pull request artifacts](https://docs.github.com/en/pull-requests/reference/pull-request-artifacts)
to the pull request's **Artifacts** tab:

- **_target_ mutation report**: the HTML report, rendered in the tab.
- **_target_ mutation summary**: the score, the counts and the surviving
  mutants, each linked to its line, as Markdown. It is the job summary's
  section, linking the report. Reviewers read it on the tab; agents read it
  through GitHub's API, its MCP server or `gh pr-artifact`, and can write the
  tests that would kill the survivors.

_target_ is the name of the project mutato tested, so the legs of a matrix that
test different projects keep their own. Legs that test the same project replace
each other's.

Both are published for the pull request's head commit, not the merge commit the
job checks out. A push after the run hides them until the next run publishes
new versions; each artifact keeps its earlier versions in its history.

The run needs two things from the workflow:

- `pull-requests: write` in its `permissions`;
- the workflow's token as `GITHUB_TOKEN` (or `GH_TOKEN`) in the `env` of
  mutato's step.

Set the token on mutato's step rather than the whole job, so other steps don't
see it. Mutato doesn't pass it on to the test processes it starts; the build
sees it, as it sees every variable of the step.

When the job is on a pull request but the step has no token, the summary says
how to add it. GitHub gives a workflow run for a pull request from a fork a
token that can't write to it: the publish is refused, mutato says so in its
output, and the summary links the report uploaded to the run instead, if there
is one. GitHub Enterprise Server has no pull request artifacts. Set
`MUTATO_NO_PR_ARTIFACTS=1` to keep the token in the step but not publish.

### The job summary

When `GITHUB_ACTIONS` is `true`, a run appends a section to the job summary,
the page a workflow run opens on. It has:

- the score, graded the way the terminal grades it, and the exit code when it is
  below `thresholds.break`;
- how many mutants were killed, survived and had no covering test, and how long
  the run took;
- the surviving mutants, each linked to its line in the commit the job checked
  out, with the code before and after the change;
- a score for each file, lowest first, and for each target in a run with
  several.

Its heading links the HTML report: **View report** opens the run's copy, which
anyone who can read the repository can open, and **On the pull request** opens
the one on the Artifacts tab. A run with only one of them links that one.

GitHub allows 1 MiB of summary per step. A section that would go past it leaves
out the file scores, then lists fewer survivors, then keeps only the score and
the counts. The HTML report always has everything.

Set `MUTATO_NO_GITHUB_SUMMARY=1` to leave the summary alone.

### Survivors on their lines

A run in GitHub Actions also annotates each line that has surviving mutants,
with the changes no test noticed. A pull request's **Files changed** tab shows
the annotation beside the line, and the run's page lists them all. With
`--since`, every survivor is on a line the pull request changed.

GitHub shows ten warnings a step, so a run with survivors on more lines
annotates the first ten, by file and line, and adds a notice that the rest are
in the job summary and the HTML report.

Set `MUTATO_NO_GITHUB_ANNOTATIONS=1` to leave the lines alone.

### The report as an artifact

The run's copy of the report opens for anyone who can read the repository,
whether or not they have turned on the Artifacts tab's preview, and it is the
only copy a run that isn't on a pull request has, such as a push to `main`.

GitHub doesn't give a `run:` step the token a process needs to upload an
artifact; only JavaScript and container actions get it. This step, before
mutato's, hands it on to the steps after it:

```yaml
      - name: Enable automated report artifact upload
        uses: actions/github-script@v9
        with:
          script: |
            core.exportVariable('ACTIONS_RUNTIME_TOKEN', process.env.ACTIONS_RUNTIME_TOKEN);
            core.exportVariable('ACTIONS_RESULTS_URL', process.env.ACTIONS_RESULTS_URL);
```

With it, mutato uploads its HTML report as an artifact of the run and links it
from the summary's heading. The artifact is the HTML file itself, not a zip, so
the link opens the report in the browser. It is the step TUnit's docs give for
its own report, so a workflow that already has it for TUnit needs nothing more.

Without that step, the summary says how to add it. To keep the step but not upload, set `MUTATO_NO_ARTIFACT_UPLOAD=1`.
Or upload the report yourself:

```yaml
      - name: Mutation test
        run: dotnet tool run mutato --since origin/${{ github.base_ref }} --plain

      - uses: actions/upload-artifact@v7
        if: always()
        with:
          path: .mutato/reports/mutation-report.html
          archive: false
```

The token lets a step upload artifacts to this run and read and write the
Actions cache, and it expires when the job ends. Every step after the `github-script` step can read
it, including your build, so put that step right before mutato's. Mutato doesn't
pass it on to the test processes it starts.

On GitHub Enterprise Server, which has no API for unzipped artifacts, the upload
fails, mutato says so in its output, and the summary is written without the
link.

### The Stryker dashboard

Mutato's JSON report is the schema the
[Stryker dashboard](https://dashboard.stryker-mutator.io) reads, and
`--dashboard` (`"dashboard": true` in the config) publishes it there at the end
of the run, as Stryker's `dashboard` reporter does. The project's API key goes
in `STRYKER_DASHBOARD_API_KEY`, set from a secret on mutato's step:

```yaml
      - name: Mutation test
        run: dotnet tool run mutato --dashboard --plain
        env:
          STRYKER_DASHBOARD_API_KEY: ${{ secrets.STRYKER_DASHBOARD_API_KEY }}
```

The summary's heading then links the report on the dashboard, and the log
prints its address. The key is never printed, and mutato doesn't pass it on to
the test processes it starts.

Where the report goes:

| Key | Flag | Default |
| --- | --- | --- |
| `dashboard-url` | `--dashboard-url` | `https://dashboard.stryker-mutator.io`; set it for a self-hosted dashboard. |
| `dashboard-project` | `--dashboard-project` | In GitHub Actions, `github.com/` and the repository (`github.com/App-vNext/Polly`). |
| `dashboard-version` | `--dashboard-version` | In GitHub Actions, the branch or tag the job runs for, or `PR-<number>` on a pull request. |
| `dashboard-module` | `--dashboard-module` | The target's name (`Polly.Core`). A run with several targets publishes one report for the whole project, with no module, unless one is named. |

The report's files are named by their path below the target's folder, as
Stryker names them, rather than by their absolute path on the runner.

Publishing is best effort. A run with no key (a pull request from a fork gets
no secrets), with no project or version to publish under (outside GitHub
Actions, set both), or whose upload fails or times out says why in its output
and exits as it would have. An aborted run publishes nothing, since its partial
report would stand as the version's result.

Coming from Stryker.NET: its `dashboard-url` key is the same; its
`project-info` `name`, `version` and `module` are the `dashboard-project`,
`dashboard-version` and `dashboard-module` keys (mutato's own `--version` prints
its version); and its `--dashboard-api-key` flag has no counterpart, since a
flag's value lands in logs. Stryker.NET takes no defaults from the CI: the
ones above are Stryker's JavaScript runner's, which mutato follows.

### Gating on the score

A run that completes exits `0` whatever its score, so survivors don't fail the
job by themselves. To fail it below a score, set `thresholds.break` in
[`.mutato/config.json`](/docs/configuration/#mutatoconfigjson) or pass
`--threshold-break <n>`: below it the run exits `2`. See
[Exit codes](/docs/configuration/#exit-codes).

### Keeping the run history

Mutato remembers each mutant's verdict between runs, which makes the next run
faster. A CI runner starts empty, so cache the history directory between
runs: see [the run history in CI](/docs/configuration/#in-ci).
