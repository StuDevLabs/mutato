using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Mutato.Cli;

/// <summary>A method that could be a test, under the class that runs it (<c>Ns.Outer+Inner</c>).</summary>
internal sealed record TestMethod(string Class, string Method);

/// <summary>
/// What a <see cref="TestSelection"/> is resolved over for a runner that takes its filter on a command line: the test
/// assembly's classes and methods, read from metadata so nothing is loaded.
/// </summary>
internal sealed class TestCandidates(IReadOnlyList<string> classes, Func<IReadOnlyList<TestMethod>> methods)
{
    private readonly Lazy<IReadOnlyList<TestMethod>> methods = new(methods);

    public static TestCandidates Of(string testDll) =>
        new(TestSelection.CandidateClasses(testDll), () => ReadMethods(testDll));

    public IReadOnlyList<string> Classes => classes;

    /// <summary>Every method with an attribute that could mark a test, in each class that could hold tests, inherited ones included: a runner
    /// names an inherited test by the class that runs it. Read on first use: only <c>--exclude-test</c> needs it.
    /// </summary>
    public IReadOnlyList<TestMethod> Methods => methods.Value;

    /// <summary>Whether the assembly holds the category's text anywhere, in either encoding metadata uses (an attribute's
    /// argument and a type's name are UTF-8, a string in code UTF-16), without case. Only a hint at a misspelled
    /// category: a framework decides what a test is in, and an attribute class from another assembly can name it there.
    /// </summary>
    public static bool Mentions(string testDll, TestCategory category)
    {
        var text = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(testDll));
        return new[] { System.Text.Encoding.UTF8, System.Text.Encoding.Unicode }.Any(e => text.Contains(
            System.Text.Encoding.Latin1.GetString(e.GetBytes(category.Value)), StringComparison.OrdinalIgnoreCase));
    }

    private static List<TestMethod> ReadMethods(string testDll)
    {
        var classes = TestSelection.CandidateClasses(testDll).ToHashSet(StringComparer.Ordinal);
        using var modules = new Modules(Path.GetDirectoryName(Path.GetFullPath(testDll))!);
        var found = new HashSet<TestMethod>();
        if (modules.Open(testDll) is not { } md)
        {
            return [];
        }

        foreach (var handle in md.TypeDefinitions)
        {
            if (TestSelection.FullName(md, md.GetTypeDefinition(handle)) is not { } name || !classes.Contains(name))
            {
                continue;
            }

            (MetadataReader Md, TypeDefinition Type)? at = (md, md.GetTypeDefinition(handle));
            while (at is var (reader, type))
            {
                foreach (var m in type.GetMethods())
                {
                    var method = reader.GetMethodDefinition(m);
                    var methodName = reader.GetString(method.Name);
                    // Every framework marks its tests with an attribute. Constructors, operators and
                    // compiler-generated methods are never one.
                    if (methodName[0] is not ('.' or '<')
                        && method.GetCustomAttributes().Any(a => CouldMarkATest(reader, a)))
                    {
                        found.Add(new(name, methodName));
                    }
                }

                at = modules.BaseOf(reader, type);
            }
        }

        return [.. found];
    }

    /// <summary>Whether an attribute could be a test framework's: not one of .NET's or FSharp.Core's, which
    /// <c>[Obsolete]</c> puts on a helper and the compiler puts on every async method.</summary>
    private static bool CouldMarkATest(MetadataReader md, CustomAttributeHandle attribute)
    {
        var constructor = md.GetCustomAttribute(attribute).Constructor;
        if (constructor.Kind != HandleKind.MemberReference)
        {
            // The assembly's own attribute, unless the compiler embedded one of .NET's there.
            var own = md.GetTypeDefinition(
                md.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType());
            return !IsPlatform(md.GetString(own.Namespace));
        }

        var type = md.GetMemberReference((MemberReferenceHandle)constructor).Parent;
        return type.Kind != HandleKind.TypeReference
            || !IsPlatform(md.GetString(md.GetTypeReference((TypeReferenceHandle)type).Namespace));
    }

    private static bool IsPlatform(string ns) => ns is "System" or "Microsoft.FSharp.Core"
        || ns.StartsWith("System.", StringComparison.Ordinal);

    /// <summary>The test assembly and those beside it that hold a base class of its tests.</summary>
    private sealed class Modules(string dir) : IDisposable
    {
        private readonly Dictionary<string, (PEReader File, MetadataReader Md)?> open = new(
            StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<MetadataReader, Dictionary<string, TypeDefinitionHandle>> types = [];

        public MetadataReader? Open(string path)
        {
            if (!open.TryGetValue(path, out var module))
            {
                open[path] = module = Read(path);
            }

            return module?.Md;
        }

        private static (PEReader, MetadataReader)? Read(string path)
        {
            if (!File.Exists(path))
            {
                return null;
            }

            PEReader? pe = null;
            try
            {
                pe = new PEReader(File.OpenRead(path));
                if (pe.HasMetadata)
                {
                    return (pe, pe.GetMetadataReader());
                }
            }
            catch (Exception e) when (e is IOException or BadImageFormatException or UnauthorizedAccessException)
            {
                // Unreadable: its classes inherit nothing mutato can see.
            }

            pe?.Dispose();
            return null;
        }

        /// <summary>The type's base class, or null at the end of the chain mutato can read: a base from the framework
        /// isn't beside the tests.</summary>
        public (MetadataReader, TypeDefinition)? BaseOf(MetadataReader md, TypeDefinition type)
        {
            var handle = type.BaseType;
            if (handle.Kind == HandleKind.TypeSpecification)
            {
                // A generic base (Base<int>): its definition is the first type its signature names.
                var blob = md.GetBlobReader(md.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
                if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                {
                    return null;
                }

                _ = blob.ReadCompressedInteger(); // class or value type
                handle = blob.ReadTypeHandle();
            }

            if (handle.IsNil)
            {
                return null;
            }

            if (handle.Kind == HandleKind.TypeDefinition)
            {
                return (md, md.GetTypeDefinition((TypeDefinitionHandle)handle));
            }

            if (handle.Kind != HandleKind.TypeReference)
            {
                return null;
            }

            var reference = md.GetTypeReference((TypeReferenceHandle)handle);
            var name = md.GetString(reference.Name);
            while (reference.ResolutionScope.Kind == HandleKind.TypeReference)
            {
                reference = md.GetTypeReference((TypeReferenceHandle)reference.ResolutionScope);
                name = $"{md.GetString(reference.Name)}+{name}";
            }

            if (reference.ResolutionScope.Kind != HandleKind.AssemblyReference)
            {
                return null;
            }

            var ns = md.GetString(reference.Namespace);
            var full = ns.Length == 0 ? name : $"{ns}.{name}";
            var assembly = md.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope);
            if (Open(Path.Combine(dir, md.GetString(assembly.Name) + ".dll")) is not { } other)
            {
                return null;
            }

            if (!types.TryGetValue(other, out var byName))
            {
                types[other] = byName = [];
                foreach (var h in other.TypeDefinitions)
                {
                    if (TestSelection.FullName(other, other.GetTypeDefinition(h)) is { } typeName)
                    {
                        byName.TryAdd(typeName, h);
                    }
                }
            }

            return byName.TryGetValue(full, out var found) ? (other, other.GetTypeDefinition(found)) : null;
        }

        public void Dispose()
        {
            foreach (var module in open.Values)
            {
                module?.File.Dispose();
            }
        }
    }
}
