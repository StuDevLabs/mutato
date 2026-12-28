using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace Mutato.Cli;

/// <summary>
/// The class and assembly set-up a test assembly declares for a framework that runs it inside the first test to need
/// it, after that test is reported started: MSTest's <c>[ClassInitialize]</c> and <c>[AssemblyInitialize]</c>, TUnit's
/// <c>[Before(Class)]</c>, <c>[Before(Assembly)]</c>, <c>[Before(TestSession)]</c> and their <c>[BeforeEvery]</c>
/// forms. Read from metadata, so nothing is loaded.
/// </summary>
internal sealed partial class SetUpDeclarations
{
    private const string MSTest = "Microsoft.VisualStudio.TestTools.UnitTesting.";
    // TUnit.Core.HookType's values.
    private const int HookClass = 1, HookAssembly = 2, HookTestSession = 3;

    private readonly HashSet<string> classes;

    private SetUpDeclarations(HashSet<string> classes, bool everyClass, bool assembly)
    {
        this.classes = classes;
        EveryClass = everyClass;
        Assembly = assembly;
    }

    /// <summary>Set-up runs once for the whole run: its code belongs to every test.</summary>
    public bool Assembly
    {
        get;
    }

    /// <summary>Set-up runs before each class's first test, whatever the class.</summary>
    public bool EveryClass
    {
        get;
    }

    public bool Any => Assembly || EveryClass || classes.Count > 0;

    /// <summary>Whether the class a host names (<c>Ns.Outer+Inner</c>, <c>Ns.Generic&lt;int&gt;</c>, ...) has set-up
    /// of its own, declared on it or on a class it derives from.</summary>
    public bool HasClassSetUp(string? className) =>
        className is { Length: > 0 } && (EveryClass || classes.Contains(Normalize(className)));

    /// <summary>The set-up <paramref name="testDll"/> declares, or null when it declares none or can't be read.</summary>
    public static SetUpDeclarations? Read(string testDll)
    {
        try
        {
            using var modules = new Modules(Path.GetDirectoryName(Path.GetFullPath(testDll))!);
            var declared = Scan(modules.Open(testDll)!, modules);
            return declared.Any ? declared : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException
                                      or InvalidOperationException)
        {
            return null;
        }
    }

    private static SetUpDeclarations Scan(Module test, Modules modules)
    {
        var md = test.Md;
        var classes = new HashSet<string>(StringComparer.Ordinal);
        bool everyClass = false, assembly = false;
        foreach (var handle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(handle);
            foreach (var kind in SetUpKinds(md, type))
            {
                everyClass |= kind == Kind.EveryClass;
                assembly |= kind == Kind.Assembly;
            }

            if ((type.Attributes & TypeAttributes.Interface) == 0 && ClassSetUpInHierarchy(test, handle, modules)
                && FullName(md, type) is { } name)
            {
                classes.Add(Normalize(name));
            }
        }

        return new SetUpDeclarations(classes, everyClass, assembly);
    }

    private enum Kind
    {
        Class,
        EveryClass,
        Assembly,
    }

    private static IEnumerable<Kind> SetUpKinds(MetadataReader md, TypeDefinition type)
    {
        foreach (var methodHandle in type.GetMethods())
        {
            foreach (var attributeHandle in md.GetMethodDefinition(methodHandle).GetCustomAttributes())
            {
                var attribute = md.GetCustomAttribute(attributeHandle);
                switch (AttributeName(md, attribute))
                {
                    case MSTest + "ClassInitializeAttribute":
                        yield return Kind.Class;
                        break;
                    case MSTest + "AssemblyInitializeAttribute":
                        yield return Kind.Assembly;
                        break;
                    case "TUnit.Core.BeforeAttribute" when HookType(md, attribute) is { } hook:
                        if (hook == HookClass)
                        {
                            yield return Kind.Class;
                        }
                        else if (hook is HookAssembly or HookTestSession)
                        {
                            yield return Kind.Assembly;
                        }

                        break;
                    case "TUnit.Core.BeforeEveryAttribute" when HookType(md, attribute) is { } hook:
                        if (hook == HookClass)
                        {
                            yield return Kind.EveryClass;
                        }
                        else if (hook is HookAssembly or HookTestSession)
                        {
                            yield return Kind.Assembly;
                        }

                        break;
                }
            }
        }
    }

    // The HookType a [Before]/[BeforeEvery] passes first: an int32 enum after the blob's prolog.
    private static int? HookType(MetadataReader md, CustomAttribute attribute)
    {
        var blob = md.GetBlobReader(attribute.Value);
        return blob.Length >= 6 && blob.ReadUInt16() == 1 ? blob.ReadInt32() : null;
    }

    private static string? AttributeName(MetadataReader md, CustomAttribute attribute)
    {
        EntityHandle owner = attribute.Constructor.Kind switch
        {
            HandleKind.MemberReference => md.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent,
            HandleKind.MethodDefinition => md.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor)
                .GetDeclaringType(),
            _ => default,
        };
        return owner.Kind switch
        {
            HandleKind.TypeReference => Qualified(md, md.GetTypeReference((TypeReferenceHandle)owner)),
            HandleKind.TypeDefinition => FullName(md, md.GetTypeDefinition((TypeDefinitionHandle)owner)),
            _ => null,
        };
    }

    // A class's own set-up, or a base class's, followed into the assemblies beside the tests.
    private static bool ClassSetUpInHierarchy(Module module, TypeDefinitionHandle handle, Modules modules)
    {
        for (var depth = 0; depth < 32; depth++)
        {
            var type = module.Md.GetTypeDefinition(handle);
            if (SetUpKinds(module.Md, type).Contains(Kind.Class))
            {
                return true;
            }

            if (Base(module, type.BaseType, modules) is not { } next)
            {
                return false;
            }

            (module, handle) = next;
        }

        return false;
    }

    private static (Module, TypeDefinitionHandle)? Base(Module module, EntityHandle baseType, Modules modules)
    {
        if (baseType.IsNil)
        {
            return null;
        }

        var md = module.Md;
        switch (baseType.Kind)
        {
            case HandleKind.TypeDefinition:
                return (module, (TypeDefinitionHandle)baseType);
            case HandleKind.TypeSpecification:
                // A generic base, Base<T>: the type it instantiates.
                var signature = md.GetBlobReader(md.GetTypeSpecification((TypeSpecificationHandle)baseType).Signature);
                return signature.ReadSignatureTypeCode() == SignatureTypeCode.GenericTypeInstance
                       && signature.ReadSignatureTypeCode() is SignatureTypeCode.TypeHandle
                    ? Base(module, signature.ReadTypeHandle(), modules)
                    : null;
            case HandleKind.TypeReference:
                return Referenced(md, (TypeReferenceHandle)baseType) is { } referenced
                       && modules.Open(referenced.Assembly) is { } other
                       && other.Find(referenced.FullName) is { } found
                    ? (other, found)
                    : null;
            default:
                return null;
        }
    }

    // The assembly a type reference resolves in, and the type's full name there; a nested type is named through the
    // types it is declared in.
    private static (string Assembly, string FullName)? Referenced(MetadataReader md, TypeReferenceHandle handle)
    {
        var reference = md.GetTypeReference(handle);
        return reference.ResolutionScope.Kind switch
        {
            HandleKind.AssemblyReference => (
                md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope).Name),
                Qualified(md, reference)),
            HandleKind.TypeReference when Referenced(md, (TypeReferenceHandle)reference.ResolutionScope) is { } outer =>
                (outer.Assembly, $"{outer.FullName}+{md.GetString(reference.Name)}"),
            _ => null,
        };
    }

    private static string Qualified(MetadataReader md, TypeReference reference)
    {
        var ns = md.GetString(reference.Namespace);
        var name = md.GetString(reference.Name);
        return ns.Length == 0 ? name : $"{ns}.{name}";
    }

    private static string? FullName(MetadataReader md, TypeDefinition type)
    {
        var name = md.GetString(type.Name);
        var declaring = type.GetDeclaringType();
        if (!declaring.IsNil)
        {
            return FullName(md, md.GetTypeDefinition(declaring)) is { } outer ? $"{outer}+{name}" : null;
        }

        var ns = md.GetString(type.Namespace);
        return ns.Length == 0 ? name : $"{ns}.{name}";
    }

    /// <summary>A class name as any host spells it, without generic arity or arguments, nesting written with a dot.
    /// </summary>
    internal static string Normalize(string className)
    {
        var name = Arity().Replace(className, "");
        string previous;
        do
        {
            previous = name;
            name = TypeArguments().Replace(name, "");
        }
        while (name != previous);

        return name.Replace('+', '.');
    }

    [GeneratedRegex(@"`\d+")]
    private static partial Regex Arity();

    // C#'s <int>, and reflection's [[System.Int32, ...]].
    [GeneratedRegex(@"<[^<>]*>|\[[^\[\]]*\]")]
    private static partial Regex TypeArguments();

    private sealed class Module(PEReader pe) : IDisposable
    {
        private Dictionary<string, TypeDefinitionHandle>? byName;

        public MetadataReader Md
        {
            get;
        } = pe.GetMetadataReader();

        public TypeDefinitionHandle? Find(string fullName)
        {
            if (byName is null)
            {
                byName = new Dictionary<string, TypeDefinitionHandle>(StringComparer.Ordinal);
                foreach (var handle in Md.TypeDefinitions)
                {
                    var type = Md.GetTypeDefinition(handle);
                    if (FullName(Md, type) is { } name)
                    {
                        byName.TryAdd(name, handle);
                    }
                }
            }

            return byName.TryGetValue(fullName, out var found) ? found : null;
        }

        public void Dispose() => pe.Dispose();
    }

    // The test assembly and the ones beside it that its classes derive from, each opened once.
    private sealed class Modules(string dir) : IDisposable
    {
        private readonly Dictionary<string, Module?> open = new(StringComparer.OrdinalIgnoreCase);

        public Module? Open(string pathOrName)
        {
            var path = pathOrName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? pathOrName
                : Path.Combine(dir, pathOrName + ".dll");
            if (open.TryGetValue(path, out var module))
            {
                return module;
            }

            module = File.Exists(path) ? Load(path) : null;
            open[path] = module;
            return module;
        }

        private static Module? Load(string path)
        {
            var pe = new PEReader(File.OpenRead(path));
            if (!pe.HasMetadata)
            {
                pe.Dispose();
                return null;
            }

            return new Module(pe);
        }

        public void Dispose()
        {
            foreach (var module in open.Values)
            {
                module?.Dispose();
            }
        }
    }
}

/// <summary>
/// Which tests of one run carried set-up their framework ran inside them (<see cref="SetUpDeclarations"/>), and what
/// that set-up's code belongs to. Class set-up runs inside the first test of its class to start; every run of the
/// class's tests runs it again, so what that test reached is credited to each test of the class: what the set-up
/// reached among it is checked by any of them. Assembly set-up runs inside the first test of the run; no tests short
/// of the whole suite share it, so what that test reached is also credited outside any test (<c>*</c>), as an xUnit
/// assembly fixture's hit is. A carrier is any test that started before the first of its class (or of the run)
/// finished, which is that one test on a host that runs one at a time. The test's own code is credited along with the
/// set-up's: the host can't tell them apart, and crediting more tests costs time but never a false survivor.
/// <para>
/// Given a clock, it also times each carrier, for the set-up a later run's carrier may spend
/// (<see cref="SetUpAllowance"/>).
/// </para>
/// </summary>
internal sealed class SetUpCarriers(SetUpDeclarations declared, TimeProvider? time = null)
{
    /// <summary>What the runtime records for a hit outside any test.</summary>
    private const string OutsideAnyTest = "*";

    private readonly object gate = new();
    // Started and not yet finished: only their finish ends a carrier's window.
    private readonly HashSet<string> running = new(StringComparer.Ordinal);
    private readonly HashSet<string> runCarriers = new(StringComparer.Ordinal);
    private bool runFinishedOne;
    private readonly Dictionary<string, ClassRun> classes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ClassRun> classOf = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> carrierStarted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> carrierMs = new(StringComparer.Ordinal);

    private sealed class ClassRun
    {
        public readonly HashSet<string> Tests = new(StringComparer.Ordinal);
        public readonly HashSet<string> Carriers = new(StringComparer.Ordinal);
        public bool FinishedOne;
    }

    public void Started(string uid, string? className)
    {
        lock (gate)
        {
            running.Add(uid);
            var carrier = false;
            if (declared.Assembly && !runFinishedOne)
            {
                carrier = runCarriers.Add(uid);
            }

            if (declared.HasClassSetUp(className))
            {
                if (!classes.TryGetValue(className!, out var run))
                {
                    classes[className!] = run = new ClassRun();
                }

                run.Tests.Add(uid);
                if (!run.FinishedOne)
                {
                    carrier |= run.Carriers.Add(uid);
                }

                classOf[uid] = run;
            }

            if (carrier && time is not null)
            {
                carrierStarted.TryAdd(uid, time.GetTimestamp());
            }
        }
    }

    public void Finished(string uid)
    {
        lock (gate)
        {
            // A host reports a test it skipped without starting it: that ends no one's set-up.
            if (!running.Remove(uid))
            {
                return;
            }

            runFinishedOne = true;
            if (classOf.TryGetValue(uid, out var run))
            {
                run.FinishedOne = true;
            }

            if (time is not null && carrierStarted.Remove(uid, out var started))
            {
                carrierMs[uid] = Math.Max(carrierMs.GetValueOrDefault(uid),
                    time.GetElapsedTime(started).TotalMilliseconds);
            }
        }
    }

    /// <summary><paramref name="ids"/> with what each carrier's set-up belongs to added: the tests of its class that
    /// ran, and <c>*</c> for assembly set-up. A test credited only with what a carrier reached off its own flow is
    /// marked as the carrier is (<see cref="MutantContext.OffFlowOnly"/>).</summary>
    public IReadOnlySet<string> Credit(IReadOnlySet<string> ids)
    {
        lock (gate)
        {
            HashSet<string>? credited = null;
            HashSet<string>? offFlow = null, onFlow = null;
            foreach (var id in ids)
            {
                if (runCarriers.Contains(id))
                {
                    (credited ??= new HashSet<string>(ids, StringComparer.Ordinal)).Add(OutsideAnyTest);
                }

                if (classOf.TryGetValue(id, out var run) && run.Carriers.Contains(id))
                {
                    (credited ??= new HashSet<string>(ids, StringComparer.Ordinal)).UnionWith(run.Tests);
                    (ids.Contains(MutantContext.OffFlowOnly(id))
                        ? offFlow ??= new HashSet<string>(StringComparer.Ordinal)
                        : onFlow ??= new HashSet<string>(StringComparer.Ordinal)).UnionWith(run.Tests);
                }
            }

            foreach (var test in offFlow ?? [])
            {
                if (!ids.Contains(test) && onFlow?.Contains(test) != true)
                {
                    credited!.Add(MutantContext.OffFlowOnly(test));
                }
            }

            return credited ?? ids;
        }
    }

    /// <summary>Each test's largest declared size, with a carrier's counted for each test its set-up is credited to.
    /// </summary>
    public IReadOnlyDictionary<string, double> Envelopes(IReadOnlyDictionary<string, double> declaredSizes)
    {
        var envelopes = new Dictionary<string, double>(declaredSizes, StringComparer.Ordinal);
        foreach (var (id, size) in declaredSizes)
        {
            foreach (var test in Credit(new HashSet<string>(StringComparer.Ordinal) { id }))
            {
                if (test != OutsideAnyTest)
                {
                    envelopes[test] = envelopes.TryGetValue(test, out var other) ? Math.Max(size, other) : size;
                }
            }
        }

        return envelopes;
    }

    /// <summary>The <c>.setup</c> sidecar's lines (<see cref="SetUpAllowance"/>): each scope's slowest timed carrier,
    /// and the tests of each class scope.</summary>
    public List<string> AllowanceLines()
    {
        lock (gate)
        {
            var scopes = new List<(string, double, IEnumerable<string>)>();
            if (Slowest(runCarriers) is { } assemblyMs)
            {
                scopes.Add((SetUpAllowance.Assembly, assemblyMs, []));
            }

            foreach (var (className, run) in classes)
            {
                if (Slowest(run.Carriers) is { } classMs)
                {
                    scopes.Add((className, classMs, run.Tests));
                }
            }

            return [.. SetUpAllowance.Lines(scopes)];
        }
    }

    // Caller holds the gate.
    private double? Slowest(IEnumerable<string> carriers)
    {
        double? slowest = null;
        foreach (var uid in carriers)
        {
            if (carrierMs.TryGetValue(uid, out var ms))
            {
                slowest = Math.Max(slowest ?? 0, ms);
            }
        }

        return slowest;
    }
}
