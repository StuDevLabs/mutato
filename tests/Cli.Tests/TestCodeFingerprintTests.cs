using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The test-code hash a reused verdict is checked against: it has to move with an edit to what a test runs,
/// and stay put for an edit to another test, so a pull request that touches one test still reuses the rest.
/// </summary>
public class TestCodeFingerprintTests
{
    private const string Framework = """
        using System;
        using System.Threading.Tasks;
        public class FactAttribute : Attribute
        {
            public FactAttribute([System.Runtime.CompilerServices.CallerFilePath] string file = "",
                [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) { }
        }
        public class TheoryAttribute : Attribute { }
        [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
        public class InlineDataAttribute : Attribute { public InlineDataAttribute(params object[] v) { } }
        public class MemberDataAttribute : Attribute { public MemberDataAttribute(string name) { } }
        public class SetUpAttribute : Attribute { }
        public class CultureAttribute : Attribute { public CultureAttribute(string name) { } }
        public class BeforeAfterTestAttribute : Attribute { public virtual void Before() { } }
        public interface IClock { DateTime Now { get; } }
        public interface ILifetime { void InitializeAsync(); }
        public interface IClassFixture<T> { }
        public interface ICollectionFixture<T> { }
        public class CollectionAttribute : Attribute { public CollectionAttribute(string name) { } }
        public class CollectionDefinitionAttribute : Attribute { public CollectionDefinitionAttribute(string name) { } }
        public interface ISink<T> { void Put(T v); }
        public static class Lib { public static int Twice(int x) => x * 2; public static DateTime Read(IClock c) => c.Now;
            public static void Both(Action<int> a, Action<int> b) => a(1); }
        public static class Check
        {
            public static void Equal(object a, object b, [System.Runtime.CompilerServices.CallerFilePath] string file = "",
                [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) { if (!Equals(a, b)) throw new Exception(); }
        }
        """;

    private const string Suite = """
        using System;
        using System.Collections.Generic;
        using System.Threading.Tasks;
        namespace Tests;
        public class FakeClock : IClock { public DateTime Now => new DateTime(2000, 1, 1); }
        public static class Expected { public static readonly int Four = 4; }
        public static class Tuned { static Tuned() { Environment.SetEnvironmentVariable("TUNED", "1"); } public static int Id(int x) => x; }
        public static class Named { public static string Name { get; } = "abc"; }
        public struct Fmt : IFormattable { public string ToString(string f, IFormatProvider p) => "fmt-x"; }
        public struct Counted : IFormattable
        {
            private readonly int n;
            public Counted(int n) => this.n = n;
            public string ToString(string f, IFormatProvider p) => "counted-" + n;
        }
        public class Sink<T> : ISink<T> { public void Put(T v) => Check.Equal(v, v); }
        public class ConverterTests
        {
            //ABOVE
            [Fact] public void Doubles() => Check.Equal(Lib.Twice(2), 4);
            [Fact] public async Task DoublesAsync() { await Task.Yield(); Func<int, int> f = x => Lib.Twice(x); Check.Equal(f(3), 6); }
            [Fact] public void Snapshot1() => Verify(Lib.Twice(1));
            [Fact] public void Snapshot2() => Verify(Lib.Twice(5));
            [Fact] public void Clock() => Check.Equal(Lib.Read(new FakeClock()).Year, 2000);
            [Theory, InlineData(1, 2)] public void Rows(int a, int b) => Check.Equal(Lib.Twice(a), b);
            [Theory, MemberData(nameof(Cases))] public void Members(int a) => Check.Equal(Lib.Twice(a) % 2, 0);
            public static IEnumerable<object[]> Cases => new[] { new object[] { 1 } };
            [Fact] public void Text() => Check.Equal("abc", "abc");
            [Fact] public void Generic() { ISink<int> s = new Sink<int>(); s.Put(1); }
            [Fact] public void FromField() => Check.Equal(Lib.Twice(2), Expected.Four);
            [Fact] public void FromProperty() => Check.Equal(Named.Name, "abc");
            [Fact] public void Formats() => Check.Equal(string.Format("{0}", default(Fmt)), "fmt-x");
            [Fact] public void FormatsCounted() { var c = new Counted(1); Check.Equal(string.Join(",", new[] { c, c }), "counted-1,counted-1"); }
            [Fact] public void UsesTuned() => Check.Equal(Tuned.Id(1), 1);
            [Fact] public void Callbacks() => Lib.Both(x => Check.Equal(x, 1), x => { });
            private static void Verify(int v) => Check.Equal(v % 2, 0);
        }
        public class LifetimeTests : ILifetime
        {
            private int n;
            void ILifetime.InitializeAsync() => n = 41;
            [Fact] public void Started() => Check.Equal(n, 41);
        }
        public class Seeded { public static int Value; public Seeded() { Value = 3; } }
        public class FixtureTests : IClassFixture<Seeded> { [Fact] public void UsesFixture() => Check.Equal(Seeded.Value, 3); }
        public class Shared { public static int Value; public Shared() { Value = 7; } }
        [CollectionDefinition("db")] public class DbCollection : ICollectionFixture<Shared> { }
        [Collection("db")] public class InCollectionTests { [Fact] public void UsesCollection() => Check.Equal(Shared.Value, 7); }
        public class MarkAttribute : BeforeAfterTestAttribute { public override void Before() => Check.Equal(11, 11); }
        public class TallyAttribute : BeforeAfterTestAttribute { public override void Before() => Check.Equal(12, 12); }
        public class MarkedTests { [Fact, Mark] public void Marked() { } }
        [Tally] public class TalliedTests { [Fact] public void Tallied() { } }
        [Culture("en-US")] public class CultureTests { [Fact] public void InCulture() { } }
        public class SetUpTests
        {
            private int seed;
            [SetUp] public void Init() => seed = 1;
            [Fact] public void A() => Check.Equal(seed, 1);
            [Fact] public void B() => Check.Equal(seed + 1, 2);
        }
        """;

    private static string Build(string dir, string name, string source, IEnumerable<string>? references = null,
        params (string Path, string Text)[] more)
    {
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Concat(references ?? [])
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();
        var opts = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true,
            optimizationLevel: OptimizationLevel.Release);
        var path = Path.Combine(dir, name + ".dll");
        var compilation = CSharpCompilation.Create(name,
            [CSharpSyntaxTree.ParseText(Framework, path: Path.Combine(dir, "Framework.cs")),
                CSharpSyntaxTree.ParseText(source, path: Path.Combine(dir, "src", "Suite.cs")),
                .. more.Select(f => CSharpSyntaxTree.ParseText(f.Text, path: f.Path))], refs, opts);
        var result = compilation.Emit(path);
        if (!result.Success)
        {
            throw new InvalidOperationException(string.Join("\n", result.Diagnostics));
        }
        return path;
    }

    /// <summary>Hashes of every named test, for one version of the suite.</summary>
    private static Dictionary<string, string> Hashes(string source, params string[] names)
    {
        // A checkout of its own each time, as a clone in another directory or on another machine would be.
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "test-code", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        try
        {
            var dll = Build(dir, "Suite.Tests", source);
            var code = TestCodeFingerprint.TryOpen(dll, null, TextWriter.Null)!;
            return names.ToDictionary(n => n, code.Of);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static readonly string[] All =
    [
        "ConverterTests.Doubles", "ConverterTests.DoublesAsync", "ConverterTests.Snapshot1", "ConverterTests.Snapshot2",
        "ConverterTests.Clock", "ConverterTests.Rows(a: 1, b: 2)", "ConverterTests.Members(a: 1)", "ConverterTests.Text",
        "SetUpTests.A", "SetUpTests.B", "ConverterTests.Generic", "ConverterTests.FromField",
        "ConverterTests.FromProperty", "ConverterTests.Callbacks",
        "LifetimeTests.Started", "FixtureTests.UsesFixture", "InCollectionTests.UsesCollection",
        "MarkedTests.Marked", "TalliedTests.Tallied", "ConverterTests.UsesTuned",
        "CultureTests.InCulture", "ConverterTests.Formats", "ConverterTests.FormatsCounted",
    ];

    /// <summary>The tests whose hash moved between two versions of the suite.</summary>
    private static string[] Moved(string before, string after)
    {
        var a = Hashes(before, All);
        var b = Hashes(after, All);
        return All.Where(n => a[n] != b[n]).ToArray();
    }

    [Test]
    public async Task The_same_code_hashes_the_same()
    {
        await Assert.That(Moved(Suite, Suite)).IsEmpty();
    }

    [Test]
    public async Task Another_checkout_and_a_line_added_above_move_nothing()
    {
        // Caller-info arguments bake the source path and line into the code; each version here builds in its own
        // directory.
        await Assert.That(Moved(Suite, Suite.Replace("//ABOVE", "\n\n// a comment\n"))).IsEmpty();
    }

    [Test]
    public async Task A_file_scoped_type_moves_only_with_its_code()
    {
        // The compiler names a file-scoped type by a hash of its source file's full path, so each checkout names it
        // differently.
        var suite = Suite + "\nfile static class Local { public static int Four => 4; }"
            + "\npublic class LocalTests { [Fact] public void UsesLocal() => Check.Equal(Lib.Twice(2), Local.Four); }";

        string Of(string source) => Hashes(source, "LocalTests.UsesLocal").Values.Single();

        await Assert.That(Of(suite)).IsEqualTo(Of(suite));
        await Assert.That(Of(suite)).IsNotEqualTo(Of(suite.Replace("Four => 4", "Four => 5")));
    }

    /// <summary>File-scoped types of one name in files of one name are told apart: a helper that moves from one to the
    /// other uses a different field.</summary>
    [Test]
    [Arguments("Local")]
    [Arguments("Local__1_Name")]
    public async Task File_scoped_types_that_share_a_name_are_told_apart(string name)
    {
        var local = $"file static class {name} {{ public static int Value; }}\n";
        var a = $"public static class A {{ public static int Next() => ++{name}.Value; }}\n";
        var b = $"public static class B {{ public static int Next() => ++{name}.Value; }}\n";
        var suite = Suite + "\npublic class PairTests { [Fact] public void Pair() => Check.Equal(A.Next() + B.Next(), 2); }";

        string Of(string left, string right)
        {
            var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "test-code", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(dir, ".git"));
            try
            {
                // One directory for both versions' sources, so that only the move can change the hash.
                var dll = Build(
                    dir,
                    "Suite.Tests",
                    suite,
                    null,
                    ("/src/left/Helpers.cs", left),
                    ("/src/right/Helpers.cs", right));
                return TestCodeFingerprint.TryOpen(dll, null, TextWriter.Null)!.Of("PairTests.Pair");
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        await Assert.That(Of(local + a, local + b)).IsEqualTo(Of(local + a, local + b));
        await Assert.That(Of(local + a + b, local)).IsNotEqualTo(Of(local + a, local + b));
    }

    /// <summary>The same in two assemblies, each with one such type: a helper that moves between them uses a different
    /// field. In place, another checkout still matches.</summary>
    [Test]
    public async Task File_scoped_types_that_share_a_name_across_assemblies_are_told_apart()
    {
        const string local = "file static class Local { public static int Value; }\n";
        const string a = "public static class A { public static int Next() => ++Local.Value; }\n";
        const string b = "public static class B { public static int Next() => ++Local.Value; }\n";
        var suite = Suite + "\npublic class PairTests { [Fact] public void Pair() => Check.Equal(A.Next() + B.Next(), 2); }";

        string Of(string first, string second)
        {
            var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "test-code", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(dir, ".git"));
            try
            {
                string[] helpers =
                [
                    Build(dir, "First", "", null, (Path.Combine(dir, "first", "Helpers.cs"), first)),
                    Build(dir, "Second", "", null, (Path.Combine(dir, "second", "Helpers.cs"), second)),
                ];
                var dll = Build(dir, "Suite.Tests", suite, helpers);
                File.WriteAllText(Path.ChangeExtension(dll, ".deps.json"), """
                    {"targets":{".NETCoreApp,Version=v10.0":{
                      "Suite.Tests/1.0.0":{"runtime":{"Suite.Tests.dll":{}}},
                      "First/1.0.0":{"runtime":{"First.dll":{}}},
                      "Second/1.0.0":{"runtime":{"Second.dll":{}}}}},
                     "libraries":{"Suite.Tests/1.0.0":{"type":"project"},"First/1.0.0":{"type":"project"},
                      "Second/1.0.0":{"type":"project"}}}
                    """);
                return TestCodeFingerprint.TryOpen(dll, null, TextWriter.Null)!.Of("PairTests.Pair");
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        await Assert.That(Of(local + a, local + b)).IsEqualTo(Of(local + a, local + b));
        await Assert.That(Of(local + a + b, local)).IsNotEqualTo(Of(local + a, local + b));
    }

    /// <summary>So does the name of one inside an attribute's argument, on its own or as an array's element.</summary>
    [Test]
    [Arguments("typeof(Local)")]
    [Arguments("typeof(Local[])")]
    [Arguments("typeof(System.Collections.Generic.List<Local>)")]
    public async Task A_file_scoped_type_named_by_an_attribute_is_told_apart(string argument)
    {
        const string left = "file enum Local { A = 1 }\n", right = "file enum Local { A = 2 }\n";
        var data = $"[Tests.Uses({argument})] public class Data {{ public static int N() => 1; }}\n";
        var suite = Suite + """

            public class UsesAttribute(Type type) : Attribute { public Type Type => type; }
            public class PairTests { [Fact] public void Pair() { new Data(); Check.Equal(typeof(Data).GetCustomAttributes(false).Length, Data.N()); } }
            """;

        string Of(string first, string second)
        {
            var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "test-code", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(dir, ".git"));
            try
            {
                var dll = Build(dir, "Suite.Tests", suite, null, ("/src/left/Helpers.cs", first),
                    ("/src/right/Helpers.cs", second));
                return TestCodeFingerprint.TryOpen(dll, null, TextWriter.Null)!.Of("PairTests.Pair");
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        await Assert.That(Of(left + data, right)).IsEqualTo(Of(left + data, right));
        await Assert.That(Of(left, right + data)).IsNotEqualTo(Of(left + data, right));
    }

    /// <summary>An attribute that takes a file-scoped enum's value still decodes, so a source path beside it is written
    /// from the checkout's root.</summary>
    [Test]
    [Arguments("Local.A")]
    [Arguments("Named = Local.A")]
    [Arguments("Boxed = Local.A")]
    [Arguments("Several = new[] { Local.A }")]
    public async Task A_file_scoped_enum_in_an_attribute_moves_nothing_in_another_checkout(string argument)
    {
        var suite = Suite + $$"""

            file enum Local { A = 1, B = 2 }
            file class LevelAttribute(Local level = default, [System.Runtime.CompilerServices.CallerFilePath] string file = "") : Attribute
            {
                public Local Level => level; public string File => file;
                public Local Named { get; set; } public object Boxed { get; set; } public Local[] Several { get; set; }
            }
            public class LevelTests { [Fact, Level({{argument}})] public void Level() => Check.Equal(1, 1); }
            """;

        string Of(string source) => Hashes(source, "LevelTests.Level").Values.Single();

        await Assert.That(Of(suite)).IsEqualTo(Of(suite));
        await Assert.That(Of(suite)).IsNotEqualTo(
            Of(suite.Replace($"Level({argument})", $"Level({argument.Replace("Local.A", "Local.B")})")));
    }

    [Test]
    public async Task A_caller_line_number_crossing_an_opcode_boundary_moves_nothing()
    {
        // The compiler writes a line up to 127 as ldc.i4.s and one past it as ldc.i4: every caller-info call here
        // moves past 128.
        await Assert.That(Moved(Suite, Suite.Replace("//ABOVE", new string('\n', 150)))).IsEmpty();
    }

    [Test]
    public async Task Expected_data_in_a_helper_class_counts()
    {
        // A static field's or static auto-property's initializer runs in its type's static constructor.
        await Assert.That(Moved(Suite, Suite.Replace("Four = 4", "Four = 5")))
            .IsEquivalentTo(["ConverterTests.FromField"]);
        await Assert.That(Moved(Suite, Suite.Replace("{ get; } = \"abc\"", "{ get; } = \"abd\"")))
            .IsEquivalentTo(["ConverterTests.FromProperty"]);
    }

    [Test]
    public async Task Weakening_a_shared_helper_moves_every_test_that_calls_it_and_no_other()
    {
        // One private helper does every snapshot test's checking.
        var after = Suite.Replace("private static void Verify(int v) => Check.Equal(v % 2, 0);",
            "private static void Verify(int v) { }");
        await Assert.That(Moved(Suite, after)).IsEquivalentTo(["ConverterTests.Snapshot1", "ConverterTests.Snapshot2"]);
    }

    [Test]
    public async Task Editing_an_async_test_or_its_lambda_moves_only_it()
    {
        await Assert.That(Moved(Suite, Suite.Replace("Check.Equal(f(3), 6)", "Check.Equal(f(3), 7)")))
            .IsEquivalentTo(["ConverterTests.DoublesAsync"]);
        await Assert.That(Moved(Suite, Suite.Replace("x => Lib.Twice(x)", "x => Lib.Twice(x + 1)")))
            .IsEquivalentTo(["ConverterTests.DoublesAsync"]);
    }

    [Test]
    public async Task A_called_helpers_static_constructor_counts()
    {
        await Assert.That(Moved(Suite, Suite.Replace("\"TUNED\", \"1\"", "\"TUNED\", \"2\"")))
            .IsEquivalentTo(["ConverterTests.UsesTuned"]);
    }

    [Test]
    public async Task Swapping_two_lambdas_of_one_test_moves_it()
    {
        // Only the first callback runs: swapping drops the check, though the same two bodies are still there.
        await Assert.That(Moved(Suite, Suite.Replace("Lib.Both(x => Check.Equal(x, 1), x => { })",
                "Lib.Both(x => { }, x => Check.Equal(x, 1))")))
            .IsEquivalentTo(["ConverterTests.Callbacks"]);
    }

    [Test]
    public async Task Adding_a_test_above_others_moves_nothing()
    {
        var after = Suite.Replace("//ABOVE", """
            [Fact] public async Task Added() { await Task.Yield(); Func<int, int> g = y => y; Check.Equal(g(1), 1); }
            """);
        await Assert.That(Moved(Suite, after)).IsEmpty();
    }

    [Test]
    public async Task A_fake_production_code_calls_back_into_counts()
    {
        var after = Suite.Replace("new DateTime(2000, 1, 1)", "new DateTime(2001, 1, 1)");
        await Assert.That(Moved(Suite, after)).IsEquivalentTo(["ConverterTests.Clock"]);
    }

    [Test]
    public async Task An_explicitly_implemented_lifecycle_hook_counts()
    {
        await Assert.That(Moved(Suite, Suite.Replace("n = 41", "n = 42"))).IsEquivalentTo(["LifetimeTests.Started"]);
    }

    [Test]
    public async Task A_class_or_collection_fixture_the_constructor_never_takes_counts()
    {
        await Assert.That(Moved(Suite, Suite.Replace("Value = 3;", "Value = 4;")))
            .IsEquivalentTo(["FixtureTests.UsesFixture"]);
        await Assert.That(Moved(Suite, Suite.Replace("Value = 7;", "Value = 8;")))
            .IsEquivalentTo(["InCollectionTests.UsesCollection"]);
    }

    [Test]
    public async Task An_attribute_the_framework_calls_into_counts()
    {
        await Assert.That(Moved(Suite, Suite.Replace("Check.Equal(11, 11)", "Check.Equal(11, 10)")))
            .IsEquivalentTo(["MarkedTests.Marked"]);
        await Assert.That(Moved(Suite, Suite.Replace("Check.Equal(12, 12)", "Check.Equal(12, 10)")))
            .IsEquivalentTo(["TalliedTests.Tallied"]);
    }

    [Test]
    public async Task A_class_attributes_arguments_count()
    {
        await Assert.That(Moved(Suite, Suite.Replace("[Culture(\"en-US\")]", "[Culture(\"fr-FR\")]")))
            .IsEquivalentTo(["CultureTests.InCulture"]);
    }

    [Test]
    public async Task A_struct_fake_production_code_calls_back_into_counts()
    {
        // Made with initobj and boxed, or built in place by its constructor and never boxed: no newobj either way.
        await Assert.That(Moved(Suite, Suite.Replace("=> \"fmt-x\"; }", "=> \"fmt-y\"; }")))
            .IsEquivalentTo(["ConverterTests.Formats"]);
        await Assert.That(Moved(Suite, Suite.Replace("=> \"counted-\" + n;", "=> \"counted-\" + (n + 1);")))
            .IsEquivalentTo(["ConverterTests.FormatsCounted"]);
    }

    [Test]
    public async Task Data_rows_and_data_members_count()
    {
        await Assert.That(Moved(Suite, Suite.Replace("InlineData(1, 2)", "InlineData(2, 4)")))
            .IsEquivalentTo(["ConverterTests.Rows(a: 1, b: 2)"]);
        await Assert.That(Moved(Suite, Suite.Replace("new object[] { 1 }", "new object[] { 2 }")))
            .IsEquivalentTo(["ConverterTests.Members(a: 1)"]);
    }

    [Test]
    public async Task A_string_literal_of_the_same_length_counts()
    {
        await Assert.That(Moved(Suite, Suite.Replace("Check.Equal(\"abc\", \"abc\")", "Check.Equal(\"abc\", \"abd\")")))
            .IsEquivalentTo(["ConverterTests.Text"]);
    }

    [Test]
    public async Task A_call_through_a_generic_interface_reaches_the_implementation()
    {
        // An interface has no base type: following one must not read a nil handle and lose every reuse.
        await Assert.That(Moved(Suite, Suite.Replace("Check.Equal(v, v)", "Check.Equal(v, default(T))")))
            .IsEquivalentTo(["ConverterTests.Generic"]);
    }

    [Test]
    public async Task Set_up_moves_every_test_of_its_class()
    {
        await Assert.That(Moved(Suite, Suite.Replace("seed = 1;", "seed = 2;")))
            .IsEquivalentTo(["SetUpTests.A", "SetUpTests.B"]);
    }

    [Test]
    public async Task A_name_tied_to_no_test_method_takes_all_the_test_code()
    {
        var before = Hashes(Suite, "Some custom.display name", "Doubles");
        var after = Hashes(Suite.Replace("seed = 1;", "seed = 2;"), "Some custom.display name", "Doubles");
        await Assert.That(after["Some custom.display name"]).IsNotEqualTo(before["Some custom.display name"]);
        // A bare method name (TUnit's) still resolves.
        await Assert.That(after["Doubles"]).IsEqualTo(before["Doubles"]);
    }
}

/// <summary>
/// Reach found missing on real repos. Each test edits code that changes what a test checks, and
/// expects that test's hash to move; a hash that stays put lets a stale kill or survivor be reused.
/// </summary>
public class TestCodeFingerprintGapTests
{
    private const string Framework = """
        using System;
        public class FactAttribute : Attribute { }
        public class LevelAttribute : Attribute { public LevelAttribute(string level) { } }
        public interface IGreeter { string Greet(); }
        public sealed class Services
        {
            private readonly System.Collections.Generic.Dictionary<Type, Type> map = new();
            public void Add<TService, TImpl>() where TImpl : TService => map[typeof(TService)] = typeof(TImpl);
            public void Add(Type service, Type impl) => map[service] = impl;
            public T Get<T>() => (T)Activator.CreateInstance(map[typeof(T)])!;
        }
        public static class Lib { public static string Hello(IGreeter g) => g.Greet(); }
        public static class Check { public static void Equal(object a, object b) { if (!Equals(a, b)) throw new Exception(); } }
        public interface ICallback { void Run(int x); }
        public static class Calls
        {
            public static void Both(ICallback a, ICallback b) { a.Run(1); b.Run(2); }
            public static void Second(ICallback a, ICallback b, ICallback c) => b.Run(2);
        }
        public class Greeter { public virtual string Greet() => "base"; }
        public static class Dispatch { public static string Via(Greeter g) => g.Greet(); }
        public class NameAttribute : Attribute { public NameAttribute(string name) => Name = name; public string Name { get; } }
        public static class Serializer
        {
            public static string NameOf<T>() =>
                ((NameAttribute)Attribute.GetCustomAttribute(typeof(T).GetProperties()[0], typeof(NameAttribute))!).Name;
            public static string NameOfValue(object o) =>
                ((NameAttribute)Attribute.GetCustomAttribute(o.GetType().GetProperties()[0], typeof(NameAttribute))!).Name;
        }
        public static class Values { public static int Count<T>() where T : struct, Enum => Enum.GetValues<T>().Length; }
        public interface IMarker { }
        public static class Is { public static bool Marked(object o) => o is IMarker; }
        public enum Narrow : byte { Low, High }
        public class DataAttribute : Attribute { public DataAttribute(Narrow level, string member) { } }
        public class AssemblyFixtureAttribute : Attribute { public AssemblyFixtureAttribute(Type fixture) { } }
        public interface IClassFixture<T> { }
        public static class Fields { public static string Names<T>() => string.Join(",", Array.ConvertAll(typeof(T).GetFields(), f => f.Name)); }
        """;

    private const string Suite = """
        using System;
        [assembly: Level("strict")]
        namespace Tests;
        public class FakeGreeter : IGreeter { public string Greet() => "hi"; }
        public class OtherGreeter : IGreeter { public string Greet() => "yo"; }
        public class MadeGreeter : IGreeter { public string Greet() => "hey"; }
        public abstract class HostTests<TStartup> where TStartup : IGreeter, new()
        {
            protected string Run() => Lib.Hello(new TStartup());
        }
        public class StartupGreeter : IGreeter { public string Greet() => "ok"; }
        public class GenericTests
        {
            // A fake registered by its type arguments, as a DI container (services.AddSingleton<IFoo, FakeFoo>()) does.
            [Fact] public void ByTypeArguments()
            {
                var s = new Services(); s.Add<IGreeter, FakeGreeter>();
                Check.Equal(Lib.Hello(s.Get<IGreeter>()), "hi");
            }
            // The same, by typeof.
            [Fact] public void ByTypeOf()
            {
                var s = new Services(); s.Add(typeof(IGreeter), typeof(OtherGreeter));
                Check.Equal(Lib.Hello(s.Get<IGreeter>()), "yo");
            }
            // new T() in a generic helper.
            [Fact] public void ByNewT() => Check.Equal(Lib.Hello(Make<MadeGreeter>()), "hey");
            private static T Make<T>() where T : new() => new T();
        }
        // A base class constructs its type argument (WebApplicationFactory<TStartup>-style).
        public class StartupTests : HostTests<StartupGreeter>
        {
            [Fact] public void ByBaseTypeArgument() => Check.Equal(Run(), "ok");
        }
        public class Unrelated { [Fact] public void Other() => Check.Equal(1, 1); }
        public class Category<T> { public static readonly Category<T> Instance = new(); }
        public class LoggedTests
        {
            [Fact] public void Logs() => Check.Equal(Category<LoggedTests>.Instance != null, true);
            [Fact] public void Sibling() => Check.Equal(2, 2);
        }
        public class AsyncTests
        {
            [Fact] public async System.Threading.Tasks.Task Waits() { await System.Threading.Tasks.Task.Yield(); Check.Equal(5, 5); }
            [Fact] public void Loops() { foreach (var x in (System.Collections.Generic.IEnumerable<int>)new[] { 1 }) Check.Equal(x, 1); }
        }
        public class ResourceTests
        {
            [Fact] public void FromResource()
            {
                using var s = typeof(ResourceTests).Assembly.GetManifestResourceStream("Tests.expected.txt")!;
                Check.Equal(new System.IO.StreamReader(s).ReadToEnd(), "expected v1");
            }
        }
        """;

    private static readonly string[] Names =
    [
        "GenericTests.ByTypeArguments", "GenericTests.ByTypeOf", "GenericTests.ByNewT",
        "StartupTests.ByBaseTypeArgument", "Unrelated.Other", "ResourceTests.FromResource",
        "LoggedTests.Logs", "LoggedTests.Sibling", "AsyncTests.Waits", "AsyncTests.Loops",
    ];

    private static Dictionary<string, string> Hashes(string source, string? resource = null, bool mappedPath = false,
        bool outside = false, Action<string>? patch = null, Action<TestCodeFingerprint>? inspect = null,
        string[]? names = null, string? helper = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "test-code-gaps", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        // Built outside the checkout: an output path that leaves the repo.
        var outDir = outside ? dir + "-out" : dir;
        Directory.CreateDirectory(outDir);
        try
        {
            var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();
            var opts = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true,
                optimizationLevel: OptimizationLevel.Release);
            // The framework and Lib stand for the code under test: their own assembly, which the hash never reads.
            var product = Path.Combine(dir, "Product.dll");
            var emitted = CSharpCompilation.Create("Product",
                [CSharpSyntaxTree.ParseText(Framework, path: Path.Combine(dir, "Framework.cs"))], refs, opts).Emit(
                product);
            if (!emitted.Success)
            {
                throw new InvalidOperationException(string.Join("\n", emitted.Diagnostics));
            }
            refs.Add(MetadataReference.CreateFromFile(product));
            // A test-helper project the tests reference: test code too, in an assembly of its own.
            if (helper is not null)
            {
                var helperPath = Path.Combine(outDir, "Helpers.dll");
                var built = CSharpCompilation.Create("Helpers",
                    [CSharpSyntaxTree.ParseText(helper, path: Path.Combine(dir, "src", "Helpers.cs"))], refs, opts)
                    .Emit(helperPath);
                if (!built.Success)
                {
                    throw new InvalidOperationException(string.Join("\n", built.Diagnostics));
                }
                refs.Add(MetadataReference.CreateFromFile(helperPath));
            }
            var path = Path.Combine(outDir, "Suite.Tests.dll");
            var compilation = CSharpCompilation.Create("Suite.Tests",
                [
                    CSharpSyntaxTree.ParseText(
                        source,
                        path: mappedPath ? "/_/src/Suite.cs" : Path.Combine(dir, "src", "Suite.cs"))
                ],
                refs, opts);
            var resources = resource is null
                ? null
                : new[]
                {
                    new ResourceDescription("Tests.expected.txt",
                        () => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(resource)), true),
                };
            var result = compilation.Emit(path, manifestResources: resources);
            if (!result.Success)
            {
                throw new InvalidOperationException(string.Join("\n", result.Diagnostics));
            }
            if (helper is not null)
            {
                File.WriteAllText(Path.ChangeExtension(path, ".deps.json"), """
                    {"targets":{".NETCoreApp,Version=v10.0":{
                      "Suite.Tests/1.0.0":{"runtime":{"Suite.Tests.dll":{}}},
                      "Helpers/1.0.0":{"runtime":{"Helpers.dll":{}}}}},
                     "libraries":{"Suite.Tests/1.0.0":{"type":"project"},"Helpers/1.0.0":{"type":"project"}}}
                    """);
            }
            patch?.Invoke(path);
            var code = TestCodeFingerprint.TryOpen(path, ["Product.dll"], TextWriter.Null, outside ? dir : null)!;
            inspect?.Invoke(code);
            return (names ?? Names).ToDictionary(n => n, code.Of);
        }
        finally
        {
            Directory.Delete(dir, true);
            if (outside)
            {
                Directory.Delete(outDir, true);
            }
        }
    }

    private static string[] Moved(string before, string after, string? resBefore = null, string? resAfter = null,
        bool mappedPath = false)
    {
        var a = Hashes(before, resBefore, mappedPath);
        var b = Hashes(after, resAfter, mappedPath);
        return Names.Where(n => a[n] != b[n]).ToArray();
    }

    [Test]
    public async Task A_fake_registered_by_type_arguments_counts()
    {
        await Assert.That(Moved(Suite, Suite.Replace("=> \"hi\";", "=> \"hello\";")))
            .IsEquivalentTo(["GenericTests.ByTypeArguments"]);
    }

    [Test]
    public async Task A_fake_registered_by_typeof_counts()
    {
        await Assert.That(Moved(Suite, Suite.Replace("=> \"yo\";", "=> \"yoyo\";")))
            .IsEquivalentTo(["GenericTests.ByTypeOf"]);
    }

    [Test]
    public async Task A_fake_made_by_new_T_counts()
    {
        await Assert.That(Moved(Suite, Suite.Replace("=> \"hey\";", "=> \"heya\";")))
            .IsEquivalentTo(["GenericTests.ByNewT"]);
    }

    [Test]
    public async Task A_base_class_type_argument_counts()
    {
        await Assert.That(Moved(Suite, Suite.Replace("=> \"ok\";", "=> \"okay\";")))
            .IsEquivalentTo(["StartupTests.ByBaseTypeArgument"]);
    }

    [Test]
    public async Task A_test_class_as_a_type_argument_ties_no_test_to_its_siblings()
    {
        // ILogger<FooTests> or NullLogger<FooTests>.Instance names a category; it doesn't run FooTests' other tests.
        await Assert.That(Moved(Suite, Suite.Replace("Check.Equal(2, 2)", "Check.Equal(2, 3)")))
            .IsEquivalentTo(["LoggedTests.Sibling"]);
    }

    [Test]
    public async Task Editing_an_async_test_leaves_a_test_that_loops_over_an_enumerable_alone()
    {
        // foreach over IEnumerable<T> is a callvirt to MoveNext; every async test's state machine has a MoveNext.
        await Assert.That(Moved(Suite, Suite.Replace("Check.Equal(5, 5)", "Check.Equal(5, 6)")))
            .IsEquivalentTo(["AsyncTests.Waits"]);
    }

    [Test]
    public async Task A_line_added_above_moves_nothing_in_a_deterministic_build()
    {
        // ContinuousIntegrationBuild maps the checkout to /_/, so a caller-info path isn't under the checkout.
        await Assert.That(Moved(WithCaller, "\n\n" + WithCaller, mappedPath: true)).IsEmpty();
    }

    private static readonly string WithCaller = Suite.Replace(
        "public class Unrelated { [Fact] public void Other() => Check.Equal(1, 1); }",
        "public class Unrelated { [Fact] public void Other() => Here(); static void Here([System.Runtime.CompilerServices.CallerFilePath] string f = \"\", [System.Runtime.CompilerServices.CallerLineNumber] int l = 0) { } }");

    [Test]
    public async Task A_line_added_above_moves_nothing_when_the_tests_are_built_outside_the_checkout()
    {
        // The checkout is found from the test project's directory when the assembly's own path has none above it.
        await Assert.That(
                Names.Where(n => Hashes(WithCaller, outside: true)[n] != Hashes("\n\n" + WithCaller, outside: true)[n]))
            .IsEmpty();
    }

    [Test]
    public async Task An_unreadable_method_hashes_the_same_every_time()
    {
        // A method whose IL ends mid-instruction: its last byte, ret, becomes ldc.i4, whose operand runs off the end.
        var source = Suite.Replace(
            "public class Unrelated {",
            "public class Unrelated { public static void Broken() { } ");

        static void Break(string dll)
        {
            var bytes = File.ReadAllBytes(dll);
            using (var pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(bytes)))
            {
                var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
                var broken = md
                    .MethodDefinitions
                    .Select(md.GetMethodDefinition)
                    .Single(d => md.GetString(d.Name) == "Broken");
                var rva = broken.RelativeVirtualAddress;
                var section = pe
                    .PEHeaders
                    .SectionHeaders
                    .Single(h => rva >= h.VirtualAddress && rva < h.VirtualAddress + h.VirtualSize);
                var at = rva - section.VirtualAddress + section.PointerToRawData;
                var il = System.Reflection.Metadata.PEReaderExtensions.GetMethodBody(pe, rva).GetILBytes()!;
                // A tiny header is one byte; the IL follows it.
                bytes[at + 1 + il.Length - 1] = 0x20;
            }
            File.WriteAllBytes(dll, bytes);
        }

        var alls = new List<string>();
        var unreadable = 0;
        var a = Hashes(source, patch: Break, inspect: c =>
        {
            alls.Add(c.All);
            unreadable = c.Unreadable;
        });
        var b = Hashes(source, patch: Break, inspect: c => alls.Add(c.All));
        await Assert.That(unreadable).IsEqualTo(1);
        await Assert.That(alls[0]).IsEqualTo(alls[1]);
        await Assert.That(a).IsEquivalentTo(b);
    }

    private static string AllOf(string source, Action<string>? patch = null)
    {
        var all = "";
        Hashes(source, patch: patch, inspect: c => all = c.All);
        return all;
    }

    /// <summary>Renames types in a built assembly by patching its string heap, same length for same length.</summary>
    private static Action<string> Rename(params (string From, string To)[] names) => dll =>
    {
        var bytes = File.ReadAllBytes(dll);
        foreach (var (from, to) in names)
        {
            var f = System.Text.Encoding.UTF8.GetBytes(from + "\0");
            var t = System.Text.Encoding.UTF8.GetBytes(to + "\0");
            for (var i = 0; i + f.Length <= bytes.Length; i++)
            {
                if (bytes.AsSpan(i, f.Length).SequenceEqual(f))
                {
                    t.CopyTo(bytes, i);
                }
            }
        }
        File.WriteAllBytes(dll, bytes);
    };

    [Test]
    public async Task Swapping_two_closures_whose_names_blank_alike_moves_the_test()
    {
        // F# names closures by line (Cb@100, Cb@105); blanked, both read Cb@#. Swapping which call site gets the
        // checking one changes what the test checks.
        const string closures = """

            public class Cb_1 : ICallback { public void Run(int x) => Check.Equal(x, 1); }
            public class Cb_2 : ICallback { public void Run(int x) { } }
            public class ClosureTests { [Fact] public void Callbacks() => Calls.Both(new Cb_1(), new Cb_2()); }
            """;
        var swapped = closures.Replace("Run(int x) => Check.Equal(x, 1); }", "RUN").Replace("Run(int x) { } }",
            "Run(int x) => Check.Equal(x, 1); }").Replace("RUN", "Run(int x) { } }");
        string[] names = ["ClosureTests.Callbacks"];
        var fsharp = Rename(("Cb_1", "Cb@1"), ("Cb_2", "Cb@2"));
        var a = Hashes(Suite + closures, patch: fsharp, names: names);
        var b = Hashes(Suite + swapped, patch: fsharp, names: names);
        await Assert.That(b["ClosureTests.Callbacks"]).IsNotEqualTo(a["ClosureTests.Callbacks"]);
        // All, which cold and fallback verdicts are compared by, too: each method's own hash alone only permutes.
        await Assert.That(AllOf(Suite + swapped, fsharp)).IsNotEqualTo(AllOf(Suite + closures, fsharp));
    }

    [Test]
    public async Task Reordering_closures_that_repeat_a_body_moves_the_test()
    {
        // [check, no-op, check] and [check, check, no-op] reach the same set of bodies; the callee runs only the
        // second, so which one sits there decides what the test checks.
        const string closures = """

            public class Cb_1 : ICallback { public void Run(int x) => Check.Equal(x, 2); }
            public class Cb_2 : ICallback { public void Run(int x) { } }
            public class Cb_3 : ICallback { public void Run(int x) => Check.Equal(x, 2); }
            public class ThreeTests { [Fact] public void Second() => Calls.Second(new Cb_1(), new Cb_2(), new Cb_3()); }
            """;
        var reordered = closures.Replace("Cb_2 : ICallback { public void Run(int x) { } }", "Cb_2 : CHECK")
            .Replace("Cb_3 : ICallback { public void Run(int x) => Check.Equal(x, 2); }",
                "Cb_3 : ICallback { public void Run(int x) { } }")
            .Replace("Cb_2 : CHECK", "Cb_2 : ICallback { public void Run(int x) => Check.Equal(x, 2); }");
        string[] names = ["ThreeTests.Second"];
        var fsharp = Rename(("Cb_1", "Cb@1"), ("Cb_2", "Cb@2"), ("Cb_3", "Cb@3"));
        var a = Hashes(Suite + closures, patch: fsharp, names: names);
        var b = Hashes(Suite + reordered, patch: fsharp, names: names);
        await Assert.That(b["ThreeTests.Second"]).IsNotEqualTo(a["ThreeTests.Second"]);
    }

    [Test]
    public async Task A_fake_switching_from_new_virtual_to_override_moves_the_test()
    {
        // Same name, signature and body; only the flags say whether a call through the base runs it.
        const string fake = """

            public class FakeBase : Greeter { public new virtual string Greet() => "fake"; }
            public class DispatchTests { [Fact] public void ThroughBase() => Check.Equal(Dispatch.Via(new FakeBase()), "base"); }
            """;
        string[] names = ["DispatchTests.ThroughBase"];
        var a = Hashes(Suite + fake, names: names);
        var b = Hashes(Suite + fake.Replace("new virtual", "override"), names: names);
        await Assert.That(b["DispatchTests.ThroughBase"]).IsNotEqualTo(a["DispatchTests.ThroughBase"]);
    }

    [Test]
    public async Task A_fake_made_by_new_T_counts_its_static_initializer()
    {
        // Nothing in the instance reads the state the initializer sets up, but making one runs it.
        const string fake = """

            public class Configured : IGreeter
            {
                static Configured() { Environment.SetEnvironmentVariable("MODE", "a"); }
                public string Greet() => "c";
            }
            public class StaticTests
            {
                [Fact] public void Made() => Check.Equal(Lib.Hello(Make<Configured>()), "c");
                private static T Make<T>() where T : new() => new T();
            }
            """;
        string[] names = ["StaticTests.Made"];
        var a = Hashes(Suite + fake, names: names);
        var b = Hashes(Suite + fake.Replace("\"MODE\", \"a\"", "\"MODE\", \"b\""), names: names);
        await Assert.That(b["StaticTests.Made"]).IsNotEqualTo(a["StaticTests.Made"]);
    }

    [Test]
    public async Task The_neutral_resources_language_counts()
    {
        // It decides which resource a ResourceManager falls back to: not a build stamp.
        var a = Suite.Replace("[assembly: Level(\"strict\")]",
            "[assembly: Level(\"strict\")]\n[assembly: System.Resources.NeutralResourcesLanguage(\"en\")]");
        var b = a.Replace("NeutralResourcesLanguage(\"en\")", "NeutralResourcesLanguage(\"fr\")");
        await Assert.That(Hashes(b)["Unrelated.Other"]).IsNotEqualTo(Hashes(a)["Unrelated.Other"]);
    }

    [Test]
    public async Task An_enum_member_added_moves_the_test_and_all()
    {
        // Enum.GetValues<Mode>() reads the members; an enum has no method to change.
        const string modes = """

            public enum Mode { A, B }
            public class EnumTests { [Fact] public void Counts() => Check.Equal(Values.Count<Mode>(), 2); }
            """;
        string[] names = ["EnumTests.Counts"];
        var more = modes.Replace("{ A, B }", "{ A, B, C }");
        await Assert.That(Hashes(Suite + more, names: names)["EnumTests.Counts"])
            .IsNotEqualTo(Hashes(Suite + modes, names: names)["EnumTests.Counts"]);
        await Assert.That(AllOf(Suite + more)).IsNotEqualTo(AllOf(Suite + modes));
    }

    [Test]
    public async Task An_assembly_level_hook_attribute_counts_its_own_code()
    {
        // No argument names a type, but the runner calls the attribute's own hooks around every test.
        const string hook = """

            public class HookAttribute : Attribute { public void Before() => Environment.SetEnvironmentVariable("H", "1"); }
            """;
        var a = Suite.Replace("[assembly: Level(\"strict\")]", "[assembly: Level(\"strict\")]\n[assembly: Tests.Hook]")
            + hook;
        var b = a.Replace("\"H\", \"1\"", "\"H\", \"2\"");
        await Assert.That(Hashes(b)["Unrelated.Other"]).IsNotEqualTo(Hashes(a)["Unrelated.Other"]);
    }

    [Test]
    public async Task A_default_interface_method_of_a_made_fake_counts()
    {
        const string loud = """

            public interface ILoud : IGreeter { string IGreeter.Greet() => "loud"; }
            public class Loud : ILoud { }
            public class LoudTests { [Fact] public void Shouts() => Check.Equal(Lib.Hello(new Loud()), "loud"); }
            """;
        string[] names = ["LoudTests.Shouts"];
        await Assert.That(
                Hashes(Suite + loud.Replace("=> \"loud\"; }", "=> \"LOUD\"; }"), names: names)["LoudTests.Shouts"])
            .IsNotEqualTo(Hashes(Suite + loud, names: names)["LoudTests.Shouts"]);
    }

    [Test]
    public async Task A_marker_interface_on_a_made_class_counts()
    {
        // Production checks `is IMarker`; no method of the class changes.
        const string plain = """

            public class Plain { }
            public class MarkerTests { [Fact] public void Unmarked() => Check.Equal(Is.Marked(new Plain()), false); }
            """;
        string[] names = ["MarkerTests.Unmarked"];
        await Assert.That(Hashes(
            Suite + plain.Replace("class Plain { }", "class Plain : IMarker { }"),
            names: names)["MarkerTests.Unmarked"]).IsNotEqualTo(
            Hashes(Suite + plain, names: names)["MarkerTests.Unmarked"]);
    }

    [Test]
    public async Task A_property_attribute_on_a_struct_dto_moves_the_test()
    {
        // A struct with no constructor of its own has no .ctor to carry its attributes.
        const string dto = """

            public struct SDto { [Name("a")] public int X { get; set; } }
            public class SDtoTests { [Fact] public void Serializes() => Check.Equal(Serializer.NameOf<SDto>(), "a"); }
            """;
        string[] names = ["SDtoTests.Serializes"];
        await Assert.That(
                Hashes(Suite + dto.Replace("[Name(\"a\")]", "[Name(\"b\")]"), names: names)["SDtoTests.Serializes"])
            .IsNotEqualTo(Hashes(Suite + dto, names: names)["SDtoTests.Serializes"]);
    }

    [Test]
    public async Task A_property_attribute_on_test_data_moves_the_test_and_all()
    {
        // A serializer reads [JsonPropertyName]-style attributes off a test DTO: no method changes.
        const string dto = """

            public class Dto { [Name("a")] public int X { get; set; } }
            public class DtoTests { [Fact] public void Serializes() => Check.Equal(Serializer.NameOf<Dto>(), "a"); }
            """;
        string[] names = ["DtoTests.Serializes"];
        var renamed = dto.Replace("[Name(\"a\")]", "[Name(\"b\")]");
        var a = Hashes(Suite + dto, names: names);
        var b = Hashes(Suite + renamed, names: names);
        await Assert.That(b["DtoTests.Serializes"]).IsNotEqualTo(a["DtoTests.Serializes"]);
        await Assert.That(AllOf(Suite + renamed)).IsNotEqualTo(AllOf(Suite + dto));
    }

    [Test]
    public async Task Switching_a_class_fixture_between_existing_types_moves_all_the_test_code()
    {
        const string fixture = """

            public class SeedA { public static int V; public SeedA() { V = 1; } }
            public class SeedB { public static int V; public SeedB() { V = 2; } }
            public class FixtureUser : IClassFixture<SeedA> { [Fact] public void Uses() { } }
            """;
        await Assert.That(AllOf(Suite + fixture.Replace("IClassFixture<SeedA>", "IClassFixture<SeedB>")))
            .IsNotEqualTo(AllOf(Suite + fixture));
    }

    [Test]
    public async Task An_inherited_test_with_a_bare_name_counts_its_deriving_class()
    {
        // TUnit and NUnit name a test by its method only; the class that runs it derives from the method's own.
        const string inherited = """

            public abstract class BaseCase { protected int Value; [Fact] public void Inherited() => Check.Equal(Value, 1); }
            public class DerivedCase : BaseCase { public DerivedCase() { Value = 1; } }
            """;
        string[] names = ["Inherited"];
        var a = Hashes(Suite + inherited, names: names);
        var b = Hashes(Suite + inherited.Replace("Value = 1;", "Value = 2;"), names: names);
        await Assert.That(b["Inherited"]).IsNotEqualTo(a["Inherited"]);
    }

    [Test]
    public async Task A_data_source_named_beside_a_byte_enum_argument_counts()
    {
        // A one-byte enum read as four bytes misreads the member name that follows it.
        const string data = """

            public class DataTests
            {
                public static object[] Cases => new object[] { 1 };
                [Fact, Data(Narrow.High, nameof(Cases))] public void FromData() { }
            }
            """;
        string[] names = ["DataTests.FromData"];
        var a = Hashes(Suite + data, names: names);
        var b = Hashes(Suite + data.Replace("new object[] { 1 }", "new object[] { 2 }"), names: names);
        await Assert.That(b["DataTests.FromData"]).IsNotEqualTo(a["DataTests.FromData"]);
    }

    [Test]
    public async Task TUnit_registration_positions_and_its_generator_version_move_nothing()
    {
        // TUnit's generated registration holds each test's line, columns and end line, and stamps its own version:
        // a blank line or a TUnit bump must not move All and re-run every mutant any test can reach.
        const string registration = """

            [System.CodeDom.Compiler.GeneratedCode("TUnit", "1.66.27.0")]
            public static class Registration
            {
                public static object Entry = Make("Inherited", "BackoffTests.cs", 8, 13, 6);
                static object Make(string name, string file, int line, int endLine, int column) => name;
            }
            """;
        var before = AllOf(Suite + registration);
        await Assert.That(AllOf(Suite + registration.Replace("8, 13, 6", "9, 14, 6").Replace("1.66.27.0", "1.67.0.0")))
            .IsEqualTo(before);
        // A name it registers still counts, and another generator's numbers do.
        await Assert.That(AllOf(Suite + registration.Replace("\"Inherited\"", "\"Inherited2\""))).IsNotEqualTo(before);
        var other = registration.Replace("\"TUnit\"", "\"Other\"");
        await Assert.That(AllOf(Suite + other.Replace("8, 13, 6", "9, 14, 6"))).IsNotEqualTo(AllOf(Suite + other));
    }

    [Test]
    public async Task Switching_an_assembly_fixture_between_existing_types_moves_all_the_test_code()
    {
        const string fixtures = """

            public class FixA { public FixA() { Environment.SetEnvironmentVariable("FIX", "A"); } }
            public class FixB { public FixB() { Environment.SetEnvironmentVariable("FIX", "B"); } }
            """;
        var a = Suite.Replace(
            "[assembly: Level(\"strict\")]",
            "[assembly: Level(\"strict\")]\n[assembly: AssemblyFixture(typeof(Tests.FixA))]") + fixtures;
        await Assert.That(AllOf(a.Replace("typeof(Tests.FixA)", "typeof(Tests.FixB)"))).IsNotEqualTo(AllOf(a));
    }

    [Test]
    public async Task An_assembly_attributes_arguments_count()
    {
        // [assembly: SetCulture("fr-FR")] (NUnit) or [assembly: CollectionBehavior(...)] (xUnit) changes what every
        // test sees without changing any method.
        await Assert.That(Moved(Suite, Suite.Replace("Level(\"strict\")", "Level(\"lax\")")))
            .IsEquivalentTo(Names);
    }

    [Test]
    public async Task An_embedded_resource_counts()
    {
        // Expected output compiled into the test assembly (<EmbeddedResource>), read by GetManifestResourceStream.
        await Assert.That(Moved(Suite, Suite, "expected v1", "expected v2")).Contains("ResourceTests.FromResource");
    }

    [Test]
    public async Task Renaming_a_field_of_test_data_moves_the_test()
    {
        // A serializer that includes fields reads their names; no method changes.
        const string dto = """

            public class FDto { public int A; }
            public class FDtoTests { [Fact] public void Reads() => Check.Equal(Fields.Names<FDto>(), "A"); }
            """;
        string[] names = ["FDtoTests.Reads"];
        await Assert.That(Hashes(Suite + dto.Replace("int A;", "int B;"), names: names)["FDtoTests.Reads"])
            .IsNotEqualTo(Hashes(Suite + dto, names: names)["FDtoTests.Reads"]);
    }

    [Test]
    public async Task A_marker_interface_on_a_test_class_that_passes_itself_counts()
    {
        // The test hands `this` to production, which checks `is IMarker`; no method changes.
        const string self = """

            public class SelfTests { [Fact] public void Unmarked() => Check.Equal(Is.Marked(this), false); }
            """;
        string[] names = ["SelfTests.Unmarked"];
        await Assert.That(Hashes(Suite + self.Replace("class SelfTests {", "class SelfTests : IMarker {"),
            names: names)["SelfTests.Unmarked"]).IsNotEqualTo(Hashes(Suite + self, names: names)["SelfTests.Unmarked"]);
    }

    [Test]
    public async Task A_property_attribute_on_a_class_fixture_moves_its_tests()
    {
        // The framework builds the fixture; the test hands it on, and production reads its attributes.
        const string fixture = """

            public class Fx { [Name("a")] public int X { get; set; } }
            public class FxTests : IClassFixture<Fx>
            {
                private readonly object fixture;
                public FxTests(Fx f) => fixture = f;
                [Fact] public void Reads() => Check.Equal(Serializer.NameOfValue(fixture), "a");
            }
            """;
        string[] names = ["FxTests.Reads"];
        await Assert.That(
                Hashes(Suite + fixture.Replace("[Name(\"a\")]", "[Name(\"b\")]"), names: names)["FxTests.Reads"])
            .IsNotEqualTo(Hashes(Suite + fixture, names: names)["FxTests.Reads"]);
    }

    [Test]
    public async Task A_local_attributes_code_on_test_data_counts()
    {
        // The attribute takes no arguments; its constructor decides the name reflection reads.
        const string dto = """

            public class LocalNameAttribute : NameAttribute { public LocalNameAttribute() : base("a") { } }
            public class LDto { [LocalName] public int X { get; set; } }
            public class LDtoTests { [Fact] public void Reads() => Check.Equal(Serializer.NameOf<LDto>(), "a"); }
            """;
        string[] names = ["LDtoTests.Reads"];
        await Assert.That(Hashes(Suite + dto.Replace("base(\"a\")", "base(\"b\")"), names: names)["LDtoTests.Reads"])
            .IsNotEqualTo(Hashes(Suite + dto, names: names)["LDtoTests.Reads"]);
    }

    [Test]
    public async Task A_test_class_as_its_own_fake_counts_its_callback()
    {
        // The test passes `this`; production calls back into it, and nothing in the test calls Run.
        const string self = """

            public class SelfCallbackTests : ICallback
            {
                public void Run(int x) => Check.Equal(x, 1);
                [Fact] public void CallsBack() => Calls.Both(this, this);
            }
            """;
        string[] names = ["SelfCallbackTests.CallsBack"];
        await Assert.That(
                Hashes(
                    Suite + self.Replace("=> Check.Equal(x, 1);", "{ }"),
                    names: names)["SelfCallbackTests.CallsBack"])
            .IsNotEqualTo(Hashes(Suite + self, names: names)["SelfCallbackTests.CallsBack"]);
    }

    [Test]
    public async Task Swapping_two_closures_in_a_cycle_moves_the_test_and_all()
    {
        // The two call each other, so they hash as one cycle; their names blank alike, so a swap leaves the cycle's
        // bodies the same. Which body the test enters first decides whether it checks anything.
        const string cycle = """

            public class Cb_1 { public void Run(int x) { if (x > 0) new Cb_2().Run(x - 1); else Check.Equal(x, 0); } }
            public class Cb_2 { public void Run(int x) { if (x > 0) new Cb_1().Run(x - 1); } }
            public class CycleTests { [Fact] public void Enters() => new Cb_1().Run(1); }
            """;
        var swapped = cycle
            .Replace("new Cb_2().Run(x - 1); else Check.Equal(x, 0); } }", "ONE")
            .Replace("new Cb_1().Run(x - 1); } }", "new Cb_1().Run(x - 1); else Check.Equal(x, 0); } }")
            .Replace("ONE", "new Cb_2().Run(x - 1); } }");
        string[] names = ["CycleTests.Enters"];
        var fsharp = Rename(("Cb_1", "Cb@1"), ("Cb_2", "Cb@2"));
        await Assert.That(Hashes(Suite + swapped, patch: fsharp, names: names)["CycleTests.Enters"])
            .IsNotEqualTo(Hashes(Suite + cycle, patch: fsharp, names: names)["CycleTests.Enters"]);
        await Assert.That(AllOf(Suite + swapped, fsharp)).IsNotEqualTo(AllOf(Suite + cycle, fsharp));
    }

    [Test]
    public async Task An_inherited_test_counts_the_deriving_assemblys_attributes()
    {
        // The test method lives in a helper project; it runs in this assembly, under this assembly's settings.
        const string helper = """
            namespace Helpers;
            public abstract class SharedTests { [Fact] public void Inherited() => Check.Equal(1, 1); }
            """;
        const string derived = """

            public class DerivedTests : Helpers.SharedTests { }
            """;
        string[] names = ["DerivedTests.Inherited"];
        var a = Hashes(Suite + derived, names: names, helper: helper);
        var b = Hashes(Suite.Replace("Level(\"strict\")", "Level(\"lax\")") + derived, names: names, helper: helper);
        await Assert.That(b["DerivedTests.Inherited"]).IsNotEqualTo(a["DerivedTests.Inherited"]);
    }

    [Test]
    public async Task An_assembly_level_hook_from_a_helper_project_counts_its_own_code()
    {
        // Its constructor is a reference into the helper assembly, not a definition in the test assembly.
        const string helper = """
            namespace Helpers;
            public class HookAttribute : System.Attribute { public void Before() => System.Environment.SetEnvironmentVariable("H", "1"); }
            """;
        var suite = Suite.Replace(
            "[assembly: Level(\"strict\")]",
            "[assembly: Level(\"strict\")]\n[assembly: Helpers.Hook]");
        var a = Hashes(suite, helper: helper);
        var b = Hashes(suite, helper: helper.Replace("\"H\", \"1\"", "\"H\", \"2\""));
        await Assert.That(b["Unrelated.Other"]).IsNotEqualTo(a["Unrelated.Other"]);
    }
}
