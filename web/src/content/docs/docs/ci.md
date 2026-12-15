---
title: Running in CI
description: Mutation-test pull requests in GitHub Actions, with the score in the job summary and the HTML report one click away.
---

Mutato needs nothing set to run in CI. In GitHub Actions it also notices where
it is and writes the run's results into the job summary, and with one more step
in the workflow it uploads the HTML report and links it from there.

## GitHub Actions

This workflow mutation-tests the code each pull request changes, shows the
result on the run's summary page and links the report:

```yaml
name: Mutation tests

on:
  pull_request:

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

      - name: Enable automated report artifact upload
        uses: actions/github-script@v9
        with:
          script: |
            core.exportVariable('ACTIONS_RUNTIME_TOKEN', process.env.ACTIONS_RUNTIME_TOKEN);
            core.exportVariable('ACTIONS_RESULTS_URL', process.env.ACTIONS_RESULTS_URL);

      - name: Mutation test
        run: dotnet tool run mutato --since origin/${{ github.base_ref }} --plain
```

It runs the mutato version pinned in the repo's tool manifest (see
[Getting started](/docs/getting-started/#install)). `--since` limits the run to
the lines the pull request changes; drop it to test everything. `--plain` keeps
the log readable.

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

GitHub allows 1 MiB of summary per step. A section that would go past it leaves
out the file scores, then lists fewer survivors, then keeps only the score and
the counts. The HTML report always has everything.

Set `MUTATO_NO_GITHUB_SUMMARY=1` to leave the summary alone.

### The report as an artifact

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

Without that step, the summary says how to add it. To keep the step but not
upload, set `MUTATO_NO_ARTIFACT_UPLOAD=1`. Or upload the report yourself:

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
