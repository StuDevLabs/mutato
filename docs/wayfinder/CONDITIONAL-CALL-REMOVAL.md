# Call statements through `?.` (E1050)

[#1050](https://github.com/StuDevLabs/mutato/issues/1050). BlockRemoval removed `sink.Flush();`
but not `sink?.Flush();`, because its rule matched only a statement whose expression is an
invocation, and `x?.M();` is a conditional access that wraps one. Nothing had decided to leave
the shape out. `docs/wayfinder/CALL-REMOVAL.md` listed it as "not an invocation statement" as a
consequence of the syntax check, with no argument or measurement. Stryker.NET removes it.

**Change.** A statement's `?.` chain is read through to the call it ends in (`x?.M();`,
`x?.A.M();`, `a?.B()?.M();`). That call then meets the rules the plain call meets:
BlockRemoval when it returns void (default-on), CallRemoval when it doesn't (`--call-removal`),
and the same refusals and carve-outs. `_log?.LogX(…)` and `_inner?.Dispose()` stay carved. A chain
that ends in an assignment (`x?.P = 1;`) has no call to remove.

**Disposition: no new flag.** This is not a new operator. It widens a default-on one to a
spelling of a statement it already removes. It was still measured as a new operator would be,
because it adds default mutants.

## Measurement

A is main's catalog (`--baseline-only`, `9717df1e`). B is a scored run of the branch
(`09994333`), on each target's pinned SHA and `targets.tsv` arguments.
[`experiments/E1050_ConditionalCallRemoval/run.sh`](../../experiments/E1050_ConditionalCallRemoval/run.sh)
holds the driver. The per-target `analyse.py flag` output is in `results/`.

| target | new | covered | survived | new surv% | shipped surv% (same run) | revert check |
|---|---:|---:|---:|---:|---:|---|
| Cake.Core | 48 | 37 | 0 | 0.0% | 15.5% | PASS, gains only |
| Shouldly | 1 | 1 | 0 | 0.0% | 16.1% | PASS |
| Polly.Core | 3 | 3 | 0 | 0.0% | 8.3% | PASS |
| OpenTelemetry.Api | 2 | 2 | 0 | 0.0% | 23.2% | PASS |
| FusionCache (DI tests only) | 88 | 19 | 16 | 84.2% | 58.6% | PASS |
| **pooled** | **142** | **62** | **16** | **25.8%** | **21.3%** | no file lost a mutant |

Cake's 37 covered mutants are all killed: `Write`, `Insert`, `Append`, `Prepend` and `Invoke`
through `?.`, whose results the suite asserts.

## Survivors: all 16, by composition

All 16 survivors are on FusionCache. Its row is scoped to `DependencyInjectionTests`, so its
shipped set survives at 58.6% too. The survivors share one shape: **the receiver is null in
every test, so the call never runs.**

- **12 metric counters.** `Metrics.CounterHit.Maybe()?.AddWithCommonTags(…)`. `Maybe()`
  returns null unless a `MeterListener` enabled the counter, and no test in scope enables one.
- **4 events with no subscriber.** `Hit?.SafeExecute(…)` (and `Miss`, `Set`,
  `FactorySuccess`): no test in scope subscribes.

All 16 are genuine gaps: no test runs the call, and a test that enabled metrics or subscribed
would kill the mutant. The plain-call spelling of the same code (`counter.Add(…)`) is already
removed and is not carved, so these follow existing policy.

One weakness of the report: the mutant counts as **covered** because the statement is reached,
yet the call inside it never ran. Such a survivor means the same thing as a NoCoverage
mutant, but the report shows it as Survived. A reach mark on the call instead of the
statement would report it as NoCoverage. That is a follow-up, not a reason to gate.
