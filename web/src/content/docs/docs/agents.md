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
claude mcp add mutato -- dnx --yes mutato mcp
```

On Windows, where `dnx` is a `.cmd` shim, start it through `cmd`:
`claude mcp add mutato -- cmd /c dnx --yes mutato mcp`.

| Tool | What it does | CLI |
| --- | --- | --- |
| `describe_setup` | What a run would use (targets, test projects, config), and any run in progress. Nothing is built. | `mutato setup --json` |
| `start_run` | Starts a detached run and returns its id. Scope: `since`, `files` (globs, each optionally with a line range: `src/Parser.cs:120-180`), `filter`, or `scope: "all"`; with none, the working tree's changes against the default branch. With `files` or `filter` (its own or the config's) it waits up to 50 s for the build to check each entry, and returns one that names nothing as its error, with the nearest names; after a longer build, `run_status` reports the miss. `excludeFiles` leaves files out without changing the scope. | `mutato run --detach` |
| `run_status` | Phase, progress, time left, and the outcome in words. `waitSeconds` (up to 50) waits for the run to end. | `mutato status --wait` |
| `list_survivors` | The survivors, a page at a time, in four groups. | `mutato survivors --json` |
| `get_mutant` | One mutant in full: the diff with context, the verdict and why, the covering tests with their baselines. | `mutato mutant <handle> --json` |
| `recheck` | After new tests, looks at the given handles again in a run over their files; its status gives each one's verdict before and now. | `mutato recheck <handle>...` |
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

To look at less than the change, or at code that hasn't changed, name it:
`--files "src/Parser.cs:120-180"` takes the mutants on those lines, `--filter
MyLib.Parsing.Lexer.Next` a member and `--filter MyLib.Parsing.Lexer` a type (see
[Scoping runs and selecting tests](/docs/scoping/)). Each survivor's `member` (and,
for C#, its `signature`) pastes back into `--filter`.
An entry that names nothing stops the run with the nearest names, so a typo never
reads as code with no survivors.

**One run at a time per clone.** Every worktree of a clone shares the lock, as
they share the [run history](/docs/performance-and-history/#run-history). A second start is
refused and names the run already going.

## Follow it

```bash
mutato status                  # the latest run
mutato status <id> --wait 60   # block until it ends, or 60 s pass
mutato status --json           # the run state, for a script
```

`status` prints the phase (`setup`, `build`, `baseline`, `scoring`, then `done`,
`failed` or `cancelled`), the progress and the time left. Once the run has ended
it gives the outcome in words: what the [exit code](/docs/cli-reference/#exit-codes)
means and what to do about it, such as *baseline red: the tests fail with no
mutation at all … fix the failing tests first*. A failed run also shows the end
of its log. The score of a run limited to a diff comes with what it covers
(*changed lines only, since origin/main (1a2b3c4d)*), and `--json` has the ref and
commit under `diff`. When every warm run got stuck in the suite's set-up, there is
no score: the outcome says why, and `--json` has it as `totals.noScore`. A run whose
process died without saying how it ended (killed, out of memory) reads as failed,
with the signal when there was one.

## Read the survivors

```bash
mutato survivors               # the latest run: a page of each group
mutato survivors --group survived --offset 10 --limit 10
mutato survivors --files "Parser*.cs" --json
mutato setup                   # what a run here would use; nothing is built
```

`survivors` lists the run's mutants in four groups, a page at a time (10 per
group by default, 100 at most):

- **survived**: covering tests ran and all passed with the mutant active. These are
  the gaps a test could close.
- **untrusted**: verdicts Mutato doesn't stand behind. Some were never scored, some
  timed out instead of failing a test, some were killed beside other lanes and not
  confirmed alone, and some were decided where an earlier mutant could have filled a
  cache first. Don't write tests for these.
- **noCoverage**: mutants no test runs at all.
- **ignored**: mutants a disable comment took out of the run, each with the
  comment's reason. They never ran and aren't in the score; leave them alone.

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

`setup` prints plain text by default. Scripts can pass `--plain` without
changing the output. With both `--plain` and `--json`, the output is still JSON.

## Look closer, then recheck

```bash
mutato mutant f43b3da04765     # the diff with context, the verdict and why, the covering tests
mutato recheck f43b3da04765 89c7fbac7215 --wait 120
```

`mutant` shows one mutant in full. The diff is taken from the source as it is
now, with a few lines of context. If those lines have changed since the run, it
shows the change alone and says so. The covering tests come with their
unmutated durations.

After writing tests, `recheck` the handles you aimed at rather than starting a
fresh run. It is a detached run over just the files those mutants are in, with
the flags and scope of the run they came from (a `--since` run's recheck
stays within that change), so it is quicker than a full run; a run that
passed `--reuse` also runs each survivor against only its new or changed tests. It reads `.mutato/config.json` as it is
then, so a config edited in between applies to the recheck too. Its reports stay in its
own run folder, and the files `json-report`, `sarif-report` and `html-report` name keep
the whole run's results. Once it ends, its status gives each handle's verdict before and now:

```
  outcome  : completed: score 100% (36 killed, 0 survived, 0 with no coverage); recheck of 3: 3 now killed
  recheck  : 3 mutant(s) from run 20261127-191504-de5f
    f43b3da04765  SampleLib/Maths.cs:70  survived → killed: killed by SampleLib.Tests.DiscountTests.Exactly_ten_is_not_bulk
```

A handle the recheck has no result for is reported as **gone** when its own
code changed, so it is a different mutant now, and as **outOfScope** when its
code is as it was but the run's scope no longer reaches it (a `--since` base
that has moved since can do that). A handle the recheck found somewhere other
than where it was shows both places, `src/Maths.cs:70 (now src/Maths.cs:74)`:
adding an identical copy of a mutant above it in the same member is the one
edit elsewhere that passes its handle on to the copy. Rechecking handles from
two different runs at once is refused: each run's handles are rechecked under
that run's setup.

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
