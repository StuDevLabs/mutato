using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Mutato.Cli;

internal static class AssemblyAttributes
{
    /// <summary>The string argument of each assembly-level <paramref name="attribute"/> (by type name, such as
    /// <c>TargetFrameworkAttribute</c>) <paramref name="dll"/> carries, read from its metadata without loading it. An
    /// unreadable file gives what was read before it failed.</summary>
    public static List<string> ReadStrings(string dll, string attribute)
    {
        var values = new List<string>();
        try
        {
            using var pe = new PEReader(File.OpenRead(dll));
            var md = pe.GetMetadataReader();
            foreach (var handle in md.GetAssemblyDefinition().GetCustomAttributes())
            {
                var ca = md.GetCustomAttribute(handle);
                if (ca.Constructor.Kind == HandleKind.MemberReference
                    && md.GetMemberReference((MemberReferenceHandle)ca.Constructor).Parent is
                    { Kind: HandleKind.TypeReference } parent
                    && md.GetString(md.GetTypeReference((TypeReferenceHandle)parent).Name) == attribute
                    && md.GetBlobReader(ca.Value) is var blob
                    && blob.ReadUInt16() == 1 // prolog
                    && blob.ReadSerializedString() is { } value)
                {
                    values.Add(value);
                }
            }
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException
            or UnauthorizedAccessException) { }

        return values;
    }
}
