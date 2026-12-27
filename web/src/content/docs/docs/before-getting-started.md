---
title: Before getting started
description: Get your test suite ready for mutation testing. Use fast in-memory tests, a test framework Mutato runs in process, cancellable waits, and a lean set of tests.
---

Mutation testing runs your tests many times: once for every mutant each test
covers, in several worker processes at once. Whatever your suite does, it does
thousands of times over, in parallel, on a busy machine. That repetition works
like a stress test, so any weakness in the suite gets bigger:

- A test that takes 2 seconds and covers 300 mutants costs 10 minutes of the
  run.
- A test that fails one run in a thousand will fail somewhere in the run. The
  failure is read as a kill the mutant didn't earn.
- A timing margin that holds on an idle laptop can fail when every core is busy.

The faster and more deterministic your tests are, the faster the run, and the
more you can trust its verdicts. None of the advice on this page is specific to
Mutato: it is what makes a test suite good anyway. Mutation testing just makes
the cost of ignoring it hard to miss.

## Check a repo with `mutato doctor`

`mutato doctor` checks your test projects for the issues this page covers. Run
it before `mutato init`:

```bash
mutato doctor        # read-only: packages and test code
mutato doctor --run  # also runs each suite once, unmutated, and times it
```

The first pass builds nothing. It reads each test project's restored packages and
its test code, then reports:

- the test framework and version, and the host Mutato will run it on;
- libraries that matter under mutation testing: Verify (and whether it's new
  enough for its assert-only mode), browser automation, containers, and
  `FakeTimeProvider` without the hooks that guard it;
- code that makes runs slow or noisy: `Thread.Sleep`, `Task.Delay`, spin waits,
  disk access, `Process.Start`, real network calls, and test categories Mutato
  can't select by.

With `--run` (or a yes on a terminal), Mutato also builds the projects and runs
each suite once, unmutated, through its own baseline pass. It then reports:

- the tests over a second each;
- a suite that spends its time waiting rather than computing;
- tests that fail when the suite runs twice in one process;
- how much memory a test process needs.

For slow tests, the report includes an `exclude-test-classes` line you can paste
into your config.

Each finding is marked `✗` (a problem that would stop or mislead a run), `!` (a
warning: slower or noisier than it needs to be), `·` (a note) or `✓` (fine). The
command exits 1 when it finds a problem (or the `--run` pass can't finish) and 0
otherwise. It changes nothing
except restoring a project whose packages it needs to read.

### Hand it to your agent

The checks are written for a coding agent to act on. Before setting up mutation
testing, give your agent an instruction like this:

```text
Before setting up mutation testing, run `dnx --yes mutato doctor --run`
from the repository root. Fix the problems it reports and the warnings that are
cheap to fix, following https://mutato.dev/docs/before-getting-started/. Ask me
before moving slow tests to another project or excluding them. Run it again,
then run `dnx --yes mutato init --yes`.
```

## Fast, in-memory, repeatable tests

The best tests for mutation testing are plain unit tests:

- **In memory.** No disk, no database, no network. Use `MemoryStream`, an
  in-memory file system or repository, or a stub `HttpMessageHandler`. Tests
  that need a file should each get their own unique folder. Mutato's workers run
  at the same time, and tests that share a path interfere with each other.
- **No browsers, no containers.** Browser automation (Playwright, Selenium) and
  container-backed tests (Testcontainers) are valuable, but each run costs
  seconds. Keep them in their own test project and
  [out of mutation runs](#keep-slow-tests-out-of-mutation-runs).
- **Repeatable in one process.** Mutato keeps long-lived workers and reruns the
  same tests in them, mutant after mutant. A test that leaves static state
  behind (a cache, a singleton, a counter, a registered handler) can pass the
  first time and fail the second, whatever the mutant did. Unless the suite
  takes over a minute, Mutato runs it twice before it starts and names the tests
  that change their result. `mutato doctor --run` always does.
- **Reliable.** A flaky test fails under mutants it has nothing to do with, and
  each of those failures is scored as a kill. Fix it or leave it out.
- **Fast.** A test runs again for every mutant it covers, so a test's time is
  multiplied by the number of mutants it covers. Shaving 100 ms off a test that
  covers 500 mutants saves almost a minute per run.

## Choose a test framework Mutato runs in process

Mutato doesn't use `dotnet test`, `vstest.console` or a test host. Each worker
is your test project's own app, and Mutato drives your test framework inside it.
How cheap and how cancellable each rerun is depends on the framework and its
version:

| Framework | Recommendation | How Mutato runs it |
| --- | --- | --- |
| **xUnit v3** 3.x or 4.x | Recommended | In process, on the suite's own xUnit. Under 1 ms per rerun. Mutato owns xUnit's cancellation token, so a stalled test is cancelled about a second past its own time. |
| **TUnit** | Recommended | TUnit's own engine, in process. The `CancellationToken` TUnit injects into a test is Mutato's deadline. |
| **NUnit** 3.14 or later (4.x preferred) | Recommended | In process, without the VSTest adapter. A few ms per run. |
| **MSTest** 3.x or 4.x | Good | Native MSTest on MTP 2.3.1 or later in the 2.x series, with `testconfig.json` or the project's `RunSettingsFilePath`. Classic suites and unsupported MTP versions use the in-process VSTest adapter when deployed. |
| NUnit before 3.14 | Upgrade | The VSTest adapter in process: about 50–70 ms more per run. |
| **xUnit v2** | Good (v3 preferred) | In process, on the suite's own `xunit.execution.dotnet.dll` without the VSTest adapter. Sub-millisecond rerun overhead, though xUnit v2 gives tests no cancellation token. |
| MSTest 2.x | Upgrade | Runs, but Mutato's MSTest support is measured on 3.x and 4.x. |

**Do I need to move to Microsoft.Testing.Platform (MTP)?** Not for Mutato.
Moving `dotnet test` from VSTest to MTP can speed up your own runs. Mutato prefers
in-process framework hosts when available and uses native MTP for MSTest test apps
on supported MTP versions to preserve their runner settings. MSTest runs serially within each
mutation worker for coverage attribution, while workers run different mutants
concurrently. Mutato ignores MTP's `maximum-failed-tests` setting so a failure
cannot stop subsequent runs in the same worker. Mutato's MTP host needs MTP 2.x;
native MSTest needs MTP 2.3.1 or later in the 2.x series. An MSTest app on MTP
2.0 to 2.3.0 runs on the VSTest adapter instead, and `--host mstest` refuses it.

Each native MSTest run builds a fresh test application and discovers the suite
again, then stops at the first failing test, like the in-process hosts do. That
fixed cost grows with the suite: a few ms per run on a few hundred tests, about
50 ms on 3,500 tests with data rows. On the suites we measured, native MSTest took
10–40% more CPU than the same suite on the VSTest adapter, with about the same wall
time. If your MSTest app has no settings in
`testconfig.json` or `.runsettings` that change which tests run or how,
`--host vstest` trims that CPU.

One framework per test project: Mutato drives one host for each suite, so a
project that mixes frameworks may not run all of its tests.

## Make tests cancellable

When a mutant makes a test hang (a loop that never ends, a completion that never
comes, a timeout grown to an hour), Mutato stops it at a deadline sized from
the test's own baseline time. What happens next depends on the test:

- A test that **observes a cancellation token** stops where it waits, in
  process. The worker moves on to the next mutant at once.
- A test that **ignores cancellation** runs on until the deadline. If it's
  blocked in a wait nothing can interrupt, Mutato has to kill the worker and
  start a new one. On Polly, each of those cost about 2 seconds.

So pass your framework's token into every wait a test makes, and into the code
under test where it accepts one:

| Framework | The test's token |
| --- | --- |
| xUnit v3 | `TestContext.Current.CancellationToken` |
| TUnit | a `CancellationToken` parameter on the test method |
| MSTest | `TestContext.CancellationToken` (`TestContext.CancellationTokenSource.Token` on older 3.x) |
| NUnit 4 | `TestContext.CurrentContext.CancellationToken` |

```csharp
[Fact]
public async Task Publishes_the_order()
{
    var ct = TestContext.Current.CancellationToken;
    await bus.PublishAsync(order, ct);
    await consumed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
}
```

Mutato's own token, `MutationTesting.CancellationToken` from the optional
`Mutato.Testing` package, fires at the mutant's deadline on every host. That
includes NUnit and xUnit v2, where Mutato can't trip the framework's token for a
test already running. Link it with the framework's token in your wait helpers.
[Cooperative hooks](/docs/hooks/#5-the-cancellation-token--the-other-kind-of-hang)
shows how.

## Wait on signals, not on time

`Thread.Sleep(500)` before an assertion, `Task.Delay(100)` in a poll loop, "wait
up to 30 seconds for the flag": fixed waits do the most damage under mutation
testing.

- **Every run pays the full wait.** A 500 ms sleep in a test that covers 200
  mutants adds 100 seconds to the run, even when the code finished in a
  millisecond.
- **They turn mutants into flaky verdicts.** A mutant that makes the code a
  little slower beats the wait on one run and misses it on the next. Under the
  CPU load of parallel workers, margins that hold on an idle machine stop
  holding.

Wait for the thing itself instead. The code under test completes a
`TaskCompletionSource`, releases a `SemaphoreSlim`, writes to a `Channel` or
raises an event, and the test awaits that, with a generous timeout and the
test's token as the backstop:

```csharp
// Before: sleeps 200 ms every run, and still fails when the machine is busy.
worker.Start();
Thread.Sleep(200);
Assert.True(worker.Processed);

// After: returns the moment the work is done.
var processed = new TaskCompletionSource();
worker.Processed += () => processed.TrySetResult();
worker.Start();
await processed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
```

### Fake the clock with `FakeTimeProvider`

Some code waits on time itself: retries, backoff, timeouts, schedules, cache
expiry. There's no signal to wait for, so the test either sleeps for real or
the code needs a clock it can be handed. Since .NET 8, that clock is
`TimeProvider`. Take one in the constructor (`TimeProvider.System` in
production) and route timers, delays and `GetUtcNow()` through it. On older
targets, the `Microsoft.Bcl.TimeProvider` package provides the same type.

In the test, pass a `FakeTimeProvider` from
`Microsoft.Extensions.TimeProvider.Testing` and move time forward yourself:

```csharp
var time = new FakeTimeProvider();
var client = new RetryingClient(flakyHandler, time); // backs off 2 s, then 4 s

var call = client.SendAsync(request);
time.Advance(TimeSpan.FromSeconds(6)); // both backoffs pass instantly

await Assert.That(await call).IsEqualTo(expected);
```

A test of a 30-second retry policy now finishes in milliseconds, and it gives
the same answer on a busy machine as on an idle one. Time only moves when the
test says so.

Under Mutato, one more step pays off. A mutant that lengthens a delay (`2 s`
becomes `2 h`, or a backoff that never stops doubling) leaves a fake-clock test
waiting for a timer the test will never advance far enough to fire. Mutato's
timeout still kills that mutant, but only at the deadline, and it takes the
worker down with it. Wrap the fake in `MutationTimeGuard.Wrap` from the
optional `Mutato.Testing` package (`mutato init --hooks` adds it), and the
mutant fails the moment it asks for the inflated delay:

```csharp
var time = new FakeTimeProvider();
var client = new RetryingClient(flakyHandler, MutationTimeGuard.Wrap(time));
time.Advance(TimeSpan.FromSeconds(6)); // keep driving the original fake
```

Outside a mutation run the wrapper passes everything through, so it can stay
in place. [Cooperative hooks](/docs/hooks/) explains how it decides what
counts as inflated.

## Don't spin the CPU

A busy-wait (`while (!done) { }`, `SpinWait.SpinUntil`, a tight retry loop) or a
test that runs work across all cores is harmless when you run the suite once:
it finishes fast and the machine is otherwise idle. Under mutation testing,
Mutato runs a worker per physical core, each rerunning tests. A test that keeps
one core busy waiting, or four cores busy computing, competes with every other
worker. The result is CPU starvation: tests run slower than their baseline,
deadlines pass, and mutants are killed by timeouts that never reproduce.

Block instead of spinning (`ManualResetEventSlim.Wait`,
`SemaphoreSlim.WaitAsync`, awaiting a task), and keep parallel stress and load
tests out of mutation runs.

## Give parallel workers their own ports

Mutato runs your suite in several processes at once. Each gets its own temporary
directory, and
[its own output folder where the suite writes there](/docs/troubleshooting/#flaky-verdicts-or-tests-failing-on-the-second-baseline-pass),
but they all share the machine's ports. A test that listens on a fixed port
fails when another worker is running it too.

Let the system pick a free port by listening on port 0. Where a test needs a
known port, offset it by `MUTATO_WORKER_ID`, a number from 1 that no other live
test process of the run has:

```csharp
var worker = int.Parse(Environment.GetEnvironmentVariable("MUTATO_WORKER_ID") ?? "0");
var port = 20000 + worker * 100;
```

Stay below 32768: from there up, Linux hands ports to outgoing connections, and
one of those can take yours. The same number keeps database or container names
apart. It isn't set outside Mutato, and a number is reused once its process has
exited.

If a suite does neither, Mutato runs a test again when its port was taken, and
decides any kill that still names a port once more at the end, with nothing else
running. That costs time on every collision, and it only works where the test
says "address already in use". A server that opens its port for sharing
(`SO_REUSEPORT`) gets no such error: two workers listen on one port, and a test
can be answered by the other worker's mutated server. Only separate ports keep
that from killing mutants that should survive.

## Snapshot tests (Verify)

[Verify](https://github.com/VerifyTests/Verify) just works on **33.9.0 or
later**: Mutato runs it in assert-only, fail-fast mode, so a failing snapshot
writes nothing to disk and stops at its first difference. Your project and
your normal `dotnet test` runs don't change. Commit your snapshots first: a
test with no `.verified.` file fails the baseline.

On an older Verify, upgrade. Verify 19 to 33.8 runs, but every failing
snapshot writes a `.received.` file the workers share, so Mutato has to decide
those kills again, one at a time, at the end of the run. Verify 11 to 18 fails
every rerun of a snapshot test. If you're upgrading from Verify 32 or earlier,
Verify 33 adopted the
[Open Source Maintenance Fee](https://github.com/VerifyTests/Verify/blob/main/docs/maintenance-fee.md),
and the build stops with error `SC021` until the project declares a license
property.

## Keep slow tests out of mutation runs

Integration and end-to-end tests have their place, but a mutation run pays their
cost over and over. We recommend a lean set of fast tests for mutation testing:

- **Separate projects.** Put the fast core tests in their own test project
  (`MyLib.Tests`) and the heavy ones in another (`MyLib.IntegrationTests`).
  `mutato init` lets you pick which test projects mutation testing uses, and
  that's the cleanest way to leave the heavy ones out.
- **Exclude categories.** If you already tag slow tests (`[Trait("Category", "Slow")]`,
  `[Category("Slow")]`, `[TestCategory("Slow")]`), leave the category out in
  `.mutato/config.json`:

  ```json
  "exclude-test-categories": ["Slow", "Integration"]
  ```

  Mutants that only those tests catch will then survive, so compare the score with
  and without them once. See [Categories](/docs/scoping/#categories---exclude-test-category).
- **Exclude classes.** Within a project, leave classes out in
  `.mutato/config.json`:

  ```json
  "exclude-test-classes": ["*EndToEnd*", "MyLib.Tests.Integration.*"]
  ```

  See [Selecting and excluding tests](/docs/scoping/#selecting-and-excluding-tests---test-class----exclude-test-class) for the
  patterns.

`mutato doctor` lists the categories a project uses, with an
`exclude-test-categories` line for those that sound slow, and `mutato doctor --run`
lists the slowest tests with an `exclude-test-classes` line to paste.

A run says so too, after its coverage pass, with the `--exclude-test-class` flag
that leaves them out. It names slow test classes that take most of the time
spent rerunning tests against mutants, and slow test classes that reach no
mutant at all. A test of the second kind, such as one that publishes an app,
never runs against a single mutant, yet the coverage pass and every cold
full-suite run still wait for it.

Leaving a test out costs some coverage: a mutant only it would have caught is
reported as a survivor (or as not covered). That's usually the right trade. A
survivor in code that only an end-to-end test exercises is worth a unit test
anyway.

## Next

Once `mutato doctor` is clean, or its remaining warnings are ones you've chosen
to accept, continue with [Getting started](/docs/getting-started/).
