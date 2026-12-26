using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Mutato.Cli;

internal static class AssemblyAttributes
{
    /// <summary>How an executable test app registers MSTest with Microsoft.Testing.Platform, read from its metadata:
    /// through the adapter's hook, as the generated entry point does, or by calling <c>AddMSTest</c> itself, which can
    /// name more assemblies than the app's own. <see cref="MSTestRegistration.None"/> for a library or classic suite.
    /// </summary>
    public static MSTestRegistration MSTestRegistrationOf(string dll)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(dll));
            if (pe.PEHeaders.CorHeader is not { EntryPointTokenOrRelativeVirtualAddress: not 0 })
            {
                return MSTestRegistration.None;
            }

            var md = pe.GetMetadataReader();
            var found = MSTestRegistration.None;
            foreach (var h in md.MemberReferences)
            {
                var member = md.GetMemberReference(h);
                if (member.Parent.Kind != HandleKind.TypeReference)
                {
                    continue;
                }

                var type = md.GetTypeReference((TypeReferenceHandle)member.Parent);
                if (type.ResolutionScope.Kind != HandleKind.AssemblyReference
                    || md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name)
                        is not ("MSTest.TestAdapter" or "Microsoft.VisualStudio.TestPlatform.MSTest.TestAdapter")
                    || md.GetString(type.Namespace) != "Microsoft.VisualStudio.TestTools.UnitTesting")
                {
                    continue;
                }

                switch ((md.GetString(type.Name), md.GetString(member.Name)))
                {
                    case ("TestApplicationBuilderExtensions", "AddMSTest"):
                        return MSTestRegistration.Custom;
                    case ("TestingPlatformBuilderHook", "AddExtensions"):
                        found = MSTestRegistration.Hook;
                        break;
                }
            }

            return found;
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            return MSTestRegistration.None;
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

    /// <summary>Whether <paramref name="dll"/> carries an assembly-level <c>[assembly: Xunit.TestFramework(...)]</c>
    /// attribute, read from PE metadata without loading the assembly. Custom xUnit v2 test frameworks fall back to the
    /// VSTest adapter host rather than binding stock <c>XunitTestFramework</c>.</summary>
    public static bool HasXunitV2CustomFramework(string dll)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(dll));
            var md = pe.GetMetadataReader();
            foreach (var handle in md.GetAssemblyDefinition().GetCustomAttributes())
            {
                var ca = md.GetCustomAttribute(handle);
                string? ns = null;
                string? name = null;
                if (ca.Constructor.Kind == HandleKind.MemberReference)
                {
                    var parent = md.GetMemberReference((MemberReferenceHandle)ca.Constructor).Parent;
                    if (parent.Kind == HandleKind.TypeReference)
                    {
                        var tr = md.GetTypeReference((TypeReferenceHandle)parent);
                        ns = md.GetString(tr.Namespace);
                        name = md.GetString(tr.Name);
                    }
                    else if (parent.Kind == HandleKind.TypeDefinition)
                    {
                        var td = md.GetTypeDefinition((TypeDefinitionHandle)parent);
                        ns = md.GetString(td.Namespace);
                        name = md.GetString(td.Name);
                    }
                }
                else if (ca.Constructor.Kind == HandleKind.MethodDefinition)
                {
                    var td = md.GetTypeDefinition(md.GetMethodDefinition((MethodDefinitionHandle)ca.Constructor)
                        .GetDeclaringType());
                    ns = md.GetString(td.Namespace);
                    name = md.GetString(td.Name);
                }

                if (ns == "Xunit" && name == "TestFrameworkAttribute")
                {
                    return true;
                }
            }
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException
            or UnauthorizedAccessException) { }

        return false;
    }
}

internal enum MSTestRegistration
{
    None,
    /// <summary>The adapter's own hook, which registers the app's assembly.</summary>
    Hook,
    /// <summary>A direct <c>AddMSTest</c> call, whose assembly list only the app's own code knows.</summary>
    Custom
}
