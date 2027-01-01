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
          fetch-depth: 2 # the merge commit and the base it is compared with
          persist-credentials: false # keep the token out of git config, where tests could read it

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
        run: dotnet tool run mutato --since auto --plain
        env:
          GITHUB_TOKEN: ${{ github.token }} # the reports on the pull request
```

It runs the mutato version pinned in the repo's tool manifest (see
[Getting started](/docs/getting-started/#install)). `--since auto` limits the run
to the lines the pull request changes; drop it, and any `since` in
`.mutato/config.json`, to test everything. `--plain` keeps the log readable.

### What `--since auto` compares with

On a pull request, GitHub checks out a merge of the pull request into its base
branch. That commit's first parent is exactly what the change is against, even
when the base branch has moved on, so two commits of history are enough. The run
says which base it picked:

```text
  --since auto: pull request #12 into main, whose merge commit is checked out: comparing with 0bbdb969316d
```

| The job | What the run covers |
| --- | --- |
| `pull_request`, default checkout | The pull request's changes. Needs `fetch-depth: 2`. |
| `pull_request`, with the head commit checked out (`ref:`) | The changes since it left the base branch. Needs `fetch-depth: 0`. Refused on a fork's pull request, or once the base branch holds the change: drop `ref:` instead. |
| `merge_group` (a merge queue) | The changes since the commit the queue builds on. Needs `fetch-depth: 2`, or `0` for a queue that rebases. |
| `pull_request_target`, default checkout | Refused: it checks out the base branch, which has none of the changes. |
| `push`, `schedule`, `workflow_dispatch` and other events with no pull request | Everything, changed or not. |
| Another CI system | Refused: name the base, `--since origin/<branch>`. |

When it can't tell for certain what the change is (too little history, or a
checkout that isn't the event's commit), the run stops with exit 1 before it
builds anything and says what to change. It never falls back to testing
everything, or nothing.

`auto` applies only where you ask for it, on the command line or as
`"since": "auto"` in `.mutato/config.json`.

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
sees it, as it sees every variable of the step. Nor do the test processes get
the other credentials a CI system hands a job: GitHub's OIDC request token
(`ACTIONS_ID_TOKEN_REQUEST_TOKEN`), Azure Pipelines' `SYSTEM_ACCESSTOKEN`,
GitLab's `CI_JOB_TOKEN` (and the repository URL and registry passwords that
carry it), and the like. Those names are removed even if your workflow sets
them itself; secrets under any other name are passed on as usual, since your
tests may need them. Mutato can't reach a
credential kept outside the environment, though: by default `actions/checkout`
stores the token in the repository's git config, which is why the example
sets `persist-credentials: false`.

When the job is on a pull request but the step has no token, the summary says
how to add it. A pull request from a fork is the exception: GitHub gives its
`pull_request` runs a read-only token by default, so mutato never publishes
there (even where a private repository sends write tokens to fork workflows),
doesn't suggest the token, and the summary links the report uploaded to the run,
if there is one.
A `pull_request_target` run has the base repository's token, so it publishes
as any other. Don't use it to test a fork's code: checking out and building the
pull request's head there hands that token to the fork's code. A pull request is from a fork when its head is in another
repository than its base. GitHub Enterprise Server has no pull request artifacts. Set
`MUTATO_NO_PR_ARTIFACTS=1` to keep the token in the step but not publish.

### The job summary

When `GITHUB_ACTIONS` is `true`, a run appends a section to the job summary,
the page a workflow run opens on. It has:

- the score, graded the way the terminal grades it, and the exit code when it is
  below `thresholds.break`;
- on a `--since` run, that the score covers the changed lines only, and the ref
  and commit they were compared with. A pull request with nothing to mutate gets a
  section that says so, with no score;
- how many mutants were killed, survived and had no covering test, and how long
  the run took;
- the surviving mutants, each linked to its line in the commit the job checked
  out, with the code before and after the change;
- the mutants disable comments took out of the run, counted beside the others
  and listed with each comment's reason, so a gated run shows what it left out
  of the score;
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

Set `MUTATO_GITHUB_ANNOTATIONS=1` in the `env` of mutato's step, and a run in
GitHub Actions also annotates each line that has surviving mutants, with the
changes no test noticed. It is off by default. A pull request's **Files changed** tab shows
the annotation beside the line, and the run's page lists them all. With
`--since`, every survivor is on a line the pull request changed.

GitHub shows ten warnings a step, so a run with survivors on more lines
annotates the first ten, by file and line, and adds a notice that the rest are
in the job summary and the HTML report.

### Survivors in code scanning

GitHub code scanning can track surviving mutants as alerts: each stays open until a
run no longer reports it, and a pull request shows the ones on the lines it changed.
Write a [SARIF log](/docs/reports-and-gui/#sarif-report---sarif) and upload it with
GitHub's own action:

```yaml
permissions:
  contents: read
  security-events: write # upload to code scanning
  actions: read # only needed in a private repository

# ...

      - name: Mutation test
        run: dotnet tool run mutato --since auto --plain --sarif .mutato/reports/mutation.sarif

      - uses: github/codeql-action/upload-sarif@v4
        if: success() || failure() # also when the score is below the break
        with:
          sarif_file: .mutato/reports/mutation.sarif
          category: mutato
```

Run the same job on pushes to your default branch too, so GitHub knows which alerts
are new. There, `--since auto` tests everything. Don't upload from a run you
stopped early: GitHub closes the alerts its log doesn't have.

Surviving mutants are warnings, and mutants no test runs are notes. GitHub refuses a
log with more than 25,000 results and shows the first 5,000, warnings before notes.
In a private repository, code scanning needs GitHub Code Security.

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

Without that step, the summary has no link to the report unless the run
published it to the pull request. To keep the step but not upload, set
`MUTATO_NO_ARTIFACT_UPLOAD=1`.
Or upload the report yourself:

```yaml
      - name: Mutation test
        run: dotnet tool run mutato --since auto --plain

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

### Gating on the score

A run that completes exits `0` whatever its score, so survivors don't fail the
job by themselves. To fail it below a score, set `thresholds.break` in
[`.mutato/config.json`](/docs/configuration/#thresholds) or pass
`--threshold-break <n>`: below it the run exits `2`. See
[Exit codes](/docs/cli-reference/#exit-codes).

With `--since` the gate reads the score of the changed lines, and excuses one
undetected mutant, so a small pull request doesn't fail over a single survivor.
See [The break on a diff](/docs/cli-reference/#the-break-on-a-diff).

### Keeping the run history

Mutato remembers each mutant's verdict between runs, which speeds up jobs that
score the whole target with `--reuse`. A CI runner starts empty, so those jobs
need to cache the history directory: see
[Caching run history in CI](/docs/performance-and-history/#caching-run-history-in-ci). Pull request jobs don't
need it.

## Other CI systems

Outside GitHub Actions (Azure Pipelines, GitLab CI, Buildkite, Jenkins, and so
on), pass the target base branch explicitly instead of `--since auto`, plus
`--plain` for clean logs:

```bash
dotnet tool run mutato --since origin/main --plain --html .mutato/reports/mutation-report.html
```

Upload `.mutato/reports/mutation-report.html` as a build artifact — it is a
single self-contained file with no external assets. For scheduled full-target
runs with `--reuse`, restore and save the `history` folder under
`MUTATO_CACHE_DIR` between runs. Mutato strips CI job tokens such as
`SYSTEM_ACCESSTOKEN` and `CI_JOB_TOKEN` from test worker processes
automatically.
