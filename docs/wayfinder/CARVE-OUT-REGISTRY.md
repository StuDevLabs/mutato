# Carve-out registry: one list of never-asserted contexts

Ticket [#409](https://github.com/StuDevLabs/mutato/issues/409), roadmap findings F1 + F2, under
the spec [#407](https://github.com/StuDevLabs/mutato/issues/407). Measured with the corpus A/B
harness in control-catalog mode ([#408](https://github.com/StuDevLabs/mutato/issues/408),
`scripts/corpus-ab`). Run script and raw output:
[`experiments/E43_CarveOutRegistry`](../../experiments/E43_CarveOutRegistry). Date: 2026-10-03.

**Result: every per-file count change on four targets is attributable to a carved context.**
245 mutants left the catalog: 239 `BlockRemoval` and 6 `String`, and no other category moved
on any target. Of the removed mutants that had coverage, 13 of 13 had survived in the
control: each was a removed log line, a blanked log message or a removed
`GC.SuppressFinalize` that no test could tell apart from the original.

## What shipped

`Mutato.CscWrapper/CarveOuts.cs` holds the registry. `CarveOuts.Of(call, model)` gives each
call one of four verdicts:

| verdict | String (the call's literal args) | BlockRemoval (the call statement) | contexts |
|---|---|---|---|
| `Message` | carved | **kept** | exception constructors; `Log*` on a receiver that is not an `ILogger` |
| `Call` | carved | carved | `Log*` on an `ILogger`; `Debug.Write*`; every other `Trace.*` member; `GC.SuppressFinalize` |
| `Invariant` | carved, with **every** other mutant inside the call | carved, whatever the arguments do | `Debug.Assert`, `Debug.Fail`, `Trace.Assert`, `Trace.Fail`; `ThrowIf*` on `ArgumentException`, `ArgumentNullException`, `ArgumentOutOfRangeException`, `ObjectDisposedException` |
| `None` | kept | kept | everything else |

The String operator skips a literal passed to any carved call (`CarveOuts.IsCarvedArgument`).
BlockRemoval skips a call whose verdict is `Call` (`CarveOuts.RemovalIsUnobservable`), but
only when its receiver and every argument are free of effects: names, literals, member and
element reads, operators, `nameof` and interpolations of those. Removing
`_log.LogInformation("{N}", Next())` also skips `Next()`, and a test can see that, so the
removal stays. A context added to the table applies to
both operators. Interpolated strings (#4) and non-void call removal (#11) will plug into the
same lookup.

Matching rules:

- **Logging** uses the rule the String carve-out has always used: the method name (`Log`,
  `LogTrace` … `LogCritical`) on a member-access receiver. `LoggerExtensions` methods and
  `[LoggerMessage]` partials have no shared containing type to key on. Every spelling of
  the call is read the same way: `log.LogX(…)`, `log?.LogX(…)` and the static form
  `LoggerExtensions.LogX(log, …)`. Removal is carved
  only when the receiver's type is or implements `Microsoft.Extensions.Logging.ILogger`, so a
  user's own `audit.Log(x)` keeps its BlockRemoval mutant (and, as before, loses its message
  mutants).
- **Exception constructors** stay syntactic: a `new` whose type name ends in `Exception`.
- **`Debug`, `Trace` and `GC`** are matched on the resolved method's containing type
  (`System.Diagnostics.Debug`, `System.Diagnostics.Trace`, `System.GC`). A user type with
  the same names is still mutated. This is a change for `Debug.Assert`: the old predicate
  matched any receiver *named* `Debug`, so a user `Debug.Assert` lost its message mutant
  and now gets it back.

**F2's keep-list was reversed on 2026-10-30** (the fennecs migration,
[`REALWORLD-FENNECS.md`](../REALWORLD-FENNECS.md)). It kept `Debug.Assert` and `ThrowIf*`
removals because the worker's throwing trace listener makes an assert observable, and a
surviving `ThrowIfNull` removal is an untested null path. The new position: an assert or an
argument guard is a *declared invariant*, and the suite is not required to test that it
holds. What its mutants measure:

- **Removal** can only be killed by a test that feeds invalid input on purpose. For an assert
  that is no test at all: on a green baseline no assert fires, and in a plain `dotnet test`
  run a failed assert takes down the host, so no suite can pin one without installing its own
  listener. fennecs had 19 surviving assert-removal lines and 5 assert-removal kills, all 5
  wrong (one confirmed on a clean checkout, one flipping between runs).
- **A flipped condition** fires on valid input, so any test that reaches the line kills it. That
  is a coverage-shaped kill (the term `GUARD-CLAUSE-REMOVAL.md` uses) and it pads the score:
  fennecs had 24, all killed.
- **The asserts do not exist in Release**, so their mutants score code that never ships.

So `Invariant` carves the whole call: no mutant inside it (`SchemataRewriter` does not descend),
and no removal. Removal is carved even when an argument has effects, unlike `Call`:
`Debug.Assert(IsValid())` is the common shape, and a condition with real effects already
behaves differently in Release. Hand-written guards (`if (x is null) throw …`) are untouched:
their removal is still `--guard-removal`, and their conditions still mutate.

`CarveOutRegistryTests` covers each context from both sides, checks look-alike user `Trace`,
`GC`, `Debug.Assert`, `WriteLine` and `Log` members, and checks that an invariant gets no mutant. `DiagnosticMessageTests` and
`RewriteParityTests` pass without changes: no existing expectation needed to move.

## The corpus check

Each target ran twice, scored: a `capture` with the CLI built from `b8b3438` (the commit
before the registry), then a `control` run with this branch, diffed per file and category.
Targets ran one after another. FusionCache was re-measured against its saved control after
each change to the logging rules (the `ILogger`-receiver narrowing, then the review fixes on
#424: `?.` and static spellings, and side-effecting operands). The table has the final run.
The other three targets call no `Log*` method, and their carved calls take only names, an
interpolation of names, or `this`, so no later change can move them.

| target | commit | scope | control → run | removed | removed, covered / survived |
|---|---|---|---|---|---|
| LunrCore | `499f4aa` | full suite | 644 → 643 | 1 `Debug.Write` | 0 / 0 |
| Shouldly | `ff69151d` | full suite | 2028 → 2028 | 0 (identical) | — |
| FusionCache | `cfe6339` | `DependencyInjectionTests`, `--host mtp` (the #355 scope) | 2532 → 2291 | 235 `ILogger.Log` removals, 6 message `String`s | 11 / 11 |
| OpenTelemetry.Api | `63d9cd172` | full suite | 875 → 872 | 3 `GC.SuppressFinalize` | 2 / 2 |

**Shouldly is the keep-list check.** Its only registry contexts are `Debug.Assert`
statements, so it should come out identical, and it does: the removals stay and the asserts'
messages were already carved.

**Only six String rows moved, all on FusionCache.** They are the messages of `_logger?.Log(…)`
calls, which the old predicate missed because it only read `.` receivers. Every other log
and exception message was already carved before this change. LunrCore's `Debug.Write` takes
an interpolated string, which has no operator yet (#4). None of the four targets calls
`Trace.*`; that row is covered by the unit tests only.

**FusionCache keeps 58 log-call removals it would otherwise have lost**, because their
arguments call something: mostly `serializer.GetType().FullName` and similar. Three of them
had survived in the control (`SetupSerializer`, `SetupDistributedCache`, `SetupBackplane`)
and are still reported.

### Removed survivors, by context

**`ILogger.Log` removal (FusionCache, 9).** These are lifecycle traces: instance created,
distributed cache and backplane removed, backplane subscribe/unsubscribe/connect, and the
multiple-registration warning in `FusionCacheProvider`. The other 226 removed log calls had
no coverage in this scope.

| id | method | line |
|---|---|---|
| #78 | `FusionCache..ctor` | `FusionCache.cs:195` |
| #206 | `FusionCache.RemoveDistributedCache` | `FusionCache.cs:844` |
| #216 | `FusionCache.RemoveBackplane` | `FusionCache.cs:920` |
| #1607 | `BackplaneAccessor.SubscribeAsync` | `BackplaneAccessor_Async.cs:19` |
| #1617 | `BackplaneAccessor.SubscribeAsync` | `BackplaneAccessor_Async.cs:62` |
| #1741 | `BackplaneAccessor.Unsubscribe` | `BackplaneAccessor_Sync.cs:81` |
| #1744 | `BackplaneAccessor.Unsubscribe` | `BackplaneAccessor_Sync.cs:86` |
| #1781 | `BackplaneAccessor.HandleConnect` | `BackplaneAccessor_Sync.cs:196` |
| #2385 | `FusionCacheProvider..ctor` | `FusionCacheProvider.cs:49` |

**`ILogger.Log` message (FusionCache, 2).** The plugin added / stopped messages in
`FusionCache.AddPlugin` (#231, `FusionCache.cs:1030`) and `FusionCache.RemovePlugin` (#242,
`FusionCache.cs:1075`), both logged through `_logger?.Log`.

**`GC.SuppressFinalize` (OpenTelemetry.Api, 2).** `BaseProvider.Dispose` (`BaseProvider.cs:23`)
and `TelemetrySpan.Dispose` (`TelemetrySpan.cs:343`). `TelemetrySpan` has no finalizer, so
the call does nothing. `BaseProvider` has one (`~BaseProvider()` calls `Dispose(false)`), so
without the call the object is finalized later. A test can only see that after a forced GC
and only if the subclass's `Dispose(false)` has a visible effect, which is not something a
suite asserts. The third removal, in `RuntimeContextSlot<T>.Dispose`, had no coverage.

**`Debug.Write*` (LunrCore, 0).** The one removal, a version-mismatch message in
`IndexJsonConverter.Read`, had no coverage.

The full listing for FusionCache is in `results/fusioncache.full.txt`.

## The F# side

The F# front-end's M5 registry (`diagnosticMessageFns`, `printOnlyFns`, `isDiagnosticHead` in
`Mutato.FscWrapper/RewriteCore.fs`) and `CarveOuts.cs` now cross-reference each other ("change
one, change the other"). They differ in two ways, and the F# comment says so. F# carves no
`Trace.*`, `Debug.Write*` or `GC.SuppressFinalize` yet. Invariants match: F#'s
`isInvariantHead` names the same calls, and no candidate inside one is emitted.
