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
        return Of(key, ordinal);
    }

    /// <summary>The uid of the <paramref name="ordinal"/>th case under <paramref name="key"/>; the first one's is
    /// also the uid for a case discovery didn't list. The ordinal goes first, up to a line break no ordinal holds, so
    /// no key can pass for another key with an ordinal.</summary>
    public static string Of(string key, int ordinal = 1) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{ordinal}\n{key}")), 0, 16).ToLowerInvariant();
}
