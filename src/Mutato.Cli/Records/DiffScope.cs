using System.Text.Json.Serialization;
using Mutato.Cli.Setup;

namespace Mutato.Cli.Records;

/// <summary>What the score of a <c>--since</c> run covers, for every output to say beside it: the changed lines, not
/// the project.</summary>
/// <param name="Since">The ref the run compared with, as it resolved it.</param>
/// <param name="Base">The commit the changes are counted from: the merge base of <paramref name="Since"/> and HEAD.
/// </param>
internal sealed record DiffScope(string Since, string Base)
{
    /// <summary>What is covered, as a title over <see cref="Since"/> and <see cref="ShortBase"/>.</summary>
    public const string Title = "Changed lines only";

    /// <summary>The run's diff, or null for a run without <c>--since</c>.</summary>
    public static DiffScope? Of(RunPlan plan) =>
        plan.SinceScope is { } scope ? new(scope.SinceRef, scope.BaseSha) : null;

    [JsonIgnore]
    public string ShortBase => Base[..Math.Min(8, Base.Length)];

    /// <summary>"Changed lines only, since origin/main (1a2b3c4d)".</summary>
    public string Label => $"{Title}, since {Since} ({ShortBase})";
}
