namespace Mutato;

/// <summary>
/// The gated mutation operators: rows that clear the rubric's law-gates but fail a
/// Stage-2 noise/value floor, so each ships behind its own opt-in flag. A closed set with
/// ONE canonical name per row — the CLI flag (<c>--collection-literals</c>), the config's
/// <c>operators</c> entry (<c>collection-literals</c>) and the wire CSV (<c>MUTATO_GATED</c>) are all the same
/// string, and every site reads it from here instead of hand-typing it, fsc-mutato's
/// RewriteCore.fs included (it references this library).
/// </summary>
internal enum GatedOperator
{
    CollectionLiterals,
    PatternConstants,
    ForceConditionals,
    OptionDefaults,
    BlankPredicates,
    GuardRemoval,
    AssignmentRemoval,
    CallRemoval,
    LinqUnwrap,
    MathMethods,
    DateTimeUnits,
    NumericUnary,
    ForIncrements,
    PatternBounds,
    BareIfConditions,
    NullHandling,
}

internal static class GatedOperators
{
    // `const` rather than a table lookup so they can serve as case labels. MutationConfig.OperatorNames
    // and the schema's operators enum are built from these — MutationConfigTests pins both.
    public const string CollectionLiterals = "collection-literals";
    public const string PatternConstants = "pattern-constants";
    public const string ForceConditionals = "force-conditionals";
    public const string OptionDefaults = "option-defaults";
    public const string BlankPredicates = "blank-predicates";
    public const string GuardRemoval = "guard-removal";
    public const string AssignmentRemoval = "assignment-removal";
    public const string CallRemoval = "call-removal";
    public const string LinqUnwrap = "linq-unwrap";
    public const string MathMethods = "math-methods";
    public const string DateTimeUnits = "date-time-units";
    public const string NumericUnary = "numeric-unary";
    public const string ForIncrements = "for-increments";
    public const string PatternBounds = "pattern-bounds";
    public const string BareIfConditions = "bare-if-conditions";
    public const string NullHandling = "null-handling";

    /// <summary>Declaration order is the canonical CSV order — the order the CLI emitted
    /// before the set was typed, so <see cref="Csv"/> stays byte-stable against existing
    /// instrument-cache stamps.</summary>
    public static readonly IReadOnlyList<GatedOperator> All = Enum.GetValues<GatedOperator>();

    public static string Name(GatedOperator op) => op switch
    {
        GatedOperator.CollectionLiterals => CollectionLiterals,
        GatedOperator.PatternConstants => PatternConstants,
        GatedOperator.ForceConditionals => ForceConditionals,
        GatedOperator.OptionDefaults => OptionDefaults,
        GatedOperator.BlankPredicates => BlankPredicates,
        GatedOperator.GuardRemoval => GuardRemoval,
        GatedOperator.AssignmentRemoval => AssignmentRemoval,
        GatedOperator.CallRemoval => CallRemoval,
        GatedOperator.LinqUnwrap => LinqUnwrap,
        GatedOperator.MathMethods => MathMethods,
        GatedOperator.DateTimeUnits => DateTimeUnits,
        GatedOperator.NumericUnary => NumericUnary,
        GatedOperator.ForIncrements => ForIncrements,
        GatedOperator.PatternBounds => PatternBounds,
        GatedOperator.BareIfConditions => BareIfConditions,
        GatedOperator.NullHandling => NullHandling,
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "unknown gated operator"),
    };

    /// <summary>The flag's <c>--help</c> text: what the row mutates, and the floor that keeps it off by default.</summary>
    public static string Description(GatedOperator op) => op switch
    {
        GatedOperator.CollectionLiterals =>
            "F#: also remove one element at a time from small collection literals ([ GET; HEAD ] -> [ GET ]). Off by default: noise floor",
        GatedOperator.PatternConstants =>
            "F# and C#: also mutate char/string constants in patterns (F#: | 'b' -> … becomes | '\\000' -> …; C#: is \"ul\" or \"ol\", { Name: \"b\" }, switch arms and case labels). Off by default: noise floor, and in a match or switch the site is the whole match, so each mutant duplicates it",
        GatedOperator.ForceConditionals =>
            "Also force conditions to true and to false (F#: if-conditions; C#: if conditions, ternaries over a comparison, negation, pattern or compound condition, and loop conditions forced false; a C# ternary or if/else over a bare bool is forced by default). Off by default: survivors above the shipped rate or mostly message text, the kills coverage-shaped, and it adds about a third to the mutant count",
        GatedOperator.OptionDefaults =>
            "F#: also neutralize option fallbacks (Option.defaultValue d x -> d, defaultArg x d -> d). Off by default: observable only where the Some path is asserted",
        GatedOperator.BlankPredicates =>
            "F#: also swap String.IsNullOrEmpty with String.IsNullOrWhiteSpace. Off by default: observable only on whitespace-only input, which suites rarely pin",
        GatedOperator.GuardRemoval =>
            "C#: also DELETE guard clauses — an else-less `if` whose whole body is a throw or return (if (x is null) throw …;). Not the same mutant as flipping the condition, which ships already: a flipped guard fires on VALID input so any happy-path test kills it, while a REMOVED guard is killable only by a test that asserts the rejection. Off by default on the noise floor: survivors run at roughly twice the shipped set's rate, and fast-path guards — where both paths agree by design — are equivalents no carve-out can spot",
        GatedOperator.AssignmentRemoval =>
            "C#: also DELETE simple assignment statements (_x = x; this.Prop = value; items[i] = v;) — the largest shape no shipped operator reaches (12.4 sites/kLOC, present in every corpus target). Locals are removed only where they are already definitely assigned, so no mutant can read an unassigned variable. Off by default on the noise floor, a close call: survivors run at the shipped set's own rate, but on an assertion library most of them are one idiom — a value re-normalised only to appear in a failure message — that no carve-out can spot, and an options object whose defaults the tests never read survives every one of them",
        GatedOperator.CallRemoval =>
            "C#: also DELETE call statements whose result is discarded (list.Remove(x); sb.Append(y); dict.TryAdd(k, v);) — BlockRemoval's statement-position rule extended past void calls. Diagnostic calls in the carve-out registry, awaited calls and calls that declare a variable are left alone. Off by default on the noise floor: survivors run at half the shipped set's rate, but most of them repeat state another statement already sets — a builder cleared on both rent and return, a reader advanced to the token it is on, a stack popped before it is dropped — which no carve-out can spot. Fluent calls whose result is unused (sb.Append(x);) are almost all killed",
        GatedOperator.LinqUnwrap =>
            "C#: also unwrap Enumerable.Where / Distinct / Reverse to their receiver (xs.Where(p) -> xs) where the receiver already has the call's type. Off by default on the noise floor: measured on four full suites, survivors run at three times the shipped set's rate (6 of 11 covered against 17%), and five of the six are filters whose removal no test can see — a Where(s => s.Length != 0) before an Append, a Where(t => t != null) after a lookup that never misses",
        GatedOperator.MathMethods =>
            "C#: also swap System.Math and System.MathF methods for their opposite (Min/Max, Floor/Ceiling, Round/Truncate), only where the resolved overload has a twin, so Round(x, digits) and Round(x, MidpointRounding) are left alone and every mutant compiles. Off by default on the noise floor: survivors run well above the shipped set's rate, a third of covered mutants against a fifth, though nearly all of them are genuine gaps (a length bound or batch cap no test drives past)",
        GatedOperator.DateTimeUnits =>
            "C#: also swap the unit of DateTime/DateTimeOffset adders (AddDays/AddHours, AddMinutes/AddSeconds, AddMilliseconds->AddSeconds, AddYears/AddMonths) and TimeSpan factories (FromDays/FromHours, FromMinutes/FromSeconds, FromMilliseconds->FromSeconds). Float-taking and int-taking units never cross, and a zero amount is left alone. Off by default on the noise floor: most covered mutants survive, and most of those survivors are default or constant timeouts (a visibility timeout, a retention period, a timer interval) that no test reads",
        GatedOperator.NumericUnary =>
            "C#: also flip the sign of a numeric operand (-x <-> +x) and drop a bitwise complement (~x -> x), reported as Unary beside !x -> x. Unsigned operands and constants that only convert because they are constant are left alone. Off by default on the noise floor: survivors run at the shipped set's own rate, but on five corpus targets every sign flip it offered was a -1 literal, so it acts as the opt-in numeric-literal operator, and its survivors are -1 sentinels overwritten or guarded before they are read",
        GatedOperator.ForIncrements =>
            "C#: also swap ++ and -- in a for loop's incrementor (for (...; ...; i++) -> i--). Off by default on the value floor: on six corpus targets none of 88 covered survived and four in five died of an index fault or the loop budget rather than a failed assertion, so a kill says the loop ran, which coverage already says. ++ and -- everywhere else (a statement, buf[pos++], if (--refs == 0)) are mutated by default",
        GatedOperator.PatternBounds =>
            "C#: also shift the bound of a relational pattern onto or off its constant (is >= 1000 and < 2000 -> is > 1000 and < 2000), wherever the shifted pattern binds; in a switch, a shift whose constant an earlier arm already takes is left alone. Off by default on the noise floor: on five corpus targets survivors ran at the binary boundary shift's own rate, but of 49, 19 were equivalent or showed only with other locale data and 22 were char or Unicode range edges",
        GatedOperator.BareIfConditions =>
            "C#: also force an else-less `if` whose condition is a bare bool (if (task.IsCompleted) …, if (got) …, if (options.Enabled) …) to true and to false — with the default-on `if`/`else` and ternary over a bare bool, the sites Stryker's negate-condition mutant reaches and no other operator does. A subset of --force-conditionals, which also forces comparison, negation, pattern and compound conditions. Off by default on the noise floor: on six corpus targets survivors ran at about one and a half times the shipped set's rate, a fifth of them one repeated idiom (a cancellation poll forced false), and two in five log or telemetry guards, platform checks, failure-message text, fast paths or bodies that change nothing when run twice. On a suite strong enough that the shipped set rarely survives, it rarely survives either",
        GatedOperator.NullHandling =>
            "C#: also mutate null handling: a ?? b -> a and -> b, x?.M() -> x.M() and x?[i] -> x[i] (one mutant per ? of a chain), x ??= y -> x = y. No mutant where nullable flow analysis proves the operand non-null. Off by default on the noise floor: on four corpus targets about half of covered mutants survived, three times the shipped set's rate, and two survivors in three were null paths that are fine by convention rather than untested — an optional dependency's default no test varies, an extension that tolerates a null receiver, a ?? throw guard, failure-message text or a memoised ??=",
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "unknown gated operator"),
    };

    /// <summary>Whether <paramref name="frontEnd"/> actually acts on a row. Not decoration:
    /// the CLI warns up front about a flag the target's wrapper ignores
    /// (<see cref="InstrumentationRequest.UnhonouredBy"/>), so the question is per-operator
    /// and is answered here, beside the name, rather than inferred at the warning site. Some
    /// rows one front-end honours and some both, so this is a predicate over a pair rather
    /// than one front-end per row.</summary>
    public static bool HonouredBy(GatedOperator op, InstrumentationFrontEnd frontEnd) => op switch
    {
        GatedOperator.ForceConditionals or GatedOperator.PatternConstants => true,
        GatedOperator.GuardRemoval or GatedOperator.AssignmentRemoval or GatedOperator.CallRemoval
            or GatedOperator.LinqUnwrap or GatedOperator.MathMethods or GatedOperator.DateTimeUnits
            or GatedOperator.NumericUnary or GatedOperator.ForIncrements or GatedOperator.PatternBounds
            or GatedOperator.BareIfConditions or GatedOperator.NullHandling => frontEnd == InstrumentationFrontEnd.Csc,
        _ => frontEnd == InstrumentationFrontEnd.Fsc,
    };

    /// <summary>The MUTATO_GATED wire form: canonical names in canonical order, empty =
    /// every gated row off.</summary>
    public static string Csv(IReadOnlySet<GatedOperator> on) =>
        string.Join(",", All.Where(on.Contains).Select(Name));

    /// <summary>Inverse of <see cref="Csv"/>. Unknown names are dropped — same outcome as
    /// the F# consumer, where a set-membership check simply never hits them; either way the
    /// defaults stay closed (a gated row must never turn itself on).</summary>
    public static IReadOnlySet<GatedOperator> Parse(string? csv)
    {
        var on = new HashSet<GatedOperator>();
        foreach (var token in (csv ?? "").Split(
            ',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var op in All)
            {
                if (string.Equals(token, Name(op), StringComparison.OrdinalIgnoreCase))
                {
                    on.Add(op);
                }
            }
        }

        return on;
    }
}
