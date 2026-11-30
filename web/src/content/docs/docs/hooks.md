---
title: Cooperative hooks
description: The optional Mutato.Testing library turns slow, hang-prone mutants into fast in-process kills.
---

Some mutants don't *fail* — they *hang*. An inflated delay or a broken completion
condition makes a test wait forever. Mutato's outer timeout and respawn always
catch these, but that's the slow path. A test author can convert many of them
into **fast in-process kills** by referencing the optional **`Mutato.Testing`**
package and wiring hooks where the tests already control time or waiting.

The library is **inert under a normal test run** — the hooks only engage when the
Mutato runner is driving. Both shipped assemblies are strong-named, so
strong-named test projects don't need `NoWarn CS8002`.

This page walks through the idea with the most common case: a test suite built
on a fake clock (`FakeTimeProvider`).

## 1. A test that owns time

With a fake clock there is no wall clock in the test at all. The code under
test asks for a 2-second backoff timer, the test calls `Advance(5 s)`, the
timer fires, and the whole thing completes in milliseconds. Waiting is *free*
— time only moves when the test says so.

<svg viewBox="0 0 680 200" role="img" aria-label="Timeline of a healthy fake-clock test: the test advances the fake clock five seconds, a backoff timer armed at two seconds fires along the way, and the test completes in milliseconds." style="width:100%;height:auto;display:block;margin:1.25rem 0;">
  <rect x="0.5" y="0.5" width="679" height="199" rx="14" fill="var(--sl-color-bg-inline-code)" stroke="var(--sl-color-hairline-light)"/>
  <text x="24" y="34" font-family="Fredoka, var(--sl-font)" font-weight="600" font-size="16" fill="var(--sl-color-white)">Normal run · waiting is free</text>
  <!-- Advance bracket -->
  <line x1="60" y1="74" x2="550" y2="74" stroke="var(--sl-color-text-accent)" stroke-width="1.5"/>
  <line x1="60" y1="68" x2="60" y2="80" stroke="var(--sl-color-text-accent)" stroke-width="1.5"/>
  <polygon points="550,69 561,74 550,79" fill="var(--sl-color-text-accent)"/>
  <text x="306" y="62" text-anchor="middle" font-family="var(--sl-font-mono)" font-size="12" fill="var(--sl-color-text-accent)">fakeTime.Advance(5 s)</text>
  <!-- Virtual-time axis -->
  <line x1="60" y1="124" x2="612" y2="124" stroke="var(--sl-color-gray-4)" stroke-width="1.5"/>
  <line x1="60" y1="119" x2="60" y2="129" stroke="var(--sl-color-gray-4)" stroke-width="1.5"/>
  <line x1="560" y1="119" x2="560" y2="129" stroke="var(--sl-color-gray-4)" stroke-width="1.5"/>
  <text x="60" y="148" text-anchor="middle" font-family="var(--sl-font-mono)" font-size="11.5" fill="var(--sl-color-gray-3)">0 s</text>
  <text x="260" y="148" text-anchor="middle" font-family="var(--sl-font-mono)" font-size="11.5" fill="var(--sl-color-gray-3)">2 s</text>
  <text x="560" y="148" text-anchor="middle" font-family="var(--sl-font-mono)" font-size="11.5" fill="var(--sl-color-gray-3)">5 s</text>
  <!-- Timer fires at 2 s -->
  <circle cx="260" cy="124" r="7" fill="var(--sl-color-green)"/>
  <text x="260" y="127.5" text-anchor="middle" font-size="9" font-weight="700" fill="#fff">✓</text>
  <text x="260" y="103" text-anchor="middle" font-size="12.5" font-weight="600" fill="var(--sl-color-green-high)">backoff timer fires</text>
  <!-- Result pill -->
  <rect x="200" y="162" width="280" height="26" rx="13" fill="var(--sl-color-green-low)" stroke="var(--sl-color-green)"/>
  <text x="340" y="179" text-anchor="middle" font-size="12.5" font-weight="600" fill="var(--sl-color-green-high)">test completes in milliseconds</text>
</svg>

## 2. The mutant that hangs it

Now Mutato switches on a mutant that inflates the backoff — say an arithmetic
mutation turns the 2-second delay into 2 hours. Here's the crucial bit: under a
fake clock this mutant is **not slow**. The code arms a timer at 2 hours of
*virtual* time, the test only ever advances 5 seconds, so the timer never
fires, the awaited task never completes — and the test hangs. Not slowly.
Forever.

<svg viewBox="0 0 680 252" role="img" aria-label="Timeline of the same test under a delay-inflating mutant: the timer is armed at two virtual hours, the test only advances five seconds, the await never completes, and the outer timeout must hard-kill and respawn the worker." style="width:100%;height:auto;display:block;margin:1.25rem 0;">
  <style>
    @media (prefers-reduced-motion: no-preference) {
      .mutato-ants { animation: mutato-march 1.4s linear infinite; }
      @keyframes mutato-march { to { stroke-dashoffset: -12; } }
      .mutato-pulse { animation: mutato-pulse 2.2s ease-in-out infinite; }
      @keyframes mutato-pulse { 50% { opacity: 0.55; } }
    }
  </style>
  <rect x="0.5" y="0.5" width="679" height="251" rx="14" fill="var(--sl-color-bg-inline-code)" stroke="var(--sl-color-hairline-light)"/>
  <text x="24" y="34" font-family="Fredoka, var(--sl-font)" font-weight="600" font-size="16" fill="var(--sl-color-white)">Mutant run · a wait nothing will ever reach</text>
  <!-- Mutation tag with a little mutant -->
  <circle cx="500" cy="29" r="8.5" fill="var(--sl-color-orange)"/>
  <circle cx="497" cy="27.5" r="2.4" fill="#fff"/>
  <circle cx="503.5" cy="27.5" r="2.4" fill="#fff"/>
  <circle cx="497.6" cy="28" r="1.1" fill="rgba(0,0,0,0.75)"/>
  <circle cx="504.1" cy="28" r="1.1" fill="rgba(0,0,0,0.75)"/>
  <rect x="518" y="16" width="138" height="26" rx="13" fill="var(--sl-color-orange-low)" stroke="var(--sl-color-orange)"/>
  <text x="587" y="33.5" text-anchor="middle" font-family="var(--sl-font-mono)" font-size="12" fill="var(--sl-color-orange-high)">2 s → 2 h</text>
  <!-- Advance bracket, stops at 5 s -->
  <line x1="60" y1="80" x2="290" y2="80" stroke="var(--sl-color-text-accent)" stroke-width="1.5"/>
  <line x1="60" y1="74" x2="60" y2="86" stroke="var(--sl-color-text-accent)" stroke-width="1.5"/>
  <polygon points="290,75 301,80 290,85" fill="var(--sl-color-text-accent)"/>
  <text x="180" y="68" text-anchor="middle" font-family="var(--sl-font-mono)" font-size="12" fill="var(--sl-color-text-accent)">Advance(5 s)</text>
  <!-- Axis: travelled, then never-reached -->
  <line x1="60" y1="132" x2="300" y2="132" stroke="var(--sl-color-gray-4)" stroke-width="1.5"/>
  <line class="mutato-ants" x1="300" y1="132" x2="604" y2="132" stroke="var(--sl-color-orange)" stroke-width="1.5" stroke-dasharray="6 6"/>
  <!-- Axis-break glyph -->
  <rect x="330" y="121" width="24" height="22" fill="var(--sl-color-bg-inline-code)"/>
  <line x1="333" y1="141" x2="343" y2="123" stroke="var(--sl-color-gray-4)" stroke-width="1.5"/>
  <line x1="341" y1="141" x2="351" y2="123" stroke="var(--sl-color-gray-4)" stroke-width="1.5"/>
  <text x="60" y="156" text-anchor="middle" font-family="var(--sl-font-mono)" font-size="11.5" fill="var(--sl-color-gray-3)">0 s</text>
  <text x="300" y="156" text-anchor="middle" font-family="var(--sl-font-mono)" font-size="11.5" fill="var(--sl-color-gray-3)">5 s</text>
  <text x="560" y="156" text-anchor="middle" font-family="var(--sl-font-mono)" font-size="11.5" fill="var(--sl-color-orange-high)">2 h</text>
  <text x="452" y="118" text-anchor="middle" font-size="12" font-style="italic" fill="var(--sl-color-orange-high)">the clock never gets here</text>
  <!-- Timer armed far beyond the advance -->
  <circle cx="560" cy="132" r="7" fill="var(--sl-color-orange)"/>
  <text x="560" y="100" text-anchor="middle" font-size="12.5" font-weight="600" fill="var(--sl-color-orange-high)">timer armed at 2 h</text>
  <!-- Consequences -->
  <rect class="mutato-pulse" x="60" y="186" width="244" height="30" rx="15" fill="var(--sl-color-red-low)" stroke="var(--sl-color-red)"/>
  <text x="182" y="205" text-anchor="middle" font-size="12.5" font-weight="600" fill="var(--sl-color-red-high)">await never completes — hang</text>
  <line x1="312" y1="201" x2="360" y2="201" stroke="var(--sl-color-gray-4)" stroke-width="1.5"/>
  <polygon points="360,196 370,201 360,206" fill="var(--sl-color-gray-4)"/>
  <rect x="378" y="186" width="242" height="30" rx="15" fill="var(--sl-color-red-low)" stroke="var(--sl-color-red)"/>
  <text x="499" y="205" text-anchor="middle" font-size="12.5" font-weight="600" fill="var(--sl-color-red-high)">hard-kill + respawn worker</text>
  <text x="340" y="240" text-anchor="middle" font-size="12" font-style="italic" fill="var(--sl-color-gray-3)">the slow path: seconds of wall-clock per hanging mutant</text>
</svg>

The mutant *is* eventually counted as killed — the outer wall-clock timeout
sees to that. The cost is speed: every hanging mutant burns seconds of real
time and takes a warm worker process down with it. On a fake-clock-heavy suite,
hangs like this can dominate the whole run.

## 3. Wire the guard

The engine can't see your test's synchronization — but *you* can. The fix is a
one-line declaration at the moment the code under test **requests** a wait. A
fake clock changes how time *passes*, never how much time the code *asks for* —
so the requested duration is still a perfectly good signal, and it's available
*before* any waiting (virtual or real) begins.

The ready-made way is **`MutationTimeGuard.Wrap`**: wrap the provider once,
hand the wrapped instance to the code under test, and keep driving the clock
through the original fake. Outside a mutation run the wrapper is a transparent
pass-through, so it's safe to leave wired in permanently.

```csharp
var fakeTime = new FakeTimeProvider();
TimeProvider provider = MutationTimeGuard.Wrap(fakeTime);

// hand `provider` to the code under test;
// the test keeps driving the clock with fakeTime.Advance(...)
```

It's worth seeing what `Wrap` does internally, because the pattern — *declare
at the request site* — isn't specific to `TimeProvider`; it applies to any
synchronization your tests own. The whole adapter is essentially a ten-line
subclass:

```csharp
sealed class GuardedFakeTimeProvider : FakeTimeProvider
{
    public override ITimer CreateTimer(
        TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        // Declare the delay so an inflated-delay mutant dies at the request site
        // instead of hanging until the outer timeout.
        MutationTesting.DeclareOperationSize(dueTime.TotalMilliseconds);
        return base.CreateTimer(callback, state, dueTime, period);
    }
}
```

Clock reads delegate unchanged, so `.Advance()` calls and every fake-clock
assertion keep working. Reach for this subclass form directly when your tests
need the guarded instance to *be* a `FakeTimeProvider` (say, an identity
assertion on the provider they registered) — but mostly, treat it as the
template: a fake message queue, a polling helper, anything that knows the size
of the work it's about to do can declare it the same way and turn its own hang
cases into instant kills.

## 4. The envelope: baseline learns, mutant dies

`DeclareOperationSize` takes a plain size — the engine doesn't know or care
that it's milliseconds. During the **baseline pass** (your unmutated tests, all
green) it learns each test's **operating envelope**: the largest operation the
test legitimately performs. During a **mutant run**, any declaration far
outside that envelope throws a *catchable* `MutationEnvelopeException` right
at the request site — the test fails instantly, the deadlock never forms, and
the worker lives on to run the next mutant.

<svg viewBox="0 0 680 268" role="img" aria-label="Two-panel diagram: during the baseline pass, declared sizes of 500, 1200 and 2000 milliseconds establish an envelope near two seconds; during the mutant run a declared size of 7,200,000 milliseconds shoots past the envelope and a MutationEnvelopeException is thrown at the request site, killing the mutant in milliseconds while the worker survives." style="width:100%;height:auto;display:block;margin:1.25rem 0;">
  <rect x="0.5" y="0.5" width="679" height="267" rx="14" fill="var(--sl-color-bg-inline-code)" stroke="var(--sl-color-hairline-light)"/>
  <line x1="340" y1="52" x2="340" y2="244" stroke="var(--sl-color-hairline-light)"/>
  <text x="24" y="34" font-family="Fredoka, var(--sl-font)" font-weight="600" font-size="14.5" fill="var(--sl-color-white)">1 · Baseline learns the envelope</text>
  <text x="364" y="34" font-family="Fredoka, var(--sl-font)" font-weight="600" font-size="14.5" fill="var(--sl-color-white)">2 · Mutant declares outside it</text>
  <!-- The learned envelope spans both panels -->
  <line x1="48" y1="90" x2="632" y2="90" stroke="var(--sl-color-text-accent)" stroke-width="1.5" stroke-dasharray="5 5"/>
  <text x="52" y="80" font-size="11.5" font-weight="600" fill="var(--sl-color-text-accent)">the envelope ≈ 2 s (+ headroom)</text>
  <!-- Baseline reports -->
  <line x1="48" y1="204" x2="316" y2="204" stroke="var(--sl-color-gray-4)" stroke-width="1.5"/>
  <rect x="70" y="160" width="40" height="44" rx="4" fill="var(--sl-color-green-low)" stroke="var(--sl-color-green)"/>
  <rect x="140" y="128" width="40" height="76" rx="4" fill="var(--sl-color-green-low)" stroke="var(--sl-color-green)"/>
  <rect x="210" y="96" width="40" height="108" rx="4" fill="var(--sl-color-green-low)" stroke="var(--sl-color-green)"/>
  <text x="90" y="222" text-anchor="middle" font-family="var(--sl-font-mono)" font-size="10.5" fill="var(--sl-color-gray-3)">500 ms</text>
  <text x="160" y="222" text-anchor="middle" font-family="var(--sl-font-mono)" font-size="10.5" fill="var(--sl-color-gray-3)">1 200 ms</text>
  <text x="230" y="222" text-anchor="middle" font-family="var(--sl-font-mono)" font-size="10.5" fill="var(--sl-color-gray-3)">2 000 ms</text>
  <text x="48" y="248" font-size="12" fill="var(--sl-color-gray-3)">every declaration during green tests stretches the envelope</text>
  <!-- Mutant report shoots past the ceiling -->
  <line x1="364" y1="204" x2="632" y2="204" stroke="var(--sl-color-gray-4)" stroke-width="1.5"/>
  <rect x="420" y="46" width="44" height="158" rx="4" fill="var(--sl-color-orange-low)" stroke="var(--sl-color-orange)"/>
  <text x="442" y="222" text-anchor="middle" font-family="var(--sl-font-mono)" font-size="10.5" fill="var(--sl-color-orange-high)">7 200 000 ms</text>
  <!-- Burst where the report crosses the ceiling -->
  <polygon class="mutato-pulse" points="457,90 447.5,92.3 452.6,100.6 444.3,95.5 442,105 439.7,95.5 431.4,100.6 436.5,92.3 427,90 436.5,87.7 431.4,79.4 439.7,84.5 442,75 444.3,84.5 452.6,79.4 447.5,87.7" fill="var(--sl-color-red)"/>
  <text x="472" y="87" font-family="var(--sl-font-mono)" font-size="11" font-weight="600" fill="var(--sl-color-red)">MutationEnvelopeException</text>
  <text x="472" y="103" font-size="11" fill="var(--sl-color-gray-3)">thrown at the request site,</text>
  <text x="472" y="118" font-size="11" fill="var(--sl-color-gray-3)">catchable — no hang begins</text>
  <!-- Outcome -->
  <rect x="378" y="228" width="238" height="26" rx="13" fill="var(--sl-color-green-low)" stroke="var(--sl-color-green)"/>
  <text x="497" y="245" text-anchor="middle" font-size="12.5" font-weight="600" fill="var(--sl-color-green-high)">killed in ms · worker survives</text>
</svg>

Because the declaration fires when the timer is *created*, the kill happens
before the code ever starts an uncancellable wait — the fatal 2-hour timer from
step 2 is never even armed. And since the size is generic, the same hook guards
retry counts, queue depths, or anything else a mutant might inflate.

## 5. The cancellation token — the other kind of hang

Fake-clock suites usually still contain *real* waiting around the edges:
helpers that await a completion signal, poll a condition "for up to 30
seconds", wait on a semaphore. A mutant that makes the condition never come
true stalls those waits in genuine real time — no size was ever declared,
because there was no oversized request; the code is simply *blocked*.

For that class, use the standard .NET idiom: a cancellation token.
**`MutationTesting.CancellationToken`** is cancelled when the engine's
per-mutant deadline passes (and is `CancellationToken.None` outside a mutation
run, so it's inert under normal `dotnet test`). Flow it into your helpers'
waits, linked with your test framework's own token:

```csharp
async Task WaitForConsumedAsync(TimeSpan timeout)
{
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(
        TestContext.Current.CancellationToken,   // your framework's token
        MutationTesting.CancellationToken);      // Mutato's per-mutant deadline
    await _consumed.Task.WaitAsync(timeout, linked.Token);
}
```

What makes this the workhorse hook is that it's *push*, not *pull*: cancelling
the wait itself reaches a mutant blocked inside a single `await`, which no
in-loop check ever could (a blocked helper never reaches its next iteration).

### Your framework's token vs Mutato's — why link both?

The two tokens answer different questions. **Your framework's token** answers
*"should this test stop?"* — it fires on Ctrl+C, a test timeout, session
teardown, and, under Mutato, the mutation deadline too. **Mutato's token**
answers *"should this mutant stop?"* — armed in-process by the engine, so it
behaves identically on every host. Flowing the framework's token is always
right, and alone it already buys cooperative kills on every warm host; what
changes per host is *how fast* it fires:

| Warm host | When the framework's token fires |
| --- | --- |
| xUnit v3 (in-proc) | at the tight per-test watchdog (≈1 s past the stalled test's own budget) — Mutato owns xUnit's pipeline token |
| TUnit direct | same — the `CancellationToken` TUnit injects *is* Mutato's deadline token |
| MTP (any framework) | only at the mutant's **full** adaptive budget, via MTP's `--timeout` — the per-test watchdog can't reach inside a running MTP session |

`MutationTesting.CancellationToken` closes the gaps. It is tripped by the
per-test watchdog and by the first-failure bail on **every** host — under the
MTP host a stalled test dies in about a second instead of waiting out the
whole mutant budget. And it needs no ambient test context: `TestContext.Current`
is async-local and disappears on pooled threads, background pumps and shared
fixtures — exactly where wait helpers tend to live — while Mutato's token is
process-global for the active mutant.

So: the framework token carries every *non*-Mutato reason to stop; Mutato's
carries the tight per-mutant deadline everywhere, with no context required.
Each alone leaves a gap — the linked source covers both. (Cold-run `.cctor`
mutants execute in a one-shot subprocess where the framework's token never
fires; Mutato arms its own deadline there through the environment, so
`MutationTesting.CancellationToken` works in cold runs too.)

The two hooks split the hang space between them:

| The hang | The hook | How it dies |
| --- | --- | --- |
| Inflated **request** — a fake-clock timer the test will never advance to | `DeclareOperationSize` at the request site (e.g. via `MutationTimeGuard.Wrap`) | `MutationEnvelopeException`, before the wait starts |
| Stalled **wait** — a blocked await or poll a mutant made unreachable | flow `MutationTesting.CancellationToken` into the wait | `OperationCanceledException` at the deadline |

## The API

- **`MutationTesting.CancellationToken`** — cancelled at the engine's per-mutant
  deadline; `None` outside a mutation run. Flow it into (or link it with) your
  test helpers' waits.
- **`MutationTesting.DeclareOperationSize(size)`** — declare the size of an
  operation about to start (a delay in ms, a retry count, …). The baseline pass
  learns each test's envelope; a mutant that declares far outside it throws a
  catchable exception at the request site, before the wait begins.
- **`MutationTesting.IsRunning` / `IsMutantActive`** — gate hooks so they only
  engage under the runner.
- **`MutationTimeGuard.Wrap(timeProvider)`** — a ready-made delegating
  `TimeProvider` adapter for `DeclareOperationSize`.

:::note
Hooks aren't a silver bullet — a hang in code no hook reaches still rides the
outer timeout (Mutato always converges; hooks only make kills faster). And the
envelope guard only has something to catch when the code under test computes
its own wait sizes: a library that defensively clamps every delay gives it
nothing to do, which is exactly what we measured on Polly.Core. When in doubt,
wire the token first.
:::
