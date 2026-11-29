# MSTest: is a native host worth it, and the MSTest 4 cancel bug

The question was whether MSTest needs a native host, as NUnit got in #663. It doesn't. The per-run cost
of MSTest's VSTest adapter is already about 1 ms, because MSTest has no engine layer between the
adapter and the framework: `MSTest.TestAdapter` is MSTest's runner. The measurement did turn up a real
MSTest 4 problem: `ITestExecutor.Cancel()` does nothing on the VSTest path, so a warm kill on an
MSTest 4 suite ran every covering test instead of stopping at the first failure.

## Scripts

- `proto/`: drives the suite's MSTest adapter in-process as `VsTestHost` does (own load context, stub
  run context, serial runsettings). It times `RunTests` over 1, 10 and 100 random tests, the largest class,
  and the whole suite, then a run cancelled after its 3rd result, once through `Cancel()` and once through
  the token constructor the fix uses. `dotnet run -c Release -- <tests.dll>`.

## Per-run cost (plain Debug builds, median)

Overhead is wall time minus the sum of the tests' own reported durations.

| Suite | MSTest | Cases | 1 test | 10 tests | 100 tests | whole suite |
| --- | --- | --- | --- | --- | --- | --- |
| FlatSharp `src/Tests/Stryker` | 3.2.2 | 202 | 0.7 ms (0.6 overhead) | 12.8 ms (2.2) | 54.7 ms (16.4) | 155 ms (30) |
| dotnet-aes-extra `UnitTests` | 4.5.3 | 563 | 1.1 ms (1.1) | 1.9 ms (1.5) | 22.8 ms (3.9) | 182 ms (14) |

The NUnit adapter's overhead was 50–70 ms per run (#663). Here it is about 1 ms, so a native host has
nothing to win on per-run cost. It would also have to bind MSTest internals (`TestExecutionManager`,
`UnitTestRunner`), which 4.x has reshaped from release to release. NUnit's `FrameworkController` is a
public, stable API, and MSTest has no equivalent. Driving MSTest over MTP would be slower, not faster:
MSTest's MTP runner wraps this same executor (VSTestBridge) and adds the MTP host's per-run floor.

## Cancel on MSTest 4

| Suite | MSTest | `Cancel()` after the 3rd result | Token constructor, cancelled after the 3rd result |
| --- | --- | --- | --- |
| FlatSharp | 3.2.2 | stops: 4 results, 5.7 ms | stops: 4 results, 2.2 ms |
| dotnet-aes-extra | 4.5.3 | **runs on: all 563 results, 36 of them "was canceled" failures, 132 ms** | stops: 4–10 results, 1.6–7.7 ms |
| fixture `MsTestClassic` | 3.6.3 | stops | stops |
| fixture `MsTestMtpHost` | 4.3.3 | (5 tests, too few to tell) | stops |

Why (testfx source, v4.0.2 through v4.5.3): `MSTestExecutor()` passes `CancellationToken.None` to the
engine, which wraps it in a `TestRunCancellationToken(originalCancellationToken)`. `Cancel()` cancels that
token's own source, which reaches `TestContext.CancellationToken` (hence the async tests that fail as
"was canceled"). But the check before each test, `ThrowIfCancellationRequested()`, reads
`_originalCancellationToken ?? _source.Token`. The original is a non-null `CancellationToken.None`, so the
check never throws. In 3.x the check read the source token. MSTest's own MTP bridge doesn't hit this
because it builds the executor with the platform's real token.

The fix (`ExecutorRun` in `src/Mutato.Cli/VsTestWorker.cs`) does the same: it builds `MSTestExecutor`
through its internal `(CancellationToken, ...)` constructor (3.x and 4.x both have one) and cancels that
token together with `Cancel()`. RunTests then throws `OperationCanceledException`, which the warm host
already catches. A full run right after a cancelled one still runs every test (checked on all four
builds above), so nothing leaks into the next run.

In mutato, the Engine.Tests fixture `MsTestMtpHost` (MSTest.Sdk 4.3.3, 33 tests covering `Add`) failed
all 33 tests in the `a - b` kill run before the fix. The test now holds it to 5 or fewer.

## Full runs (dotnet-aes-extra)

Built at `MainTargetFramework=net10.0` (the repo's default is net11.0, which mutato's net10 worker can't
load). One run per arm, `-w 4 --no-history`, under `flock -o ~/.cache/perf-timing.lock`, on 2026-11-29.
Base is main `31d3b024`, fix is `3c97ecde`. 530 mutants, all warm.

| | base | fix |
| --- | --- | --- |
| verdicts | 395 killed, 132 survived, 3 no-cover | identical, mutant by mutant |
| kill runs | 393 | 393 |
| failed tests across the kill runs | 17,004 (worst run 329; 270 runs over 5) | 393 (1 per run) |
| passed tests across the kill runs | 3,269 | 1,659 |
| warm phase | 2.3 s | 1.9 s |
| wall | 1:10 | 1:10 |
| user CPU | 22.9 s | 20.7 s |

This suite's whole run takes about 130 ms, so the wall clock is the build. The kill-run counts are what
carry over to an MSTest 4 suite with slower tests: on main, each kill ran on through every remaining
covering test.
