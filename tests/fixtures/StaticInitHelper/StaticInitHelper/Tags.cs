namespace StaticInitHelper;

// The Html2Markdown shape (MarkdownRenderer.BuildDefaults): a static readonly table built by a
// private helper that nothing else calls. The helper runs once per process, inside type
// initialization, so a warm lane never executes its mutants. They must be routed cold and
// Killed; scored warm they come back Survived.
public static class Tags
{
    // Public, so it stays warm. Its one mutant (the label) is never asserted and survives. It is
    // declared FIRST so it takes the lowest mutant id, and a one-lane sweep breaks its ties by id:
    // its run initializes the tables UNMUTATED, and a survivor does not recycle the lane, so the
    // tables stay frozen for every helper mutant the lane runs afterwards. Left warm, those survive.
    public static IReadOnlyDictionary<string, string> Table(bool tables)
    {
        LastLabel = "table";
        return tables ? WithTables : Defaults;
    }

    public static string LastLabel { get; private set; } = "";

    private static readonly Dictionary<string, string> Defaults = BuildDefaults(false);
    private static readonly Dictionary<string, string> WithTables = BuildDefaults(true);

    private static Dictionary<string, string> BuildDefaults(bool convertTables)
    {
        var renderers = new Dictionary<string, string> { ["b"] = "**" };
        if (convertTables)
        {
            renderers["table"] = "|";
        }

        return renderers;
    }
}

// No test touches this type, so its initializer and helper never run. The helper's mutant must
// read NoCoverage, as any unexecuted site does, not Survived from a green cold run.
public static class Untouched
{
    public static readonly int Seed = MakeSeed();

    private static int MakeSeed() => 2 + 3;
}

// Pidgin's Parser.ReturnUnit shape (#569): a lazy static. The null check runs on every call, but
// only the first decides anything. Label is declared first, so its unasserted mutant takes the
// lower id and runs first in the one lane: it fills _unit unmutated, and a check or body mutant
// left warm after it would find the field set and falsely survive.
public static class Units
{
    public static string LastLabel { get; private set; } = "";

    public static string Label()
    {
        LastLabel = "unit";
        return Unit;
    }

    private static string? _unit;

    private static string Unit
    {
        get
        {
            if (_unit == null)
            {
                _unit = "()";
            }

            return _unit;
        }
    }
}
