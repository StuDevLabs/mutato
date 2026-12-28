# Mutato

Mutation testing engine for .NET: it compiles mutant schemata into the target via the
csc/fsc front-ends, then scores each mutant by rerunning its covering tests in warm
worker processes (or cold one-shots) and reports which survived.

## Language

### Run setup

**Target**:
A project under mutation: its compilation goes through csc-mutato or fsc-mutato and its mutants are what a run
scores. A run has one or more (`projects`, ADR 0002).
_Avoid_: source project, project under test

**Suite**:
A test project a run builds and runs against its targets (`test-projects`). A run has one or more, scored one
after another; a mutant an earlier suite killed is not run by a later one (ADR 0002).
_Avoid_: test assembly (that is the suite's build output, `--test-assembly`)

**Reach**:
A suite reaches a target when the target is in the suite's `ProjectReference` closure. A suite tests every
target of its run that it reaches; nothing declares the pairing (ADR 0002). A reference marked
`ReferenceOutputAssembly="false"` is no part of that closure: it orders the build, and the suite never loads
what it builds.

### Scoring

**Verdict**:
The engine's final judgement on one mutant — Killed, Survived, or a fabrication-free
refusal to say (Pending). Owned by the run's ledger; a verdict never moves without a
cold second opinion.
_Avoid_: result, outcome, status

**Baseline**:
A test's unmutated duration, recorded once by the coverage pass. Every budget term is
arithmetic over baselines.

**Test selection**:
The tests a run lets decide verdicts: by class (`--test-class`, `--exclude-test-class`, #548), less single tests
(`--exclude-test`, whole methods, never one row, #1037) and categories (`--exclude-test-category`, as the framework
itself reports them). Mutato matches the patterns itself, never by translating them into a framework's filter language, so the coverage pass, every
warm rerun and every cold run use the same tests on every host; a framework told on its command line (the MTP
host, a bare cold exec) is handed only the exact class and method names the selection resolved to, and the categories. A test outside it never covers a
mutant, so it can never kill one. Part of a run's setup in the **run history**, so a verdict decided under
one selection is reused only under the same one.
_Avoid_: test filter (that is a framework's own syntax), scope (`--filter`/`--files`/`--since` scope the mutants)

**Excluded files**:
Source files a run never mutates (`--exclude-files`, config `exclude-files`): a repo's standing word that its checked-in
generator output isn't its code. Not part of the scope: a run with only exclusions is still unscoped (a detached run
still defaults to the branch's changes, an unscoped run that reaches nothing is still refused), and a `--files` on the
command line replaces the config's `files` but leaves its exclusions in force. Counted in the build summary beside
`[ExcludeFromCodeCoverage]`.
_Avoid_: negated `files` patterns (`!glob`)

**Scope**:
The code a run mutates: what its selectors name, narrowed further by `--since`. The report and the score cover only
the scope.
_Avoid_: filter (that is one option that writes selectors)

**Selector**:
One entry that names code for a scope: a type, namespace or member (`--filter`), or a source file with an optional
line range (`--files`). It stands for a set, never for "the first match", and one that names nothing stops the run
rather than leaving it empty (ADR 0005).
_Avoid_: filter, pattern

**Owner**:
The member a mutant belongs to as a reader sees it: a lambda or local function belongs to the member it is written
in, an initializer to its field or property. A member selector takes everything its owner holds.
_Avoid_: enclosing method, containing method

**Budget**:
The clock a mutant is judged against — sized from the baselines of its covering tests,
floored and ceilinged, and never adjusted afterwards. Tight by design: a hang dies in
seconds, and a budget that cannot grow cannot be inflated by the thing it judges.
_Avoid_: timeout (that is the `--timeout` ceiling, one input to the budget)

**Coop-timeout**:
A kill scored because a rerun overran its budget and the cooperative guard stopped it —
the one verdict kind that can be fabricated by a sick worker rather than earned by the
mutant.

**Await guard**:
The weave that routes every wait on a task in target code (`await`, `.Wait()`, `.Result`,
`.GetAwaiter().GetResult()`) through the mutant's deadline, so a mutant that never completes
a task unwinds in-process when its budget runs out instead of costing a hard kill and a
respawn. Not reached: an await with `ConfigureAwaitOptions.SuppressThrowing` swallows the
guard's exception and runs on, though the run still scores as a timeout if no test fails.
Adds no mutant; inert unless a mutant is active. `--no-await-guard` turns it off. The
backstop also turns it off, file by file, where a source generator copies a guarded body into
code that doesn't compile with it (a sync twin, #564).

### Worker health

**Warm worker**:
A long-lived test-host process serving many mutants' reruns in one lane. Fast, but its
health is an assumption the engine must police rather than trust. The process is the
suite's own test app (`dotnet exec tests.dll`) with mutato's **agent** as a startup hook
(ADR 0003): the suite's runtime, dependencies and settings, mutato as the guest.
_Avoid_: mutato worker process (the process is never mutato's)

**Agent**:
The worker side of mutato (`mutato-agent.dll`, src/Mutato.Agent), loaded into the suite's
own process as a .NET startup hook. It serves the worker protocol and drives the suite
through a **driver**, a per-framework-family assembly compiled against that family's
oldest supported version that binds the suite's own copy of the framework.

**Cold one-shot**:
A fresh process scoring exactly one mutant against the whole suite. A correctness route,
never a speed route — it exists for the mutants a warm lane cannot judge (`.cctor`
bodies and the private helpers only they reach, lazy static initializations such as
`F ??= …`, mutants covered outside any test context, first-touch rechecks), and it is the
structurally more expensive way to score anything else: it pays process startup plus the
whole suite where a warm rerun pays a filtered subset plus milliseconds. Cold beating
warm on wall is therefore a symptom that the warm lane is sick, not a routing
opportunity (#299).
_Avoid_: cold lane (as a performance mode — it is not one)

**Folder copy**:
The copy of the tests' output folder a test process starts in (#880), beside it at the same depth. No test process
runs in the build output itself. The coverage pass, each **cold one-shot** and each fresh worker get a copy no other
process has run in. **Warm workers** share one copy unless the coverage pass saw the suite write into its folder;
then each gets its own. A fresh process is a clean slate on disk as well as in memory.
_Avoid_: sandbox, isolated folder

**Test slot**:
What one live test process has to itself besides its **folder copy**: a number from 1 that no other live one has, in
`MUTATO_WORKER_ID`, and a temp directory, in `TMPDIR`, `TMP` and `TEMP`. Both go when the process exits.
_Avoid_: worker index (cold one-shots and the coverage pass have one too)

**Collision**:
A test failing because another test process holds something the machine has one of: a `.received.` file or a port. A
warm worker runs a test that found its port taken again itself; a kill that still names one is provisional, and is
decided again after the sweep with nothing else running.
_Avoid_: conflict, interference

**Precompiled suite**:
The tests' output folder after crossgen2 has compiled its assemblies to native code (ReadyToRun), between the
build and the coverage pass. Every warm worker and cold one-shot of the run then starts from that code instead of
JIT-compiling the same methods again: a fresh process's cost is its JIT, not its start. Only optimized assemblies
are compiled (packages, a Release build's own, and the code under test, which mutato compiles optimized by default);
a Debug build is left to the JIT, so it runs as it always has.
An image keeps its IL, so what runs is unchanged. Images are cached across runs by content. `--no-precompile` turns
it off.
_Avoid_: pre-JIT, warm-up (no process is started early: see the warm spare pool that wasn't)

**Reading**:
What one worker run of a mutant's tests says: which passed, which failed first and how, or no answer at all. Not a
**verdict**. A warm worker can hold what an earlier mutant left, and a busy machine can slow a run past its budget, so
some readings are taken again before one is believed. How a verdict's reading came about (which re-reads and
re-decisions it went through) is its **path**, the start of the report's status reason.
_Avoid_: result (says neither which), verdict (for a single run)

**Prior**:
What is known of a mutant before it is read, from coverage and the **run history**: its route, whether its hits are
off-flow, how last run scored it and which tests killed it. A prior never scores a mutant. It says how much a reading
of it needs to be believed.

**Cold handover**:
A sweep leaving a mutant for a **cold one-shot** to decide: from the start by its route, after a warm reading only the
whole suite can settle, or because the second unmutated pass found it first-touch. A mutant is handed over once,
whoever asks, and its warm verdict is withdrawn when it goes.

**Off-flow hit**:
A coverage hit where its test's async flow doesn't reach (a pool thread under
`ExecutionContext.SuppressFlow`, a timer), on a host that runs one test at a time and so knows
which test is running. It is attributed to that test, and its mutant is scored warm with no cold
one-shot. A kill by a test that reached the mutant only off its own flow, or one that names no test, is read a second
time in a fresh worker: work an earlier test left running could have caused it. A kill by a test that also reached it on
its own flow stands like any other. A hit with no test running stays `*`,
outside any test context, and still owes the cold one-shot, unless it is a **fixture hit**.
_Avoid_: star hit (that is the hit with no test running)

**Fixture hit**:
A coverage hit while the in-process xUnit v3 host builds or disposes a class or collection fixture, when no test case
is running. Every run of the tests that share the fixture builds it again, so the hit is credited to each of them, and
its mutant is read warm like any other: a warm run of those tests builds the fixture with the mutant active, and a kill
there stands. What the fixture's code keeps for the process is still found as for any test (a static initializer is a
**type-init hit**, a cache the first-touch scan finds). An assembly fixture's hit stays `*`: no tests short of the
whole suite share it.
_Avoid_: startup hit (code no test runs, which stays `*`)

**Set-up carrier**:
The test MSTest or TUnit runs class or assembly set-up inside: the first test of a class with `[ClassInitialize]` or
`[Before(Class)]`, or the run's first test when the suite has `[AssemblyInitialize]`, `[Before(Assembly)]` or
`[Before(TestSession)]` (or their `[BeforeEvery]` forms). The framework reports the test started before the set-up runs,
so the set-up's hits are recorded as that test's. The worker credits what a class's carrier reached to every test of the
class, and what the run's carrier reached also to `*`, as an assembly **fixture hit** is: a later test that checks what
the set-up built then covers it. Which tests carry set-up is read from the test assembly's metadata, and the carrier's own
code is credited along with the set-up's, which costs time on its mutants but never a false survivor.
The set-up also runs on the carrier's clock, so the coverage pass times each carrier, and every test that may carry the
set-up in a later run gets that time on its budget: a slow `[ClassInitialize]` is not a test overstaying.
_Avoid_: first-test hit

**Type-init hit**:
A coverage hit while the target's type initialization runs (#825): a static field or property initializer, or a static
constructor body, which csc-mutato brackets so the runtime can tell. What that code builds is kept for the process, so
every later test that only reads it runs the code's result without being credited with it:
`static readonly Options Default = new()` runs each instance initializer once, under whichever test reads `Default`
first. Its mutant runs warm first on the tests it has, as a mutant also hit outside any test does, and one that survives
them gets the cold one-shot, whose whole suite includes the readers. A mutant the first-touch scan finds (its code runs
only once per process) is left to that scan, so while the second unmutated pass is still running beside the sweep, a
type-init mutant waits for it and the other warm mutants run first. Not bracketed: the test assembly's own statics, F#
targets, and lazy caches (`Lazy<T>`, `??=`), which aren't type initialization.
_Avoid_: cctor mutant (that is code written in the initializer, routed cold by name)

**Clean replay**:
After a warm kill, its failing test run again alone in the same worker with no mutant active (#568). A failure
there means the worker fails that test whatever runs, usually because an earlier mutant was active while a cached
object was first built, so the worker is replaced and the mutant re-decided in a fresh one. After a kill decided in a
fresh worker, a failure means the mutant left the worker failing its own killer: the verdict stands and the worker is
replaced before the next mutant runs in it. Skipped for a kill the run history saw last run by the same test, and for a
test that fails when run twice alone in a fresh worker with no mutant active. `MUTATO_CLEAN_REPLAY=0` turns it off; a
warm kill recorded then names no test, so no later run reuses it or skips its replay.
_Avoid_: kill recheck (the off-flow, warm-first and survivor rechecks re-run the mutant, not the test)

**Unstable test**:
A test that both passed and failed with no mutant active in processes no mutant had run in (#1118): in the second
unmutated pass, in the two runs alone that vet a failed **clean replay**, or as part of the whole suite. Usually it
calls something outside the process that a mutation run wears out, such as a public service that limits its callers. Its
kills say nothing about the mutants, and its clean replays pass and fail by luck. After the sweep, each kill that quotes
a failure such a test, or another test of its class, gave with no mutant active is decided again on the mutant's other
tests. If none of them kills it, the tests left out run in fresh workers with the mutant and without it, in turn, up to
three times: passing with it means it survived, failing only with it every time confirms the kill, and anything else
leaves an **unconfirmed kill**. A failed clean replay alone doesn't make a test unstable, since a mutant may have
poisoned the worker.
_Avoid_: flaky test (nothing says it fails at random: a live service can refuse every call after the first hundred)

**Unreached survivor**:
A warm survivor whose own mutation point didn't run while it was active (#569), in any of its passing covering tests or
in some of them. Those tests reached the point in the coverage pass, but the worker held what that code builds (a
pattern cache, a table filled on first use, a memo) from an earlier mutant's run, so they passed without running it:
passes that tested nothing. The runtime notes when, and in which test, the active mutant's `IsActive` call runs, and such a
survivor is read again in a fresh worker, where the mutant is active before anything is cached; a kill there is vetted
as the survivor read of last run's kill is (see Reused verdict). One whose point ran in none of its tests in a fresh
worker either (that read, or its first run when that was already in a fresh worker) has the wrong covering tests, since
no cache answered there: a host that credited the point to a neighbouring test (#855), or a test that reaches it only
after another ran. A cold full-suite run decides it. It catches what the first-touch scan can't: a cache
keyed on input, which other tests keep reaching, and a suite the scan stands down on. First-touch mutants left warm
over the reroute budget have their own read (see First-touch read). Not caught: a point that runs on every call while
only its effect is cached (#599). `MUTATO_UNREACHED_RECHECK=0` turns it off.
_Avoid_: uncovered (coverage did see it), not reached (a kill whose point didn't run stays a kill)

**First-touch read**:
A survivor among the first-touch mutants the scan left warm over its reroute budget, read again in a fresh worker
(#701). Its own covering tests are whichever filled the cache first, often one, and seldom the one that would see the
mutant, so the read runs every test covering a warm mutant in its source file. A kill there is vetted as the survivor
read of last run's kill is, and the file's tests must also pass in the read's order in a worker of their own with no
mutant active (once per file): one test can fail after another where a test the read left out would have reset what
the first left behind (Humanizer's Vocabularies tests, in some orders). If they don't, the read is void and the warm
pass stands. A kill that passes counts, and is kept in the history without its test, since it rests on tests outside
the mutant's covering key: it is read again rather than reused. A survivor stays unverified, out of the score: a suite
whose tests depend on what ran before them passes a subset in a fresh worker that the whole suite fails.
`MUTATO_FIRST_TOUCH_READ=0` turns it off.
_Avoid_: first-touch recheck (that is the second unmutated pass)

**Run trace**:
The JSON-lines record of what one run did and when: phases, workers, warm readings, cold attempts.
Written only by the orchestrator and off unless asked for, so a test process never sees it. Observes a
run and never decides anything in it (docs/TRACING.md).
_Avoid_: event log, telemetry

**Run history**:
What earlier runs learned about each mutant, kept in the user's cache and shared by every worktree of a clone
(CI keeps it with its own cache step): its verdict and, for a kill, the test that scored it. Runs merge into
it and never replace it; what no run has seen for 90 days ages out. Mutants are keyed by what they are (file, member, operator,
the source lines of their span), never by line number or catalog id; tests by display name, never by uid,
which can carry the checkout path. It decides which test runs first (#501), and, only under `--reuse`, lets a
survivor stand without a re-run (a **reused verdict**, #502), for which it keeps the covering tests each survivor has
survived, by a hash of each one's class, name and code. It also keeps the second
unmutated pass's answer per build of the tests, a **remembered recheck** (#549).
_Avoid_: baseline (that is a test's unmutated duration), cache (the instrument cache is a build artifact)

**Remembered recheck**:
The second unmutated pass's answer (the suite ran twice clean, and these mutants only run on first touch), taken
from the run history instead of running the pass. Kept against a fingerprint of every file in the tests' output
directory, so any change to the tests, the code under test or a package copied there runs the pass again; a package
loaded from elsewhere (a shared framework other than the one mutato runs on) isn't in it. The first-touch set spans
every mutant instrumented in that build, and `--filter`, `--files`, `--exclude-files` and `--since` change what is
instrumented, so they change the fingerprint too. Taken only by the default recheck, after two clean passes in a row under that build, never once one has failed, and the pass still
runs one run in five. Named as such in the run's notes and on the trust banner.
Each mutant a pass found first-touch only also gets a **first-touch mark** in the run history (#611), kept against its
own member and the whole suite by name and code: a run's first-touch set is its pass's answer plus every mark that
still holds, since which test fills a cache first, and so what the pass sees, can change between runs.
_Avoid_: skipped recheck (that is the default standing down on a slow coverage pass)

**Known killer**:
The test a mutant's run history says killed it. A warm run puts it first; a cold one-shot tries it alone in a
fresh worker started with the mutant active, before paying for the whole suite. It counts only on a clean
failure, and only if the test passes alone with no mutant active, so a test that depends on what ran before it
is never mistaken for one.

**Cold probe**:
A cold one-shot's first try when no known killer names one: in fresh workers started with the mutant active, the
test that has killed most mutants of its type this run alone, then the rest of the tests covering its type, which stop
at the first failure. A kill there counts only under the known-killer rule, and anything else falls through to the
whole suite. Tried only where a cold run costs many more worker starts than a known killer needs, since a try costs
several and a miss delays the cold run; shelved once most of its tries miss.
_Avoid_: cold runner, direct cold host

**Reused verdict**:
A survivor or hang taken from the run history instead of re-run, only when the run asks for it (`--reuse` or
`"reuse": true`; off by default, since it can't see a change elsewhere in the code under test): same key, same code in the rest of the
mutant's own member (a method, property or field, with its lambdas and local functions), no covering test it hasn't
survived before under the same name and code (their IL and what it reaches in the test code), same route (warm, warm-first or cold), same verdict epoch and host,
the same test selection, and for a mutant any test can reach, the same suite.
A survivor whose covering tests are partly new or changed is a **narrowed survivor**: it runs against those tests alone,
any kill there is a kill, and passing them makes it a survivor of all its tests, the history standing for the rest. A
test that no longer covers it doesn't matter. A test that shares its class and display name with another always counts as
changed. Narrowing needs the tests to decide the mutant on their own, so all of them run for a mutant hit off its test's
flow, in a suite whose second unmutated pass failed, on the mutant's recheck turn, and wherever the few tests end in
anything but a clean pass or a kill whose test passes with no mutant active. A mutant any test can reach (cold or
warm-first), a first-touch one and one several suites decide are reused only with all their covering tests unchanged.
A kill is never reused, since a wrong one inflates the score: its known killer runs first. A hang, which costs a timeout
and a worker, needs the same covering tests and three in
a row, since a busy machine can fake one, or two when each ran at least five times its tests' unmutated time, which
no busy machine has come near, or crashed the worker on its own, as a stack overflow does (#612); nothing that has flipped between survived and
killed under its current covering tests is reused; and a rotating twentieth of what could be reused is re-run each run as a check. Named as such
in its status reason and on the trust banner, because it was not observed in the run that reports it.
A kill of a mutant that survived last run is read a second time in a fresh worker, so a lane's leftovers aren't
recorded as a flip. A survivor of a mutant last run saw killed under the same code and tests is read
again in a fresh worker too (#611), so a cache a lane filled first doesn't turn a kill into a false survivor. Its kill
stands only if the failing test passes with no mutant active, in that worker or alone twice in a new one (the clean
replay's vet); otherwise a cold full-suite run decides, and the history keeps that as a cold verdict.
A run that reuses verdicts last run over 30 days ago suggests a periodic full run (without `--reuse`), since reuse can't see
package versions or files the tests read.
_Avoid_: cached verdict

**Verdict epoch**:
The number every reuse rule compares in place of mutato's build (`VerdictEpoch.Value`, stored as `epoch-<n>`, #668), so a
new build keeps what the last one learned. It is bumped by hand when a change can alter the verdict of a mutant whose key
the change leaves alone: a guard, a host, a budget, how a kill or hang is classified, what the rewriter emits around an
existing mutant. A change to the mutants themselves needs no bump, since it changes their keys. A Cli.Tests guard pins a
hash of the source in that scope (`tests/Cli.Tests/VerdictSource.cs`, without comments or layout) and fails until the
author updates the pin and decides on the bump.
_Avoid_: engine version (the build's informational version, which carries the commit: it stays in the report and the
trace, out of the history's keys)

**Prediction**:
What one healthy rerun of a mutant's covering tests should cost — their baselines plus
the overhead of dispatching that many of them. Fixed before any mutant runs, so nothing
a mutant does can move it.
_Avoid_: summed baseline (that is one of the two terms; alone it under-predicts a wide
covering set in proportion to how wide it is)

**Excess**:
What a completed rerun cost beyond its prediction. The raw health signal for a warm
worker: healthy excess should be noise, whatever the size of the covering set. It is
not, and the residual is not width (#329): a worker's FIRST completed run pays
first-touch cost a second time in a second process, and contention scales every run
alike. At one lane no run clears the tolerance band; at eleven, five do.

**Drift**:
A sustained, worker-wide growth in excess across reruns of identical work — a property
of the worker, never of a mutant. Drift charged to mutants fabricates kills; the engine
recycles the worker instead.
_Avoid_: slowdown, degradation (too generic — drift is specifically sustained and
worker-scoped)

**Drift detector**:
The per-worker watch on the GROWTH in excess across completed reruns only, net of the
growth the covering sets' own widths explain. Growth, not height: a flat excess however
high is contention, and recycling is the wrong remedy for it. Non-completed runs teach it
nothing, so a hanging mutant cannot influence it, and neither does a worker's first
completed run — that one is a measurement of process startup.

**Bind recurrence**:
One assembly name coming back unresolved over and over in a single worker. The
mechanism-specific counterpart to drift: nothing caches a failed bind, so every
reflection touch re-fails and the runtime pins an exception per attempt, which is what
made reruns get slower. The recurrence is the signal, never the raw miss count — a
first miss is ordinary, because discovery fires before the host has loaded the test
closure. Report-only; the drift detector still owns recycle.
_Avoid_: failed bind, unresolved bind (a single one is normal and says nothing)

**Contention squeeze**:
Budgets sized on a quiet machine and spent on a busy one, so healthy reruns overrun and
coop-timeouts are fabricated. A property of the machine — not of a worker and not of a
mutant, which is what separates it from drift and why recycling is the wrong remedy: it
spends more of the resource that is already short. Its remedy is requeue-once.

**Timeout burst**:
Consecutive coop-timeouts on distinct mutants in one worker — the drift signature in
the regime where the budget ceiling sits too close to healthy cost for completed runs
to reveal drift first. Distinct mutants is what separates a sick worker from one
genuinely hanging mutant.

**Recycle**:
Deliberately retiring a warm worker (drift, timeout burst) and continuing its lane in a
fresh process. Distinct from a **respawn**, which replaces a worker that died.

**Requeue-once**:
Re-scoring a coop-timed-out mutant exactly once, later in the sweep. A real hang
re-times-out and keeps its Killed; the single retry is what keeps a squeeze or a burst
from fabricating and a hang from looping. Placement at the tail is the work — it is also
what rescues a target with seconds of one-time cost, where the first mutant in every
lane can time out on the opening rerun alone and the retry lands in a now-warm worker.
With other lanes running, a retry that times out again doesn't keep its Killed: it goes
to the **alone re-score**, since a neighbour's mutant can still be there (#854), unless
no test of the mutant's own had started, which keeps its Killed even beside a spin. A
deadline guard's kill gets no retry: beside other lanes it goes to the alone re-score
on its first reading.

**Alone re-score**:
The pass after every warm lane and cold run is done that reads each held timeout kill
again on one lane (#858, #854): a hard kill beside other lanes or before any test of its
own started, a coop-timeout whose requeue timed out again, a deadline guard's kill, and
any of these while another lane's mutant spun (**spin**). Never a coop-timeout before any
test of the mutant's own started: alone that is no verdict, so it keeps its Killed. The reading alone decides the
verdict. It goes most doubtful first and stops after 5 in a row are killed again (hung,
failed a test, crashed), except for kills beside a spin, which it always reads and which
don't count. `trust` counts the held and the flipped. A held kill it stops before reading is
an **unconfirmed kill**: some are a busy machine's doing and nothing cheap says which, so it is
out of the score, `Ignored` in the JSON report, and not kept in the run history (#1024). A kill
only an **unstable test** made is one too.
_Avoid_: retry, second chance (requeue-once is the in-sweep retry)

**Spin**:
A warm lane's worker using at least 4x the cores the coverage pass kept busy, and never
under 2, while its active mutant's own code runs at least 100,000 times a second, in two
0.5 s samples in a row (#854). A mutant that keeps a thread pool's workers from parking
does it, and starves every other lane. A single-threaded loop, or a lane busy with the
suite's own threads, never counts.

### Reporting

**Trust note**:
A run-level annotation naming anything that qualifies how far the printed score can be
trusted (audits, recycles, requeues). The anti-invisibility surface: the engine never
absorbs a health event silently.

### Agent workflow

**Detached run**:
A run started with `mutato run --detach` (#641): it leads its own session and process group under a small
supervisor process, so it outlives the shell or agent that started it, and it returns its id at once. One at a
time per clone, by a lock every worktree shares. With no scope given (flag or config) it mutates only the working
tree's changes against the default branch; `--all` widens it. `mutato cancel` stops it as Ctrl-C would.
_Avoid_: background job, daemon (nothing stays running once the run ends)

**Run state**:
What a detached run says about itself in `.mutato/runs/<id>/status.json`: phase, progress, time left, scope, its
supervisor's pid and, once it has ended, the exit code and its meaning in words. Written only by the run's own
processes, always whole; every surface (`mutato status`, the MCP tools) only reads it. A run that hasn't ended but
whose supervisor is gone reads as failed.
_Avoid_: run status (that is one field of it, the phase)

**Mutant handle**:
A 12-hex name for one mutant that a later run gives the same mutant (#641), so an agent can write tests and then
recheck exactly the mutants it aimed at. A hash of the run history's own key for the mutant (file relative to the
repo, containing member, operator, the change, and the source lines its span covers with columns, plus an ordinal
among identical mutants in one member), taken over the whole build as those keys are, plus the target's assembly
name, as the history is kept per target: a linked file gives its mutant one handle in each target, whichever other
targets a run has. No line numbers and no test
code are in it, so adding tests or editing elsewhere in the file leaves it alone; editing the mutant's own lines
makes it a different mutant. The one edit elsewhere that moves a handle is adding an identical copy of a mutant
earlier in the same member: identical mutants are told apart only by order, so the copy takes the handle (a recheck
shows it found the handle somewhere else). Catalog ids, by contrast, are positions in
one build and move.
_Avoid_: mutant id (that is the catalog id, per build)

**Handle recheck**:
A detached run started for a list of mutant handles (`mutato recheck`, the `recheck` tool; #641): it mutates only the
files those mutants are in, with the command-line flags and scope of the run they came from (the config is read as it
is then), and its status gives each handle's verdict
before and now, with where it is now when that moved; a handle it has no result for is "gone" when its own code
changed and "outOfScope" when it didn't (every line its span covers, as the handle's key reads them), told from what
the recheck kept as it started. What an agent runs after
writing tests, instead of a fresh run; the
run history makes it quick.
_Avoid_: recheck on its own (that is the second unmutated pass, `--recheck`), rerun

**Untrusted verdict**:
A verdict mutato itself would not stand behind, listed apart from the survivors: a mutant never scored (Pending),
a kill inferred from a budget rather than a failing test (a coop-timeout or hang) or ended by a deadline guard, a
verdict the isolation audit got differently in another order, or a verdict decided warm on a mutant that only runs on
first touch. No test should be written against one.

### Emission

**Site**:
A place in source where a mutant could be emitted. The unit the operator set is measured
against — distinct from a mutant, which is what an operator actually put there.

**Blind site**:
A site no shipped, default-on operator keys on, so no mutant can land there however the
run is configured. A property of the operator set, never of a run.
_Avoid_: unmutated site (ambiguous with a site skipped by `--filter` or by coverage — those
are reachable sites the run declined, and the distinction is the whole point of the term)

**Reachable site**:
The complement — a site at least one shipped default-on operator keys on. An upper bound
on mutants, not a count of them: reaching a site is not the same as emitting there, and
the semantic-model gates (numeric operands, `System.Linq.Enumerable` symbols, void
returns) narrow it further.
_Note_: reachable is not the same as **covered by value**. Two operators at one site can be
killed by disjoint populations of tests, so a site being reached says nothing about whether
another operator there would be redundant (#357).

**Guard clause**:
An else-less `if` whose whole body is a single jump — `if (x is null) throw …;`,
`if (!Enabled) return;`. The emission unit `--guard-removal` deletes, and the shape that
provably cannot produce CS0161 when removed: the fall-through path it leaves is the one the
guard's own `if` already forced the compiler to accept.
_Avoid_: precondition (that is what a guard usually expresses, not what the shape IS — a
mid-algorithm early exit is the same shape and #357 measured no reason to score them apart)
