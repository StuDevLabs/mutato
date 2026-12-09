namespace Mutato.Cli.Infra;

/// <summary>
/// Ends the command with <see cref="ExitCode"/>. Code below <c>Commands</c> throws this instead of ending the process,
/// so every <c>finally</c> on the way out runs (temp folders, workers, the cursor, the window), and the command that
/// started it decides how the process ends. <see cref="Exception.Message"/> is what the user reads, written to stderr
/// once the stack has unwound; an empty one adds nothing to what was already said.
/// </summary>
internal sealed class ExitException(int exitCode, string message) : Exception(message)
{
    public int ExitCode
    {
        get;
    } = exitCode;

    /// <summary>A refusal: nothing trustworthy came of the run (<c>ExitCodes.NoResult</c>).</summary>
    public static ExitException Refused(string message) => new(1, message);

    /// <summary>Lines said as one refusal.</summary>
    public static ExitException Refused(IEnumerable<string> lines) => Refused(string.Join(Environment.NewLine, lines));

    /// <summary>Ctrl-C before anything was scored (<c>ExitCodes.Aborted</c>).</summary>
    public static ExitException Aborted(string message) => new(130, message);
}
