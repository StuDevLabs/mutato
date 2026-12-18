# Null handling: measured

Ticket: [#413](https://github.com/StuDevLabs/mutato/issues/413), a child of
[#407](https://github.com/StuDevLabs/mutato/issues/407). First built and measured in
[#500](https://github.com/StuDevLabs/mutato/pull/500) (2026-11-08), which went stale unmerged.
This is the revival on current main, re-measured: 2026-12-17. Harness: `scripts/corpus-ab`
batch mode, at the gated commit `5a5e6e31`. Raw output, the per-survivor classification and the
run script are in [`experiments/E413_NullHandling`](../../experiments/E413_NullHandling). Pinned
SHAs are in `results/targets.txt`.

## Verdict

| Row | Category | Disposition | Pooled survival of covered | Same runs' shipped set |
|---|---|---|---:|---:|
| `a ?? b` → `a` / → `b`, `x?.M()` → `x.M()`, `x ??= y` → `x = y` | `NullHandling` | **opt-in**, `--null-handling`. The floor that fails is **N, on rate and on composition** | **48.6%** (169 / 348) | 16.3% (1036 / 6360) |

Per-file counts of every shipped category are identical with the flag off and on, on all four
targets (revert check PASS, lost = 0). The new set survives at about three times the shipped
set's rate, and at 46.5% on the three nullable-enabled targets alone, so the NRT-flow carve-out
removes the provable equivalents but not the ones that matter. About a third of the survivors
are untested null paths; the rest are idioms a suite has no reason to assert.

The month of engine changes since #500 moved the shipped baseline (18.3% → 16.3%) but not this
row: the new set offers the same number of mutants on every target as in #500, and its pooled
rate moved by under a point (47.9% → 48.6%).

## What was built

Category `NullHandling`, behind `--null-handling` (config `"operators": ["null-handling"]`,
`MUTATO_GATED` value `null-handling`), honoured by csc-mutato only.
`src/Mutato.CscWrapper/NullHandling.cs`.

- `a ?? b` → `a` (symbol `a ?? b -> a`) and → `b` (`a ?? b -> b`).
- `x?.M()` → `x.M()` (`?. -> .`), `x?[i]` → `x[i]` (`?[] -> []`). It is emitted once, at the
  outermost node of a chain, with one mutant per `?`: `a?.B?.C` → `a.B?.C` and `a?.B.C`. A
  member binding cannot leave its chain, so the inner nodes have no schema of their own.
- `x ??= y` → `x = y` (`??= -> =`).
- A discarded `x?.M();` or `x ??= y;` is mutated as a statement (the if/else statement switch). The
  same `x?.M();` also gets BlockRemoval (CONDITIONAL-CALL-REMOVAL.md): its guard wraps the switch, so
  each mutant runs on its own.
  Everything else uses the expression ternary.

**The NRT-flow carve-out.** No mutant where Roslyn's nullable flow analysis proves the operand
non-null at the site: after a null check, a non-nullable local, field or parameter, a `new`.
In code that means `TypeInfo.Nullability.FlowState == NotNull` with a non-oblivious
annotation. The whole site goes, the dead `?? b` arm included. The rule has two halves:

- **Nullable disabled**: the flow state is `None`, so every site is emitted (Cake.Core).
- **Oblivious values** (a member of a library compiled without annotations): Roslyn reports
  them `NotNull` with annotation `None`. It cannot say otherwise, which is not a proof, so
  they are emitted.

Refused, each compiled with the gate open in `NullHandlingTests` (and, for the hostile ones,
with every opt-in operator on in `HostileShapesTests`):

- an arm whose type is not the site's: `n ?? 0` → `n` on an `int?` is an `int?` where the site
  is an `int` (CS0266 at `int x =`). The same holds when `?.` feeds `??`: `s?.Length ?? 0` →
  `s?.Length` is refused, and the `?.` inside it is still offered. A reference conversion to
  the site's type is allowed (`xs ?? Enumerable.Empty<int>()` → `xs`).
- `x ??= y` in expression position where `x = y` has another type (`int r = n ??= 1;` on an
  `int?`).
- a throw arm (`a ?? throw …` → `throw …`): a throw expression cannot stand parenthesised in a
  ternary, and it would always throw.
- `-> a` over a null or default literal (equivalent), and `-> b` where `a` writes an outer
  local through `out` (CS0165 once `a` is skipped).
- a nullable value receiver: `n?.CompareTo(1)` on an `int?` reaches `int`'s members, and
  `n.CompareTo(1)` would look them up on `Nullable<int>` (CS1061, or a different member).
- a void expression body (`=> _timer?.Dispose()`, `x => x?.Dispose()` as an `Action`): a
  ternary cannot be a statement.
- **new in the revival:** a `?.` chain that first assigns an outer variable
  (`if (d?.TryGetValue(k, out v) == true) return v;`). Roslyn tracks `v` as assigned when the
  comparison is true only on the bare `?.`, not through the schema's ternary, so the mutant is
  CS0165 (or CS0177 on an `out` parameter). `OutParameterExitTests`, which postdates #500, caught
  it with every operator on.
- C# 14's null-conditional assignment (`a?.B = c`), declared variables, directives,
  expression trees.

Every `?.` removal is bound speculatively at the site before it is offered, and it must convert
to the site's type. The ternary keeps the site's type: `s?.Length` is an `int?` and `s.Length`
an `int`, and the ternary lifts the result back to `int?`.

## Targets

| Target | Role | Nullable | SHA | A | B | new |
|---|---|---|---|---:|---:|---:|
| LunrCore | general | enabled | `499f4aa` | 747 | 783 | 36 |
| Shouldly | general | enabled | `ff69151d` | 2828 | 2901 | 73 |
| Cake.Core | general | **disabled** | `329e253` | 3264 | 3488 | 224 |
| OpenTelemetry.Api | held out | enabled | `454041748` | 1082 | 1147 | 65 |

The same four as #500, all full suites with green baselines. OpenTelemetry.Api was not read
while the refusals were written. Cake.Core runs with nullable disabled, so it measures the
operator with no carve-out at all.

## Survival of covered (run B)

| Target | new surv / cov | shipped surv / cov |
|---|---:|---:|
| LunrCore | 21 / 36 (58.3%) | 75 / 690 (10.9%) |
| Shouldly | 26 / 58 (44.8%) | 359 / 2226 (16.1%) |
| Cake.Core | 97 / 193 (50.3%) | 399 / 2582 (15.5%) |
| OpenTelemetry.Api | 25 / 61 (41.0%) | 203 / 862 (23.5%) |
| **pooled** | **169 / 348 (48.6%)** | **1036 / 6360 (16.3%)** |
| nullable-enabled only | 72 / 155 (46.5%) | 637 / 3778 (16.9%) |

By symbol, pooled:

| Symbol | covered | survived | rate |
|---|---:|---:|---:|
| `a ?? b -> a` | 130 | 49 | 37.7% |
| `a ?? b -> b` | 91 | 41 | 45.1% |
| `?. -> .` | 112 | 70 | 62.5% |
| `??= -> =` | 15 | 9 | 60.0% |

No symbol is near the shipped rate, so no sub-row can be promoted on its own. `?. -> .` is 74%
on Cake.Core, where two thirds of its survivors are null-tolerant extension receivers, and 41%
(16 / 39) on the nullable-enabled targets. LunrCore offers no `?.` mutant: its only conditional
access is on a `CancellationToken?`, a nullable value receiver, which is refused.

## Composition

All 169 survivors were read and classified one by one (`results/composition.tsv`, by target,
symbol and site). Where the class was not clear from the line, the surrounding code was read.

| Class | Survivors | Reading |
|---|---:|---|
| **Genuine untested null path** | **48** | The class the row exists for. OpenTelemetry's no-op span (`this.Activity?.Dispose()`, `span?.Activate()`, `attributes?.Attributes`), a parent span no test passes (`parentSpan?.Context ?? default`), `SetBaggage` removing two keys in one call (`newBaggage ??= Copy()` → `=` drops the first removal), Shouldly's untested `AggregateException` and `Nullable<T>` unwraps, a static member in an expression (`node.Expression?.NodeType`), Cake's glob parser at end of input (`CurrentToken?.Kind`), its nullable-annotation reader on generic parameters. |
| Null input normalised (`x ?? []`, `x ?? string.Empty`, `path?.Trim() ?? string.Empty`) | 13 | All Cake.Core, nullable disabled. Real behaviour (null is accepted), but no test passes null. On an annotated target the parameter would be non-nullable and the carve-out would remove the site. |
| Optional-dependency default no test varies (`culture ?? CultureInfo.CurrentCulture`, `tokenizer ?? new Tokenizer()`, `idProvider ??= TokenSetIdProvider.Instance`, `processSettings ?? new ProcessSettings()`, output filters) | 31 | Equivalent under test: suites pass null, so `-> b` is the same value, or pass the default itself, so `-> a` is too. 19 of LunrCore's 21. |
| Null-tolerant receiver: Cake's `builder?.Append(…)` ×28, `log?.Write(…)` ×6, `console?.WriteLine(…)` ×2 | 36 | One idiom, one target: an extension method that quietly accepts a null `this`. The logging ones are unobservable by the carve-out registry's own rule. |
| Message and diagnostic text: Shouldly's message generators and `type.FullName ?? type.Name`, OpenTelemetry's `Guard` cast message, Cake's script-analyzer error location | 17 | Never asserted (ADR 0001). |
| `x ?? throw new ArgumentNullException(…)` → `x`, and `s?.M() ?? throw` → `s.M()` | 14 | Argument guards, the `ThrowIfNull` shape ADR 0001 gives no mutants. All on Cake.Core (nullable disabled); on an annotated target such a parameter is non-nullable and the carve-out removes the site. |
| Memoised or pooled `??=` | 3 | Equivalent: a cached string recomputed, a pooled list replaced by a fresh one. |
| Other: equivalent | 7 | Hash-combining fallbacks (`?.GetHashCode() ?? 0` → `0` is still a valid hash), a capacity hint, a null check after `ThrowIfNull`, environment variables that are never null, a type implementing both interfaces a `??` chooses between. |

So 48 of 169 (28%) are the genuine gaps the roadmap promised, 61 (36%) if null-input
normalisation counts. Two survivors in three are idioms that are equivalent or never asserted.
The same reading as #500, which found about a quarter genuine.

## Disposition

**Opt-in**, behind `--null-handling`. The floor that fails is **N**, on both counts: the rate is
three times the shipped set's on the same runs, and about two survivors in three are idioms
rather than gaps. The roadmap's premise was that the NRT-flow carve-out would remove the
equivalents. It removes the provable ones. The survivors that remain are equivalent by
convention (a default the suite never varies, a memo, a tolerant receiver), not by flow, and no
flow query can spell them. On the three nullable-enabled targets the rate is 46.5%: hardly
better than Cake.Core's 50.3% with no carve-out at all.

**What could flip it**, each needing a re-measure:

- Route the sites through the carve-out registry: `?? throw` (ADR 0001's guard shape), logging
  receivers (`RemovalIsUnobservable`), and exception and assertion message text. That removes
  about 40 survivors, most of them Cake.Core's and Shouldly's. Not enough alone: the rest
  would still survive at about 42% (130 of 309).
- Drop `-> b` where `b` is a fresh default (`new T()`, a static `Instance`, `CurrentCulture`,
  `string.Empty`, `[]`). That is the largest class after receivers, but it is also where some
  genuine "no test passes a custom X" gaps live.
- What would remain is `?.` removal on non-extension receivers and `??` on data paths. That
  subset should be measured on more nullable-enabled targets before it is proposed default-on.

## Reproduce

```bash
experiments/E413_NullHandling/run.sh ~/.cache/corpus-ab/e413-revive 5a5e6e31
job wait revive-null-handling-e413
```
