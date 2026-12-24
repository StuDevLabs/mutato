using System.Text;

namespace Mutato;

internal static class ResponseFile
{
    // Minimal csc response-file tokenizer. Returns each token's RAW text (quotes
    // intact) plus its unquoted value. We must preserve raw text verbatim: csc's
    // comma-list switches (/embed:"a,b" /analyzer:...) rely on the quotes staying
    // exactly where they were, so we only rewrite the tokens we actually change.
    public static List<(string Raw, string Value)> Tokenize(string text)
    {
        var toks = new List<(string, string)>();
        var raw = new StringBuilder();
        var val = new StringBuilder();
        bool inQuote = false, has = false;

        void Flush()
        {
            if (has)
            {
                toks.Add((raw.ToString(), val.ToString()));
                raw.Clear();
                val.Clear();
                has = false;
            }
        }

        foreach (var c in text)
        {
            if (c == '"')
            {
                raw.Append(c);
                inQuote = !inQuote;
                has = true;
            }
            else if (!inQuote && (c == ' ' || c == '\t' || c == '\r' || c == '\n'))
            {
                Flush();
            }
            else
            {
                raw.Append(c);
                val.Append(c);
                has = true;
            }
        }
        Flush();
        return toks;
    }

    /// <summary>Extracts the output assembly file name from <c>/out:</c> (or <c>-out:</c>) in
    /// <paramref name="argv"/> and any top-level <c>@rsp</c> without loading Roslyn. Returns false
    /// when no <c>/out:</c> is found, a nested <c>@rsp</c> makes the switch order ambiguous, or the
    /// response file contains <c>#</c> comment lines, so the caller falls through to Roslyn's own
    /// parser.</summary>
    public static bool TryExtractOutputFileName(string[] argv, out string fileName)
    {
        fileName = "";
        string? lastOut = null;

        foreach (var arg in argv)
        {
            if (arg.StartsWith('@'))
            {
                var rspPath = arg[1..];
                string rspText;
                try
                {
                    if (!File.Exists(rspPath))
                    {
                        return false;
                    }
                    rspText = File.ReadAllText(rspPath).TrimStart('\uFEFF');
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException
                    or ArgumentException or NotSupportedException)
                {
                    return false;
                }

                if (HasCommentLine(rspText))
                {
                    return false;
                }

                foreach (var (_, value) in Tokenize(rspText))
                {
                    if (value.StartsWith('@'))
                    {
                        return false;
                    }
                    if (OutValue(value) is { } outPath)
                    {
                        lastOut = outPath;
                    }
                }
            }
            else if (OutValue(arg) is { } outPath)
            {
                lastOut = outPath;
            }
        }

        if (string.IsNullOrEmpty(lastOut))
        {
            return false;
        }

        var normalized = lastOut.Replace('\\', '/');
        var name = Path.GetFileName(normalized);
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        fileName = name;
        return true;
    }

    /// <summary>Whether the environment's target filter rules out <paramref name="outputFileName"/>
    /// without needing to read sources, frameworks or Roslyn options.</summary>
    public static bool IsExcludedByEnv(string outputFileName, Func<string, string?> env)
    {
        if (env(EnvKnobs.Targets.Name) is { Length: > 0 } targetsPath)
        {
            var targets = InstrumentationRequest.ReadTargets(targetsPath);
            return !targets.Any(t => string.Equals(t.Assembly, outputFileName, StringComparison.OrdinalIgnoreCase));
        }

        if (env(EnvKnobs.Only.Name) is { Length: > 0 } only)
        {
            return !string.Equals(only, outputFileName, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool HasCommentLine(string rspText)
    {
        foreach (var line in rspText.AsSpan().EnumerateLines())
        {
            if (line.TrimStart().StartsWith('#'))
            {
                return true;
            }
        }

        return false;
    }

    private static string? OutValue(string token)
    {
        if (token.Length > 5
            && (token.StartsWith("/out:", StringComparison.OrdinalIgnoreCase)
                || token.StartsWith("-out:", StringComparison.OrdinalIgnoreCase)))
        {
            return token[5..].Trim('"');
        }

        return null;
    }
}
