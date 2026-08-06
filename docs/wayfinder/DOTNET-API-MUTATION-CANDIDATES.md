# Common .NET API-surface mining for low-hanging mutation value

Resolves [#59](https://github.com/slang25/mutato/issues/59) (research), a frontier child of the
curated-mutator-roadmap map [#55](https://github.com/slang25/mutato/issues/55). Date: 2026-07-17.

## Question

Which common .NET BCL/library **API patterns** (String, Math, DateTime, LINQ, guard clauses,
null-handling, async) offer *elegant, low-hanging* mutation value — high real-code frequency, a
clear behavioural flip, and low equivalent-mutant risk? Produce a candidate list, each backed by
**frequency evidence** from the real-world corpus, framed for the #60 roadmap synthesis.

This is the **API-frequency** angle. It complements — and deliberately does **not** duplicate —
[`MUTATOR-SURVEY-ECOSYSTEMS.md`](MUTATOR-SURVEY-ECOSYSTEMS.md) (#57), which mines the *operator-set
gap* against Stryker/PIT/Infection/mutmut/etc. Where #57 asks "what operator *families* do mature
tools ship that mutato lacks", #59 asks "which concrete .NET *API calls* appear often enough in real
code to be worth a narrow swap mutator". The two overlap at exactly two rows — the **string-method
swap** family (mutmut analog, #57 candidate 5) and the **null-handling** family (`??`/`?.`, #57
candidate 2) — and this doc cites #57 rather than re-deriving them.

## Method — what corpus, how frequency was estimated

**Corpus.** The 18 `docs/REALWORLD-*.md` run logs (ALBA, DEKAF, DEKAF-FULLRUN, DOTNET-AES-EXTRA,
DOTNET-DEBOUNCE, FASTENDPOINTS, HUMANIZER, LUNRCORE, NERDBANK-MESSAGEPACK, NSUBSTITUTE, PARSECSHARP,
POLYTYPE, SHOULDLY, SPACKLENET, SPLAT, SUPERLINQ, ZLINQ) plus the `tests/fixtures/` engine fixtures
and the current operator set in `src/Mutato.CscWrapper/Support.cs`.

**The frequency signal is indirect and it must be read honestly.** The run logs are *narrative*
(they describe survivor *categories* and target *domains*), not raw source dumps — so "frequency"
here means: *does an API pattern show up in the survivor clusters, target-profile descriptions, or
fixtures the logs actually name?* That is a real signal for **what value clusters where** (the logs
are unusually consistent), but it under-counts APIs that appear in code yet never became a *cited
survivor*. Where the corpus is thin I say so explicitly and fall back to general .NET-idiom
frequency — flagged as **[general knowledge]** — because a candidate with no corpus signal is a
`frequency-floor` / `not-yet` case for #60, not a silent omission.

**The single most important corpus finding, up front:** across all 18 runs, real-code mutation value
clusters into a *narrow* set of shapes, and **mutato already covers almost all of them** —
comparison-boundary flips (`>=`↔`>`, `<`↔`<=`), exception-message string→`""`, `Debug.Assert` /
`ThrowIfNull` void-call removals, static data-table string literals, internal `++`/`--` counters,
and LINQ `Any`↔`All`/`Min`↔`Max`/`First`↔`Last` swaps. The API families this ticket was asked to
mine (String-method swap, `Math.*`, `DateTime` arithmetic, LINQ `Distinct`/`Union`/`Reverse`,
`??`/`?.`) are **almost entirely absent from the cited survivor record** — even in the targets
built to stress them (Humanizer/Shouldly for strings, SuperLinq/ZLinq for LINQ). That absence is
itself the headline result: most of these are `frequency-floor` candidates *on current corpus
evidence*, and #60 should treat their frequency claims as general-knowledge-backed, not
corpus-proven.

## What mutato already covers (so we don't re-propose it)

From `Support.cs` (see [`STRYKER-GAP-TABLE.md`](STRYKER-GAP-TABLE.md), #58, for the full
mutato-coverage table). Relevant to this ticket:

- **Comparison** boundary+negation (`>=`↔`>`, `<`↔`<=`) — the single most-cited survivor shape.
- **LINQ method swaps** (`LinqSwaps` dict, `Support.cs:657-682`): `First`/`Last`/`Single`(+OrDefault),
  `Min`↔`Max`, `Sum`→`Min/Max`, `Average`→`Sum`, `OrderBy`↔`OrderByDescending`, `ThenBy`↔`ThenByDescending`,
  **`Any`↔`All`**, `Skip`↔`Take`, `SkipWhile`↔`TakeWhile`. **No `Count`→`LongCount`** (G1 type change).
- **BlockRemoval** — drops a void-returning call *statement*. This already deletes
  `ArgumentNullException.ThrowIfNull(x)`, `Debug.Assert(...)`, `GC.SuppressFinalize(...)`,
  `Dispose()` calls (all void calls) — the guard-clause family is **largely already exercised**.
- **String** literal `"x"`→`""`, **Boolean** flip, **Assignment**/**Update** (`++`↔`--`), **DataTable** collapse.

The corpus survivor clusters map almost 1:1 onto this list — which is *why* mutato scores 75-93%
"covered" on these targets with a clean survivor profile.

---

## Candidate table

Rough ordering by (corpus-frequency × flip-clarity). **#60 does the real ranking** against the
G1/G2 gates and the three `not-yet` triggers; the ordering here is only to group the genuinely
low-hanging fruit near the top. "Flip clarity" = how unambiguously the mutant changes observable
behaviour. "Noise risk" = equivalent-mutant / CE exposure.

| # | candidate | transformation | frequency evidence (corpus cites) | flip clarity | noise / equivalent risk | notes for #60 |
|---|---|---|---|---|---|---|
| 1 | **String-method swap** | `StartsWith`↔`EndsWith`, `ToUpper`↔`ToLower` (+`Invariant`), `TrimStart`↔`TrimEnd`, `PadLeft`↔`PadRight`, `IndexOf`↔`LastIndexOf` | **Corpus-THIN.** String-heavy targets exist (Humanizer, Shouldly `GraphemeClusterHelper`/`StringDifferenceHighlighter`, lunr-core lexer/stemmer) but **no log cites a string-method-swap survivor** — cited string survivors are all *literal→`""`* (exception msgs, stop-word tables). `StartsWith` appears only in mutato's own filter code. Frequency claim rests on **[general knowledge]**: these are pervasive C# idioms. | **High** — genuinely opposite methods, near-zero equivalence | **Low** (opposite ops rarely coincide; reuses overload-verified swap infra, `SiblingExists`) | Reuse `LinqSwaps` machinery on `System.String`/`char`. #57 candidate 5 (mutmut analog). **G1-safe** (same signature/return type). The low-risk winner *on flip clarity*, but flag **unmeasured-value**: no corpus datapoint proves frequency → needs a prototype spike to confirm it fires on real code. |
| 2 | **LINQ `Where`/`Distinct`/`Reverse` removal (unwrap)** | `xs.Where(p)`→`xs`, `xs.Distinct()`→`xs`, `xs.Reverse()`→`xs` (drop the call) | **Corpus-THIN as consumed API.** SuperLinq/ZLinq are LINQ-*operator* libraries (they *implement* these, mutated as branchy logic, not as `.Where()` call sites). No log cites a `Distinct`/`Where`/`Reverse` *removal* survivor. **[general knowledge]**: `.Where()`/`.Select()` are the most common LINQ calls in app code. | **High** (`Where` removal changes the result set; `Distinct`/`Reverse` removal changes contents/order) | **Low-medium** — `Distinct` removal is equivalent when input is already distinct; `Reverse` equivalent on symmetric/singleton data; `Where` removal rarely equivalent | Generalises mutato's existing sibling-swap into the "unwrap `f(x)`→`x`" family (Infection `Unwrap*`, #57 candidate 6). **G1 hazard**: `Where`/`Distinct`/`Reverse` return the same `IEnumerable<T>`, so removal is type-valid — but `First()`/`Single()` chained after a removed `Where` could change nullability, not type. Safe subset. |
| 3 | **Null-coalescing `??` / null-conditional `?.`** | `a ?? b`→`a` (and →`b`); `x?.M()`→`x.M()` | **THIN-but-present.** `Nullable enable` on nearly every target; PolyType survivor "getter/setter-nullability logic"; Nerdbank `Assumes.NotNull`/`Ensure` defensive blocks. No *direct* `??`/`?.` survivor cited. | **Medium-high** (`?.`→`.` throws NRE = kill when null path untested; `??`→`a` drops the fallback) | **Medium** — `??`→`a` equivalent when LHS provably non-null; `?.`→`.` equivalent when receiver provably non-null | **This is #57 candidate 2** (Stryker `NullCoalescingToAnd`, Infection `Coalesce`/`NullSafe*`; shared Stryker table marks `?.` **JS-only** → unfilled C# niche). Cross-ref, don't double-count. **G2 hazard**: equivalence when the compiler/flow proves non-null. Needs a prototype to measure equivalent-rate. |
| 4 | **`Math.Min`↔`Math.Max`** | swap the static two-arg call | **Corpus-ABSENT.** No `Math.*` survivor in any log (Dekaf mentions `short.MaxValue`/`StackallocCharThreshold` *constants*, not `Math.Min/Max`). **[general knowledge]**: `Math.Min/Max` common in clamping/bounds code. | **High** (opposite selection) | **Low** (opposite; equivalent only when both args equal) | Clean flip, but **frequency-floor** on corpus. Note: distinct from LINQ `Min`↔`Max` (already covered). Cheap to add if String-swap infra generalises to static-method pairs. |
| 5 | **`Math.Floor`↔`Math.Ceiling`, `Truncate`/`Round`, `Abs` removal** | swap / drop | **Corpus-ABSENT.** No cite. **[general knowledge]**: rounding common in formatting/money/graphics (Splat `SplatColor` HSL/hex is the closest domain but no cite). | **High** (Floor/Ceiling opposite; Abs removal flips sign handling) | **Low-medium** (`Round`↔`Truncate` equivalent on already-integral values; `Abs` removal equivalent when arg provably non-negative) | **Frequency-floor.** Group with #4 under a "`Math.*` swap" family; ships together or not at all. |
| 6 | **Guard-clause condition flip** (not removal) | `ArgumentOutOfRangeException.ThrowIfNegative(x)` → `ThrowIfPositive`; `ThrowIfNull` → no-op is **already BlockRemoval** | **Present but ALREADY-COVERED as removal.** ThrowIfNull-removal survivors cited: Humanizer `RomanNumeralExtensions`, ZLinq ("ThrowIfNull block-removals on already-validated args"), Nerdbank (`Assumes.NotNull`/`Ensure`), dotnet-debounce (`ThrowIfDisposed`). **They consistently SURVIVE.** | Low-medium (removal survives; condition-flip on `ThrowIf*` siblings is a truer flip) | **HIGH** — the corpus proves guard *removal* is a chronic equivalent/survivor factory (defensive code on already-validated args). A condition-*flip* variant is narrower but the same domain. | **Cautionary.** BlockRemoval already mutates these and they survive → a dedicated guard-removal mutator is **redundant + high-equivalent**. A `ThrowIf*` sibling-swap (`ThrowIfNegative`↔`ThrowIfPositive`, `ThrowIfNull`↔`ThrowIfNotNull`... which mostly don't pair) is thin. **Recommend `not-yet`**: value already captured by BlockRemoval; the residual is noise. |
| 7 | **LINQ `Append`↔`Prepend`, `Union`↔`Intersect`↔`Except`, `Concat`, `DefaultIfEmpty` removal** | sibling swap / removal | **Corpus-ABSENT.** No cite (again: SuperLinq/ZLinq implement, don't consume). **[general knowledge]**: `Union`/`Except`/`Concat` common in set logic but far rarer than `Where`/`Select`. | Medium-high (`Union`↔`Except` genuinely opposite) | Low-medium (`Union`↔`Intersect` equivalent when one set ⊆ other; `Concat` order rarely asserted) | **Frequency-floor.** Natural extension of `LinqSwaps` if/when #2 lands. `Append`↔`Prepend` is a clean opposite (mmap of `First`↔`Last` design). |
| 8 | **`DateTime`/`TimeSpan` `Add*` swaps, `From*` factory swaps, component swaps** | `AddDays`↔`AddHours`, `FromSeconds`↔`FromMinutes`, `.Hours`↔`.Minutes` | **Corpus-ABSENT.** Only DateTime cite is `typeof(DateTime)` as a *dictionary key* in PolyType's schema table (data, not arithmetic). dotnet-debounce uses `TimeProvider`/`FakeTimeProvider` but survivors are boundary guards, not time arithmetic. **[general knowledge]**: common in scheduling/business logic — a domain the corpus (LINQ/serializer/parser libs) simply doesn't sample. | High (`AddDays`↔`AddHours` clearly changes the instant) | Low-medium (equivalent when the delta is 0 or the component is untested) | **Frequency-floor on corpus** — but a genuine gap: the corpus has *no* date-heavy business-logic target. Flag for #60 as "plausibly high-frequency in app code the corpus under-samples". Clean flip, G1-safe (same return type). |
| 9 | **`DateTime.Now`↔`UtcNow`** | swap the property | **Corpus-ABSENT.** | Low-medium | **HIGH** — a `ConfigureAwait`-class hazard: the mutant is behaviour-*equivalent* under any test that doesn't pin the machine timezone/clock, and non-deterministic where it isn't. | **Needs-prototype / likely reject.** Direct parallel to mutato's `ConfigureAwait(true/false)` rejection (G2 observability). Do **not** ship without a measured equivalent-rate. |
| 10 | **Async `WhenAll`↔`WhenAny`** | swap the combinator | **Corpus-ABSENT as target code** (appears only in mutato's *own* orchestrator: `Task.WhenAll(so,se)` / `Task.WhenAny(drain, Delay)` in ALBA's fix). **[general knowledge]**: common in fan-out/fan-in async. | Medium (`WhenAll`→`WhenAny` returns after the first task — real semantic change) | **HIGH** — equivalent when the set has one task or tasks complete together; G1 hazard: `WhenAll` returns `Task`/`Task<T[]>` while `WhenAny` returns `Task<Task>`/`Task<Task<T>>` → **type change breaks callers (CE)**. | **G1 hazard is disqualifying for the naive swap** (return-type differs). Only viable as a guarded rewrite. **Needs-prototype**; subtle. |
| 11 | **Async `.Result` / `.GetAwaiter().GetResult()` / `Task.FromResult`** | remove/rewrite | **Corpus-ABSENT.** **[general knowledge]** common. | Low (no observable behaviour flip — same value, different sync/async mechanics) | **HIGH** — `.Result`↔`GetAwaiter().GetResult()` is behaviour-equivalent (both block); `Task.FromResult(x)` has no meaningful mutant that stays type-valid. | **Reject / `not-yet`.** No behavioural flip (fails G2). Explicitly the subtle-equivalent territory the ticket flagged. |
| 12 | **`Substring` off-by-one, `Replace` no-op, `First`/`Last` char** | `Substring(i)`→`Substring(i±1)`, `Replace(a,b)`→ no-op | **Corpus-THIN.** Parser/lexer targets (ParsecSharp buffer `_index < MaxBufferSize - 1`, lunr lexer) have *boundary* survivors but those are already the **Comparison/Literal** operators, not `Substring`-arg mutation. | Medium (off-by-one on string index) | Medium-high (`Substring` off-by-one → often `ArgumentOutOfRangeException` = kill, or equivalent; `Replace` no-op equivalent when the pattern is absent) | Overlaps mutato's existing numeric-literal (`--numeric-literals`) and boundary operators for the *index arithmetic*. Low marginal value; **`not-yet`**. |
| 13 | **`Contains` negation, `Any()`↔`All()`** | negate / swap | `Any`↔`All` **ALREADY COVERED** — PolyType cites `All`→`Any` on a union-case null check as a real survivor. `Contains` negation is `!xs.Contains(y)` = a Unary-op the negation operator could reach. | High | Low | **Mostly already shipped.** Note `Any`↔`All` explicitly as *done* (per ticket). `Contains`→`!Contains` is the general "force-condition" / negation family (#57 candidate 3), not an API-specific swap. |

---

## High-frequency, low-risk shortlist (the genuinely low-hanging fruit)

Ranked by flip-clarity × G1/G2-safety, with the honest caveat that corpus *frequency* proof is
weak for all of them (the corpus over-samples algorithmic libraries where value already lands on
mutato's existing operators):

1. **String-method swap** (`StartsWith`↔`EndsWith`, `ToUpper`↔`ToLower`, `TrimStart`↔`TrimEnd`,
   `PadLeft`↔`PadRight`, `IndexOf`↔`LastIndexOf`). Cleanest flip, lowest equivalence, **G1-safe**
   (identical signatures), reuses the overload-verified swap infra. The only caveat is
   *unmeasured-value*: no corpus survivor proves frequency, so a prototype spike should confirm it
   fires. This is the top pick and it's shared with #57 candidate 5.
2. **LINQ `Where`/`Distinct`/`Reverse` removal** and **`Append`↔`Prepend` / `Union`↔`Except` swaps** —
   natural extensions of the shipped `LinqSwaps`, G1-safe subset, low equivalence for the removals
   of `Where`. Frequency-floor on corpus but high general-idiom frequency.
3. **`Math.Min`↔`Math.Max`** (+ `Floor`↔`Ceiling`) — clean opposite flips, G1-safe, trivially cheap
   if the swap infra generalises to static-method pairs. Frequency-floor on corpus.

All three are the **same underlying machinery** as mutato's existing LINQ sibling-swap (a
type-preserving, overload-verified method-name swap), which is why they're low-hanging: no new
suppression machinery, both law gates satisfied by construction.

## High-risk / needs-prototype list (subtle equivalent-mutant territory)

- **`??` / `?.` null-handling** (#57 candidate 2) — real value, but equivalent-rate depends on
  flow-provable non-nullness; needs a measured spike. **Medium** risk.
- **`DateTime` `Add*`/`From*` arithmetic swaps** — plausibly high-frequency in app code the corpus
  *doesn't sample*; clean flip, but frequency is unproven here. Prototype on a date-heavy target.
- **`DateTime.Now`↔`UtcNow`** — a `ConfigureAwait`-class G2 hazard (equivalent/non-deterministic in
  most test hosts). Likely **reject**; measure before considering.
- **Async `WhenAll`↔`WhenAny`** — **G1 return-type hazard** (naive swap won't compile) plus high
  equivalence. Only a guarded rewrite is viable. Subtle.
- **Async `.Result` / `Task.FromResult`** — **no behavioural flip (fails G2)**; effectively reject.
- **Guard-clause removal** — the corpus *proves* this is a survivor/equivalent factory, and
  **BlockRemoval already does it**. Redundant; `not-yet`.

## Frequency-floor / `not-yet` (honest absence — flagged, not omitted)

These have **zero corpus survivor evidence** and rest entirely on general .NET-idiom frequency:
`Math.*` (all), `DateTime`/`TimeSpan` arithmetic, `DateTime.Now`↔`UtcNow`, LINQ
`Distinct`/`Union`/`Intersect`/`Except`/`Concat`/`DefaultIfEmpty`/`Append`/`Prepend`, `??`/`?.` (as
a *directly cited* survivor), async combinators, `Substring`/`Replace`. Per the rubric's frequency
floor, each is a `not-yet` *on current corpus evidence* — the fix is not to drop them but to note
the corpus **under-samples the domains they live in** (date/business logic, set-heavy app code,
async fan-out). A targeted real-world run on a date-heavy or set-heavy target would convert the
strongest of these (String-swap, `Math.Min/Max`, `DateTime.Add*`) from `not-yet` to scored.

## Cross-reference to #57 (`MUTATOR-SURVEY-ECOSYSTEMS.md`) and #58 (`STRYKER-GAP-TABLE.md`)

#57 (the cross-ecosystem operator survey) approaches from the *operator-family* angle; #59 from the
*API-call-frequency* angle. Shared rows, cited not re-derived:

| family | #57 (ecosystem gap) | #59 (this doc, API-frequency) |
|---|---|---|
| **String-method swap** | candidate 5 — mutmut `lower↔upper`/`lstrip↔rstrip`/`find↔rfind` analog; "low-equivalent, reuses swap infra" | ranked **#1 shortlist**; flip-clarity high, **corpus-frequency unproven** (no cited survivor even on Humanizer/Shouldly) → *unmeasured-value* |
| **Null-handling `??`/`?.`** | candidate 2 — Stryker `NullCoalescingToAnd`, Infection `Coalesce`/`NullSafe*`; `?.` a JS-only-in-Stryker → unfilled C# niche | needs-prototype; corpus thin (nullable-everywhere but no direct cite) |
| **Return-value family** | candidate **1 — the strongest single candidate** (PIT/Infection default-on; mutato has none) | *out of scope for #59* (a `return`-statement mutator, not an API-call swap) — deferred to #57 |
| **Non-void call-result substitution / STD** | candidate 6 — high noise, gate hard | overlaps guard-removal finding (#59 row 6): corpus shows removal survives → keep opt-in |

The **companion #58 doc, [`STRYKER-GAP-TABLE.md`](STRYKER-GAP-TABLE.md)**, is the Stryker.NET↔mutato
gap table (distinct from #57's cross-ecosystem survey) and holds the authoritative
mutato-coverage/Stryker-parity view; #60 has all three — #57 (ecosystem families), #58 (Stryker
gap), #59 (API frequency).

Net: #59 adds the **frequency reality-check** to #57's family list. The headline #59 contribution
for #60 is the *negative* result — the API families the ticket asked about are corpus-frequency-thin
because the 18-run corpus is algorithmic-library-heavy, so their value scores must lean on
general-idiom frequency and (for String-swap especially) a prototype spike, not corpus proof.

## Sources

- Real-world corpus: `docs/REALWORLD-{ALBA,DEKAF,DEKAF-FULLRUN,DOTNET-AES-EXTRA,DOTNET-DEBOUNCE,`
  `FASTENDPOINTS,HUMANIZER,LUNRCORE,NERDBANK-MESSAGEPACK,NSUBSTITUTE,PARSECSHARP,POLYTYPE,SHOULDLY,`
  `SPACKLENET,SPLAT,SUPERLINQ,ZLINQ}.md`
- Key survivor cites: HUMANIZER (ThrowIfNull removal, `||`→`&&`), ZLINQ (ThrowIfNull block-removals,
  `>=`→`>` capacity guards), POLYTYPE (`All`→`Any` union-case null check, dictionary lookup table),
  DOTNET-DEBOUNCE (boundary guards `>=`→`>`, `ThrowIfDisposed`, internal `++`/`--` counters),
  SUPERLINQ (`>=`/`>` sift comparisons, `<`→`<=` boundaries), LUNRCORE (binary-search/Trimmer
  boundary gaps, stop-word string tables), SHOULDLY (`>=`↔`>`/`<`↔`<=` Unicode-boundary cluster).
- Current operator set: `src/Mutato.CscWrapper/Support.cs` (`LinqSwaps` 657-682, Comparison 601-604,
  BlockRemoval 481-486).
- Companion cross-ecosystem survey: `docs/wayfinder/MUTATOR-SURVEY-ECOSYSTEMS.md` (#57).
- Companion Stryker-gap table: `docs/wayfinder/STRYKER-GAP-TABLE.md` (#58).
