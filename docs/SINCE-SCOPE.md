# `--since <git-ref>` — incremental (PR-scoped) mutation runs

`mutato --since origin/main` restricts the run to code changed since the merge-base with the
given ref: the working tree — uncommitted and staged edits included — is diffed against
`merge-base(<ref>, HEAD)`, and only mutants whose source span intersects the changed line
ranges are injected and run. Config key: `"since": "origin/main"` (CLI wins, as always).
`--since auto` picks the ref itself (below).

mutato is fast by default, so this is less of a survival feature than in slower frameworks —
but on a large project a PR-scoped run is the difference between "runs on every PR" and
"runs nightly, findings arrive after merge".

## Semantics

- **Merge-base (PR) semantics.** The base is `merge-base(<ref>, HEAD)`, not `<ref>` itself:
  only *your* changes count, not what landed on the target branch since you forked. This is
  the same reading a PR diff gives you (and what Stryker's `since` does).
- **Worktree included.** The diff's new side is the working tree — the thing the build
  compiles. Staged-then-reverted edits correctly drop out (worktree equals base). Untracked
  new `.cs` files are whole-file in scope; `.gitignore`d files are not.
- **New-side lines only.** A mutant is in scope when its span `[StartLine..EndLine]`
  overlaps an added/modified line range. Deletion-only hunks contribute no range — a mutant
  *near* deleted code is not changed code. No context widening.
- **Out-of-scope mutants are dropped, not reported.** Like `--files`, the report, score and
  break gate cover only the diff. There are no "Ignored" rows for unchanged code.
- **Every output says the score is partial.** The console summary, the HTML report, the GitHub job
  summary and the Markdown on the pull request, `status` and `survivors` carry "Changed lines only,
  since origin/main (1a2b3c4d)": the ref and the merge base. The Stryker JSON has it in `config.diff`
  (`label`, `since`, `base`), since the schema has no field for a partial report and leaves `config`
  free-form. Verdicts from earlier runs are never filled in for the rest of the target.
- **The break excuses one miss.** The run exits 2 only if the score would still be below
  `thresholds.break` with one undetected mutant (survived or uncovered) counted as killed: of 25 diffs
  measured, 12 had fewer than 10 scored mutants, where one survivor decides the score. "No gate under
  10 mutants" was rejected, since it passes a nine-mutant change with no tests. A pass by the excuse
  reads "below break (80%), one miss excused on a diff", in amber. With nothing scored but mutants left
  out of the score, one is excused and two fail. Whole-target runs are excused nothing.
- **Empty diff = pass.** No changed `.cs` lines (docs-only PR) → a one-line explanation,
  an empty-but-well-formed Stryker JSON when `--json` was asked for (its `config.diff.nothingToMutate`
  says why), a "nothing to mutate in the diff" section in the GitHub job summary, exit 0, no build.
- **Scoping, not verdict caching.** `--since` drops what's out of scope rather than
  reusing a verdict for it, so the report covers the diff only. Every mutant in scope is
  scored against today's suite; its own lines changed, so the run history (#501, #502)
  holds nothing to reuse for it. The other way of working is a full run with `--reuse`,
  which reports the whole target and runs each survivor against only its new or changed tests
  (as far as reuse can see).

## `--since auto`

`src/Mutato.Cli/Scope/SinceAuto.cs` picks the base, prints which one and why, and leaves the rest
to the same diff. Nothing happens without the word `auto`: on by default, existing jobs would have
gone silently from a whole-target score to a diff score.

| Where | Base |
| --- | --- |
| GitHub event with a pull request, HEAD is the merge of its head (`HEAD^2` = `pull_request.head.sha`) | `HEAD^1`. No walk, so `fetch-depth: 2` is enough. |
| … HEAD is the pull request's head | Merge base with `origin/<base branch>`. Refused when the history or that branch is missing, when the branch already holds HEAD (a job re-run after the merge), or when the pull request is from a fork. |
| … HEAD is neither (`pull_request_target`'s default checkout, a newer push) | Refused. |
| `merge_group`, HEAD = `merge_group.head_sha` | Merge base with `merge_group.base_sha`, which is `HEAD^1` for a queue that merges or squashes. |
| Any other GitHub event | None: the run covers unchanged code too, and says so. |
| Another CI system (`CI`, `TF_BUILD`, `JENKINS_URL` or `TEAMCITY_VERSION` set) | Refused. The local rule would find no change on the default branch and pass with nothing tested. |
| Not in CI | Merge base with the default branch: `origin/HEAD`, else `origin/main`, `origin/master`, `main`, `master`. |

- **The payload's base commit isn't used.** GitHub doesn't move `pull_request.base.sha` along with
  the branch. Counting from a stale one charges a head that has since merged or been rebased onto
  `main` with `main`'s changes, and misses a line it put back to what it was at that commit. The
  merge commit's first parent has no such lag, so a head checkout that `origin/<base branch>` can't
  answer for is told to drop `ref:` and take the merge commit. A fork's always is, because `origin`
  may be the fork, whose own `main` can hold part of the change.
- **Refusing is the default when unsure.** Too little history, a payload that can't be read or a
  checkout that isn't the event's commit ends the run with exit 1 and the fix, before any build.
- **The payload is untrusted.** Up to 32 MB of it is read, hashes must be 40 hex digits, and a
  branch name is only looked up among the refs and printed. No process is started with either.
- **A ref named `auto`** is reached by its full name, `refs/heads/auto` or `refs/tags/auto`.

## What actually gets cheaper

The savings are (1) instrumentation — unchanged files are never rewritten (they pass
through the wrapper untouched), and an unchanged scope reuses the instrument cache — and
(2) above all the warm/cold sweeps, which scale with mutant count. The baseline/coverage
phase does **not** shrink: it was already a single full-suite pass, and it still runs once
to prove the suite is green and map coverage.

## Supported ref forms

Branch (`main`, `origin/main`), tag, commit hash, `HEAD`, or a full ref name
(`refs/heads/main`, `refs/remotes/origin/main`, `refs/tags/v1`) — each with optional `~N` /
`^N` suffixes (`main~2`, `HEAD^2`, `ec014e9~1`). `auto` is a keyword, not a ref. Not supported (v1): reflog/`@{u}`/date
expressions.

A commit hash may be abbreviated to 4 or more hex digits, in either case, as in git. Like
git reading a commit-ish, a prefix names the single *commit* it matches: blobs and trees
sharing it don't make it ambiguous, but two commits do, and the run stops and asks for more
digits. A branch or tag spelled like the prefix wins over it. When the object store can't be
read cleanly (an unreadable or version 1 pack index, a quoted alternates entry, or two
back-to-back reads that disagree because a repack ran between them), the run refuses the prefix
and asks for the full commit hash rather than guess.

Repository layouts GitReader can't read fail whatever the ref: a repository that borrows
objects through `objects/info/alternates` (`git clone --shared` or `--reference`) — the
error says so, and `git repack -a -d` copies the objects in — and packs with a version 1
index (`git pack-objects --index-version=1`; git hasn't written them by default since 1.5.2) —
the error names the index, and `git index-pack --index-version=2 <pack>` rewrites it in place.

## Implementation notes

Git is read with [GitReader](https://github.com/kekyo/GitReader) — 100% managed, read-only;
no `git` binary and no native library (libgit2) at run time. Three pieces are hand-rolled,
in `src/Mutato.Cli/GitScope.cs` unless noted:

- **abbreviated hashes** (`src/Mutato.Cli/AbbreviatedHash.cs`): GitReader looks objects up by full hash
  only, so a prefix is expanded by reading the object store: the loose-object directory, and
  a binary search of each pack `.idx` name table. A linked worktree's objects come from the
  common gitdir (`commondir`), plus any `objects/info/alternates` (plain entries; C-quoted ones
  are refused, not decoded). The store is read twice, and anything unusual — an index it can't
  read or that isn't v2, two reads that disagree — refuses the prefix rather than answer short,
  since a missed match could make an ambiguous prefix look unique. A full hash skips the lookup.
- **merge-base**: a paint-down walk over the commit graph, newest-first by committer date.
  Skewed dates (rebases) can pick a slightly older ancestor — over-inclusive, never
  under-inclusive. A ref that is one of HEAD's parents is the answer without a walk.
- **the content diff**: a Myers line diff (`src/Mutato.Cli/LineDiff.cs`) between the base
  blob and the worktree file. Lines are split CRLF-insensitively, so an autocrlf worktree
  diffed against its LF-normalized blob is *not* a whole-file change (a case where this
  beats `git diff`). Oversized diffs fall back to whole-region — over-inclusion is always
  the safe direction here.

The scope is applied at two levels:

1. **File level, rewrite time.** The changed-file list flows to the csc wrapper
   (`MUTATO_SINCE_FILES`, an exact-path list file — not globs), which drops unchanged
   files before building the semantic model. They are never rewritten and their mutants
   never exist.
2. **Line level, CLI side.** After the catalog loads, mutants in changed files whose spans
   miss the changed ranges are filtered out — before partitioning, coverage and scheduling.

The changed-file **set** is also part of the instrument-cache stamp (`since:` line in
`obj/mutato/instrument.stamp`): the same worktree diffed against a different ref changes
the set without any source mtime moving, which MSBuild's up-to-date check cannot see. Line
ranges are deliberately not stamped — they're recomputed and applied CLI-side every run.

## Trade-offs (v1)

- **No rename detection.** A renamed file comes back as all-new → whole file in scope.
  Over-inclusive (extra mutants run), never under-inclusive.
- **Test-file edits bust the instrument cache.** The stamp digests the repo-wide changed
  set, so editing only tests re-instruments the (unchanged) target once. Correct, mildly
  wasteful; a future refinement could scope the digest to the target's own sources.
- **Shallow clones need history.** Except under `--since auto` on a pull request's merge commit,
  the merge-base walk needs the common ancestor present: `actions/checkout` with `fetch-depth: 0`,
  or `git fetch --unshallow` / `git fetch origin <ref>` first. Failures are reported before
  anything builds.

## CI example

```yaml
- uses: actions/checkout@v4
  with:
    fetch-depth: 2          # the pull request's merge commit and its base
- run: dotnet tool restore
- run: dotnet mutato --since auto --json mutation-report.json
```

Tests: `tests/Cli.Tests` (LineDiff, GitScope and SinceAuto units against scratch repos),
`tests/Engine.Tests/SinceScopeTests.cs` (end-to-end, including the cache regression).
