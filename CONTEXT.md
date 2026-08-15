# Mutato

Mutation testing engine for .NET: it compiles mutant schemata into the target via the
csc/fsc front-ends, then scores each mutant by rerunning its covering tests in warm
worker processes (or cold one-shots) and reports which survived.

## Language

### Scoring

**Verdict**:
The engine's final judgement on one mutant — Killed, Survived, or a fabrication-free
refusal to say (Pending). Owned by the run's ledger; a verdict never moves without a
cold second opinion.
_Avoid_: result, outcome, status

**Baseline**:
A test's unmutated duration, recorded once by the coverage pass. Every budget term is
arithmetic over baselines.

**Budget**:
The clock a mutant is judged against — sized from the baselines of its covering tests,
floored and ceilinged, and never adjusted afterwards. Tight by design: a hang dies in
seconds, and a budget that cannot grow cannot be inflated by the thing it judges.
_Avoid_: timeout (that is the `--timeout` ceiling, one input to the budget)

**Coop-timeout**:
A kill scored because a rerun overran its budget and the cooperative guard stopped it —
the one verdict kind that can be fabricated by a sick worker rather than earned by the
mutant.

### Worker health

**Warm worker**:
A long-lived test-host process serving many mutants' reruns in one lane. Fast, but its
health is an assumption the engine must police rather than trust.

**Excess**:
What a completed rerun cost beyond its prediction (elapsed minus summed baseline). The
raw health signal for a warm worker: healthy excess is per-run fixed overhead plus
noise, whatever the suite's size.

**Drift**:
A sustained, worker-wide growth in excess across reruns of identical work — a property
of the worker, never of a mutant. Drift charged to mutants fabricates kills; the engine
recycles the worker instead.
_Avoid_: slowdown, degradation (too generic — drift is specifically sustained and
worker-scoped)

**Drift detector**:
The per-worker watch on excess from completed reruns only. Non-completed runs teach it
nothing, so a hanging mutant cannot influence it.

**Timeout burst**:
Consecutive coop-timeouts on distinct mutants in one worker — the drift signature in
the regime where the budget ceiling sits too close to healthy cost for completed runs
to reveal drift first. Distinct mutants is what separates a sick worker from one
genuinely hanging mutant.

**Recycle**:
Deliberately retiring a warm worker (drift, timeout burst) and continuing its lane in a
fresh process. Distinct from a **respawn**, which replaces a worker that died.

**Requeue-once**:
Re-scoring a burst's mutants exactly once in the fresh worker. A real hang re-times-out
and keeps its Killed; the single retry is what keeps a burst from fabricating and a
hang from looping.

### Reporting

**Trust note**:
A run-level annotation naming anything that qualifies how far the printed score can be
trusted (audits, recycles, requeues). The anti-invisibility surface: the engine never
absorbs a health event silently.
