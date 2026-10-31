# Delegating to parallel agents

Several agents often work on this box at once, each in its own worktree: operator tickets
side by side, a Stryker trial beside a bug fix. This page is the shared contract. A brief
points here instead of restating it.

## Writing a brief

A brief carries what only you know: the goal, the ticket numbers, the decisions already made,
what's out of scope, and which docs apply (`docs/agents/adding-an-operator.md`,
`docs/agents/stryker-trial.md`, ...). Leave the rest to the environment, since the child already
gets `CLAUDE.md` and the docs it points at:

- `DOTNET_ROOT` is set in every agent shell (`~/.claude/docs/dotnetup.md`); a brief needs no
  dotnetup step.
- Long or heavy runs go through `job` (`~/.claude/docs/long-jobs.md`); a brief needs no
  `systemd-run` recipe. Name a memory cap only when you know the job needs a specific one.
- Test commands are in `CLAUDE.md`'s Tests section.
- Reading an issue: `docs/agents/issue-tracker.md` (`--json`, never `--comments`).

End the brief with "Read `docs/agents/delegating.md`" and the report you want back.

## Rules for every child

- **Scratch on disk.** Clones, CLI snapshots, run output and `TMPDIR` live under
  `~/.cache/<branch>/` or the job's out dir, never `/tmp` (a 14 GB RAM tmpfs that every
  session shares; filling it fails everyone's runs).
- **Own clones.** Clone each corpus or trial target into your own scratch dir; another thread
  may be building or patching the shared one.
- **One heavy job at a time per thread**, named `<branch>-<what>` so `job status` shows whose
  it is. Check `job status` before starting one; if the box is busy, use fewer workers
  (`-w 2`) rather than queue a second job.
- **Wait inside your turn.** Run `job wait` (or the babysit `wait.sh`) with `run_in_background`
  and keep working or stay in the turn until it reports. Ending your turn while a job runs
  wakes the parent with a status message that says nothing; end it only when the PR is open,
  or when you are blocked and need an answer.
- **Rebase onto `origin/main` before opening the PR**, and again if it conflicts: GitHub runs
  no CI on a conflicting PR. Parallel operator branches collide on the same tables (the gated
  enum, config keys, the schema); keep your rows appended last, and enable
  `git config rerere.enabled true` so a resolution repeats itself on the next rebase.
- **Don't merge** unless the brief says to.

## The report back

The last lines of the child's final message:

```
PR <full URL>, head <short SHA>, checks <green | failing: names | pending>
Closes: #<n>, ...      Not run: <anything skipped, and why>
```
