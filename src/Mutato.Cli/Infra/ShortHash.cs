using System.Security.Cryptography;
using System.Text;

namespace Mutato.Cli.Infra;

internal static class ShortHash
{
    /// <summary>The first <paramref name="hexChars"/> (even) lowercase hex digits of the SHA-256 of
    /// <paramref name="s"/>'s UTF-8. History keys and file names, handles and line hashes are persisted, so neither
    /// a call site's input nor its length may change.</summary>
    public static string Of(string s, int hexChars) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)), 0, hexChars / 2);
}
