namespace TypeInitDefault;

// ===========================================================================================
// TYPE-INIT DEFAULT fixture (#825): XenoAtom.CommandLine's CommandConfig.Default.
//
// Default is built once per process, inside Options' type initializer, under whichever test reads
// it first; every later test reads that instance. Strict's initializer also runs for each test
// that builds an Options of its own, so it runs in the second unmutated pass too and the
// first-touch scan doesn't find it. The coverage pass credits it to those tests and to the one
// that triggered the type initializer, and none of them notices `true -> false`: the test that
// would, Unknown_option_is_an_error_by_default, only reads Default.
//
// Name's `"app"` is the CONTROL: the test that reads it (A_Default_name_is_app) built Default, so
// it is credited either way, and the mutant is killed with or without the fix.
// ===========================================================================================
public sealed class Options
{
    public static readonly Options Default = new();

    public bool Strict { get; init; } = true;

    public string Name { get; init; } = "app";
}

public static class Parser
{
    /// <summary>1 for an option when parsing is strict, else 0.</summary>
    public static int Parse(string arg, Options? options = null)
    {
        options ??= Options.Default;
        return arg.StartsWith("--", StringComparison.Ordinal) && options.Strict ? 1 : 0;
    }
}
