using Mutato.HostContract;

namespace Mutato.Cli;

internal static class TestSelectionFilter
{
    /// <summary>The selection as a driver asks it, or null when there is none.</summary>
    public static TestFilter? ToFilter(this TestSelection? selection) => selection is null
        ? null
        : new(selection.ByClass ? selection.Matches : null, selection.Matches);
}
