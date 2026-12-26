---
title: Trusting the score
description: How Mutato calculates mutation scores, isolates warm workers, detects flaky or cached verdicts, and surfaces trust notes.
---

A warm lane is a single long-lived test process that evaluates many mutants one
after another without restarting between them. That is what makes Mutato fast,
and it is also where mutation testing can quietly lie in both directions:

- **False survivors:** static caches, `Lazy<T>`, or one-time registration frozen
  by an earlier run mean a later mutant's code never executes, so every test
  passes even though the bug is real.
- **False kills:** state an earlier mutant left behind poisons the worker so the
  next mutant fails an unrelated test, or a busy machine starves a lane past its
  timeout.

Mutato's stance is to **measure isolation rather than assume it away**, and to
refuse to pad or fake a score when a verdict cannot be backed up.

## How the score is calculated

The mutation score uses the same denominator as Stryker:

```text
score = killed / (killed + survived + no-cover)
```

Mutants with **no covering test** (`no-cover`) count as survived in the score.
When more than 10% of mutants have no covering test, the summary prints an
`untested` callout naming the files they live in so you can tell missing
coverage apart from weak assertions.

### What is excluded from the score

Mutato leaves mutants out of the score when scoring them would distort the
number. In Stryker-schema JSON reports (`--json`), excluded mutants are emitted
as `Ignored` with a `statusReason` prefixed by why they were left out, so any
Stryker viewer calculates the same score as the console:

| Excluded category | Stryker JSON `statusReason` prefix | Why it is left out |
| --- | --- | --- |
| **Compile-error drops** | *(not emitted; reported in trust banner)* | Dropped by the compile-error backstop before the real compiler runs. The trust banner shows what percentage of possible mutants the score covers. |
| **Disable comments** | Comment reason (or `no reason given`) | Explicitly excluded by `// mutation disable` or `// Stryker disable`. Never run. |
| **Data-table mutants (`--data-detail`)** | `data-coverage: <status>` | Tracked separately as data coverage rather than suite adequacy. |
| **Unverified first-touch survivors** | `unverified: Survived` | First-touch mutants left in warm lanes past the cold reroute budget that survived. Their warm verdict depends on what ran before them. |
| **Unconfirmed alone-rescore kills** | `unconfirmed: <status>` | Timeout or hard-kill verdicts held for alone re-scoring that were not reached once the alone pass stopped on a streak of confirmed kills. |
| **`no score` runs** | `no score: <status>` | Every warm run got stuck in the suite's set-up or teardown with no test running, so none of the warm kills mean anything. |

If every mutant in a run is excluded (for example, only unverified survivors and
unconfirmed kills remain), the run reports no verified score instead of
inventing `0%` or `100%`.

### Diff scores and the break threshold

When you scope a run with `--since`, the score covers only the changed lines —
never the whole project — and every report says what ref and merge base it
compared against (`Changed lines only, since origin/main (1a2b3c4d)`).

A small diff often has only a handful of mutants, where a single survivor
(perhaps an equivalent mutant no test can kill) can swing the score by 30
percentage points. To keep PR gates usable, a `--since` run is **excused one
undetected mutant** (survived or uncovered) against `thresholds.break` /
`--threshold-break`: it exits `2` only if the score would still fall below the
break with one more mutant killed.

With a break of `80`:

| Missed | Score | Exit |
| --- | --- | --- |
| 1 of 3 | 66.7% | `0`, one miss excused |
| 3 of 3 | 0.0% | `2` |
| 9 of 40 | 77.5% | `0`, one miss excused |
| 10 of 40 | 75.0% | `2` |

A run that passes only because of this rule prints it beside the score:
`66.7% · below break (80%), one miss excused on a diff`. If every mutant in a
diff was left out of the score (unverified survivors or unconfirmed kills), one
such mutant is excused and two or more exit `2`. A run without `--since` is
excused nothing.

## Static routing for type initialisation

Static constructors (`.cctor`), static field and property initialisers, and
private helpers reached **only** from them run once per process, before any warm
mutant is active. In C#, the rewriter statically identifies these mutants and
routes them straight to cold one-shot subprocesses so each one runs in a fresh
process where its mutation actually takes effect.

This static analysis is deliberately conservative. It leaves a method in the
warm pool whenever:

- another caller outside type initialisation can reach it;
- it is referenced as a delegate or method group, or named via `nameof` or
  strings (reflection);
- it is non-private, virtual, or an interface implementation; or
- the code sits in a lambda that may execute later.

Everything left warm is guarded by the runtime isolation checks below.

## Runtime isolation checks

Mutato runs six automatic checks (plus one opt-in audit) to detect and repair
warm-lane isolation problems as they happen.

### 1. Second baseline pass (`--recheck` / `--no-recheck`)

- **Default:** On automatically when the coverage pass takes 60 seconds or less;
  stands down automatically (and prints why) when the coverage pass alone
  exceeds 60 seconds. Pass `--recheck` to force it or `--no-recheck` to skip it.
- **What it catches:**
  1. **Non-idempotent suites:** runs the unmutated suite twice in the same
     process. If pass 2 fails, state leaks between runs. When failures stay in a
     class or two, Mutato names those classes, counts the covered mutants at
     risk, and prints an `--exclude-test-class` flag to leave them out. When
     failures spread across the suite, Mutato warns that no warm verdict is
     reproducible.
  2. **First-touch-only mutants:** compares coverage between pass 1 and pass 2.
     Any mutant hit in pass 1 and absent in pass 2 ran only on first touch
     (static memos, `Lazy<T>`, caches inside dependencies) and is rerouted to
     cold one-shot runs up to a 60-second wall-time budget. Mutants past that
     budget stay warm, are marked `first touch`, and go to the
     [first-touch read](#4-first-touch-read) if they survive.
- **Scoped runs:** On runs narrowed by `--since`, `--files`, or `--filter`, pass
  2 re-runs only the tests that reach the run's mutants, since warm lanes run no
  others. Passing `--recheck` forces a full-suite pass 2.
- **Run history memory:** Once two consecutive second passes are clean under the
  exact fingerprint of the tests' output directory, Mutato reuses that answer
  and re-verifies at least every 5th run (and never skips again if a pass under
  that build ever fails). First-touch marks are unioned across runs until the
  mutant's member or the tests change, because parallel test execution can vary
  which test fills a cache first.
- **If pass 2 hangs or its worker dies:** Mutato continues scoring and notes the
  affected suites on the trust banner so you know no first-touch scan ran.

:::tip
Run `mutato --baseline-only --recheck` (or `mutato doctor --run`) on a new
repository for the cheapest check of whether the suite is idempotent in-process
before spending time on a full mutation sweep.
:::

### 2. Clean replay

- **Default:** On (`MUTATO_CLEAN_REPLAY=0` disables it).
- **What it catches:** Worker poisoning — an earlier mutant corrupted static
  state or a cache, causing the next mutant's test to fail even though the new
  mutant did not break it.
- **How it works:** After a warm kill, Mutato replays the failing test in the
  **same worker** with no mutant active. If the test still fails, the worker is
  poisoned: Mutato discards it and re-decides the mutant in a fresh worker. If a
  kill verified in a fresh worker still fails its own clean replay, the kill
  stands (the mutant itself poisoned the worker) and the worker is replaced so
  it cannot taint the next mutant.
- **Cost:** Roughly 6–11% of warm-lane time on VSTest suites and 20–26% on MTP
  suites. Repeat runs skip clean replays for kills already seen by the same test
  in [run history](/docs/performance-and-history/#run-history).

### 3. Unreached recheck

- **Default:** On (`MUTATO_UNREACHED_RECHECK=0` disables it).
- **What it catches:** Input-keyed caches (for example a compiled regex or
  pattern table populated on first use) and first-touch state in suites where
  the second baseline pass stood down.
- **How it works:** The injected runtime records whether — and in which tests —
  the active mutant's own code actually executed. If a warm survivor's code
  never ran in some or all of its passing covering tests, those tests hit a
  cached value instead of exercising the mutant. Mutato re-reads the mutant in a
  fresh worker where it is active before anything is cached, and vets any kill
  there like any other fresh read.
- **Cost:** Typically 2–8% of warm-lane time.

### 4. First-touch read

- **Default:** On (`MUTATO_FIRST_TOUCH_READ=0` disables it).
- **What it catches:** False survivors among first-touch mutants that the second
  baseline pass had to leave warm because sending all of them cold would exceed
  its reroute budget.
- **How it works:** When one of those left-warm first-touch mutants survives,
  Mutato re-reads it in a fresh worker running **every test covering any warm
  mutant in the same source file** — because the test that filled the cache is
  often not the test that asserts on its result. Any kill is checked against a
  control run of those same tests in the same order with no mutant active: if
  the control fails, the read is void and the warm verdict stands.
  - A vetted **kill** counts in the score.
  - A **survivor** stays `unverified` and is left out of the score, because an
    order-dependent suite can pass a file's subset where the full suite would
    fail.
  - To avoid wasting workers on files where first-touch reads never kill
    anything, Mutato shelves further first-touch reads for a file after 8 misses
    with no kills, or 24 consecutive misses (or immediately if the control run
    fails). Shelved survivors stay `unverified`.
- **Cost:** Roughly 0.35–1 s per read, compared to 4–30 s for a full-suite cold
  run.

### 5. Shared-failure check

- **Default:** On for the MTP host (`--host mtp`); off by default on other hosts
  (`MUTATO_SHARED_FAILURES=0` disables it, `MUTATO_SHARED_FAILURES=1` enables it
  on any host).
- **What it catches:** Leaked framework teardown messages corrupting captured
  console output — specifically xUnit's MTP adapter writing
  `"Waiting 10 seconds for foreground threads to exit."` during teardown, which
  the next run's test captures and fails on even though a clean replay in the
  same worker passes.
- **How it works:** When a warm kill produces the exact same failure message
  from the same test as a kill already recorded in another file or the same
  worker, Mutato re-decides it in a fresh worker.
  - If the fresh worker reproduces the failure, that failure is **vouched** for
    and future kills with it stand.
  - If the fresh worker passes, the failure is marked **suspect**: every kill
    already taken as read with that failure is handed back for fresh
    re-decision, and every future kill with it is re-decided.
  - If 40 checks complete with none overturned, Mutato stops checking new
    failures for the rest of the run (already suspect failures are still
    re-decided).

### 6. Alone re-score

- **Default:** Always on.
- **What it catches:** Timeouts, deadline-guard kills, and hard kills caused by
  a busy machine or a neighbouring lane's mutant (for example holding a shared
  mutex or spinning CPU cores).
- **How it works:** During the warm sweep, Mutato holds back:
  - hard kills where no test of the mutant's own started, or where other lanes
    ran beside it (process crashes of the worker's own, such as stack
    overflows, are not held unless another lane was spinning the CPU);
  - cooperative timeouts that timed out a second time after being requeued once
    beside other lanes, and deadline-guard kills beside other lanes;
  - any timeout or hard kill that happened while another lane's mutant was
    detected spinning the CPU.
- Once all warm lanes and cold runs finish, Mutato re-runs held mutants **alone
  on one lane**, most doubtful first (beside a CPU spin first, then no test
  started, then smallest timeout margin).
- To avoid paying a serial re-run for dozens of genuine hangs, the alone pass
  stops after **5 consecutive kills** confirm alone (kills beside a CPU spin are
  always checked and neither count toward nor break the streak). Any held kills
  left unread after the streak stops are marked `unconfirmed` and left out of
  the score.

### 7. Order audit (`--audit-percent <n>`)

- **Default:** Opt-in (`--audit-percent <n>` or `"audit-percent": <n>` in
  config; `--audit` is an alias).
- **What it catches:** State leaked by a mutant that changes a later mutant's
  verdict in ways single-test replay cannot see.
- **How it works:** Re-decides a deterministic `<n>`% slice of warm mutants in a
  second pass with different lane assignments and reports any mutant whose
  verdict changed from execution order alone.

## Reading trust notes and `untrusted` verdicts

### The trust banner

When a run is completely clean, the HTML report's trust banner does not render
at all. Whenever something affected isolation, scope, or reliability, the
terminal summary and HTML report display **trust notes** grouped by severity:

- **Caution notes** mean some verdicts on the page may be wrong or could not be
  verified:
  - every warm run stuck in set-up or teardown (`no score`);
  - approved snapshot files modified during the run;
  - unstable tests failing even with no mutant active (with the mutants they
    killed re-decided and an `--exclude-test-class` suggestion);
  - tests running their own linked copy of target source files;
  - second baseline pass did not complete, or found non-idempotent tests;
  - first-touch mutants left warm past the budget;
  - divergences found by `--audit-percent`.
- **Informational notes** explain how the run behaved while the verdicts stand:
  - verdicts reused from [run history](/docs/performance-and-history/#reusing-steady-verdicts---reuse);
  - possible mutants dropped to keep the target compiling;
  - second baseline pass skipped via run history memory;
  - alone re-score results (held kills, flipped kills, unconfirmed kills);
  - workers restarted for drift (slowing down over time), timeout bursts, or
    repeated assembly-load failures;
  - timeouts requeued once.

### The `untrusted` group in `mutato survivors`

When inspecting a detached run with `mutato survivors` (or the MCP server — see
[Using Mutato with agents](/docs/agents/)), Mutato separates dubious outcomes
into an **`untrusted`** group rather than mixing them into `survived`:

- mutants that were never scored (for example after `Ctrl-C` or a run with no
  worker left);
- verdicts decided by timeout rather than an assertion failure;
- `unconfirmed` kills that the alone re-score stopped before reaching;
- `unverified` first-touch survivors left warm past the reroute budget.

:::caution
Do not write new tests for mutants in the `untrusted` group. A verdict there
means Mutato does not stand behind the result yet — writing a test for it risks
chasing a phantom survivor or pinning an implementation detail.
:::

### Investigating and re-scoring untrusted verdicts

To turn untrusted or noisy verdicts into firm answers:

1. **Narrow the scope** with `--filter` or `--files` so first-touch mutants fit
   inside the cold reroute budget and each one runs in a fresh process.
2. **Re-score contention kills alone** by targeting those files or types with
   `--workers 1`.
3. **Sample for leaked mutant state** with `--audit-percent 25` on a narrowed
   scope.
4. **Force a full second baseline pass** with `--recheck` if the pass stood down
   on a slow suite or was skipped from history.
5. **Isolate leaky test classes** named by the trust banner using
   `--exclude-test-class` (or fix the shared static state they leave behind).
