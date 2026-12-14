using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Mutato.Cli;

internal static class AssemblyAttributes
{
    public static bool ReferencesMSTestRegistration(string dll)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(dll));
            if (pe.PEHeaders.CorHeader is not { EntryPointTokenOrRelativeVirtualAddress: not 0 })
            {
                return false;
            }

            var md = pe.GetMetadataReader();
            return md.MemberReferences.Any(h =>
            {
                var member = md.GetMemberReference(h);
                if (member.Parent.Kind != HandleKind.TypeReference)
                {
                    return false;
                }

                var type = md.GetTypeReference((TypeReferenceHandle)member.Parent);
                return type.ResolutionScope.Kind == HandleKind.AssemblyReference
                    && md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name)
                        is "MSTest.TestAdapter" or "Microsoft.VisualStudio.TestPlatform.MSTest.TestAdapter"
                    && md.GetString(type.Namespace) == "Microsoft.VisualStudio.TestTools.UnitTesting"
                    && (md.GetString(type.Name), md.GetString(member.Name))
                        is ("TestingPlatformBuilderHook", "AddExtensions") or ("TestApplicationBuilderExtensions", "AddMSTest");
            });
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            return false;
        }
    }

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
