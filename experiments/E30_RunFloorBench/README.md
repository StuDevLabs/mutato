# E30 — per-RUN floor micro-benchmark

Measures the warm host's per-RUN pipeline floor by driving one worker over the
COVER/RUN protocol directly: spawn, COVER, pick a mutant with one fast covering
test, replay the same RUN N times, report the RES latency distribution.

```bash
python3 bench-run-floor.py <Mutato.Cli.dll> <tests.dll> [xunit|mtp|tunit-direct] [N]
```

Measured 2026-07-04 on the full Polly.Core suite (777 tests, 353 mutants):

| host | spawn→READY | COVER | per-RUN floor (p50, 1 fast test) | 10-test RUN p50 |
|---|---:|---:|---:|---:|
| xunit (in-proc) | 0.12s | 4.2s | **0.5ms (~0.4ms floor)** | 0.5ms |
| mtp | 0.05s | 5.7s | **26.8ms (~27ms floor)** | 54.8ms (~3ms/test marginal) |

Conclusion (closes the Tier-4 "xunit-direct" question in docs/PERF-E2E-POLLY.md):
the E29-era "~85–114ms pipeline floor" belongs to the **MTP** host (fresh
TestApplication + re-discovery per RUN), NOT the in-proc xUnit host — whose floor
is sub-millisecond, so a direct-invocation xUnit path has nothing to win. The
warm-phase "body" time on Polly is real test execution (p50 3ms; the top ~30
mutants covered by genuinely slow tests hold ~78% of body worker-time). For
MTP-only frameworks the ~27ms floor is the lever (session reuse), and TUnit
already has the tunit-direct host.
