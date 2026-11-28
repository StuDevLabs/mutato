---
title: Agents and background runs
description: Run Mutato in the background, follow it, and stop it, from a shell, a script or a coding agent.
---

A mutation run takes minutes to hours. A coding agent, a script or a CI step that
starts one shouldn't have to sit on it, and shouldn't lose it when its own
session ends. A **detached run** goes on in the background, writes its state to
disk, and every other command reads that state.

## The MCP server

`mutato mcp` is an MCP server on stdio. Add it to an agent with one line, e.g. for
Claude Code:

```bash
claude mcp add mutato -- dnx --yes dotnet-mutato mcp
```

On Windows, where `dnx` is a `.cmd` shim, start it through `cmd`:
`claude mcp add mutato -- cmd /c dnx --yes dotnet-mutato mcp`.

| Tool | What it does | CLI |
| --- | --- | --- |
| `describe_setup` | What a run would use (targets, test projects, config), and any run in progress. Nothing is built. | `mutato setup --json` |
| `start_run` | Starts a detached run and returns its id at once. Scope: `since`, `files`, `filter`, or `scope: "all"`; with none, the working tree's changes against the default branch. | `mutato run --detach` |
| `run_status` | Phase, progress, time left, and the outcome in words. `waitSeconds` (up to 50) waits for the run to end. | `mutato status --wait` |
| `list_survivors` | The survivors, a page at a time, in three groups. | `mutato survivors --json` |
| `cancel_run` | Stops a run; the partial results stay readable. | `mutato cancel` |

Every tool takes an optional `path`, the repo directory; the default is the
directory the server started in. Runs are detached: ending the agent's session
leaves a run going, and the next session's server picks it up. The server only
reads and runs, and never edits code. It describes this workflow to the agent
when they connect (start narrow, wait rather than poll, treat a survivor as a
signal, not a hard rule).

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

## Read the survivors

```bash
mutato survivors               # the latest run: a page of each group
mutato survivors --group survived --offset 10 --limit 10
mutato survivors --files "Parser*.cs" --json
mutato setup                   # what a run here would use; nothing is built
```

`survivors` lists the run's mutants in three groups, a page at a time (10 per
group by default, 100 at most):

- **survived**: covering tests ran and all passed with the mutant active. These are
  the gaps a test could close.
- **untrusted**: verdicts Mutato doesn't stand behind. Some were never scored, some
  timed out instead of failing a test, and some were decided where an earlier
  mutant could have filled a cache first. Don't write tests for these.
- **noCoverage**: mutants no test runs at all.

Each entry gives the mutant's **handle**, `file:line`, operator, the change on one
line (`qty > 10 → qty >= 10`), the containing member, and the names of the
covering tests. The handle is stable across runs: adding tests, or editing
elsewhere in the file, leaves it alone, and editing the mutant's own lines makes
it a different mutant. The totals and the score come first.

A survivor is a signal, not a hard rule. Some mutants change the code without
changing what it does (equivalent mutants), and no test can kill them; leave
those alone. A test that exists only to pin an implementation detail is worse
than a survivor.

`setup` (and `setup --json`) shows what a run here would use, without building
anything: the config, the targets and test projects (from the config, or
discovered), whether the tests reference `Mutato.Testing`, what a detached run
with no scope would mutate, and any run in progress.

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
| `results.json` | Every mutant with its handle, change, verdict and covering tests: what `survivors` reads. |

The folder hides itself from git. A new run deletes the oldest ended runs beyond
the latest 20.
