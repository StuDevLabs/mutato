namespace Mutato;

/// <summary>One site a rewrite left out on purpose: why, what kind of site, and a key that names it once however many
/// times the rewrite reaches it (a partial type's parts share their type's name).</summary>
internal sealed record ExcludedSite(string Reason, string Kind, string Key);

/// <summary>How many sites of one kind one reason left out: a row of the recovery record's <c>Excluded</c>.</summary>
internal sealed record RecoveryExclusion(string Reason, string Kind, int Count);

/// <summary>
/// What both wrappers leave unmutated on purpose, counted beside the catalog so a run that comes out empty, or short,
/// can say why. The reasons: the author's <c>[ExcludeFromCodeCoverage]</c> and disable comments, the project's
/// <c>ignore-methods</c>, <c>exclude-files</c> and <c>exclude-operators</c>, the invariant calls (asserts, argument
/// guards, disposal) no wrapper ever mutates, the C# code that only feeds a diagnostic (log arguments and the locals
/// only they read), the C# members whose compiled IL InlineIL.Fody rewrites, and the F# literals too large to
/// instrument in one method. Generated
/// files and package sources are left out a file at a time too, and have sidecars of their own. A mutant a disable comment took out is in the catalog as well, so the report can list it.
/// </summary>
internal static class Exclusions
{
    public const string ExcludeFromCodeCoverage = "ExcludeFromCodeCoverage";
    public const string IgnoreMethods = "ignore-methods";
    public const string Invariant = "invariant";
    public const string DiagnosticOnly = "diagnostic-only";
    public const string ExcludeFiles = "exclude-files";
    public const string ExcludeOperators = "exclude-operators";
    public const string DisableComment = "disable-comment";
    public const string LargeLiteral = "large-literal";
    public const string InlineIl = "inline-il";

    public const string Type = "type";
    public const string Member = "member";
    public const string Call = "call";
    public const string Local = "local";
    public const string File = "file";
    public const string Mutant = "mutant";
    public const string Literal = "literal";

    /// <summary>Each distinct site once, counted by reason and kind, in a fixed order.</summary>
    public static RecoveryExclusion[] Tally(IEnumerable<ExcludedSite> sites) =>
        Sum(sites.Distinct().Select(s => new RecoveryExclusion(s.Reason, s.Kind, 1)));

    /// <summary>Rows of the same reason and kind added up, as several targets' records are for one run.</summary>
    public static RecoveryExclusion[] Sum(IEnumerable<RecoveryExclusion> rows) =>
        [
            .. rows.GroupBy(r => (r.Reason, r.Kind))
                .Select(g => new RecoveryExclusion(g.Key.Reason, g.Key.Kind, g.Sum(r => r.Count)))
                .Where(r => r.Count > 0)
                .OrderBy(r => Rank(r.Reason)).ThenBy(r => Rank(r.Kind)).ThenBy(r => r.Reason, StringComparer.Ordinal)
                .ThenBy(r => r.Kind, StringComparer.Ordinal),
        ];

    private static int Rank(string word) => word switch
    {
        ExcludeFromCodeCoverage or Type => 0,
        IgnoreMethods or Member => 1,
        ExcludeFiles or File => 2,
        Invariant or Call => 3,
        DiagnosticOnly or Local => 4,
        DisableComment or Mutant => 5,
        ExcludeOperators => 6,
        LargeLiteral or Literal => 7,
        InlineIl => 8,
        _ => 9,
    };
}
