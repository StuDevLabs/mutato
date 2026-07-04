using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace GeneratedPartials;

// Pins the generator-output incident (Brighter CommandProcessor): the real csc runs
// source generators during emit, so [LoggerMessage]/[GeneratedRegex] partials have
// implementations in the produced assembly — but a re-created analysis compilation
// WITHOUT the generators sees phantom CS8795s, the semantic model degrades, and the
// backstop reverts the whole file: 0 mutants where there should be many.
public sealed partial class Notifier(ILogger logger)
{
    [LoggerMessage(Level = LogLevel.Information, Message = "sent {Count} items")]
    private partial void LogSent(int count);

    public int Send(int a, int b)
    {
        var total = a + b;
        LogSent(total);
        return total * 2;
    }
}

public static partial class Ids
{
    [GeneratedRegex("^[a-z]+$")]
    private static partial Regex Lower();

    public static bool IsLowerWord(string s) => s.Length > 0 && Lower().IsMatch(s);
}
