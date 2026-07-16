# Batch active-mutant invariants & warm-host signaling races

Resolves [#100](https://github.com/slang25/mutato/issues/100) (research), child of the
mutant-emission-hygiene map [#95](https://github.com/slang25/mutato/issues/95).
Date: 2026-07-16.

## Question

Two silent score-corruption modes in the schemata/warm-host model:

- **(a) No-mutant-active batch → mass false survivors.** Can a batch run with *no* intended
  mutant active (id unset / `-1` / off-by-one) so every test passes and the whole batch scores
  **Survived**? A peer engine hit exactly this and was saved only by an *accidental* invariant
  that was nowhere enforced. Does mutato assert, per batch, that exactly the intended active
  id(s) are set — and if not, add it?
- **(b) Stale-mutant handoff race.** Is the active-mutant signal ever timestamp/file-gated
  (re-read only when a file's `LastWriteTimeUtc` changes)? At ~7 ms/mutant tunit-direct
  switching, or under a parallel framework running tests *during* a switch, could tests
  observe the **wrong** active mutant?

## TL;DR

- **mutato has no HOM/schemata *batch* of multiple active mutants.** `MutantContext.ActiveId`
  is a **single `int` cell**; every mutation point is `Sel(id) == ActiveId ? mutated : original`
  (`src/Mutato.Runtime/MutantContext.cs:118,165`). One mutant is active at a time; one RUN =
  one mutant. The peer engine's "batch ran with the wrong subset active" failure mode **does
  not exist by construction** — there is no subset to get wrong.
- **(a) The literal "no mutant active" mode is structurally unreachable, but its semantic twin
  — a RUN that exercises *zero (or a subset of)* its requested covering tests yet scores
  Survived — is a live surface guarded only by the *determinism* of the test-id scheme.**
  That is precisely "an accidental invariant nowhere enforced." → **1 confirmed gap.**
- **(b) The handoff is in-memory and immune.** `ActiveId` is set in-process
  (`= id`), never file/timestamp-gated; the cold path seeds it once per **fresh subprocess**
  from `MUTANT_ACTIVE_ID`. The switch happens *between* RUNs, with no covering test executing,
  and a test that could straddle a switch forces `Environment.Exit(87)` + respawn rather than
  proceeding. → **already-handled; no gap.**

---

## (a) Activation-path invariant analysis

### The model: one cell, one mutant

`ActiveId` is `int[1]` (`MutantContext.cs:34,118`). `Sel(mutantId)` records coverage and
returns `_activeId[0]`; the woven site is the pure expression `Sel(id) == id ? mutated :
original` (`MutantContext.cs:158-169`). `0` = original behaviour. There is no set of
simultaneously-active mutants — so no batch can run with "the wrong members active."

### Why the literal *no-active-mutant* mode is unreachable

For a mutant's RUN to run as original (`ActiveId == 0`) and thus falsely Survive, the
activation would have to be skipped or stale. Every warm host closes that:

1. **Unconditional set from a parsed id.** Each RUN handler does
   `int id = int.Parse(head[1]); … MutantContext.ActiveId = id;`
   (`TUnitDirectWorker.cs:161,187`; `MtpWorker.cs:144,172`; `XunitV3Worker.cs`/`VsTestWorker.cs:181`).
   A malformed RUN throws at `int.Parse` **before** any test runs — a crash/respawn, never a
   silent survivor.
2. **`finally` resets to 0.** Every RUN ends `finally { … MutantContext.ActiveId = 0; }`
   (`TUnitDirectWorker.cs:252`). The inter-RUN default is 0, and the *next* RUN re-sets it
   unconditionally, so a stale non-zero id from a prior mutant cannot leak into the next.
3. **Ids start at 1; only covered mutants get a RUN.** `MutantContext.cs:181` ("Mutant ids
   start at 1"); the orchestrator sends a RUN only for mutants with ≥1 covering test
   (`Orchestrator.cs:445-453` → uncovered = `NoCoverage`), and always with ≥1 uid
   (`Orchestrator.cs:534`). So `id == 0` is never a RUN target.
4. **RES is id-matched.** The orchestrator reads `RES {m.Id} ` specifically
   (`Orchestrator.cs:536-537`); a RES for a different id never matches → the read times out →
   respawn, rather than a cross-mutant verdict mix-up.

**Conclusion:** mutato is **not** vulnerable to the peer engine's exact bug.

### The confirmed gap: a Survived verdict does not prove the covering tests ran

The dangerous residue is not `ActiveId == 0` — it is a RUN that **matches zero (or a strict
subset) of its requested covering uids** and still scores Survived. Path:

- The RUN carries the covering uids (`Orchestrator.cs:534`). Each host selects the runnables
  whose id matches, and **silently skips any uid it doesn't recognise**
  (`TUnitDirectWorker.cs:173` `if (!byId.TryGetValue(f[0], out var r)) continue;`; MTP/xUnit/
  VsTest filter by uid similarly). No host tracks how many requested uids failed to match.
- If the selected set is empty (test-id drift between the coverage pass and the run worker —
  a data source whose row count differs, a discovery-order/id-format skew), the loop runs
  **zero** tests → `passedR = 0, failedR = 0` → `RES id 0 0 0`.
- The orchestrator's verdict is `failed > 0 || cancelled ? Killed : Survived`
  (`Orchestrator.cs:576`). Zero-failure, not-cancelled ⇒ **Survived** — a mutant that no test
  ever exercised, scored as a clean survivor.

**The passed-count is discarded.** RES is `RES {id} {passed} {failed} {cancelled}`; the
orchestrator parses `f[3]` (failed) and `f[4]` (cancelled) but **never reads `f[2]`
(passed)** (`Orchestrator.cs:570,576`). So it *cannot* notice that a "survivor" passed fewer
tests than were requested.

**What defends this today is determinism, not an assertion.** Coverage and run use the same
discovery in the same worker binary, so ids match in practice (tunit-direct: `{cls}.{name}#{rIdx}`,
`TUnitDirectWorker.cs:398`; the platform hosts reuse the framework's stable case ids). That is
exactly the peer engine's "saved by an accidental invariant that was nowhere enforced."

**Partial existing guard — MTP only, and only a rerun trigger.** `MtpWorker.cs:258-268`
already encodes the right invariant in prose — *"a genuine survivor PASSES every requested
covering test"* — and reruns without fail-fast when `rsink.Passed < requested`. But (i) it
exists to defeat the TUnit `--fail-fast` result-drop race, not the uid-drift case; (ii) it is
a **rerun trigger, not a final gate** — if `Passed < requested` persists after the rerun (e.g.
0 matches), it still emits `RES id 0 0 0` → Survived; and (iii) the other three warm hosts
(`TUnitDirectWorker`, `XunitV3Worker`, `VsTestWorker`) have **no** count comparison at all.

The team already reasons about this exact failure class on the **cold** path — the unfiltered
full-suite run is chosen specifically because a rejected class filter "would run nothing and
exit 0, scoring every cold mutant Survived" (`Orchestrator.cs:620-626`). The warm path lacks
the equivalent defense.

**Recommended assertion (the ticket's "add it if implicit"):** promote the count invariant to
a **shared, host-agnostic final gate in the orchestrator**, where `m.CoveringTests` is already
known (`Orchestrator.cs:447`). On a would-be Survived verdict (`failed == 0 && !cancelled`),
require the passed count (`f[2]`, currently unused) to account for every requested covering
test; a shortfall means some covering test silently didn't run → **do not score Survived**
(rerun once, else flag as an error / re-queue, never a clean survivor). The predicate needs
care — legitimately-skipped tests and dynamic data-row drift mean it should be
`passed + skipped == requested` rather than strict equality — which is why this is a downstream
fix task, not a one-liner, but the direction is unambiguous. Defense in depth beats the current
single-host, rerun-only partial.

---

## (b) Stale-mutant handoff race

### The signal is in-memory, never file/timestamp-gated

There is no `LastWriteTimeUtc` gate anywhere on the activation path. Two mechanisms, both
immune to the coarse-granularity worry the ticket raises:

- **Warm hosts:** `MutantContext.ActiveId = id` writes the process-global `int[1]` cell
  directly (`TUnitDirectWorker.cs:187` et al). The runtime copies injected into the target,
  the host, and `Mutato.Testing` all **alias the same corlib cell** via the AppDomain
  rendezvous (`MutantContext.cs:31-115`) — no file, no serialization, no mtime.
- **Cold path:** each cold (`.cctor`) mutant is its **own fresh subprocess**; the orchestrator
  sets `MUTANT_ACTIVE_ID` per process (`Orchestrator.cs:645`), read **once** in the static ctor
  (`MutantContext.cs:82`). Zero cross-mutant sharing — immune by construction.

### The switch never overlaps test execution

At ~7 ms/mutant, the worry is a test observing a switch mid-flight. It cannot, because the
switch is *between* RUNs, when no covering test is running:

1. The warm loop is `while ((line = ReadLine()) …)`; a RUN fully `await`s its test loop and
   runs the `finally` (reset `ActiveId = 0`) **before** returning to `ReadLine`
   (`TUnitDirectWorker.cs:209-256`). The next RUN's `ActiveId = id` therefore executes with no
   test in flight.
2. **Within** a RUN, `ActiveId` is constant — set once, reset once. If the framework runs the
   covering tests in parallel (MTP/xUnit collections), every thread reads the *same* stable id;
   parallelism inside a RUN is safe. `int` reads are atomic, and the task-scheduling edges
   (await / thread start after the write) provide the happens-before, so no torn or stale read.
3. **A test that could straddle a switch forces a process exit, not progression.** The per-test
   watchdog cancels, poisons the deadline (`ArmDeadline(1)`), and if the wait is still stuck
   after a 500 ms grace calls `Environment.Exit(87)` → orchestrator respawns
   (`TUnitDirectWorker.cs:221-230`; `MtpWorker.cs:232-237`). So there is **no path** where a
   zombie test from mutant *X* is still alive when mutant *Y*'s `ActiveId` is set — either the
   test completes/cancels first, or the process dies.

**Conclusion:** the handoff is immune to both the file-mtime gate the ticket names and the
in-memory mid-switch race. No guard to add.

---

## Disposition summary

| # | Finding | Disposition |
|---|---------|-------------|
| (a) | No literal *no-mutant-active* mode: single `ActiveId` cell, unconditional set, `finally`-reset, ids ≥ 1, covered-only RUNs, id-matched RES | **already-handled** (structural) |
| (a) | **A Survived verdict does not prove the covering tests ran.** Hosts silently skip unmatched uids; a zero-/subset-match RUN scores Survived; the orchestrator discards the passed-count (`f[2]`). Guarded only by id-scheme determinism; MTP's `Passed < requested` is a rerun trigger on one host, not a final gate | **CONFIRMED GAP** → downstream task |
| (b) | Handoff is in-memory (warm) / per-subprocess env (cold), never file/timestamp-gated; switch is between RUNs with no concurrent test; straddling tests force exit+respawn | **already-handled** (immune) |

### Confirmed gap for the downstream execution map

**G-100: Enforce "a survivor passed every requested covering test" as a host-agnostic final
gate.** Add the passed-count (`f[2]`) to the orchestrator's warm verdict at
`Orchestrator.cs:576`: a would-be Survived (`failed == 0 && !cancelled`) whose accounted-for
tests (`passed + skipped`) fall short of `m.CoveringTests` must not score Survived — rerun once,
else flag/re-queue. Generalises `MtpWorker`'s single-host, rerun-only partial and the cold-path
"run-nothing → false-Survived" reasoning into one gate covering all four warm hosts. Cheap
(compares two ints already in hand); the only care needed is the skipped-test / dynamic-data-row
tolerance in the predicate.

*No new pre-emission machinery, no `Equivalent`-style status — a single count comparison at the
verdict site, consistent with #96–#99's "cheap targeted guard" conclusion.*
