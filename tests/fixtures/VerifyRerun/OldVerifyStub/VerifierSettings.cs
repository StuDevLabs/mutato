using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace VerifyTests;

/// <summary>Verify 11–18 in miniature: every snapshot prefix may be used once per process, and there
/// is no public switch to relax that.</summary>
public static class VerifierSettings
{
    private static readonly ConcurrentDictionary<string, byte> prefixes = new();

    public static void Check(object actual, object expected, [CallerMemberName] string test = "")
    {
        if (!prefixes.TryAdd(test, 0))
        {
            throw new InvalidOperationException($"The prefix has already been used: {test}");
        }

        if (!Equals(actual, expected))
        {
            throw new InvalidOperationException($"{test}: expected {expected}, got {actual}");
        }
    }
}
