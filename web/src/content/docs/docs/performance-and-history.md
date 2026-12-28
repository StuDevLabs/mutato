---
title: Performance and run history
description: Speed up mutation runs with run history, verdict reuse, crossgen2 precompilation, optimised builds, output folder isolation, and worker sizing.
---

Mutato gets its baseline speed from compiling once and running coverage-filtered
tests in warm processes (see [How it works](/docs/how-it-works/)). On top of
that, several mechanisms trim wall time and CPU across both first runs and
repeat runs without silently compromising accuracy.

## Run history

At the end of every run, Mutato merges what it learned into a local run history:
each mutant's verdict, which test killed it, how it was decided, how steady that
verdict has been, the second baseline pass's results, and how much memory test
processes used.

### Where it lives and how it is shared

The history lives in your user cache, never inside the repository:

| OS | Default location |
| --- | --- |
| Linux | `$XDG_CACHE_HOME/mutato` or `~/.cache/mutato` |
| macOS | `~/Library/Caches/mutato` |
| Windows | `%LOCALAPPDATA%\mutato` |

- Set `MUTATO_CACHE_DIR` to move the whole cache (both run history and
  [precompiled images](#precompiling-the-suite-crossgen2)).
- Set `history` in `.mutato/config.json` or pass `--history <path>` to store the
  history file somewhere else.
- Pass `--no-history` to neither read nor write the history for a single run.

Mutato keeps one protobuf history file (~45 bytes per mutant) per target project
per repository, keyed by the `origin` remote URL so every `git worktree` and
clone shares what the others learned (a repository without `origin` gets one per
clone). Verdicts are only reused on the operating system and processor
architecture they were recorded on.

Mutants are matched by **file, member, operator, and source lines** — not line
number — and tests are matched by display name. Editing lines elsewhere in a
file keeps its mutants' history intact, and a history built in one checkout
works in another. A run merges into the file rather than replacing it so
parallel worktrees on other branches do not wipe each other's entries; two runs
finishing at the same time both land. Entries no run has seen for **90 days**
are pruned automatically.

### Known killers run first

Enabled whenever run history is active — even without `--reuse`. Every kill is
still observed in the current run; history only changes which test runs first:

- **Warm runs** move the mutant's previous killing test to the front of its
  covering tests, so the lane stops on the first failure instead of running
  faster non-killing tests first.
- **Cold runs** (static initialisers and first-touch mutants) try the previous
  killer alone in a fresh worker first, rather than running the whole suite —
  only when a full-suite run costs many times what starting a worker does, and
  never for a test that fails alone without a mutant.

If the previous killer no longer fails, the mutant falls back to the normal
decision path.

### Reusing steady verdicts (`--reuse`)

By default, every verdict in a report is freshly observed in that run. Pass
`--reuse` (or set `"reuse": true` in config) to let Mutato reuse steady
survivors and repeated hangs from history. Pass `--no-reuse` to override config
and take nothing from history except killer ordering.

**How steady survivors are reused:**

- If no covering test is new or changed since the mutant survived, it is skipped
  and stays a survivor.
- If some covering tests are new or changed, Mutato runs **only those tests**:
  if one fails, the mutant is killed; if all pass, it remains a survivor.
- A test that no longer covers the mutant makes no difference.

**How kills and hangs are handled:**

- Every normal **kill** is always run again (previous killer first) so a stale
  kill can never inflate the score.
- A repeated **hang** is reused once it has hung **3 runs in a row** with all
  covering tests unchanged — or **2 runs in a row** when each ran at least 5× as
  long as its unmutated tests (beyond busy-machine slowdown) or crashed the test
  process on its own (such as a stack overflow).

**What is fingerprinted before reusing:**

- The mutant's own source lines and the rest of the method, property, or field
  containing it (comment and whitespace edits are ignored in C#; indentation and
  line breaks count in F#).
- Execution mode (warm or cold), Mutato's version, test host, test project,
  target framework, build configuration, `--no-optimize` setting,
  [test selection](/docs/scoping/#selecting-and-excluding-tests---test-class----exclude-test-class), .NET runtime
  version, `runtimeconfig.json` settings (`InvariantGlobalization`, GC settings,
  `RuntimeHostConfigurationOption`s), and `--timeout` for hangs.
- Each covering test's name and compiled IL — including everything it reaches
  inside the test projects (helpers, fakes, type arguments and `typeof` targets,
  lambdas, class set-up, and data rows) plus its assembly's attributes and
  embedded resources. A test whose display name cannot be mapped to one method
  is hashed against all test code, and duplicate display names in the same class
  always count as changed.

Some mutants cannot be decided a few tests at a time: a mutant running outside
any test or in a static initialiser requires the whole suite's test names and
code to be unchanged; one covered by several test projects or running only on
first touch requires all covering tests to be unchanged; and a survivor whose
code ran off its test's own execution flow (or in a non-idempotent suite) runs
all its covering tests whenever any one of them changes.

:::caution
**What `--reuse` does not check:** edits outside the mutant's own method,
property, or field (for instance another method it calls), external files a test
reads (snapshots or fixture data), and NuGet package versions. Because reused
verdicts count toward the score and `--threshold-break` just like observed ones,
`--reuse` is off by default. It pays off most while iterating on tests locally
or on scheduled whole-repo CI runs paired with a periodic full refresh.
:::

**Flip detection and staleness guards:**

- **Flips:** A mutant whose verdict ever flipped between survived and killed
  under unchanged code and covering tests is never reused. Editing the covering
  tests clears prior flip history.
- **Cross-checks with or without `--reuse`:** A mutant that survived last run
  and is killed this run is re-read in a fresh worker so leaked worker state is
  not misrecorded as a flip. Conversely, a mutant killed last run that survives
  this run under unchanged code and tests is re-read in a fresh worker before it
  is reported (in case an earlier mutant filled a cache). A kill that normally
  needs two reads (hit outside a test, or by a test that only reached it
  off-flow) is read once when last run saw the same test kill it.
- **Rotating spot-checks:** Every `--reuse` run re-checks a rotating **1 in 20**
  of eligible reused verdicts with all their covering tests; any disagreement
  stops reuse for that mutant. Any verdict not observed for **40 runs** is
  re-checked regardless of its turn (protecting alternating `--filter` runs).
- **30-day staleness nudge:** If a run reuses verdicts last observed more than
  30 days ago, it reports how many and recommends a full `--no-reuse` run.

Reused verdicts are marked in the report's `statusReason` and on the trust
banner.

### Second-pass memory

With or without `--reuse`, history remembers the
[second unmutated baseline pass](/docs/trusting-the-score/#1-second-baseline-pass---recheck----no-recheck)
against a SHA-256 fingerprint of every file in the tests' output directory
(excluding `TestResults/`). Once a build passes **2 clean second passes in a
row** without ever failing one, Mutato reuses that answer and re-verifies every
**5th run**. Any change in the output directory — even a comment edit — triggers
a fresh second pass. `--recheck` always runs it, and `--no-reuse` disables
taking the remembered answer.

### Caching run history in CI

Pull request jobs scoped with `--since` do not need cached history: they already
mutate only changed lines, and restoring a cache typically saves two seconds or
less.

A scheduled job scoring the whole target benefits from `--reuse` with
`MUTATO_CACHE_DIR` cached across runs. Cache only the `history` directory (it is
small). On GitHub Actions (see [Running in CI](/docs/ci/) for the full
workflow):

```yaml
on:
  schedule:
    - cron: "0 3 * * 2-6" # Tuesday to Saturday, 03:00 UTC

# ... after checkout:
      - name: Restore mutato history
        uses: actions/cache/restore@v4
        with:
          path: ${{ runner.temp }}/mutato-cache/history
          key: mutato-history-${{ runner.os }}-${{ runner.arch }}-MyLib-${{ github.run_id }}
          restore-keys: mutato-history-${{ runner.os }}-${{ runner.arch }}-MyLib-

      - name: Mutation test
        run: mutato --reuse --plain
        env:
          MUTATO_CACHE_DIR: ${{ runner.temp }}/mutato-cache

      - name: Save mutato history
        if: always()
        uses: actions/cache/save@v4
        with:
          path: ${{ runner.temp }}/mutato-cache/history
          key: mutato-history-${{ runner.os }}-${{ runner.arch }}-MyLib-${{ github.run_id }}
```

Because GitHub Actions caches are immutable, save each run under a unique key
(`github.run_id`) and restore the newest by prefix. Include the project name and
any matrix dimensions in the key, and keep `if: always()` on save so runs that
fail `--threshold-break` still preserve what they learned.

Pair this with a weekly full refresh using `--no-reuse` (which overrides
`"reuse": true` in config) so anything `--reuse` cannot see is refreshed at
least once a week:

```yaml
on:
  schedule:
    - cron: "0 3 * * 1" # Mondays, 03:00 UTC

# ... same restore and save steps as above, with:
      - name: Mutation test (full refresh)
        run: mutato --no-reuse --plain
        env:
          MUTATO_CACHE_DIR: ${{ runner.temp }}/mutato-cache
```

## Precompiling the suite (`crossgen2`)

A mutation run launches many test processes: the coverage pass, one worker per
warm lane, fresh replacements after hangs or crashes, and cold subprocesses.
Without precompilation, every process JIT-compiles the same assemblies again.

After building and before the baseline, Mutato compiles eligible assemblies in
the tests' output directory to native ReadyToRun images with **`crossgen2`**, so
the baseline validates the exact images used during the sweep:

- **Only optimised assemblies:** NuGet packages, Release builds (`-c Release`),
  and the [optimised code under test](#optimised-code-under-test) are
  precompiled. Debug builds of your test project are left to the JIT (the
  runtime does not re-JIT precompiled Debug code, which would make hot loops
  slower). Unused test-platform, coverage, and logger assemblies are skipped,
  and cold-cache runs with too few mutants to pay back the compile cost (or
  `--baseline-only`) skip compiling uncached assemblies.
- **Content-addressed cache:** Compiled images are cached in `MUTATO_CACHE_DIR`
  by content and expire after **30 days** without use. On warm caches,
  installing them takes a fraction of a second.
- **Where `crossgen2` comes from:** Mutato reuses `crossgen2` from your local
  NuGet packages cache or downloads the version matching your .NET runtime from
  your configured NuGet sources on first use. If that fails (offline environment
  or private feed without it), the run continues without precompiling, prints
  why, and retries a day later.
- **Only in Mutato's build output:** Prebuilt `--test-assembly` folders are left
  untouched.
- **When it pays off:** Suites with many fresh processes (hangs, crashes, cold
  runs) typically see 10–30% less CPU.

Pass `--no-precompile` (or `"precompile": false` in config) to disable it.

:::note
Rarely, `crossgen2` keeps a boxing or allocation that the runtime JIT folds
away, which can fail a zero-allocation test. If a precompiled baseline goes red
while `dotnet test` passes, re-run with `--no-precompile`.
:::

## Optimised code under test

By default, Mutato compiles C# target projects with `/optimize+`, whatever
`--configuration` you use. Everything else stays as configured: preprocessor
symbols (`#if DEBUG`, `Debug.Assert`) still follow your configuration, and your
test projects compile as configured.

- **Faster execution:** Instrumented Debug code runs several times slower than
  optimised code. Across 22 open-source libraries, suites with heavy tests ran
  10–40% faster (Markdig 39%, Cronos 31%), with none slowing down beyond noise.
- **Safer stack frames:** Instrumentation enlarges Debug stack frames. Without
  `/optimize+`, deeply recursive tests can overflow the stack under Mutato
  alone, crashing the coverage pass or falsely killing mutants.
- **When Debug behaviour differs:** Optimised code ends a local variable's
  lifetime at its last use (rather than at method exit) and compiles
  synchronously completing `async` methods without allocating. Tests that rely
  on Debug object lifetimes or allocations may fail on the baseline.

Pass `--no-optimize` (or `"optimize": false` in config) to build the target
without forcing `/optimize+`. Run history keeps optimised and non-optimised
verdicts separate so they never mix. F# targets are always built as configured.

## Per-process output folder isolation

Tests often write temporary files beside their binaries. If parallel workers
shared the build output folder, one worker's file writes could fail a test in
another worker and manufacture false kills.

Instead, Mutato starts test processes in sibling copies of the output folder at
the same directory depth (`bin/mutato-Debug/net8.0~mutato<pid>.<n>`), so tests
that walk up relative paths to locate fixtures still find them:

- The **coverage pass**, every **cold run**, and every **fresh worker** always
  get a clean copy no other process has used.
- **Warm workers** share one copy by default, unless the coverage pass observes
  the suite writing into its output directory. When writes are detected, every
  warm worker gets its own copy and Mutato logs what was written:

  ```text
    folder    : the tests write into their output folder (10 added: TestDocuments/Out.docx, …) → every worker runs in a copy of its own
  ```

Copies are removed as processes exit and when the run ends (a killed run's
leftovers are cleaned up on the next run). On copy-on-write filesystems (`xfs`,
`btrfs`, `APFS`), cloning a folder takes milliseconds and no extra disk space;
other filesystems pay one copy per process.

:::note
The MTP host (`--host mtp`) and native MSTest host (`--host mstest`) run every
process in the build output directory because MTP test IDs can depend on the
assembly path. If the coverage pass sees such a suite write into its output
folder, Mutato prints a warning.
:::

## Worker concurrency and memory sizing

### Default `--workers` and dynamic lane scaling

By default, Mutato sizes warm lanes from your CPU topology:

- **Linux and macOS:** physical core count, capped at `logical CPUs − 1` (which
  honours container cgroup limits and CPU affinity, and leaves a thread for the
  orchestrator).
- **Windows:** `logical CPUs − 1` (minimum 1).

Hyper-threads add little to CPU-bound test runs and increase timeout pressure.
However, if the coverage pass shows your suite spends much of its wall time
waiting rather than burning CPU, Mutato can automatically scale warm lanes above
the base physical-core count — up to `min(2 × base lanes, logical CPUs)` — as
long as projected memory fits.

Setting `--workers <n>` (or `"workers": <n>` in config) pins the warm lane count
and also caps concurrent cold runs at the same number.

### Memory planning and lane recycling

After the coverage pass, Mutato builds a memory plan using **80%** of available
(or container cgroup) memory as its budget:

- It sizes cold runs from the coverage pass peak (and the largest cold peak
  remembered in history) and warm lanes from the coverage peak and remembered
  per-mutant lane growth.
- If the default lane count plus one cold run would exceed the 80% budget,
  Mutato automatically lowers the warm lane count to fit and prints a `memory`
  note. If a specific test class repeatedly grew lanes (by 256 MB or more across
  at least 3 mutants), the note names it with an `--exclude-test-class` flag.
- If you pinned `--workers`, Mutato honours your count and warns if the run may
  not fit.
- During the sweep, any warm lane whose memory stays above its share of the
  budget after a mutant is recycled before taking the next one.

### Dynamic admission for cold runs

Cold one-shot runs overlap the warm sweep so their startup and suite time hide
behind warm work. Rather than using a fixed slot count, Mutato gates cold runs
dynamically:

- **CPU gate:** While the warm sweep is active, new cold runs wait when the
  run's test processes are using **70% or more** of logical CPUs, protecting
  warm lanes from timeout starvation. Once the warm sweep finishes, the CPU gate
  lifts.
- **Memory gate:** Up to one cold run per lane is checked against the hard
  memory limit; additional cold runs wait when projected memory would exceed the
  80% budget. At least one cold run can always proceed once memory permits so
  the cold queue never starves.

### Where to look if runs are still slow

- Run `mutato doctor --run` to find slow tests, sleep/delay calls, and memory
  hogs before tuning flags (see
  [Before getting started](/docs/before-getting-started/)).
- Exclude slow integration or end-to-end tests with `--exclude-test-category`,
  `--exclude-test-class` or `--exclude-test`
  (see [Selecting and excluding tests](/docs/scoping/#selecting-and-excluding-tests---test-class----exclude-test-class)).
- Add [Cooperative hooks](/docs/hooks/) (`Mutato.Testing`) to turn fake-clock
  and delay hangs into instant in-process kills instead of waiting out timeouts.
