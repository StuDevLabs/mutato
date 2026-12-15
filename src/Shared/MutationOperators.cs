namespace Mutato;

/// <summary>
/// The mutation operators by the names a user writes. An operator is a catalog category (<c>BlockRemoval</c>), written
/// in kebab case (<c>block-removal</c>) or as it is, in any letter case: <c>exclude-operators</c> and
/// <c>// mutation disable</c> comments take these. Stryker.NET's mutator names map onto them for
/// <c>// Stryker disable</c> comments and an imported <c>ignore-mutations</c> (ADR 0004).
/// </summary>
internal static class MutationOperators
{
    /// <summary>Every category a front-end writes: csc-mutato's, then the ones only fsc-mutato writes.</summary>
    public static readonly IReadOnlyList<string> Categories =
    [
        "Arithmetic", "Assignment", "AssignmentRemoval", "Bitwise", "BlockRemoval", "Boolean", "CallRemoval",
        "Comparison", "DataTable", "DateTime", "Equality", "ForcedConditional", "GuardRemoval", "InitializerValue",
        "Linq", "LinqUnwrap", "Literal", "Logical", "Math", "Pattern", "Return", "String", "StringMethod", "Unary",
        "Update",
        "Argument", "Char", "CollectionLiteral", "Composition", "Guard", "LogicalOperand", "ModuleFn", "Option",
        "OptionDefault", "PatternConstant", "Pipeline", "StringConcat", "Unwrap",
    ];

    private static readonly Dictionary<string, string> CategoryByKey =
        Categories.ToDictionary(Key, c => c, StringComparer.Ordinal);

    /// <summary>A category as a user writes it: <c>BlockRemoval</c> → <c>block-removal</c>.</summary>
    public static string Name(string category) =>
        string.Concat(category.Select((c, i) => char.IsUpper(c) && i > 0 ? "-" + char.ToLowerInvariant(c)
            : char.ToLowerInvariant(c).ToString()));

    /// <summary>The category <paramref name="name"/> means (<c>block-removal</c>, <c>BlockRemoval</c>,
    /// <c>blockremoval</c>), or null for a name no front-end writes.</summary>
    public static string? Category(string name) => CategoryByKey.GetValueOrDefault(Key(name));

    /// <summary>Stryker.NET's mutators (its <c>Mutator</c> enum), each with the categories that make the same kind of
    /// change. An empty list is a mutator mutato has no counterpart to: the name is valid and covers nothing.</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> Stryker =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Statement"] = ["BlockRemoval", "CallRemoval", "AssignmentRemoval", "GuardRemoval"],
            ["Arithmetic"] = ["Arithmetic"],
            ["Block"] = ["BlockRemoval", "CallRemoval", "AssignmentRemoval", "GuardRemoval"],
            // Stryker's equality mutator also flips <, <=, > and >=, and relational and is-not patterns.
            ["Equality"] = ["Equality", "Comparison", "Pattern"],
            ["Boolean"] = ["Boolean"],
            // and/or patterns are Stryker's logical mutator.
            ["Logical"] = ["Logical", "Pattern"],
            ["Assignment"] = ["Assignment"],
            ["Unary"] = ["Unary"],
            ["Update"] = ["Update"],
            ["Checked"] = [],
            ["Linq"] = ["Linq", "LinqUnwrap"],
            ["String"] = ["String"],
            ["Bitwise"] = ["Bitwise"],
            ["Initializer"] = [],
            ["Regex"] = [],
            ["NullCoalescing"] = [],
            ["Math"] = ["Math"],
            ["StringMethod"] = ["StringMethod"],
            ["Conditional"] = ["ForcedConditional"],
            ["CollectionExpression"] = [],
        };

    private static string Key(string name) =>
        new([.. name.Where(c => c is not ('-' or '_' or ' ')).Select(char.ToLowerInvariant)]);
}
