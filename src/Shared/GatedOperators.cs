namespace Mutato;

/// <summary>
/// The gated mutation operators (#191): rows that clear the rubric's law-gates but fail a
/// Stage-2 noise/value floor, so each ships behind its own opt-in flag. A closed set with
/// ONE canonical name per row — the CLI flag (<c>--collection-literals</c>), the config key
/// (<c>collection-literals</c>) and the wire CSV (<c>MUTATO_GATED</c>) are all the same
/// string, and every C# site reads it from here instead of hand-typing it. The F# consumer
/// (RewriteCore.fs's <c>gated "collection-literals"</c> checks) still spells each name as a
/// literal — crossing into F# the name lands as a string on the wire either way — so
/// FscRewriter.Tests' InstrumentationContractTests pins every canonical name against the
/// row it must activate.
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
    InitializerValue,
}

internal static class GatedOperators
{
    // `const` rather than a table lookup so they can serve as case labels. MutationConfig's
    // keys come from a kebab-case naming policy over its property names, which yields these
    // same strings — MutationConfigTests pins that.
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
    public const string InitializerValue = "initializer-value";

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
        GatedOperator.InitializerValue => InitializerValue,
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "unknown gated operator"),
    };

    /// <summary>Whether <paramref name="frontEnd"/> actually acts on a row. Not decoration:
    /// the CLI warns up front about a flag the target's wrapper ignores
    /// (<see cref="InstrumentationRequest.UnhonouredBy"/>), and until #357 every gated row
    /// was fsc-only, so that warning could be written as one blanket "C# honours none of
    /// them". <see cref="GuardRemoval"/> is the first csc row, so the question is now
    /// per-operator and has to be answered here — beside the name — rather than inferred at
    /// the warning site. <see cref="AssignmentRemoval"/> (#361) is the second csc row and
    /// <see cref="CallRemoval"/> (#418) the third; <see cref="LinqUnwrap"/> (#415) follows. <see cref="ForceConditionals"/> (#453) is the
    /// first row both front-ends honour, which is why this is a predicate over a pair rather
    /// than one front-end per row; <see cref="PatternConstants"/> is the second, its C# half
    /// mirroring the F# one's name and semantics. <see cref="MathMethods"/> (#419) and
    /// <see cref="DateTimeUnits"/> (#420) are csc rows: F# ships its copy of both tables
    /// default-on, ungated. <see cref="NumericUnary"/> (#417) is a csc row, and so is
    /// <see cref="ForIncrements"/> (#527), and <see cref="InitializerValue"/>
    /// (#553).</summary>
    public static bool HonouredBy(GatedOperator op, InstrumentationFrontEnd frontEnd) => op switch
    {
        GatedOperator.ForceConditionals or GatedOperator.PatternConstants => true,
        GatedOperator.GuardRemoval or GatedOperator.AssignmentRemoval or GatedOperator.CallRemoval
            or GatedOperator.LinqUnwrap or GatedOperator.MathMethods or GatedOperator.DateTimeUnits
            or GatedOperator.NumericUnary or GatedOperator.ForIncrements
            or GatedOperator.InitializerValue => frontEnd == InstrumentationFrontEnd.Csc,
        _ => frontEnd == InstrumentationFrontEnd.Fsc,
    };

    /// <summary>The MUTATO_GATED wire form: canonical names in canonical order, empty =
    /// every gated row off.</summary>
    public static string Csv(IReadOnlySet<GatedOperator> on) =>
        string.Join(",", All.Where(on.Contains).Select(Name));

    /// <summary>Inverse of <see cref="Csv"/>. Unknown names are dropped — same outcome as
    /// the F# consumer, where a set-membership check simply never hits them; either way the
    /// defaults stay closed (#191's contract: a gated row must never turn itself on).</summary>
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
