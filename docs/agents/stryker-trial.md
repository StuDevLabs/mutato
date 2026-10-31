# Trialling mutato against Stryker.NET on an OSS repo

Use this to adopt mutato on a repo that already runs Stryker.NET, and to compare the two tools'
findings and performance. The result is a `docs/REALWORLD-<X>.md` write-up in the shape of
[REALWORLD-FENNECS.md](../REALWORLD-FENNECS.md), two published HTML reports, and an updated
row in [`docs/realworld/TARGETS.md`](../realworld/TARGETS.md).

The scripts live in `scripts/realworld/`. Use them; don't write per-trial copies. Each earlier
trial wrote its own, and they repeated the same bugs. If one of them is missing something,
fix it there.

## Box facts that bite

- **`/tmp` is a 14 GB RAM tmpfs** shared by every session. Keep clones, reports and scratch under
  `~/realworld` or `~/.cache`, never `/tmp`.
- **Run Stryker, mutato and ground truth under `job`** (read `~/.claude/docs/long-jobs.md`). Each
  then runs in its own systemd unit with a memory cap, so it survives the session ending, and a
  20 GB testhost kills only itself. Use `job run <name> --mem 12G [-E VAR] -- <cmd>`, then
  `job wait <name>` under `run_in_background` or Monitor. Start the wait as a **separate
  command**: a `job wait` chained straight after `job run` can see the unit before it is active
  and return at once with exit 1. Check `job status` before starting a heavy job, and never run
  two timing jobs at once.
- **mutato exits 2 when survivors exist.** That is a normal result, not a failure. A real failure
  is exit 1 or a missing report.
- `DOTNET_ROOT` is already set. Don't eval `dotnetup`. `job` passes `PATH`, `DOTNET_ROOT` and
  `HOME` through; add `-E` for anything else the suite reads (for example `-E TestPath`).

## 1. Pick a target

1. Read [`TARGETS.md`](../realworld/TARGETS.md). Skip anything trialled or rejected. Html2Markdown
   got trialled twice, and BCrypt.net (a 5 m 30 s suite) got re-shortlisted after it was
   rejected.
2. A good target has a `stryker-config.json` or a Stryker CI job, a suite that runs in under about
   a minute (ground truth runs it once per disagreement), and a library of a few thousand lines
   or more. VSTest-only suites (xunit v2, NUnit, classic MSTest) are fine. Search with
   `gh search code --filename stryker-config.json`.
3. **Add its row to TARGETS.md now**, with status *in progress*, the commit, and the clone path.
   Commit that row on your branch before you start the runs.

## 2. Workspace

```
~/realworld/
  clones/<repo>/          the clone both tools run in (pin the commit: git checkout <sha>)
  clones/<repo>-gt/       a second clean clone for ground truth (never run tools in it)
  tools/                  stryker-<version>/, mutato-<sha>/ (shared across trials)
  runs/<repo>/            logs, JSON + HTML reports, compare output, ground-truth logs
```

```bash
R=<repo>; mkdir -p ~/realworld/{clones,tools,runs/$R}
git clone https://github.com/<owner>/<repo> ~/realworld/clones/$R
git -C ~/realworld/clones/$R checkout <sha>
git clone ~/realworld/clones/$R ~/realworld/clones/$R-gt && git -C ~/realworld/clones/$R-gt checkout <sha>
```

## 3. Read how the repo runs Stryker

Read the Stryker config and the CI workflow that runs it (`.github/workflows/*.yml`). Find:
- the directory Stryker runs from, and the exact command line (`-c`, `-r`, `--since`, `-b`);
- the pinned Stryker version (`.config/dotnet-tools.json` or the workflow);
- `concurrency`, `mutate` globs, `ignore-methods`, `ignore-mutations`, `// Stryker disable`
  comments. mutato doesn't import the last three, so their mutants show up as extra survivors;
- env vars the tests need (Html2Markdown needs `TestPath`), and the SDK in `global.json`.

Write it down; it goes in the write-up's "Pre-flight".

## 4. Baseline

```bash
cd ~/realworld/clones/$R
dotnet build <tests.csproj> && /usr/bin/time -f 'WALL %e' dotnet test <tests.csproj> --no-build
```

The suite must be green before mutation. Record the wall time. If it fails, say so in the
write-up and decide whether a local fix is fair (fennecs needed `-b 75` for Stryker; Dekaf needed a
one-line csproj fix). Fix it the same way for both tools.

## 5. Install the tools, pinned

```bash
V=<stryker version from the repo>          # e.g. 5.0.0
dotnet tool install dotnet-stryker --version $V --tool-path ~/realworld/tools/stryker-$V   # skip if present
S=~/realworld/tools/stryker-$V/dotnet-stryker

M=$(scripts/realworld/install-mutato.sh)   # run from this repo's worktree
```

`install-mutato.sh` packs the worktree and installs it to `~/realworld/tools/mutato-<sha>`. If
the tree is dirty, the directory gets `-dirty-<hash>` appended. It reuses an existing install
for the same source. Each pack gets a unique package version, so NuGet's cache can't hand back
a stale build. After an engine fix, run it again and use the new path. Record which `mutato-<sha>`
produced each run.

## 6. Run both tools, twice

Run both at the **same concurrency**: the repo's Stryker `concurrency`, or pick one and set it
for both. Run them **one at a time**, never overlapping, and run each **twice** so the write-up
can state the noise.

```bash
O=~/realworld/runs/$R
# Stryker, as CI runs it: same directory, same flags, plus JSON + HTML reporters.
job run $R-stryker-1 --mem 14G --dir <dir CI runs it from> -- \
  /usr/bin/time -v $S -c 12 -r Json -r Html -r Progress <CI flags>
job wait $R-stryker-1          # separately, under run_in_background
cp <dir>/StrykerOutput/<stamp>/reports/mutation-report.json $O/stryker-1.json
cp <dir>/StrykerOutput/<stamp>/reports/mutation-report.html $O/stryker-1.html

# mutato: import the Stryker config, then run at the same concurrency.
cd ~/realworld/clones/$R && $M init --from-stryker --project <lib.csproj> --tests-project <tests.csproj>
job run $R-mutato-1 --mem 12G --dir ~/realworld/clones/$R -- \
  /usr/bin/time -v $M --plain --workers 12 --json $O/mutato-1.json
job wait $R-mutato-1
cp ~/realworld/clones/$R/.mutato/reports/mutation-report.html $O/mutato-1.html
```

From each log, record wall time, CPU (user+sys) and peak RSS (`Maximum resident set size`).
Then read what `init` imported and what it listed as *not imported*. Each item it can't
carry over is a migration gap, and it goes in the write-up.

## 7. Compare

```bash
python3 -I scripts/realworld/compare.py $O/stryker-1.json $O/mutato-1.json \
  --md $O/compare.md --json $O/disagreements.json
```

`compare.md` holds the totals, the line-level survivor overlap, the agreement matrix (for
identical mutants and for all pairs), per-family counts, and a table of each verdict
disagreement. A disagreement is a paired mutant that one tool killed and the other didn't, shown
with `killedBy` and mutato's `statusReason` where the report has them. Mutants pair when they
have the same file and line plus the same span and replacement (*identical*), or else the same
operator family. Unpaired mutants are differences in scope, not in verdicts; explain the big
groups (Stryker compile errors and `ignore-methods`, mutato's carve-outs). Run `compare.py`
on run 1 against run 2 of the same tool too: the disagreements between them are the noise.

## 8. Ground-truth the disagreements

Each disagreement is applied to the clean `-gt` clone, built, and run through the real suite in a
fresh process:

```bash
job run $R-gt --mem 12G -- python3 -I $PWD/scripts/realworld/groundtruth.py $O/disagreements.json \
  --repo ~/realworld/clones/$R-gt \
  --build-cmd 'dotnet build <tests.csproj> -v q -nologo' \
  --test-cmd 'dotnet test --no-build <tests.csproj>' --timeout 300
job wait $R-gt
python3 -I scripts/realworld/groundtruth.py $O/disagreements.json --repo ~/realworld/clones/$R-gt --summary
```

How `groundtruth.py` behaves:
- It refuses a dirty clone, and restores any file a killed run left patched.
- It logs every finished case to `disagreements.gt.jsonl`. Re-running resumes where it stopped.
- Removals are applied as `{ }`. Stryker's `;` is CS0642 after an `if`, and `/* removed */`
  swallows the next statement.
- It reports `Regenerated` when the build rewrote the patched file. A source generator owns that
  file (FlatSharp's `CodeGen/FlatSharp.cs`): patch the generator's input, or turn generation off
  in `--build-cmd`.
- It reports `SourceMismatch` when the clone is at the wrong commit.

If there are more than about 50 disagreements, also take a seeded random sample (about 30) of
mutato kills that have no identical Stryker mutant. Put them in a disagreements-shaped file and
run them the same way, to estimate the false-kill rate the agreement table can't see (fennecs: 1
of 30).

## 9. Write it up

Write `docs/REALWORLD-<X>.md` in the [fennecs](../REALWORLD-FENNECS.md) format:
- a title that states the outcome, then date, target @ commit, versions of both tools, hardware,
  concurrency and unit caps, and a bold **Outcome** paragraph with the headline numbers;
- report links;
- sections in this order: Why this target, Pre-flight, the migration in the order a user meets
  it (each trip, and whether it was fixed), the runs table (mutants, compile errors, ignored,
  tested, killed, survived, no coverage, score, wall, CPU, memory peak), and where the wall goes;
- Findings compared, built from `compare.md` and the ground-truth summary: who was right, with
  examples;
- Rough edges that are not mutato's, Code changes, Issues to file, and Re-running this baseline
  (exact commands).

## 10. Publish and close out

```bash
scripts/publish-report.sh --label $R-mutato $O/mutato-1.html   # prints a tailnet URL
share-file --label $R-stryker $O/stryker-1.html                # prints a tailnet URL
```

Put both URLs in the write-up and in the reply. Then update the TARGETS row: set the status to
*trialled*, link the write-up, and fill in the outcome.
