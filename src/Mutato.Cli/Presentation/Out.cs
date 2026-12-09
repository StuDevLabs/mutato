namespace Mutato.Cli.Presentation;

/// <summary>
/// The lines a run prints outside its cards: what a run that ends before it has a UI, or after its UI stopped, still
/// says (<see cref="Say"/>), and a warning from a module with no UI to hand, such as a record that could not be written
/// (<see cref="Warn"/>). Each goes to the GUI session too, as every card line does. A refusal that ends the run is
/// <see cref="SetupLog.Refuse"/>.
/// </summary>
internal static class Out
{
    /// <summary>Standard error, for the few APIs that take the writer their warnings go to.</summary>
    public static TextWriter Errors => Console.Error;

    /// <summary>A line on standard output, printed now in both modes.</summary>
    public static void Say(string line)
    {
        GuiSession.Current?.Note(line);
        Console.WriteLine(line);
    }

    /// <summary>A warning on standard error, printed now in both modes.</summary>
    public static void Warn(string line)
    {
        GuiSession.Current?.Note(line, warn: true);
        Console.Error.WriteLine(line);
    }
}
