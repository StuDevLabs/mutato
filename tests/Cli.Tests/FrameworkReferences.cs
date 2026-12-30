using Microsoft.CodeAnalysis;

namespace Cli.Tests;

/// <summary>
/// The framework's assemblies, for a test that compiles one with Roslyn. Shared, because each reference
/// loads its assembly's metadata: a list per compilation costs the suite gigabytes.
/// </summary>
internal static class FrameworkReferences
{
    public static IReadOnlyList<MetadataReference> All { get; } =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();
}
