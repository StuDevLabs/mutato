# Null handling: measured

Ticket: [#413](https://github.com/StuDevLabs/mutato/issues/413), a child of
[#407](https://github.com/StuDevLabs/mutato/issues/407). Date: 2026-11-08. Harness:
`scripts/corpus-ab` batch mode, at the gated commit `616fdd6`. Raw output and the run script
are in [`experiments/E413_NullHandling`](../../experiments/E413_NullHandling). Pinned SHAs
are in `results/targets.txt`.

## Verdict

| Row | Category | Disposition | Pooled survival of covered | Same runs' shipped set |
|---|---|---|---:|---:|
| `a ?? b` → `a` / → `b`, `x?.M()` → `x.M()`, `x ??= y` → `x = y` | `NullHandling` | **opt-in**, `--null-handling`. The floor that fails is **N, on rate** (and on composition) | **47.9%** (168 / 351) | 18.3% (1071 / 5866) |

Per-file counts of every shipped category are identical with the flag off and on, on all four
targets. No new mutant reverted a file. The new set survives at well over twice the shipped
set's rate on every target and for every symbol. That holds on the three nullable-enabled
targets alone (44.9%, against their shipped 19.5%), so the NRT-flow carve-out is working but
not enough. A plain majority of the survivors are idioms nobody should assert, not untested
null paths.

## What was built

Category `NullHandling`, behind `--null-handling` (config key `null-handling`, `MUTATO_GATED`
value `null-handling`), honoured by csc-mutato only. `src/Mutato.CscWrapper/NullHandling.cs`.

- `a ?? b` → `a` (symbol `a ?? b -> a`) and → `b` (`a ?? b -> b`).
- `x?.M()` → `x.M()` (`?. -> .`), `x?[i]` → `x[i]` (`?[] -> []`). It is emitted once, at the
  outermost node of a chain, with one mutant per `?`: `a?.B?.C` → `a.B?.C` and `a?.B.C`. A
  member binding cannot leave its chain, so the inner nodes have no schema of their own.
- `x ??= y` → `x = y` (`??= -> =`).
- A discarded `x?.M();` or `x ??= y;` is mutated as a statement (the if/else statement switch).
  Everything else uses the expression ternary.

**The NRT-flow carve-out.** No mutant where Roslyn's nullable flow analysis proves the operand
non-null at the site: after a null check, a non-nullable local, field or parameter, a `new`.
In code that means `TypeInfo.Nullability.FlowState == NotNull` with a non-oblivious
annotation. The whole site goes, the dead `?? b` arm included. The rule has two halves:

- **Nullable disabled**: the flow state is `None`, so every site is emitted (Cake.Core).
- **Oblivious values** (a member of a library compiled without annotations): Roslyn reports
  them `NotNull` with annotation `None`. It cannot say otherwise, which is not a proof, so
  they are emitted. A probe confirmed both readings before the rule was written.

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
- C# 14's null-conditional assignment (`a?.B = c`), declared variables, directives,
  expression trees.

Every `?.` removal is bound speculatively at the site before it is offered, and it must convert
to the site's type. The ternary keeps the site's type. `s?.Length` is an `int?` and `s.Length`
an `int`, and the ternary lifts the result back to `int?`, so a removal never changes what
surrounds it.

## Targets

| Target | Role | Nullable | SHA | A | B | new |
|---|---|---|---|---:|---:|---:|
| LunrCore | general | enabled | `499f4aa` | 730 | 766 | 36 |
| Shouldly | general | enabled | `ff69151d` | 2523 | 2596 | 73 |
| Cake.Core | general | **disabled** | `329e253` | 3057 | 3281 | 224 |
| OpenTelemetry.Api | held out | enabled | `454041748` | 979 | 1044 | 65 |

The ticket allows any three full-suite targets for this row. These four have green baselines
and full suites in `targets.tsv`. OpenTelemetry.Api was not read while the refusals were
written. Cake.Core runs with nullable disabled, so it measures the operator with no carve-out
at all. All four ran in one batch: 484 s, all PASS.

## Survival of covered (run B)

| Target | new surv / cov | shipped surv / cov |
|---|---:|---:|
| LunrCore | 21 / 36 (58.3%) | 109 / 678 (16.1%) |
| Shouldly | 29 / 61 (47.5%) | 390 / 1996 (19.5%) |
| Cake.Core | 97 / 193 (50.3%) | 388 / 2423 (16.0%) |
| OpenTelemetry.Api | 21 / 61 (34.4%) | 174 / 769 (22.6%) |
| **pooled** | **168 / 351 (47.9%)** | **1071 / 5866 (18.3%)** |
| nullable-enabled only | 71 / 158 (44.9%) | 673 / 3443 (19.5%) |

By symbol, pooled:

| Symbol | covered | survived | rate |
|---|---:|---:|---:|
| `a ?? b -> a` | 131 | 49 | 37.4% |
| `a ?? b -> b` | 92 | 39 | 42.4% |
| `?. -> .` | 113 | 71 | 62.8% |
| `??= -> =` | 15 | 9 | 60.0% |

No symbol is near the shipped rate, so no sub-row can be promoted on its own. LunrCore
offered no `?.` mutant: its only conditional access, `cancellationToken?.IsCancellationRequested`,
is on a `CancellationToken?`, a nullable value receiver, which is refused.

## Composition

All 168 survivors were read (`results/*.survivors.tsv`). The classes below were assigned by
pattern and checked by eye. The boundaries are approximate, but no plausible re-drawing changes
the verdict.

| Class | Survivors | Reading |
|---|---:|---|
| Optional-dependency default: `culture ?? CultureInfo.CurrentCulture`, `tokenizer ?? new Tokenizer()`, `idProvider ?? Instance`, `contents ?? string.Empty`, `settings ?? new ProcessSettings()` | 54 | Mostly equivalent under test. Suites pass null (so `-> b` is the same value) or pass the default itself (so `-> a` is too). The default-timeout family that failed `--date-time-units` on N, in another shape. |
| Null-tolerant extension receiver: Cake's `builder?.Append(…)` ×28, `log?.Write(…)` ×6, `console?.WriteLine(…)` ×2 | 36 | One idiom, one target. An extension method that quietly accepts a null `this`. Logging receivers are unobservable by the carve-out registry's own rule. |
| Message and diagnostic text: `type.FullName ?? type.Name`, Shouldly's `codePart ?? …` message generators, OpenTelemetry's `Guard` cast message | 13 | Never asserted (ADR 0001, F1). |
| `x ?? throw new ArgumentNullException(…)` → `x` | 11 | Argument guards, the `ThrowIfNull` shape that ADR 0001 says gets no mutants. All are on Cake.Core (nullable disabled). On an annotated target such a parameter is usually declared non-nullable, and then the carve-out suppresses the site. |
| Lazy init / memo `??=` → `=` | 9 | Equivalent: recomputing a cached value returns the same value. |
| Idempotent fallback `t = Nullable.GetUnderlyingType(t) ?? t`, `e = (e as AggregateException)?.InnerException ?? e` | 8 | Genuine but narrow gaps: no test reaches the unwrapping case. |
| Other reads: `?.` on a member whose null path no test drives (`span?.Activate()`, `activitySource?.Dispose()`, `context.CurrentToken?.Kind`, `pattern?.Pattern`), `??` fallbacks on real data paths | 37 | Mostly genuine untested null paths: the class the row exists for. |

So roughly 45 of 168 (about a quarter) are the genuine test gaps the roadmap promised. The rest
are idioms that read as equivalent or never-asserted. Composition fails as well as rate.

## Disposition

**Opt-in**, behind `--null-handling`. The floor that fails is **N**: the rate is 2.6× the
shipped set's on the same runs, and about three survivors in four are idioms rather than gaps.
The roadmap's premise was that the NRT-flow carve-out would remove the equivalents. It removes
the provable ones. But the survivors that remain are equivalent by convention (a default the
suite never varies, a memo, a tolerant receiver), not by flow, and no flow query can spell
them. On the three nullable-enabled targets the rate is 44.9%: hardly better than Cake.Core's
50.3% with no carve-out at all.

**What could flip it**, each needing a re-measure:

- Carve out `?? throw` (ADR 0001's guard shape) and logging receivers (the registry's
  `RemovalIsUnobservable`). That removes about 17 survivors, mostly on Cake.Core. Not enough
  alone.
- Drop `??= -> =` (memo-equivalent) and `-> b` where `b` is a fresh default (`new T()`, a
  static `Instance`, `CurrentCulture`, `string.Empty`, `[]`). That is the largest class, but it
  is also where some genuine "no test passes a custom X" gaps live.
- What would remain is `?.` removal on non-extension receivers and `??` on data paths. That
  subset should be measured on more nullable-enabled targets before it is proposed default-on.

## Reproduce

```bash
experiments/E413_NullHandling/run.sh ~/.cache/corpus-ab/e413 616fdd6
job wait t3-bbbdd6e9-e413
```
