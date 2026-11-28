---
title: Agents and background runs
description: Run Mutato in the background, follow it, and stop it, from a shell, a script or a coding agent.
---

A mutation run takes minutes to hours. A coding agent, a script or a CI step that
starts one shouldn't have to sit on it, and shouldn't lose it when its own
session ends. A **detached run** goes on in the background, writes its state to
disk, and every other command reads that state.

## Start a run in the background

```bash
mutato run --detach            # prints the run id, e.g. 20261127-142501-3fa9
```

`mutato run` takes the same flags as `mutato`. With `--detach` the run starts in
its own process group, outlives the shell (or agent) that started it, and the
command returns at once with the run's id on stdout.

With no `--since`, `--files` or `--filter`, on the command line or in
`.mutato/config.json`, a detached run mutates only **the working tree's changes
against the default branch** (`origin/HEAD`, else `origin/main`, `origin/master`,
`main` or `master`), uncommitted edits included. So nobody starts a two-hour
whole-repo run by accident. `--all` widens it to the whole repo.

**One run at a time per clone.** Every worktree of a clone shares the lock, as
they share the [run history](/docs/configuration#run-history). A second start is
refused and names the run already going.

## Follow it

```bash
mutato status                  # the latest run
mutato status <id> --wait 60   # block until it ends, or 60 s pass
mutato status --json           # the run state, for a script
```

`status` prints the phase (`setup`, `build`, `baseline`, `scoring`, then `done`,
`failed` or `cancelled`), the progress and the time left. Once the run has ended
it gives the outcome in words: what the [exit code](/docs/configuration#exit-codes)
means and what to do about it, such as *baseline red: the tests fail with no
mutation at all … fix the failing tests first*. A failed run also shows the end
of its log. A run whose process died without saying how it ended (killed, out of
memory) reads as failed, with the signal when there was one.

## Stop it

```bash
mutato cancel                  # the run going in this clone
mutato cancel <id>
```

`cancel` stops a run the way Ctrl-C stops one in a terminal: it finishes the
mutants in flight and writes its partial results, which stay readable. Whatever
is still running a minute later is killed. (On Windows the run's processes are
killed at once, and no partial report is written.)

## What a run leaves on disk

Each detached run has a folder, `.mutato/runs/<id>/`:

| File | What it holds |
| --- | --- |
| `status.json` | The run state: phase, progress, time left, scope, pid, and at the end the exit code and its meaning. Always written whole, so a reader never sees half of one. |
| `run.log` | Everything the run printed (what `--plain` prints in a terminal). |
| `mutation-report.html` | The report, unless `--html` or the config sends it elsewhere. |

The folder hides itself from git. A new run deletes the oldest ended runs beyond
the latest 20.
