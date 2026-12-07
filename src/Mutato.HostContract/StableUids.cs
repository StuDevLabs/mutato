using System.Security.Cryptography;
using System.Text;

namespace Mutato.HostContract;

/// <summary>
/// Test uids that name the same case in every process of a run (#880). Each process starts from its own copy of the
/// tests' output folder, and a framework's own id can hash the assembly's full path (VSTest's TestCase.Id, xUnit's
/// unique ids), so the same case has a different one in each copy. A driver keys each case by what names it apart
/// from its path, in discovery order, which is the assembly's and the same in every process; <see cref="Next"/> hashes
/// the key with the case's ordinal among the cases that share it.
/// </summary>
public sealed class StableUids
{
    private readonly Dictionary<string, int> seen = new(StringComparer.Ordinal);

    /// <summary>The uid of the next case discovery found under <paramref name="key"/>.</summary>
    public string Next(string key)
    {
        var ordinal = seen[key] = seen.GetValueOrDefault(key) + 1;
        return Of(ordinal == 1 ? key : $"{key}\n#{ordinal}");
    }

    /// <summary>The uid for <paramref name="key"/> alone: for a case discovery didn't list.</summary>
    public static string Of(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0, 16).ToLowerInvariant();
}
