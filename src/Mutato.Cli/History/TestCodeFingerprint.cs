using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mutato.Cli.History;

/// <summary>
/// What each test's own code is, as a hash, so a verdict the run history reuses dies when a covering test's
/// code changes and not only when its name does: a weakened assert in a shared helper must not keep its tests' kills.
/// <para>
/// A test's hash covers the IL of its method and of everything that IL reaches in the test assembly and the projects
/// it references (never the assembly under mutation, which is instrumented and checked by its own source lines):
/// the methods it calls, its lambdas and async state machines, every method of a type it constructs (a fake that
/// production code calls back through an interface), overrides of a virtual it calls, its class's constructors and
/// set-up and tear-down methods, the members its data attributes name, and the suite-wide set-up. Tokens are
/// written as the names they mean, so renumbering from an edit elsewhere changes nothing, and compiler-generated
/// ordinals are blanked, so adding a test above another leaves the other's hash alone.
/// </para>
/// <para>
/// It errs toward invalidating: a display name that can't be tied to a test method takes <see cref="All"/>, the hash
/// of all the test code, and an over-wide reach only re-runs more. Not covered: files a test reads (snapshots, data
/// files) and package versions.
/// </para>
/// </summary>
internal sealed class TestCodeFingerprint
{
    private static readonly Regex TestAttribute = new("(Fact|Theory|Test|Property)", RegexOptions.CultureInvariant);

    private static readonly Regex SetupAttribute = new("(Before|After|Set[Uu]p|Tear[Dd]own|Initiali[sz]e|Cleanup)",
        RegexOptions.CultureInvariant);

    private static readonly Regex MappedRoot = new(@"^[/\\]_[0-9]*[/\\]", RegexOptions.CultureInvariant);

    private static readonly Regex Ordinals = new(
        @"(?<=__|DisplayClass|\|)[0-9]+(?=_)|(?<=d__)[0-9]+|(?<=@)[0-9]+(-[0-9]+)?",
        RegexOptions.CultureInvariant);

    private static readonly string[] Lifecycle = [".ctor", ".cctor", "Dispose", "DisposeAsync", "InitializeAsync"];

    private readonly Dictionary<string, Module> modules = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<MethodRef>> testsByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<MethodRef>> virtualsByName = new(StringComparer.Ordinal);
    private readonly List<MethodRef> globalSeeds = [];
    private readonly Dictionary<MethodRef, (string Hash, List<MethodRef> Next)> analyzed = new();
    private readonly Dictionary<string, string> ofName = new(StringComparer.Ordinal);
    private readonly HashSet<TypeRef> testClasses = [];

    /// <summary>What every test sees from its assembly as a whole, by assembly name: their attributes, but for the version stamps
    /// that carry a commit (an assembly-wide <c>[SetCulture]</c>, <c>[CollectionBehavior]</c>), and their embedded
    /// resources (expected output read by <c>GetManifestResourceStream</c>), which no test can be tied to.</summary>
    private readonly Dictionary<string, string> assemblyWide = new(StringComparer.Ordinal);

    /// <summary>The hash of all the test code: what a name that can't be tied to a test method, a hit outside any
    /// test, and a mutant any test can reach are compared by.</summary>
    public string All
    {
        get;
    }

    /// <summary>Names hashed by their own test's code.</summary>
    public int ByOwnCode
    {
        get; private set;
    }

    /// <summary>Methods whose code couldn't be read, compared by their raw bytes instead.</summary>
    public int Unreadable
    {
        get; private set;
    }

    /// <summary>Names that fell back to <see cref="All"/>.</summary>
    public int ByAllCode
    {
        get; private set;
    }

    /// <summary>The checkout the tests were built in, with a trailing separator: caller-info arguments
    /// (<c>[CallerFilePath]</c>, xUnit v3's <c>[Fact]</c>) bake absolute source paths into the code, and a history read
    /// from another checkout must still match.</summary>
    private readonly string? root;

    private TestCodeFingerprint(IEnumerable<string> paths, string? root)
    {
        this.root = root;
        foreach (var path in paths)
        {
            var m = new Module(this, path);
            modules.TryAdd(m.Name, m);
        }
        foreach (var m in modules.Values)
        {
            Index(m);
        }

        var all = new List<string>();
        foreach (var m in modules.Values)
        {
            foreach (var h in m.Md.MethodDefinitions)
            {
                // By reach, not own hash: two closures whose names blank alike swapping bodies only permute own hashes,
                // where their callers' reach records which call site gets which.
                all.Add(Reach(new MethodRef(m, h)));
            }
            foreach (var h in m.Md.TypeDefinitions)
            {
                all.Add(AttributesOf(new TypeRef(m, h)));
                all.Add(ShapeOf(new TypeRef(m, h)));
            }
        }
        foreach (var m in modules.Values)
        {
            all.Add(assemblyWide[m.Name] = AssemblyWide(m));
        }
        All = Digest(all);
    }

    /// <summary>A type's base type, interfaces and fields: switching a class's <c>IClassFixture&lt;T&gt;</c> or base
    /// between existing types changes no method, but it does change what runs around its tests.</summary>
    private static string ShapeOf(TypeRef t)
    {
        var m = t.Module;
        var sb = new StringBuilder("s ").Append(m.TypeName(t.Handle));
        if (!t.Def.BaseType.IsNil)
        {
            sb.Append(" : ").Append(TypeToken(m, t.Def.BaseType));
        }
        foreach (var ih in t.Def.GetInterfaceImplementations())
        {
            sb.Append(", ").Append(TypeToken(m, m.Md.GetInterfaceImplementation(ih).Interface));
        }
        // Instance fields by name, flags and type: a serializer that includes fields reads them, and renaming one
        // changes no method. Constants with their values: an enum's members (Enum.GetValues<Mode>() reads them). Not
        // other static fields: their values come from code that is hashed already, and generated glue holds one per
        // test class (TUnit's registration) or per array literal (<PrivateImplementationDetails>), so adding a test
        // anywhere would move every test that reaches it. Read with no type collection running, so a caller
        // collecting what a method makes doesn't take the fields' types.
        var collecting = m.Decoder.Seen;
        m.Decoder.Seen = null;
        try
        {
            foreach (var fh in t.Def.GetFields())
            {
                var f = m.Md.GetFieldDefinition(fh);
                var constant = (f.Attributes & FieldAttributes.Literal) != 0 && !f.GetDefaultValue().IsNil;
                if ((f.Attributes & FieldAttributes.Static) != 0 && !constant)
                {
                    continue;
                }
                sb.Append("; ").Append(m.Written(m.Md.GetString(f.Name))).Append(' ')
                    .Append(((int)f.Attributes).ToString("x")).Append(' ').Append(f.DecodeSignature(m.Decoder, null));
                if (constant)
                {
                    sb.Append('=').Append(
                        Convert.ToHexString(m.Md.GetBlobBytes(m.Md.GetConstant(f.GetDefaultValue()).Value)));
                }
            }
        }
        finally
        {
            m.Decoder.Seen = collecting;
        }
        return sb.ToString();
    }

    /// <summary>What code handed a made type can see of it without calling it: its and its bases' and interfaces'
    /// attributes (member attributes a serializer reads), their base types and interfaces (an <c>is IMarker</c>
    /// check) and their constants (an enum's members).</summary>
    private string TypeMeta(TypeRef t)
    {
        if (!typeMeta.TryGetValue(t, out var meta))
        {
            typeMeta[t] = meta = Digest(WithInterfaces(t).SelectMany(u => new[] { AttributesOf(u), ShapeOf(u) }));
        }
        return meta;
    }

    private readonly Dictionary<TypeRef, string> typeMeta = [];

    /// <summary>The code of the attributes <see cref="TypeMeta"/> hashes the arguments of, where they are defined in the
    /// read assemblies: reflection that reads one runs its constructor and getters.</summary>
    private List<MethodRef> MetaSeeds(TypeRef t)
    {
        if (metaSeeds.TryGetValue(t, out var seeds))
        {
            return seeds;
        }

        seeds = [];
        foreach (var u in WithInterfaces(t))
        {
            var md = u.Module.Md;
            var attributes = u.Def.GetCustomAttributes()
                .Concat(u.Def.GetFields().SelectMany(f => md.GetFieldDefinition(f).GetCustomAttributes()))
                .Concat(u.Def.GetProperties().SelectMany(p => md.GetPropertyDefinition(p).GetCustomAttributes()));
            foreach (var h in attributes)
            {
                if (AttributeType(u.Module, md.GetCustomAttribute(h)) is { } a)
                {
                    seeds.AddRange(AllMethodsOf(a));
                }
            }
        }
        metaSeeds[t] = seeds = seeds.Distinct().ToList();
        return seeds;
    }

    private readonly Dictionary<TypeRef, List<MethodRef>> metaSeeds = [];

    /// <summary>The types the method being analyzed makes or hands on (new, a type argument, a typeof), for
    /// <see cref="TypeMeta"/>; null outside <see cref="Analyze"/>.</summary>
    private List<TypeRef>? made;

    private void Made(TypeRef t) => made?.Add(t);

    /// <summary>Assembly attributes that say nothing about what a test sees: the build's stamps (Assembly*: version,
    /// company, metadata), its target framework and friends, and a runner package's registrations (xUnit v3's
    /// RegisterResultWriter, ...), which a package bump adds to every test assembly.
    /// Matched on the constructor's type, namespace and all: xUnit's own <c>AssemblyFixtureAttribute</c> is not a stamp.
    /// </summary>
    private static bool Inert(string ctor, string name) =>
        ctor.StartsWith("System.Reflection.Assembly", StringComparison.Ordinal)
        || ctor.StartsWith("System.Runtime.Versioning.", StringComparison.Ordinal)
        || name.StartsWith("Register", StringComparison.Ordinal)
        || name is "InternalsVisibleToAttribute" or "UserSecretsIdAttribute";

    private string AssemblyWide(Module m)
    {
        var lines = new List<string>();
        foreach (var h in m.Md.GetAssemblyDefinition().GetCustomAttributes())
        {
            var ca = m.Md.GetCustomAttribute(h);
            var ctor = MemberToken(m, ca.Constructor, [], OpKind.Plain);
            if (AttributeName(m, ca) is { } n && !Inert(ctor, n))
            {
                lines.Add("@ " + ctor + " " + AttributeValue(m, ca));
            }
        }
        var resources = m.Pe.PEHeaders.CorHeader?.ResourcesDirectory;
        foreach (var rh in m.Md.ManifestResources)
        {
            var r = m.Md.GetManifestResource(rh);
            var name = m.Md.GetString(r.Name);
            if (!r.Implementation.IsNil || resources is not { Size: > 0 } dir)
            {
                lines.Add("res " + name);
                continue;
            }
            var block = m.Pe.GetSectionData(dir.RelativeVirtualAddress).GetReader();
            block.Offset = (int)r.Offset;
            var length = block.ReadInt32();
            lines.Add("res " + name + " " + Convert.ToHexStringLower(SHA256.HashData(block.ReadBytes(length)), 0, 8));
        }
        return Digest(lines);
    }

    /// <summary>The test assembly and the project assemblies its deps.json names, without <paramref name="targets"/>
    /// (the file names of the assemblies under mutation, ADR 0002). Null, said on <paramref name="diag"/>, when the test assembly
    /// can't be read: the caller then reuses nothing. The checkout is found above the test assembly, or else above
    /// <paramref name="projectDir"/> (the test project's directory), for an assembly built outside the repo.</summary>
    public static TestCodeFingerprint? TryOpen(
        string testDll,
        IReadOnlyCollection<string>? targets,
        TextWriter diag,
        string? projectDir = null)
    {
        try
        {
            return new TestCodeFingerprint(AssembliesOf(testDll, targets ?? []),
                CheckoutOf(Path.GetDirectoryName(Path.GetFullPath(testDll)))
                ?? (projectDir is null ? null : CheckoutOf(Path.GetFullPath(projectDir))));
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or InvalidOperationException
            or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            diag.WriteLine(
                $"  history   : the test code could not be read ({ex.Message}); no verdict is reused this run");
            return null;
        }
    }

    private static string? CheckoutOf(string? dir)
    {
        for (var d = dir; d is not null; d = Path.GetDirectoryName(d))
        {
            if (Directory.Exists(Path.Combine(d, ".git")) || File.Exists(Path.Combine(d, ".git")))
            {
                return Path.TrimEndingDirectorySeparator(d) + Path.DirectorySeparatorChar;
            }
        }
        return null;
    }

    /// <summary>A string as the hash sees it: a path inside the checkout is written from the checkout's root. Says
    /// whether it was a source file's path, whose caller-info line number comes next.</summary>
    private string Literal(string s, out bool sourcePath)
    {
        var source = s.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || s.EndsWith(
            ".fs",
            StringComparison.OrdinalIgnoreCase)
            || s.EndsWith(".vb", StringComparison.OrdinalIgnoreCase);
        // A deterministic build (ContinuousIntegrationBuild, PathMap) writes the checkout as /_/ (/_1/, ... for more
        // source roots): already checkout-free, and still a source file whose line number comes next.
        if (source && MappedRoot.IsMatch(s))
        {
            sourcePath = true;
            return s;
        }
        sourcePath = false;
        if (root is null || !s.StartsWith(root, StringComparison.Ordinal))
        {
            return s;
        }
        sourcePath = source;
        return "<root>/" + s[root.Length..].Replace('\\', '/');
    }

    private static List<string> AssembliesOf(string testDll, IReadOnlyCollection<string> underMutation)
    {
        var paths = new List<string> { testDll };
        var dir = Path.GetDirectoryName(Path.GetFullPath(testDll))!;
        var deps = Path.ChangeExtension(testDll, ".deps.json");
        if (!File.Exists(deps))
        {
            return paths;
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(deps));
        if (!doc.RootElement.TryGetProperty("libraries", out var libraries)
            || !doc.RootElement.TryGetProperty("targets", out var targets))
        {
            return paths;
        }
        foreach (var t in targets.EnumerateObject().Take(1))
        {
            foreach (var lib in t.Value.EnumerateObject())
            {
                if (!libraries.TryGetProperty(lib.Name, out var info)
                    || !info.TryGetProperty("type", out var type) || type.GetString() != "project"
                    || !lib.Value.TryGetProperty("runtime", out var runtime))
                {
                    continue;
                }
                foreach (var f in runtime.EnumerateObject())
                {
                    var name = Path.GetFileName(f.Name);
                    var path = Path.Combine(dir, name);
                    if (File.Exists(path) && !underMutation.Contains(name, StringComparer.OrdinalIgnoreCase)
                        && !paths.Contains(path, StringComparer.Ordinal)
                        && !string.Equals(name, Path.GetFileName(testDll), StringComparison.OrdinalIgnoreCase))
                    {
                        paths.Add(path);
                    }
                }
            }
        }
        return paths;
    }

    /// <summary>The hash of the code behind a test, by its display name: the method before any argument list, with
    /// the class before it when the name has one. A name that matches no test method takes <see cref="All"/>.</summary>
    public string Of(string displayName)
    {
        if (ofName.TryGetValue(displayName, out var known))
        {
            return known;
        }

        // A name whose set-up can't be read is compared by all the test code, like one tied to no test method.
        (List<MethodRef> Methods, List<string> Classes)? roots;
        try
        {
            roots = RootsOf(displayName);
        }
        catch (Exception ex) when (ex is BadImageFormatException or ArgumentException or InvalidOperationException
            or NotSupportedException)
        {
            roots = null;
        }
        string hash;
        if (roots is null)
        {
            ByAllCode++;
            hash = All;
        }
        else
        {
            ByOwnCode++;
            hash = Digest(roots.Value.Methods.Distinct().Select(Reach).Concat(roots.Value.Classes).Distinct());
        }
        ofName[displayName] = hash;
        return hash;
    }

    private readonly Dictionary<TypeRef, List<MethodRef>> classSeeds = new();

    /// <summary>Where a test's hash starts: its own seeds, the suite-wide ones and its classes' set-up, with the hash
    /// of its classes' metadata. Null for a name tied to no test method.</summary>
    private bool globalSeedsIncomplete;

    private (List<MethodRef> Methods, List<string> Classes)? RootsOf(string displayName)
    {
        if (globalSeedsIncomplete || SeedsOf(displayName) is not { } seeds)
        {
            return null;
        }
        var roots = seeds.Own.Concat(globalSeeds).ToList();
        // Its own assembly's and those of the classes it runs in (an inherited test runs under the deriving assembly's
        // settings), not every read assembly's: a project reference added to the tests moves no test.
        var attributes = seeds.Own.Select(r => r.Module).Concat(seeds.Classes.Select(c => c.Module))
            .Select(m => assemblyWide[m.Name]).Distinct().ToList();
        foreach (var t in seeds.Classes.Distinct())
        {
            if (!classSeeds.TryGetValue(t, out var c))
            {
                classSeeds[t] = c = ClassSeeds(t).ToList();
            }
            roots.AddRange(c);
            // Its and its bases' and interfaces' attributes and shape: a test that hands `this` to the code under
            // test is seen through them (an `is IMarker` check) without any method changing.
            attributes.Add(TypeMeta(t));
        }
        return (roots, attributes);
    }

    /// <summary>A type's attributes and its fields' and properties', with their arguments, as a hash: a class setting
    /// (<c>[SetCulture("en-US")]</c>) changes what its tests see without changing any method, and so does a
    /// <c>[JsonPropertyName]</c> on test data a serializer reads.</summary>
    private string AttributesOf(TypeRef t)
    {
        var lines = new List<string>();
        foreach (var h in t.Def.GetCustomAttributes())
        {
            var ca = t.Module.Md.GetCustomAttribute(h);
            // A generator's version is a package version: a TUnit bump stamps it on every generated class, which would
            // move All with no test changed.
            lines.Add(AttributeName(t.Module, ca) == "GeneratedCodeAttribute"
                ? "@ generated " + GeneratorOf(t)
                : "@ " + MemberToken(t.Module, ca.Constructor, [], OpKind.Plain) + " " + AttributeValue(t.Module, ca));
        }
        var md = t.Module.Md;
        foreach (var fh in t.Def.GetFields())
        {
            var f = md.GetFieldDefinition(fh);
            foreach (var h in f.GetCustomAttributes())
            {
                var ca = md.GetCustomAttribute(h);
                lines.Add("@f " + md.GetString(f.Name) + " " + MemberToken(t.Module, ca.Constructor, [], OpKind.Plain)
                    + " " + AttributeValue(t.Module, ca));
            }
        }
        foreach (var ph in t.Def.GetProperties())
        {
            var p = md.GetPropertyDefinition(ph);
            foreach (var h in p.GetCustomAttributes())
            {
                var ca = md.GetCustomAttribute(h);
                lines.Add("@p " + md.GetString(p.Name) + " " + MemberToken(t.Module, ca.Constructor, [], OpKind.Plain)
                    + " " + AttributeValue(t.Module, ca));
            }
        }
        return "a " + Digest(lines);
    }

    /// <summary>A test's own starting points (its method and what its attributes name), and the classes whose set-up
    /// runs around it. Null for a name tied to no test method.</summary>
    private (List<MethodRef> Own, List<TypeRef> Classes)? SeedsOf(string displayName) =>
        SeedsOfSplit(displayName) ?? SeedsOfKnownMethod(displayName);

    /// <summary>A name whose method itself holds a dot or a parenthesis (F#'s <c>``ModelParser.parse with x``</c>,
    /// <c>``routeStartsWith(f|Cif)``</c>): each dot is tried as the class's end, and the rest must be a known test
    /// method's name, alone or followed by its arguments. The longest such method wins.</summary>
    private (List<MethodRef> Own, List<TypeRef> Classes)? SeedsOfKnownMethod(string displayName)
    {
        for (var dot = displayName.IndexOf('.'); dot > 0; dot = displayName.IndexOf('.', dot + 1))
        {
            var rest = displayName[(dot + 1)..];
            var method = testsByName.Keys
                .Where(n => rest == n || rest.StartsWith(n + "(", StringComparison.Ordinal))
                .MaxBy(n => n.Length);
            if (method is not null && TypesNamed(displayName[..dot]).Count > 0
                && SeedsFor(displayName[..dot], method) is { } seeds)
            {
                return seeds;
            }
        }
        return null;
    }

    private (List<MethodRef> Own, List<TypeRef> Classes)? SeedsOfSplit(string displayName)
    {
        var head = displayName;
        var paren = head.IndexOf('(');
        if (paren >= 0)
        {
            head = head[..paren];
        }
        head = head.Trim();
        var dot = head.LastIndexOf('.');
        return SeedsFor(dot >= 0 ? head[..dot] : null, dot >= 0 ? head[(dot + 1)..] : head);
    }

    private (List<MethodRef> Own, List<TypeRef> Classes)? SeedsFor(string? hint, string method)
    {
        if (method.Length == 0 || !testsByName.TryGetValue(method, out var candidates))
        {
            return null;
        }

        List<(MethodRef Test, TypeRef? Class)> chosen;
        if (hint is null)
        {
            // A bare name (TUnit, NUnit) doesn't say which class ran it: an inherited test runs in every class deriving
            // from its own, each with its own constructor, set-up and attributes, so all of them count.
            chosen = candidates.SelectMany(c => DerivedFrom(c.DeclaringType).Prepend(c.DeclaringType)
                .Select(t => (c, (TypeRef?)t))).ToList();
        }
        else
        {
            // The class in the name can be one deriving from the method's own.
            chosen = [];
            foreach (var t in TypesNamed(hint))
            {
                var chain = Chain(t).ToList();
                foreach (var c in candidates)
                {
                    if (chain.Contains(c.DeclaringType))
                    {
                        chosen.Add((c, t));
                    }
                }
            }
            if (chosen.Count == 0)
            {
                return null; // a dotted name that isn't Class.Method: guessing could pick another test's code
            }
        }

        var own = new List<MethodRef>();
        var classes = new List<TypeRef>();
        foreach (var (test, cls) in chosen)
        {
            own.Add(test);
            classes.Add(test.DeclaringType);
            if (cls is { } c)
            {
                classes.Add(c);
            }
            own.AddRange(AttributeSeeds(test.Module, test.Def.GetCustomAttributes(), cls ?? test.DeclaringType));
        }
        return (own, classes);
    }

    private Dictionary<TypeRef, List<TypeRef>>? derived;

    /// <summary>Every type in the read assemblies whose base chain includes <paramref name="type"/>, not itself.</summary>
    private List<TypeRef> DerivedFrom(TypeRef type)
    {
        if (derived is null)
        {
            derived = new Dictionary<TypeRef, List<TypeRef>>();
            foreach (var m in modules.Values)
            {
                foreach (var h in m.Md.TypeDefinitions)
                {
                    var t = new TypeRef(m, h);
                    foreach (var b in Chain(t).Skip(1))
                    {
                        Add(derived, b, t);
                    }
                }
            }
        }
        return derived.GetValueOrDefault(type) ?? [];
    }

    private readonly Dictionary<string, List<TypeRef>> typesNamed = new(StringComparer.Ordinal);

    private List<TypeRef> TypesNamed(string hint)
    {
        if (!typesNamed.TryGetValue(hint, out var list))
        {
            typesNamed[hint] = list = TypesNamedUncached(hint).ToList();
        }
        return list;
    }

    private IEnumerable<TypeRef> TypesNamedUncached(string hint)
    {
        foreach (var m in modules.Values)
        {
            foreach (var (full, h) in m.Types)
            {
                if (full == hint || full.EndsWith("." + hint, StringComparison.Ordinal)
                    || full.EndsWith("+" + hint, StringComparison.Ordinal))
                {
                    yield return new TypeRef(m, h);
                }
            }
        }
    }

    /// <summary>What runs around every test of a class: its and its bases' constructors, lifecycle and set-up
    /// methods, overrides and interface implementations, the fixtures its constructors take, and what its class
    /// attributes name.</summary>
    private IEnumerable<MethodRef> ClassSeeds(TypeRef type)
    {
        foreach (var t in Chain(type))
        {
            var def = t.Def;
            foreach (var h in def.GetMethods())
            {
                var md = t.Module.Md.GetMethodDefinition(h);
                var name = t.Module.Md.GetString(md.Name);
                // An explicit implementation (IAsyncLifetime.InitializeAsync) carries its interface in its name.
                var simple = name.LastIndexOf('.') is > 0 and var dot ? name[(dot + 1)..] : name;
                if (Lifecycle.Contains(simple) || HasAttribute(t.Module, md.GetCustomAttributes(), SetupAttribute))
                {
                    yield return new MethodRef(t.Module, h);
                }
                // An override or interface implementation: a test can hand `this` to code that calls back into it, the
                // class as its own fake. Not another test.
                else if ((md.Attributes & MethodAttributes.Virtual) != 0
                    && !HasAttribute(t.Module, md.GetCustomAttributes(), TestAttribute))
                {
                    yield return new MethodRef(t.Module, h);
                }
                if (name == ".ctor")
                {
                    var seen = new HashSet<TypeRef>();
                    t.Module.Decoder.Seen = seen;
                    md.DecodeSignature(t.Module.Decoder, null);
                    t.Module.Decoder.Seen = null;
                    foreach (var fixture in seen)
                    {
                        foreach (var r in AllMethodsOf(fixture))
                        {
                            yield return r;
                        }
                    }
                }
            }
            foreach (var r in AttributeSeeds(t.Module, def.GetCustomAttributes(), type))
            {
                yield return r;
            }
            // A base class's type arguments (WebApplicationFactory<TStartup>, a fixture base's TFake): the base can
            // construct them.
            if (def.BaseType.Kind == HandleKind.TypeSpecification)
            {
                var found = new List<MethodRef>();
                Arguments(t.Module, () => [TypeToken(t.Module, def.BaseType)], found);
                foreach (var r in found)
                {
                    yield return r;
                }
            }
            // The fixtures the framework builds for the class whether or not its constructor takes them: its own
            // (IClassFixture<T>) and its collection's (ICollectionFixture<T> on the collection's definition).
            foreach (var r in InterfaceFixtures(t))
            {
                yield return r;
            }
            foreach (var h in def.GetCustomAttributes())
            {
                var ca = t.Module.Md.GetCustomAttribute(h);
                // A class attribute the framework calls into, as a test method's (BeforeAfterTestAttribute).
                if (AttributeType(t.Module, ca) is { } attributeType)
                {
                    foreach (var r in AllMethodsOf(attributeType))
                    {
                        yield return r;
                    }
                }
                if (AttributeName(t.Module, ca) == "CollectionAttribute")
                {
                    foreach (var r in CollectionOf(t.Module, ca).SelectMany(InterfaceFixtures))
                    {
                        yield return r;
                    }
                }
            }
        }
    }

    /// <summary>An attribute's type, when it is defined in one of the read assemblies.</summary>
    private TypeRef? AttributeType(Module m, CustomAttribute ca) => ca.Constructor.Kind switch
    {
        HandleKind.MethodDefinition => new MethodRef(m, (MethodDefinitionHandle)ca.Constructor).DeclaringType,
        HandleKind.MemberReference => LocalType(m,
            m.Md.GetMemberReference((MemberReferenceHandle)ca.Constructor).Parent is var p
            && p.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification
                ? (EntityHandle)p
                : default),
        _ => null,
    };

    /// <summary>Every method of each type a class's generic interfaces take as an argument (a fixture's).</summary>
    private List<MethodRef> InterfaceFixtures(TypeRef t)
    {
        var md = t.Module.Md;
        var seen = new HashSet<TypeRef>();
        t.Module.Decoder.Seen = seen;
        try
        {
            foreach (var ih in t.Def.GetInterfaceImplementations())
            {
                var i = md.GetInterfaceImplementation(ih).Interface;
                if (i.Kind == HandleKind.TypeSpecification)
                {
                    md.GetTypeSpecification((TypeSpecificationHandle)i).DecodeSignature(t.Module.Decoder, null);
                }
            }
        }
        finally
        {
            t.Module.Decoder.Seen = null;
        }
        return seen.SelectMany(AllMethodsOf).ToList();
    }

    /// <summary>The collection definitions a <c>[Collection]</c> names: by type (<c>typeof</c>, or xUnit v3's generic
    /// form) or by the name a <c>[CollectionDefinition]</c> gives.</summary>
    private List<TypeRef> CollectionOf(Module m, CustomAttribute ca)
    {
        var found = new HashSet<TypeRef>();
        m.Decoder.Seen = found;
        try
        {
            var parent = ca.Constructor.Kind == HandleKind.MemberReference
                ? m.Md.GetMemberReference((MemberReferenceHandle)ca.Constructor).Parent
                : default;
            if (parent.Kind == HandleKind.TypeSpecification)
            {
                m.Md.GetTypeSpecification((TypeSpecificationHandle)parent).DecodeSignature(m.Decoder, null);
            }
            foreach (var arg in ca.DecodeValue(m.Decoder).FixedArguments)
            {
                if (arg.Value is not string s)
                {
                    continue;
                }
                if (arg.Type == "System.Type")
                {
                    var name = s.Split(',')[0].Trim();
                    foreach (var mod in modules.Values)
                    {
                        if (mod.Types.TryGetValue(name, out var th))
                        {
                            found.Add(new TypeRef(mod, th));
                        }
                    }
                }
                else
                {
                    found.UnionWith(collections.GetValueOrDefault(s) ?? []);
                }
            }
        }
        finally
        {
            m.Decoder.Seen = null;
        }
        // The generic form's own attribute type is noted too; it has no fixtures of its own.
        return found.ToList();
    }

    /// <summary>Collection definitions by the name their <c>[CollectionDefinition]</c> gives.</summary>
    private readonly Dictionary<string, List<TypeRef>> collections = new(StringComparer.Ordinal);

    /// <summary>What a test's or class's attributes name: a type (a generic argument or a typeof), all of whose
    /// methods count, and a member of the class by string (a data source).</summary>
    private List<MethodRef> AttributeSeeds(Module module, CustomAttributeHandleCollection attributes, TypeRef? cls)
    {
        var seeds = new List<MethodRef>();
        foreach (var h in attributes)
        {
            var ca = module.Md.GetCustomAttribute(h);
            var seen = new HashSet<TypeRef>();
            module.Decoder.Seen = seen;
            try
            {
                if (ca.Constructor.Kind == HandleKind.MemberReference)
                {
                    var parent = module.Md.GetMemberReference((MemberReferenceHandle)ca.Constructor).Parent;
                    if (parent.Kind == HandleKind.TypeSpecification)
                    {
                        module
                            .Md
                            .GetTypeSpecification((TypeSpecificationHandle)parent)
                            .DecodeSignature(module.Decoder, null);
                    }
                }
                // An attribute defined in the read assemblies, this one or a helper project: a runner calls its own
                // hooks (NUnit's ITestAction, xUnit's BeforeAfterTestAttribute) around the tests it is applied to,
                // assembly-wide ones around every test.
                if (AttributeType(module, ca) is { } local)
                {
                    seen.Add(local);
                }
                var value = ca.DecodeValue(module.Decoder);
                foreach (var arg in value.FixedArguments.Concat(value.NamedArguments.Select(
                    n => new CustomAttributeTypedArgument<string>(n.Type, n.Value))))
                {
                    foreach (var (type, s) in Flatten(arg))
                    {
                        if (type == "System.Type")
                        {
                            var name = s.Split(',')[0].Trim();
                            foreach (var m in modules.Values)
                            {
                                if (m.Types.TryGetValue(name, out var t))
                                {
                                    seen.Add(new TypeRef(m, t));
                                }
                            }
                        }
                        else if (cls is { } owner)
                        {
                            foreach (var t in Chain(owner))
                            {
                                foreach (var mh in t.Def.GetMethods())
                                {
                                    var n = t.Module.Md.GetString(t.Module.Md.GetMethodDefinition(mh).Name);
                                    if (n == s || n == "get_" + s)
                                    {
                                        seeds.Add(new MethodRef(t.Module, mh));
                                    }
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                module.Decoder.Seen = null;
            }
            foreach (var t in seen)
            {
                seeds.AddRange(AllMethodsOf(t));
            }
        }
        return seeds;
    }

    private static IEnumerable<(string Type, string Value)> Flatten(CustomAttributeTypedArgument<string> arg)
    {
        switch (arg.Value)
        {
            case ImmutableArray<CustomAttributeTypedArgument<string>> items:
                foreach (var item in items)
                {
                    foreach (var x in Flatten(item))
                    {
                        yield return x;
                    }
                }
                break;
            case string s:
                yield return (arg.Type, s);
                break;
        }
    }

    private void Index(Module m)
    {
        var md = m.Md;
        foreach (var th in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(th);
            var suiteWideType = HasAttribute(m, type.GetCustomAttributes(), SetupAttribute);
            foreach (var ah in type.GetCustomAttributes())
            {
                var ca = md.GetCustomAttribute(ah);
                if (AttributeName(m, ca) == "CollectionDefinitionAttribute")
                {
                    try
                    {
                        if (ca.DecodeValue(m.Decoder).FixedArguments is [{ Value: string name }, ..])
                        {
                            Add(collections, name, new TypeRef(m, th));
                        }
                    }
                    catch (Exception ex) when (ex is BadImageFormatException or ArgumentException
                        or InvalidOperationException or NotSupportedException)
                    {
                        // Unreadable: a [Collection] naming it doesn't reach its fixtures.
                    }
                }
            }
            foreach (var h in type.GetMethods())
            {
                var def = md.GetMethodDefinition(h);
                var name = md.GetString(def.Name);
                var r = new MethodRef(m, h);
                if (HasAttribute(m, def.GetCustomAttributes(), TestAttribute))
                {
                    Add(testsByName, name, r);
                    testClasses.Add(r.DeclaringType);
                }
                // Not a state machine's or closure's (an async test's MoveNext): the method that makes one already
                // reaches all of it, and a foreach's callvirt MoveNext would otherwise reach every async test.
                if ((def.Attributes & MethodAttributes.Virtual) != 0 && !md.GetString(type.Name).StartsWith('<'))
                {
                    Add(virtualsByName, name, r);
                    var dot = name.LastIndexOf('.');
                    if (dot > 0)
                    {
                        Add(virtualsByName, name[(dot + 1)..], r); // an explicit interface implementation
                    }
                }
                if (suiteWideType
                    || ((def.Attributes & MethodAttributes.Static) != 0
                        && (HasAttribute(m, def.GetCustomAttributes(), SetupAttribute)
                            || (name == ".cctor" && md.GetString(type.Name) == "<Module>"))))
                {
                    globalSeeds.Add(r);
                }
            }
        }
        // Assembly-level attributes that name a type (xUnit's AssemblyFixture) run around every test. One that can't be
        // decoded may name one too, so every test is then compared by all the test code.
        try
        {
            globalSeeds.AddRange(AttributeSeeds(m, md.GetAssemblyDefinition().GetCustomAttributes(), null));
        }
        catch (Exception ex) when (ex is BadImageFormatException or ArgumentException or InvalidOperationException
            or NotSupportedException)
        {
            globalSeedsIncomplete = true;
        }
    }

    private static void Add<TKey, T>(Dictionary<TKey, List<T>> index, TKey key, T r) where TKey : notnull
    {
        if (!index.TryGetValue(key, out var list))
        {
            index[key] = list = [];
        }
        list.Add(r);
    }

    private static bool HasAttribute(Module m, CustomAttributeHandleCollection attributes, Regex name)
    {
        foreach (var h in attributes)
        {
            if (AttributeName(m, m.Md.GetCustomAttribute(h)) is { } n && name.IsMatch(n))
            {
                return true;
            }
        }
        return false;
    }

    private static string? AttributeName(Module m, CustomAttribute ca)
    {
        var md = m.Md;
        StringHandle name;
        switch (ca.Constructor.Kind)
        {
            case HandleKind.MethodDefinition:
                name = md.GetTypeDefinition(
                    md.GetMethodDefinition((MethodDefinitionHandle)ca.Constructor).GetDeclaringType()).Name;
                break;
            case HandleKind.MemberReference:
                var parent = md.GetMemberReference((MemberReferenceHandle)ca.Constructor).Parent;
                if (parent.Kind == HandleKind.TypeSpecification)
                {
                    var blob = md.GetBlobReader(md.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
                    if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                    {
                        return null;
                    }
                    blob.ReadByte(); // class or valuetype
                    parent = blob.ReadTypeHandle();
                }
                name = parent.Kind switch
                {
                    HandleKind.TypeReference => md.GetTypeReference((TypeReferenceHandle)parent).Name,
                    HandleKind.TypeDefinition => md.GetTypeDefinition((TypeDefinitionHandle)parent).Name,
                    _ => default,
                };
                break;
            default:
                return null;
        }
        if (name.IsNil)
        {
            return null;
        }
        var s = md.GetString(name);
        var tick = s.IndexOf('`');
        return tick >= 0 ? s[..tick] : s;
    }

    private IEnumerable<TypeRef> Chain(TypeRef type)
    {
        var seen = new HashSet<TypeRef>();
        for (TypeRef? t = type; t is { } cur && seen.Add(cur); t = LocalType(cur.Module, cur.Def.BaseType))
        {
            yield return cur;
        }
    }

    /// <summary>A type, its bases, and the interfaces defined here that any of them implements, transitively: an
    /// interface's default method runs on the type as its own does.</summary>
    private IEnumerable<TypeRef> WithInterfaces(TypeRef type)
    {
        var seen = new HashSet<TypeRef>();
        var queue = new Queue<TypeRef>(Chain(type));
        while (queue.TryDequeue(out var t))
        {
            if (!seen.Add(t))
            {
                continue;
            }
            yield return t;
            foreach (var ih in t.Def.GetInterfaceImplementations())
            {
                if (LocalType(t.Module, t.Module.Md.GetInterfaceImplementation(ih).Interface) is { } i)
                {
                    queue.Enqueue(i);
                }
            }
        }
    }

    private readonly Dictionary<TypeRef, List<MethodRef>> allMethods = [];

    private List<MethodRef> AllMethodsOf(TypeRef type)
    {
        if (allMethods.TryGetValue(type, out var cached))
        {
            return cached;
        }
        var list = allMethods[type] = [];
        foreach (var t in WithInterfaces(type))
        {
            list.AddRange(t.Def.GetMethods().Select(h => new MethodRef(t.Module, h)));
        }
        return list;
    }

    /// <summary>The type a handle names, when it is defined in one of the read assemblies; a generic instantiation
    /// gives its definition.</summary>
    private TypeRef? LocalType(Module m, EntityHandle h)
    {
        if (h.IsNil)
        {
            return null; // an interface's or System.Object's base type
        }
        switch (h.Kind)
        {
            case HandleKind.TypeDefinition:
                return new TypeRef(m, (TypeDefinitionHandle)h);
            case HandleKind.TypeReference:
                var (asm, full) = m.RefName((TypeReferenceHandle)h);
                return modules.TryGetValue(asm, out var other) && other.Types.TryGetValue(full, out var t)
                    ? new TypeRef(other, t)
                    : null;
            case HandleKind.TypeSpecification:
                var blob = m.Md.GetBlobReader(m.Md.GetTypeSpecification((TypeSpecificationHandle)h).Signature);
                if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                {
                    return null;
                }
                blob.ReadByte();
                return LocalType(m, blob.ReadTypeHandle());
            default:
                return null;
        }
    }

    private readonly Dictionary<string, PrimitiveTypeCode?> enumUnderlying = new(StringComparer.Ordinal);
    private Dictionary<string, PrimitiveTypeCode>? outsideEnums;

    /// <summary>The underlying type of the enum named <paramref name="fullName"/> (a custom attribute blob names it
    /// with an optional assembly), read from its <c>value__</c> field.</summary>
    internal PrimitiveTypeCode? EnumUnderlying(string fullName, Module from)
    {
        var name = fullName.Split(',')[0].Trim();
        if (enumUnderlying.TryGetValue(name, out var known))
        {
            return known;
        }
        PrimitiveTypeCode? found = null;
        foreach (var m in modules.Values)
        {
            if (m.ByAnyName(name) is { } h && ValueField(m.Md, h) is { } code)
            {
                found = code;
                break;
            }
        }
        if (found is null && BclEnum(fullName) is { } bcl)
        {
            found = bcl;
        }
        if (found is null)
        {
            // An enum from a package (NUnit's ParallelScope): every assembly beside the test assembly, read once.
            if (outsideEnums is null)
            {
                outsideEnums = new Dictionary<string, PrimitiveTypeCode>(StringComparer.Ordinal);
                foreach (var dll in Directory.EnumerateFiles(Path.GetDirectoryName(from.FilePath)!, "*.dll"))
                {
                    try
                    {
                        using var pe = new PEReader(File.OpenRead(dll));
                        if (!pe.HasMetadata)
                        {
                            continue;
                        }
                        var md = pe.GetMetadataReader();
                        foreach (var h in md.TypeDefinitions)
                        {
                            if (ValueField(md, h) is { } code)
                            {
                                outsideEnums.TryAdd(FullName(md, h), code);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException
                        or InvalidOperationException)
                    {
                        // Not a managed assembly this reader takes: it holds no enum we can use.
                    }
                }
            }
            if (outsideEnums.TryGetValue(name, out var code2))
            {
                found = code2;
            }
        }
        enumUnderlying[name] = found;
        return found;
    }

    /// <summary>A runtime enum (DebuggableAttribute.DebuggingModes, on every assembly), from the running runtime.</summary>
    private static PrimitiveTypeCode? BclEnum(string name)
    {
        try
        {
            return Type.GetType(name, throwOnError: false) is { IsEnum: true } t
                ? Type.GetTypeCode(Enum.GetUnderlyingType(t)) switch
                {
                    TypeCode.Byte => PrimitiveTypeCode.Byte,
                    TypeCode.SByte => PrimitiveTypeCode.SByte,
                    TypeCode.Int16 => PrimitiveTypeCode.Int16,
                    TypeCode.UInt16 => PrimitiveTypeCode.UInt16,
                    TypeCode.Int32 => PrimitiveTypeCode.Int32,
                    TypeCode.UInt32 => PrimitiveTypeCode.UInt32,
                    TypeCode.Int64 => PrimitiveTypeCode.Int64,
                    TypeCode.UInt64 => PrimitiveTypeCode.UInt64,
                    _ => null,
                }
                : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or BadImageFormatException
            or TypeLoadException)
        {
            return null;
        }
    }

    private static string FullName(MetadataReader md, TypeDefinitionHandle h)
    {
        var t = md.GetTypeDefinition(h);
        var name = md.GetString(t.Name);
        if (!t.GetDeclaringType().IsNil)
        {
            return FullName(md, t.GetDeclaringType()) + "+" + name;
        }
        var ns = md.GetString(t.Namespace);
        return ns.Length > 0 ? ns + "." + name : name;
    }

    /// <summary>An enum type's underlying primitive, or null for a type that isn't one.</summary>
    private static PrimitiveTypeCode? ValueField(MetadataReader md, TypeDefinitionHandle h)
    {
        var t = md.GetTypeDefinition(h);
        if (t.BaseType.Kind != HandleKind.TypeReference
            || md.GetString(md.GetTypeReference((TypeReferenceHandle)t.BaseType).Name) != "Enum")
        {
            return null;
        }
        foreach (var fh in t.GetFields())
        {
            var f = md.GetFieldDefinition(fh);
            if ((f.Attributes & FieldAttributes.Static) == 0)
            {
                var blob = md.GetBlobReader(f.Signature);
                blob.ReadSignatureHeader();
                return (PrimitiveTypeCode)blob.ReadSignatureTypeCode();
            }
        }
        return null;
    }

    internal TypeRef? LocalByName(string assembly, string fullName) =>
        modules.TryGetValue(assembly, out var m) && m.Types.TryGetValue(fullName, out var t) ? new TypeRef(m, t) : null;

    private readonly Dictionary<MethodRef, string> reach = new();

    private sealed class Frame(MethodRef method, List<MethodRef> next)
    {
        public readonly MethodRef Method = method;
        public readonly List<MethodRef> Next = next;
        public int At;
    }

    /// <summary>The hash of a method and everything it reaches, computed once for the whole graph: a method's own
    /// hash with the reach hashes of what it calls, a cycle (strongly connected methods, by Tarjan's algorithm)
    /// hashed as one. Any change to anything reachable changes it; nothing else does.</summary>
    private string Reach(MethodRef root)
    {
        if (reach.TryGetValue(root, out var done))
        {
            return done;
        }

        var index = new Dictionary<MethodRef, int>();
        var low = new Dictionary<MethodRef, int>();
        var stack = new Stack<MethodRef>();
        var onStack = new HashSet<MethodRef>();
        var frames = new Stack<Frame>();

        void Enter(MethodRef v)
        {
            index[v] = low[v] = index.Count;
            stack.Push(v);
            onStack.Add(v);
            frames.Push(new Frame(v, Analyze(v).Next));
        }

        Enter(root);
        while (frames.Count > 0)
        {
            var f = frames.Peek();
            var v = f.Method;
            if (f.At < f.Next.Count)
            {
                var w = f.Next[f.At++];
                if (reach.ContainsKey(w))
                {
                    continue; // finished on an earlier call: its component is complete
                }
                if (!index.ContainsKey(w))
                {
                    Enter(w);
                }
                else if (onStack.Contains(w))
                {
                    low[v] = Math.Min(low[v], index[w]);
                }
                continue;
            }

            frames.Pop();
            if (frames.Count > 0)
            {
                var u = frames.Peek().Method;
                low[u] = Math.Min(low[u], low[v]);
            }
            if (low[v] != index[v])
            {
                continue;
            }

            var members = new List<MethodRef>();
            MethodRef x;
            do
            {
                x = stack.Pop();
                onStack.Remove(x);
                members.Add(x);
            }
            while (!x.Equals(v));
            var inside = members.ToHashSet();
            // What each member reaches, in the order its code reaches it, repeats and all: two compiler-generated
            // closures can share a name once their line numbers are blanked (F#'s f@100 and f@105), and only the order
            // tells which call site gets which body. A member of the cycle is named by its own body.
            var parts = members.Select(m => (Own: Analyze(m).Hash, Reached: string.Join(',', Analyze(m).Next
                    .Select(w => inside.Contains(w) ? "@" + Analyze(w).Hash : reach[w]))))
                .Select(p => "m " + p.Own + " -> " + p.Reached);
            var hash = Digest(parts.Distinct());
            // Each member's own body beside the cycle's: swapping two such closures' bodies leaves the cycle the same,
            // but a call into it now reaches the other body first.
            foreach (var m in members)
            {
                reach[m] = members.Count == 1 ? hash : Digest([hash, "e " + Analyze(m).Hash]);
            }
        }
        return reach[root];
    }

    private static string Digest(IEnumerable<string> hashes) =>
        Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', hashes.Order(StringComparer.Ordinal)))),
            0,
            8);

    /// <summary>A method's own hash (its name, signature, attributes and body with tokens written as names) and the
    /// methods its code reaches.</summary>
    private (string Hash, List<MethodRef> Next) Analyze(MethodRef r)
    {
        if (analyzed.TryGetValue(r, out var done))
        {
            return done;
        }

        var m = r.Module;
        var md = m.Md;
        var def = r.Def;
        var sb = new StringBuilder();
        var next = new List<MethodRef>();
        var seen = new HashSet<TypeRef>();
        m.Decoder.Seen = seen;
        var outerMade = made;
        made = [];
        try
        {
            // Its flags too: new virtual and override differ in nothing else, yet decide what a call through the base
            // runs.
            sb.Append(m.MethodName(r.Handle)).Append(' ').Append(((int)def.Attributes).ToString("x")).Append('\n');
            foreach (var h in def.GetCustomAttributes())
            {
                var ca = md.GetCustomAttribute(h);
                // Constructed: the framework calls into an attribute (BeforeAfterTestAttribute.Before and After).
                sb.Append("@ ").Append(MemberToken(m, ca.Constructor, next, OpKind.New)).Append(' ')
                    .Append(AttributeValue(m, ca)).Append('\n');
            }
            if (def.RelativeVirtualAddress != 0)
            {
                var body = m.Pe.GetMethodBody(def.RelativeVirtualAddress);
                sb
                    .Append("stack ")
                    .Append(body.MaxStack)
                    .Append(body.LocalVariablesInitialized ? " init" : "")
                    .Append('\n');
                if (!body.LocalSignature.IsNil)
                {
                    sb.Append("locals ").AppendJoin(',',
                        md.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(m.Decoder, null)).Append(
                        '\n');
                }
                var at = InstructionIndex(body.GetILReader());
                foreach (var region in body.ExceptionRegions)
                {
                    // By instruction, not byte: a caller-info line number's encoding can grow the code before it.
                    sb.Append("try ").Append(region.Kind).Append(' ').Append(At(at, region.TryOffset)).Append(' ')
                        .Append(At(at, region.TryOffset + region.TryLength)).Append(' ')
                        .Append(At(at, region.HandlerOffset)).Append(' ')
                        .Append(At(at, region.HandlerOffset + region.HandlerLength)).Append(' ')
                        .Append(region.Kind == ExceptionRegionKind.Filter ? At(at, region.FilterOffset) : "").Append(
                            ' ');
                    if (!region.CatchType.IsNil)
                    {
                        sb.Append(TypeToken(m, region.CatchType));
                    }
                    sb.Append('\n');
                }
                WriteIl(m, body.GetILReader(), sb, next, at,
                    positions: GeneratorOf(new TypeRef(m, def.GetDeclaringType())) == "TUnit");
            }
        }
        catch (Exception ex) when (ex is BadImageFormatException or ArgumentException or InvalidOperationException
            or NotSupportedException)
        {
            // A method this reader can't follow is compared by its raw bytes: its signature and IL as they are, tokens
            // and all. That moves with more edits than the normalized form (a token renumbered by an edit elsewhere),
            // but it is the same from run to run; a random value would make All, and every mutant compared by it,
            // match nothing ever again. The calls read before the failure are still followed.
            Unreadable++;
            sb.Clear().Append("unreadable ").Append(m.Name).Append(' ')
                .Append(Convert.ToHexString(md.GetBlobBytes(def.Signature)));
            if (def.RelativeVirtualAddress != 0)
            {
                sb.Append(' ').Append(
                    Convert.ToHexString(m.Pe.GetMethodBody(def.RelativeVirtualAddress).GetILBytes()!));
            }
            seen.Clear();
        }
        finally
        {
            m.Decoder.Seen = null;
        }

        // Code the compiler generated for this method (its state machine, a closure's display class) runs as part of
        // it: everything in it counts. The shared lambda cache (<>c) is only followed lambda by lambda.
        foreach (var t in seen)
        {
            var name = t.Module.Md.GetString(t.Def.Name);
            if (name.StartsWith('<') && name is not "<>c" and not "<PrivateImplementationDetails>" and not "<Module>")
            {
                next.AddRange(AllMethodsOf(t));
            }
        }

        // A constructor makes its own type: a fixture the framework builds is seen through its metadata (a property's
        // serialization attribute) as well as its code.
        if (md.GetString(def.Name) == ".ctor")
        {
            Made(new TypeRef(m, def.GetDeclaringType()));
        }
        // What code handed the types this method makes can see of them without calling them (TypeMeta). Not generated
        // glue, nor a test class: ILogger<FooTests> names a category.
        foreach (var t in made.Distinct().Where(Constructible).ToArray())
        {
            sb.Append("made ").Append(TypeMeta(t)).Append('\n');
            next.AddRange(MetaSeeds(t));
        }
        made = outerMade;

        // Making an instance runs its type's static initializer, whatever the instance then reads. Not for generated
        // glue: TUnit's registration's initializer registers every test.
        if (md.GetString(def.Name) == ".ctor" && new TypeRef(m, def.GetDeclaringType()) is var declaring
            && !IsGenerated(declaring))
        {
            foreach (var h in declaring.Def.GetMethods())
            {
                if (md.GetString(md.GetMethodDefinition(h).Name) == ".cctor")
                {
                    next.Add(new MethodRef(m, h));
                }
            }
        }

        var result = (Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())), 0, 8), next);
        analyzed[r] = result;
        return result;
    }

    /// <summary>An attribute's arguments. A type argument is a name, whose compiler-generated ordinal is blanked (an
    /// async method's state machine); every other value is kept as it is. An argument that won't decode is kept as
    /// its raw bytes.</summary>
    private string AttributeValue(Module m, CustomAttribute ca)
    {
        var seen = m.Decoder.Seen;
        m.Decoder.Seen = null;
        try
        {
            var value = ca.DecodeValue(m.Decoder);
            var sb = new StringBuilder();
            var afterSource = false;
            foreach (var arg in value.FixedArguments)
            {
                afterSource = AppendArgument(m, sb, arg, afterSource);
            }
            foreach (var arg in value.NamedArguments)
            {
                sb.Append(arg.Name).Append('=');
                // Written out in the source, so never a line number the compiler filled in.
                AppendArgument(m, sb, new CustomAttributeTypedArgument<string>(arg.Type, arg.Value), false);
            }
            return sb.ToString();
        }
        catch (Exception ex) when (ex is BadImageFormatException or ArgumentException or InvalidOperationException
            or NotSupportedException)
        {
            return Convert.ToHexString(m.Md.GetBlobBytes(ca.Value));
        }
        finally
        {
            m.Decoder.Seen = seen;
        }
    }

    /// <summary>Appends one argument; returns whether it was a source path, so a caller-info line number after it is
    /// left out (an edit above a test moves it, and it decides nothing).</summary>
    private bool AppendArgument(Module m, StringBuilder sb, CustomAttributeTypedArgument<string> arg, bool afterSource)
    {
        sb.Append(m.Written(arg.Type)).Append(':');
        var sourcePath = false;
        if (afterSource && arg is { Type: "Int32", Value: int })
        {
            sb.Append("line;");
            return false;
        }
        switch (arg.Value)
        {
            case ImmutableArray<CustomAttributeTypedArgument<string>> items:
                sb.Append('[');
                foreach (var item in items)
                {
                    AppendArgument(m, sb, item, false);
                }
                sb.Append(']');
                break;
            case string s when arg.Type == "System.Type":
                sb.Append(m.Written(s));
                break;
            case string s:
                s = Literal(s, out sourcePath);
                sb.Append('"').Append(s.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');
                break;
            case null:
                sb.Append("null");
                break;
            case IFormattable f:
                sb.Append(f.ToString(null, System.Globalization.CultureInfo.InvariantCulture));
                break;
            default:
                sb.Append(arg.Value);
                break;
        }
        sb.Append(';');
        return sourcePath;
    }

    private enum Operand
    {
        None,
        I1,
        I2,
        I4,
        I8,
        R4,
        R8,
        Br1,
        Br4,
        Switch,
        Token,
    }

    private enum OpKind
    {
        Plain,
        Virtual,
        New,
        TypeOf,
    }

    private static Operand OperandOf(int op) => op switch
    {
        >= 0x0E and <= 0x13 or 0x1F or 0xFE12 or 0xFE19 => Operand.I1,
        >= 0x2B and <= 0x37 or 0xDE => Operand.Br1,
        0x20 => Operand.I4,
        0x21 => Operand.I8,
        0x22 => Operand.R4,
        0x23 => Operand.R8,
        >= 0x38 and <= 0x44 or 0xDD => Operand.Br4,
        0x45 => Operand.Switch,
        0x27 or 0x28 or 0x29 or 0x6F or 0x70 or 0x71 or 0x72 or 0x73 or 0x74 or 0x75 or 0x79 or (>= 0x7B and <= 0x81)
            or 0x8C or 0x8D or 0x8F or 0xA3 or 0xA4 or 0xA5 or 0xC2 or 0xC6 or 0xD0 or 0xFE06 or 0xFE07 or 0xFE15
            or 0xFE16 or 0xFE1C => Operand.Token,
        >= 0xFE09 and <= 0xFE0E => Operand.I2,
        _ => Operand.None,
    };

    /// <param name="positions">The method is TUnit's generated registration, whose integer literals are source
    /// positions (line, column, end line and column) and indices: they move with a blank line, and what else they
    /// carry (<c>[Arguments]</c>, <c>[Repeat]</c>) the test method's own attributes already hash.</param>
    private void WriteIl(Module m, BlobReader il, StringBuilder sb, List<MethodRef> next,
        IReadOnlyDictionary<int, int> at, bool positions = false)
    {
        var afterSource = false;
        while (il.RemainingBytes > 0)
        {
            int op = il.ReadByte();
            if (op == 0xFE)
            {
                op = 0xFE00 | il.ReadByte();
            }
            var lineNext = afterSource;
            afterSource = false;
            if (positions && op is >= 0x15 and <= 0x20)
            {
                sb.Append("int;");
                il.Offset += op switch
                {
                    0x1F => 1,
                    0x20 => 4,
                    _ => 0,
                };
                continue;
            }
            if (lineNext && op is >= 0x15 and <= 0x20)
            {
                // [CallerLineNumber] after a [CallerFilePath]: an edit above the call moves it. The compiler picks the
                // opcode by value (ldc.i4.1-8, ldc.i4.s to 127, ldc.i4 beyond), so the opcode goes too.
                sb.Append("line;");
                il.Offset += op switch
                {
                    0x1F => 1,
                    0x20 => 4,
                    _ => 0,
                };
                continue;
            }
            // A short branch is written as its long form, and every branch by the instruction it lands on: a
            // caller-info line number's encoding can move the code in between, and the compiler then picks the form.
            sb.Append((op switch
            {
                >= 0x2B and <= 0x37 => op + 13,
                0xDE => 0xDD,
                _ => op,
            }).ToString("x"));
            switch (OperandOf(op))
            {
                case Operand.I1:
                    sb.Append(' ').Append(il.ReadSByte());
                    break;
                case Operand.Br1:
                {
                    var delta = il.ReadSByte();
                    sb.Append(' ').Append(At(at, il.Offset + delta));
                    break;
                }
                case Operand.I2:
                    sb.Append(' ').Append(il.ReadUInt16());
                    break;
                case Operand.I4:
                    sb.Append(' ').Append(il.ReadInt32());
                    break;
                case Operand.Br4:
                {
                    var delta = il.ReadInt32();
                    sb.Append(' ').Append(At(at, il.Offset + delta));
                    break;
                }
                case Operand.I8:
                    sb.Append(' ').Append(il.ReadInt64());
                    break;
                case Operand.R4:
                    sb.Append(' ').Append(BitConverter.SingleToInt32Bits(il.ReadSingle()));
                    break;
                case Operand.R8:
                    sb.Append(' ').Append(BitConverter.DoubleToInt64Bits(il.ReadDouble()));
                    break;
                case Operand.Switch:
                    var n = il.ReadUInt32();
                    sb.Append(' ').Append(n);
                    var deltas = new int[n];
                    for (var i = 0; i < n; i++)
                    {
                        deltas[i] = il.ReadInt32();
                    }
                    foreach (var delta in deltas)
                    {
                        sb.Append(' ').Append(At(at, il.Offset + delta)); // relative to the switch's end
                    }
                    break;
                case Operand.Token:
                    var token = il.ReadInt32();
                    sb.Append(' ');
                    if (op == 0x72)
                    {
                        sb.Append('"').Append(Literal(m.Md.GetUserString((UserStringHandle)MetadataTokens.Handle(token)),
                            out afterSource)).Append('"');
                    }
                    else
                    {
                        var kind = op switch
                        {
                            0x6F or 0xFE07 => OpKind.Virtual,
                            // newobj, and a value type's other ways in: initobj (default(S)) and box (a struct fake
                            // passed as an interface)
                            0x73 or 0xFE15 or 0x8C => OpKind.New,
                            // typeof(FakeFoo), handed to a container or Activator.CreateInstance
                            0xD0 when MetadataTokens.EntityHandle(token).Kind is HandleKind.TypeDefinition
                                or HandleKind.TypeReference or HandleKind.TypeSpecification => OpKind.TypeOf,
                            _ => OpKind.Plain,
                        };
                        sb.Append(MemberToken(m, MetadataTokens.EntityHandle(token), next, kind));
                    }
                    break;
            }
            sb.Append(';');
        }
    }

    /// <summary>Each instruction's start (and the body's end) by byte offset, to its index in the body.</summary>
    private static Dictionary<int, int> InstructionIndex(BlobReader il)
    {
        var at = new Dictionary<int, int>();
        var i = 0;
        while (il.RemainingBytes > 0)
        {
            at[il.Offset] = i++;
            int op = il.ReadByte();
            if (op == 0xFE)
            {
                op = 0xFE00 | il.ReadByte();
            }
            var operand = OperandOf(op);
            var targets = operand == Operand.Switch ? (int)il.ReadUInt32() : 0;
            il.Offset += operand switch
            {
                Operand.I1 or Operand.Br1 => 1,
                Operand.I2 => 2,
                Operand.I4 or Operand.Br4 or Operand.R4 or Operand.Token => 4,
                Operand.I8 or Operand.R8 => 8,
                Operand.Switch => 4 * targets,
                _ => 0,
            };
        }
        at[il.Offset] = i;
        return at;
    }

    /// <summary>A byte offset as an instruction index; one that lands mid-instruction stays a byte offset.</summary>
    private static string At(IReadOnlyDictionary<int, int> at, int offset) =>
        at.TryGetValue(offset, out var i) ? "#" + i : "+" + offset;

    private string MemberToken(Module m, EntityHandle h, List<MethodRef> next, OpKind kind)
    {
        var md = m.Md;
        switch (h.Kind)
        {
            case HandleKind.MethodDefinition:
            {
                var mh = (MethodDefinitionHandle)h;
                var r = new MethodRef(m, mh);
                next.Add(r);
                TypeInitOf(m, r.Def.GetDeclaringType(), next);
                // A struct is constructed in place by calling its constructor (new S(1) into a local).
                if (kind == OpKind.New || (md.GetString(md.GetMethodDefinition(mh).Name) == ".ctor"
                    && IsValueType(r.DeclaringType)))
                {
                    next.AddRange(AllMethodsOf(r.DeclaringType));
                    Made(r.DeclaringType);
                }
                var def = md.GetMethodDefinition(mh);
                if (kind == OpKind.Virtual && (def.Attributes & MethodAttributes.Virtual) != 0)
                {
                    next.AddRange(virtualsByName.GetValueOrDefault(md.GetString(def.Name)) ?? []);
                }
                return m.MethodName(mh);
            }
            case HandleKind.MemberReference:
            {
                var mr = md.GetMemberReference((MemberReferenceHandle)h);
                var name = md.GetString(mr.Name);
                var parent = mr.Parent.Kind switch
                {
                    HandleKind.TypeSpecification => string.Join("", Arguments(m,
                        () => [TypeToken(m, (EntityHandle)mr.Parent)], next)),
                    HandleKind.TypeDefinition or HandleKind.TypeReference => TypeToken(m, (EntityHandle)mr.Parent),
                    _ => "",
                };
                if (mr.GetKind() == MemberReferenceKind.Field)
                {
                    if (mr.Parent.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference
                            or HandleKind.TypeSpecification
                        && LocalType(m, (EntityHandle)mr.Parent) is { } owner)
                    {
                        foreach (var t in Chain(owner))
                        {
                            foreach (var fh in t.Def.GetFields())
                            {
                                var fd = t.Module.Md.GetFieldDefinition(fh);
                                if (t.Module.Md.GetString(fd.Name) == name)
                                {
                                    StaticInitOf(t.Module, fd, next);
                                }
                            }
                        }
                    }
                    return parent + "::" + m.Written(name) + " " + mr.DecodeFieldSignature(m.Decoder, null);
                }

                var sig = mr.DecodeMethodSignature(m.Decoder, null);
                if (mr.Parent.Kind != HandleKind.ModuleReference && mr.Parent.Kind != HandleKind.MethodDefinition
                    && LocalType(m, (EntityHandle)mr.Parent) is { } local)
                {
                    foreach (var t in Chain(local))
                    {
                        foreach (var mh in t.Def.GetMethods())
                        {
                            var d = t.Module.Md.GetMethodDefinition(mh);
                            if (t.Module.Md.GetString(d.Name) == name
                                && ParamCount(t.Module.Md, d.Signature) == sig.ParameterTypes.Length)
                            {
                                next.Add(new MethodRef(t.Module, mh));
                                TypeInitOf(t.Module, t.Handle, next);
                            }
                        }
                    }
                    if (kind == OpKind.New || (name == ".ctor" && IsValueType(local)))
                    {
                        next.AddRange(AllMethodsOf(local));
                        Made(local);
                    }
                }
                // Only a virtual declared in the test code fans out to its overrides there. One declared outside
                // (IDisposable.Dispose, IEnumerator.MoveNext, object.ToString) reaches a test type's override only on
                // an object the test made, and making it already reaches all its methods.
                if (kind == OpKind.Virtual && mr.Parent.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference
                        or HandleKind.TypeSpecification
                    && LocalType(m, (EntityHandle)mr.Parent) is not null)
                {
                    next.AddRange(virtualsByName.GetValueOrDefault(name) ?? []);
                }
                return parent + "::" + m.Written(name) + Signature(sig);
            }
            case HandleKind.MethodSpecification:
            {
                var spec = md.GetMethodSpecification((MethodSpecificationHandle)h);
                var token = MemberToken(m, spec.Method, next, kind);
                // A type argument is a type the callee can construct (services.AddSingleton<IFoo, FakeFoo>(), new T()).
                return token + "<" + string.Join(",", Arguments(m, () => spec.DecodeSignature(m.Decoder, null), next))
                    + ">";
            }
            case HandleKind.FieldDefinition:
            {
                var f = md.GetFieldDefinition((FieldDefinitionHandle)h);
                m.Decoder.Seen?.Add(new TypeRef(m, f.GetDeclaringType()));
                StaticInitOf(m, f, next);
                return m.TypeName(f.GetDeclaringType()) + "::" + m.Written(md.GetString(f.Name)) + " "
                    + f.DecodeSignature(m.Decoder, null);
            }
            case HandleKind.StandaloneSignature:
                return Signature(
                    md.GetStandaloneSignature((StandaloneSignatureHandle)h).DecodeMethodSignature(m.Decoder, null));
            case HandleKind.TypeDefinition:
            case HandleKind.TypeReference:
            case HandleKind.TypeSpecification:
                if (kind == OpKind.New && LocalType(m, h) is { } newed)
                {
                    next.AddRange(AllMethodsOf(newed));
                    Made(newed);
                }
                else if (kind == OpKind.TypeOf && LocalType(m, h) is { } named && Constructible(named))
                {
                    next.AddRange(InstanceMethodsOf(named));
                    Made(named);
                }
                return h.Kind == HandleKind.TypeSpecification
                    ? string.Join("", Arguments(m, () => [TypeToken(m, h)], next))
                    : TypeToken(m, h);
            default:
                return h.Kind.ToString();
        }
    }

    /// <summary>Decodes a signature and follows every type in it defined in a read assembly, all of whose methods count:
    /// a type argument or a typeof is a type the code it is handed to can construct, by reflection or new T(), where
    /// no newobj names it.</summary>
    private IEnumerable<string> Arguments(Module m, Func<IEnumerable<string>> decode, List<MethodRef> next)
    {
        var outer = m.Decoder.Seen;
        var seen = new HashSet<TypeRef>();
        m.Decoder.Seen = seen;
        List<string> decoded;
        try
        {
            decoded = decode().ToList();
        }
        finally
        {
            m.Decoder.Seen = outer;
        }
        outer?.UnionWith(seen);
        foreach (var t in seen)
        {
            // Not a test class: ILogger<FooTests> names a category, and following it would tie each test to its
            // class's every other test.
            // Nor source-generated glue: TUnit registers every test class's [GeneratedCode] __TestSource by type
            // argument from its module initializer, which every test reaches, and each __TestSource calls all its tests.
            if (Constructible(t))
            {
                next.AddRange(InstanceMethodsOf(t));
                Made(t);
            }
        }
        return decoded;
    }

    /// <summary>Whether a type named by a type argument or a typeof counts as made there: not compiler-generated, not a
    /// test class, not source-generated glue.</summary>
    private bool Constructible(TypeRef t) =>
        !t.Module.Md.GetString(t.Def.Name).StartsWith('<') && !testClasses.Contains(t) && !IsGenerated(t);

    /// <summary>What a container or <c>new T()</c> can run on a type it is handed: its and its bases' instance
    /// methods. Not its static ones: <c>typeof(Registry)</c> handed to <c>RunClassConstructor</c> (TUnit's generated
    /// registration, from a module initializer every test reaches) would otherwise reach every test.</summary>
    private List<MethodRef> InstanceMethodsOf(TypeRef type) => AllMethodsOf(type)
        .Where(r => (r.Def.Attributes & MethodAttributes.Static) == 0)
        .ToList();

    /// <summary>The tool a <c>[GeneratedCode]</c> on the type or one it is nested in names, or null.</summary>
    private static string? GeneratorOf(TypeRef t)
    {
        for (var h = t.Handle; !h.IsNil; h = t.Module.Md.GetTypeDefinition(h).GetDeclaringType())
        {
            foreach (var a in t.Module.Md.GetTypeDefinition(h).GetCustomAttributes())
            {
                var ca = t.Module.Md.GetCustomAttribute(a);
                if (AttributeName(t.Module, ca) != "GeneratedCodeAttribute")
                {
                    continue;
                }
                var blob = t.Module.Md.GetBlobReader(ca.Value);
                try
                {
                    return blob.ReadUInt16() == 1 ? blob.ReadSerializedString() ?? "" : "";
                }
                catch (BadImageFormatException)
                {
                    return "";
                }
            }
        }
        return null;
    }

    private static bool IsGenerated(TypeRef t)
    {
        for (var h = t.Handle; !h.IsNil; h = t.Module.Md.GetTypeDefinition(h).GetDeclaringType())
        {
            foreach (var a in t.Module.Md.GetTypeDefinition(h).GetCustomAttributes())
            {
                if (AttributeName(t.Module, t.Module.Md.GetCustomAttribute(a)) == "GeneratedCodeAttribute")
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Whether a type is a struct or an enum: its base type is System.ValueType or System.Enum.</summary>
    private static bool IsValueType(TypeRef t)
    {
        var md = t.Module.Md;
        var b = t.Def.BaseType;
        if (b.Kind != HandleKind.TypeReference)
        {
            return false;
        }
        var r = md.GetTypeReference((TypeReferenceHandle)b);
        return md.GetString(r.Namespace) == "System" && md.GetString(r.Name) is "ValueType" or "Enum";
    }

    /// <summary>A static field's value comes from its type's static constructor: expected data a test reads from a
    /// helper class (<c>static readonly</c>, or a static auto-property's initializer) is set there.</summary>
    private static void StaticInitOf(Module m, FieldDefinition f, List<MethodRef> next)
    {
        if ((f.Attributes & FieldAttributes.Static) != 0)
        {
            TypeInitOf(m, f.GetDeclaringType(), next);
        }
    }

    /// <summary>A type's static constructor, which runs before any of its members is used: a helper's can set what its
    /// methods do (an assertion library's options) without any field the test reads.</summary>
    private static void TypeInitOf(Module m, TypeDefinitionHandle th, List<MethodRef> next)
    {
        var type = m.Md.GetTypeDefinition(th);
        // Not a compiler-generated type: the lambda cache's (<>c) constructs it, which would reach every lambda in it,
        // and a state machine or closure is already followed as a whole.
        if (m.Md.GetString(type.Name).StartsWith('<'))
        {
            return;
        }
        foreach (var mh in type.GetMethods())
        {
            if (m.Md.GetString(m.Md.GetMethodDefinition(mh).Name) == ".cctor")
            {
                next.Add(new MethodRef(m, mh));
            }
        }
    }

    private static string TypeToken(Module m, EntityHandle h) => h.Kind switch
    {
        HandleKind.TypeDefinition => m.Decoder.GetTypeFromDefinition(m.Md, (TypeDefinitionHandle)h, 0),
        HandleKind.TypeReference => m.Decoder.GetTypeFromReference(m.Md, (TypeReferenceHandle)h, 0),
        HandleKind.TypeSpecification => m
            .Md
            .GetTypeSpecification((TypeSpecificationHandle)h)
            .DecodeSignature(m.Decoder, null),
        _ => h.Kind.ToString(),
    };

    private static int ParamCount(MetadataReader md, BlobHandle signature)
    {
        var blob = md.GetBlobReader(signature);
        var header = blob.ReadSignatureHeader();
        if (header.IsGeneric)
        {
            blob.ReadCompressedInteger();
        }
        return blob.ReadCompressedInteger();
    }

    private static string Signature(MethodSignature<string> sig) =>
        (sig.GenericParameterCount > 0 ? "`" + sig.GenericParameterCount : "") + "(" + string.Join(
            ",",
            sig.ParameterTypes)
        + ")" + sig.ReturnType;

    /// <summary>Compiler-generated names carry ordinals that move when a method is added above: the method's
    /// (<c>&lt;M&gt;d__12</c>, the <c>5</c> of <c>&lt;M&gt;b__5_0</c>) and F#'s line (<c>clo@123-4</c>); they are blanked.
    /// A lambda's own ordinal within its method (the <c>0</c>) stays, so swapping two lambdas' bodies moves the hash.
    /// </summary>
    private static string Normalize(string name) =>
        name.Contains('<') || name.Contains('@') ? Ordinals.Replace(name, "#") : name;

    internal readonly record struct MethodRef(Module Module, MethodDefinitionHandle Handle)
    {
        public MethodDefinition Def => Module.Md.GetMethodDefinition(Handle);

        public TypeRef DeclaringType => new(Module, Def.GetDeclaringType());
    }

    internal readonly record struct TypeRef(Module Module, TypeDefinitionHandle Handle)
    {
        public TypeDefinition Def => Module.Md.GetTypeDefinition(Handle);
    }

    internal sealed class Module
    {
        /// <summary>A <c>file</c>-scoped type's name as the compiler writes it, <c>&lt;File&gt;F0123…__Type</c>: the number is
        /// a hash of the source file's full path, which differs in every checkout.</summary>
        private static readonly Regex FileScoped = new("(<[^>]*>F)([0-9A-F]{64})(__[^+.,`&*\\[\\]]*)",
            RegexOptions.CultureInvariant);

        public readonly PEReader Pe;
        public readonly MetadataReader Md;
        public readonly string Name;
        public readonly string FilePath;
        public readonly Dictionary<string, TypeDefinitionHandle> Types = new(StringComparer.Ordinal);
        public readonly Names Decoder;

        /// <summary>The file-scoped types here that only the hash of their path tells apart, by file and type name (two
        /// files of one name in different directories). They keep it: another checkout then reuses nothing that reaches
        /// them, where one name for both would hide a test moving from one to the other. Without their namespaces, since not
        /// every name that holds one is sure to have it: two that only the namespace tells apart keep theirs too.</summary>
        private readonly HashSet<string> ambiguous = new(StringComparer.Ordinal);

        private readonly Dictionary<string, TypeDefinitionHandle> byWrittenName = new(StringComparer.Ordinal);

        public Module(TestCodeFingerprint owner, string path)
        {
            FilePath = path;
            Pe = new PEReader(new MemoryStream(File.ReadAllBytes(path)));
            Md = Pe.GetMetadataReader();
            Name = Md.GetString(Md.GetAssemblyDefinition().Name);
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var h in Md.TypeDefinitions)
            {
                Types.TryAdd(RawTypeName(h), h);
                if (FileScoped.Match(Normalize(Md.GetString(Md.GetTypeDefinition(h).Name))) is { Success: true } name
                    && !hashes.TryAdd(KeyOf(name), name.Groups[2].Value)
                    && hashes[KeyOf(name)] != name.Groups[2].Value)
                {
                    ambiguous.Add(KeyOf(name));
                }
            }
            foreach (var (raw, h) in Types)
            {
                byWrittenName.TryAdd(Written(raw), h);
            }
            Decoder = new Names(owner, this);
        }

        public string RawTypeName(TypeDefinitionHandle h)
        {
            var t = Md.GetTypeDefinition(h);
            var name = Md.GetString(t.Name);
            var declaring = t.GetDeclaringType();
            if (!declaring.IsNil)
            {
                return RawTypeName(declaring) + "+" + name;
            }
            var ns = Md.GetString(t.Namespace);
            return ns.Length > 0 ? ns + "." + name : name;
        }

        public string TypeName(TypeDefinitionHandle h) => Written(RawTypeName(h));

        /// <summary>Any name from this assembly's metadata as the hash sees it: <see cref="Normalize"/>, with the path hash
        /// of a file-scoped type, wherever in the name it is, giving way to the assembly's name.</summary>
        public string Written(string name) => name.Contains('<')
            ? FileScoped.Replace(
                Normalize(name),
                m => m.Groups[1].Value + (ambiguous.Contains(KeyOf(m)) ? m.Groups[2].Value : "#") + "@" + Name
                    + m.Groups[3].Value)
            : Normalize(name);

        /// <summary>A type by its metadata name, or by the one <see cref="Written"/> gives it.</summary>
        public TypeDefinitionHandle? ByAnyName(string name) =>
            Types.TryGetValue(name, out var h) || byWrittenName.TryGetValue(name, out h) ? h : null;

        private static string KeyOf(Match fileScoped) => fileScoped.Groups[1].Value + fileScoped.Groups[3].Value;

        public (string Assembly, string FullName) RefName(TypeReferenceHandle h)
        {
            var r = Md.GetTypeReference(h);
            var name = Md.GetString(r.Name);
            switch (r.ResolutionScope.Kind)
            {
                case HandleKind.TypeReference:
                    var (asm, outer) = RefName((TypeReferenceHandle)r.ResolutionScope);
                    return (asm, outer + "+" + name);
                case HandleKind.AssemblyReference:
                    var a = Md.GetAssemblyReference((AssemblyReferenceHandle)r.ResolutionScope);
                    return (Md.GetString(a.Name), Qualify(r, name));
                default:
                    return (Name, Qualify(r, name));
            }
        }

        private string Qualify(TypeReference r, string name)
        {
            var ns = Md.GetString(r.Namespace);
            return ns.Length > 0 ? ns + "." + name : name;
        }

        public string MethodName(MethodDefinitionHandle h)
        {
            var d = Md.GetMethodDefinition(h);
            return TypeName(d.GetDeclaringType()) + "::" + Written(Md.GetString(d.Name))
                + Signature(d.DecodeSignature(Decoder, null));
        }
    }

    /// <summary>Writes types as names, and notes each one defined in a read assembly, for the caller to follow.
    /// </summary>
    internal sealed class Names(
        TestCodeFingerprint owner,
        Module module) : ISignatureTypeProvider<string, object?>, ICustomAttributeTypeProvider<string>
    {
        public HashSet<TypeRef>? Seen;

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            Seen?.Add(new TypeRef(module, handle));
            return module.TypeName(handle);
        }

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var (asm, full) = module.RefName(handle);
            if (Seen is not null && owner.LocalByName(asm, full) is { } t)
            {
                Seen.Add(t);
            }
            return module.Written(full);
        }

        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext,
            TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        public string GetSZArrayType(string elementType) => elementType + "[]";

        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[" + shape.Rank + "]";

        public string GetByReferenceType(string elementType) => elementType + "&";

        public string GetPointerType(string elementType) => elementType + "*";

        public string GetPinnedType(string elementType) => elementType + " pinned";

        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) =>
            genericType + "<" + string.Join(",", typeArguments) + ">";

        public string GetGenericTypeParameter(object? genericContext, int index) => "!" + index;

        public string GetGenericMethodParameter(object? genericContext, int index) => "!!" + index;

        public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr" + Signature(signature);

        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) =>
            unmodifiedType + (isRequired ? " modreq(" : " modopt(") + modifier + ")";

        public string GetSystemType() => "System.Type";

        public bool IsSystemType(string type) => type == "System.Type";

        public string GetTypeFromSerializedName(string name) => name;

        /// <summary>An enum's underlying type, from the read assemblies or the test assembly's directory. One that can't
        /// be found throws: decoding with a guessed width would read the wrong bytes without saying so.</summary>
        public PrimitiveTypeCode GetUnderlyingEnumType(string type) => owner.EnumUnderlying(type, module)
            ?? throw new NotSupportedException($"underlying type of enum {type} unknown");
    }
}
