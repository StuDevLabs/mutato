# The rerun drift, diagnosed: a failed assembly bind that could never stop failing

Resolves [#298](https://github.com/StuDevLabs/mutato/issues/298). Companion to
[`WARM-HOST-DRIFT.md`](WARM-HOST-DRIFT.md) (the original measurement and what it does to a
score) and [`WARM-HOST-DRIFT-PER-HOST.md`](WARM-HOST-DRIFT-PER-HOST.md) (the 24-series
localisation to Giraffe × xunit.v2 × vstest). Measured 2026-08-12 on macOS/arm64 with the
[`E39_RerunDrift`](../experiments/E39_RerunDrift/README.md) harness.

## The chain, one sentence per link

1. Per `DiaSession` construction — which the xunit VSTest adapter performs per `RunTests` —
   the TestPlatform ObjectModel's `PortableSymbolReader.PopulateCacheForTypeAndMethodSymbols`
   calls `Assembly.Load(<test assembly>)` **from the Default load context** (the ObjectModel
   is deliberately shared with the worker host) and then reflects over every type with
   `GetTypes()`.
2. That loads a **second copy** of `Giraffe.Tests` into Default (the copy the tests actually
   run against lives in the private `AdapterLoadContext`) — the `asm=73→74` tick in the
   `--stats` series.
3. Reflecting over the Default copy forces Default-context binds of its references —
   including `FSharp.Core, Version=11.0.0.0`. The worker is `dotnet exec Mutato.Cli.dll`, and
   mutato ships its **own** FSharp.Core (10.1.0.0, the F# front-end's) on the Default
   context's TPA list. A TPA pin can satisfy an equal-or-lower ref, not a higher one: the
   bind fails.
4. The failure raises the worker's last-chance `AppDomain.AssemblyResolve`, whose
   `Assembly.LoadFrom(<test dir>/FSharp.Core.dll)` is **refused with a ref-def mismatch** —
   you cannot `LoadFrom` a TPA-shadowed name into Default at another version (the same trap
   `VsTestWorker.AdapterSet.Load` documents for `Microsoft.Testing.Platform`).
5. **The runtime records every failed bind attempt in the binder's failure cache with a
   strong GC handle to a freshly allocated `FileLoadException`** — and a failed bind is never
   cached *as an answer*, so the next reflection touch of the same unresolved ref fails
   again, allocates again, and pins again. Returning `null` from the handler does not help:
   the binder then throws (and pins) its own exception per attempt, each new one wrapping the
   original as `InnerException`.
6. Giraffe's test assembly has ~1,400 F#-typed entries, so **every rerun adds ~1,400 strong
   handles and ~5 MB of live exceptions/message strings** (35,261 live `FileLoadException`s
   and 34,672 strong handles by rep 25 in the captured dump). Every GC must scan the whole
   handle table and walk the growing rooted set — so the **entire process** slows linearly,
   which is why a whole-suite `COVER` that ran once at session start degraded 8.5× without
   ever being part of the loop.

The per-`RUN` fixed cost and the drift were one bug, as the co-occurrence in
`WARM-HOST-DRIFT-PER-HOST.md` suggested: the 468 ms rep-1 floor was the *same* ~1,400
exception-throwing binds, before any accumulation.

Every exoneration in the per-host table falls out of the chain: NUnit's adapter does not
rebuild a `DiaSession` per `RunTests` (flat on Fantomas, F# included); the C# fixture's refs
all resolve against Default's TPA (flat under the same adapter); the native xUnit and MTP
hosts never touch the ObjectModel's symbol reader. The pairing needed **all three** of
per-run re-entry, an F#-typed assembly, and a TPA-shadowed `FSharp.Core` version skew.

## The fix

`WorkerEntry`'s last-chance resolver now (a) answers from an **already-loaded** assembly
when one satisfies the ref — the host ALC's private copy, the same identity the tests run
against; (b) falls back to `LoadFrom` as before; (c) when `LoadFrom` is refused because the
Default TPA shadows the name at another version, binds the test dir's file in a private
`mutato-lastchance` context and answers with that, provided it honours the ref; and (d)
memoizes successes only, so a miss during discovery (before the host ALC has loaded the test
closure) can still succeed on the next raise. The bind now succeeds, so nothing accumulates.
"Satisfies the ref" rolls **version** forward and nothing else — culture and public key token,
when the request specifies them, must match, so the handler can't answer a ref with a
same-named-but-different assembly and push the failure down to the first type load.

## Before / after

Giraffe `385eeed`, `--host vstest`, generous budgets, same harness invocations as the
per-host table:

| series | rep 1 | rep 20 | rep 40 | slope | final whole-suite `COVER` |
|---|---:|---:|---:|---:|---:|
| scoped (7 tests), before | 468 ms | 2,526 ms | 5,902 ms | +132 ms/rep | 9.50 s (vs 1.12 s first) |
| scoped (7 tests), after | 16 ms | 7 ms | — | **−0.23 ms/rep** | 0.006 s |
| unscoped (427 tests), after | 21 ms | 10 ms | 6 ms | **−0.12 ms/rep** | 0.32 s (vs 0.93 s first) |

Heap now oscillates in a single-digit-MB band where it grew 75→308 MB. `asm` is pinned at 77
(the one extra being the fallback context's FSharp.Core). Rep-1-slowest everywhere — the JIT
shape every healthy host shows. The engine regression suite (52, including `KnownVerdicts`)
passes; the fixture's `vstest` pairings stay flat (they were the no-regression control).

## What this hands the rest of the map

- **[#302](https://github.com/StuDevLabs/mutato/issues/302) (the CI guard):** the checked-in
  fixture cannot catch this bug class — its C# suites' refs always resolve. A guard that can
  catch it needs the triggering triple: an **F# xunit.v2 suite whose FSharp.Core is pinned
  above the worker's own**, under `vstest`. Alternatively (or additionally), a cheap
  invariant guard: `STATS` now effectively exposes the leak as monotonic heap growth;
  strong-handle count would be sharper still.
- **[#300](https://github.com/StuDevLabs/mutato/issues/300) / [#301](https://github.com/StuDevLabs/mutato/issues/301):**
  unblocked on the mechanism side once the fix merges; the score arithmetic (does Giraffe
  read 67.5% at defaults) is theirs, not this document's.
- **Upstream, worth reporting (not yet filed):**
  1. **dotnet/runtime** — a bind that fails through the `AssemblyResolve` path pins a fresh
     exception with a strong GC handle *per attempt*, unbounded; repeated attempts also chain
     `InnerException`s. Nothing upstream documents a per-attempt cost for repeated failing
     binds (#295 found the whole space undocumented).
  2. **xunit/visualstudio.xunit** — a new `DiaSession`/`PortableSymbolReader` per `RunTests`
     re-loads and re-`GetTypes()`es the test assembly in the Default context every run;
     wasteful everywhere, pathological under version skew.
