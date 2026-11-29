# E663: the in-process NUnit host

What driving NUnit's `FrameworkController` directly saves over the VSTest adapter (#663), measured on Markdig.

## Scripts

- `proto/`: the FrameworkController microbenchmark. It loads a suite through reflection in its own load
  context, as the host does, and times `RunTests` with id filters of 1–7,000 tests and a stop after 3 results.
  `dotnet run -c Release -- <test-bin-dir> <tests.dll>`. `dotnet run -- shape <nunit.framework.dll>...` prints
  which API members each NUnit build has.
- `ab.sh <name> [mutato args]`: one traced Markdig run under `flock -o ~/.cache/perf-timing.lock`, with
  `--no-history` and its own cache dir. Writes `<name>.json/.trace.jsonl/.time` under `$OUT`.
- `ab-pair.sh`: the pair that ran, native host first, then `--host vstest`, at `-w 4`.

Build: mutato `f04faed3` (`scripts/realworld/install-mutato.sh`). Target: Markdig `df722d0`, 7,745 mutants.
The two runs went one after the other in a 9 GB job on 2026-11-29, with another thread's sweep on the box (load
10–13 on 16 cores). It's one run per arm, so expect a few percent of noise on the timings.

## API shape across NUnit versions

| nunit.framework | `RunTests(Action<string>, string)` | `StopRun` | `<or>` of ids as a hash lookup (`InFilter`) |
| --- | --- | --- | --- |
| 3.13.2 | yes | `StopRun(bool)` | no |
| 3.14.0 | yes | `StopRun(bool)` | yes |
| 4.3–4.6 | yes | `StopRun(bool)` | yes |
| 5.0.0 | yes | `StopRun()` | yes |

Without `InFilter`, each id in an `<or>` filter walks the test tree from every suite it is asked about. That is why
the host's floor is 3.14; older suites stay on the VSTest host.

## Microbenchmark (Markdig.Tests, plain Debug build, NUnit 4.6)

Load 207 ms, explore 91 ms (7,560 cases, 2.3 MB of XML), once per worker.

| Run | Median |
| --- | --- |
| 1 test | 6.4 ms |
| 10 tests | 8.3 ms |
| 100 tests | 15.5 ms |
| 1,000 tests | 88 ms |
| 3,000 tests | 241 ms |
| all 7,560 | 1,066 ms |
| all, stopped after the 3rd result | 6.4 ms |
| 7,000 ids, stopped after the 3rd result | 16.5 ms |

The issue's harness (`NUnitTestAssemblyRunner` with its own `ITestFilter`) took 2–4 ms for one test. The XML API
adds about 2–3 ms per run: the filter's parse and the result XML. That is still a tenth of the adapter's 50–70 ms.

## Full runs

| | native (`nunit`) | `--host vstest` |
| --- | --- | --- |
| wall | 5:21 | 9:30 |
| user CPU | 1,349 s | 3,001 s |
| warm phase | 279 s | 544 s |
| coverage pass | 7.8 s | 8.8 s |
| warm mutants, mean | ~147 ms | ~291 ms |
| respawns | 24 | 25 |
| drift recycles | 27 | 27 |
| cases discovered | 7,560 | 7,528 |
| score (covered) | 84.0% | 83.9% |

The VSTest host finds 32 fewer cases because it drops cases that share a full name (its ids hash the name). The
native host keeps them, numbering the repeats.

Three of the 7,726 verdicts in both reports differ. All three are Killed on the native host and Survived on
the VSTest host, and all are load-sensitive first-touch mutants:

- `MarkdownExtensions.cs:57` (BlockRemoval): the native run's reroute budget sent it to a cold one-shot, which
  killed it. The VSTest run left it in a warm lane past the budget and marked it "may not reproduce".
- `HtmlHelper.cs:501` and `:536`: the native run re-decided each one in a fresh worker after its failing test
  failed again with no mutant active, and it was killed there. This is the same 501–549 range that flipped with
  box load in the Nov 27 Markdig runs.
