using Mutato;
using Mutato.Cli.Records;
using Mutato.Cli.Scope;

namespace Cli.Tests;

/// <summary>
/// The zero-match guard and line ranges on <c>--files</c> (ADR 0005): every selector names something in the code or
/// stops the run, and a range takes the mutants whose span overlaps it.
/// </summary>
public class ScopeSelectorTests
{
    private static readonly SelectorGuard.Origin Flags = new(false, false);

    private static SelectorGuard.Declared Target(string name, string[] files, string[]? types = null,
        string[]? members = null) =>
        new(name, new DeclaredCode(files, types, types is null ? null : members ?? []));

    private static readonly SelectorGuard.Declared ByteSizeLib = Target("ByteSizeLib",
        ["/repo/src/ByteSizeLib/ByteSize.cs", "/repo/src/ByteSizeLib/BinaryByteSize.cs"],
        ["ByteSizeLib.ByteSize", "ByteSizeLib.ByteSize.Units", "ByteSizeLib.ByteSizeTypeConverter",
            "ByteSizeLib.EnumerableExtensions<T>"],
        ["M:ByteSizeLib.ByteSize.Clamp(System.Double,System.Double,System.Double)",
            "M:ByteSizeLib.ByteSize.Parse(System.String)",
            "M:ByteSizeLib.ByteSize.Parse(System.String,System.IFormatProvider)",
            "M:ByteSizeLib.ByteSize.#ctor(System.Double)", "P:ByteSizeLib.ByteSize.Bytes",
            "M:ByteSizeLib.ByteSize.ToString(System.String,System.IFormatProvider,System.Boolean)"]);

    [Test]
    [Arguments("src/Foo.cs:400-420", "src/Foo.cs", 400, 420)]
    [Arguments("Foo.cs:57", "Foo.cs", 57, 57)]
    [Arguments("**/Retry/*.cs", "**/Retry/*.cs", 1, int.MaxValue)]
    [Arguments(@"C:\src\Foo.cs:3-4", @"C:\src\Foo.cs", 3, 4)]
    [Arguments("weird:name.cs", "weird:name.cs", 1, int.MaxValue)]
    public async Task Only_a_trailing_line_or_line_range_is_a_range(string entry, string glob, int from, int to)
    {
        var s = FileSelector.Parse(entry);

        await Assert.That(s.Glob).IsEqualTo(glob);
        await Assert.That(s.From).IsEqualTo(from);
        await Assert.That(s.To).IsEqualTo(to);
        await Assert.That(s.Entry).IsEqualTo(entry);
    }

    [Test]
    public async Task A_range_takes_the_mutants_whose_span_overlaps_it()
    {
        var selectors = FileSelector.Split("src/Foo.cs:10-20,Bar.cs");

        await Assert.That(FileSelector.InScope(selectors, "/repo/src/Foo.cs", 20, 20)).IsTrue();
        await Assert.That(FileSelector.InScope(selectors, "/repo/src/Foo.cs", 5, 10)).IsTrue();
        await Assert.That(FileSelector.InScope(selectors, "/repo/src/Foo.cs", 8, 30)).IsTrue();
        await Assert.That(FileSelector.InScope(selectors, "/repo/src/Foo.cs", 21, 22)).IsFalse();
        await Assert.That(FileSelector.InScope(selectors, "/repo/src/Foo.cs", 1, 9)).IsFalse();
        // An entry without a range takes every line of its files.
        await Assert.That(FileSelector.InScope(selectors, "/repo/src/Bar.cs", 900, 900)).IsTrue();
        await Assert.That(FileSelector.InScope(selectors, "/repo/src/Baz.cs", 15, 15)).IsFalse();
        await Assert.That(FileSelector.InScope([], "/repo/src/Baz.cs", 15, 15)).IsTrue();
    }

    [Test]
    public async Task The_front_ends_get_the_globs_without_their_ranges()
    {
        // Moving a range doesn't change what is compiled, so it mustn't bust the instrument cache.
        await Assert.That(FileSelector.Globs("src/Foo.cs:10-20,src/Foo.cs:40,Bar.cs")).IsEqualTo("src/Foo.cs,Bar.cs");
        await Assert.That(FileSelector.Globs(null)).IsNull();
    }

    [Test]
    [Arguments("Foo.cs:0", "lines count from 1")]
    [Arguments("Foo.cs:0-2147483647", "lines count from 1")]
    [Arguments("Foo.cs:20-10", "ends before it starts")]
    [Arguments("Foo.cs:2147483648-2147483647", "too large")]
    public async Task A_range_that_names_no_line_is_refused(string entry, string problem)
    {
        await Assert.That(FileSelector.Parse(entry).Problem()).Contains(problem);
        await Assert.That(FileSelector.Parse("Foo.cs:10-20").Problem()).IsNull();
    }

    [Test]
    public async Task Each_filter_entry_must_name_a_type_or_namespace_on_its_own()
    {
        var misses = SelectorGuard.Misses("ByteSizeLib.ByteSize,ByteSizeLib.BiteSize", null, [ByteSizeLib], Flags);

        // The entry that matches doesn't hide the one that doesn't.
        await Assert.That(misses).Count().IsEqualTo(1);
        await Assert.That(misses[0]).IsEqualTo(
            "--filter entry 'ByteSizeLib.BiteSize' names no type, namespace or member in ByteSizeLib. "
            + "Did you mean ByteSizeLib.ByteSize?");
    }

    [Test]
    public async Task A_comma_inside_brackets_is_not_an_entry_separator()
    {
        await Assert.That(TypeFilter.Split("Ns.Map<TKey, TValue>, Ns.U ,,Ns.W"))
            .IsEquivalentTo(new[] { "Ns.Map<TKey, TValue>", "Ns.U", "Ns.W" });
        await Assert.That(SelectorGuard.Misses("ByteSizeLib.EnumerableExtensions<T, U>", null, [ByteSizeLib], Flags))
            .IsEmpty();
    }

    [Test]
    public async Task Namespaces_types_nested_types_and_generic_types_all_count_as_named()
    {
        await Assert.That(SelectorGuard.Misses(
                "ByteSizeLib,ByteSizeLib.ByteSize.Units,ByteSizeLib.EnumerableExtensions", null, [ByteSizeLib], Flags))
            .IsEmpty();
    }

    [Test]
    public async Task A_member_counts_as_named_and_a_misspelt_one_suggests_its_neighbour()
    {
        await Assert.That(SelectorGuard.Misses("ByteSizeLib.ByteSize.Clamp,ByteSizeLib.ByteSize.ctor", null,
            [ByteSizeLib], Flags)).IsEmpty();
        var misses = SelectorGuard.Misses("ByteSizeLib.ByteSize.Clmap", null, [ByteSizeLib], Flags);

        await Assert.That(misses.Single()).EndsWith("Did you mean ByteSizeLib.ByteSize.Clamp?");
    }

    [Test]
    public async Task A_comma_inside_a_member_selector_is_not_an_entry_separator()
    {
        await Assert.That(
                TypeFilter.Split("Ns.T.Parse(string, int), Ns.U ,Ns.V.Get(Dictionary<string, int>),,Ns.T.<,Ns.W"))
            .IsEquivalentTo(new[]
            {
                "Ns.T.Parse(string, int)",
                "Ns.U",
                "Ns.V.Get(Dictionary<string, int>)",
                "Ns.T.<",
                "Ns.W",
            });
    }

    [Test]
    public async Task An_operator_s_angle_bracket_opens_nothing()
    {
        await Assert.That(TypeFilter.Split("Ns.T.operator<, Ns.U,Ns.T.operator<=(Ns.T, Ns.T),Ns.T.operator<<,Ns.V"))
            .IsEquivalentTo(new[]
            {
                "Ns.T.operator<",
                "Ns.U",
                "Ns.T.operator<=(Ns.T, Ns.T)",
                "Ns.T.operator<<",
                "Ns.V"
            });
    }

    [Test]
    public async Task A_type_written_in_another_case_suggests_its_name()
    {
        await Assert.That(SelectorGuard.Misses("bytesize", null, [ByteSizeLib], Flags).Single())
            .EndsWith("Did you mean ByteSizeLib.ByteSize?");
        await Assert.That(
                SelectorGuard.Misses("bytesizelib.bytesize.Nothing.Near", null, [ByteSizeLib], Flags).Single())
            .EndsWith("Did you mean ByteSizeLib.ByteSize?");
    }

    [Test]
    public async Task An_overload_that_does_not_exist_suggests_the_ones_that_do()
    {
        var misses = SelectorGuard.Misses("ByteSizeLib.ByteSize.Parse(int)", null, [ByteSizeLib], Flags);

        await Assert.That(misses.Single()).EndsWith("Did you mean M:ByteSizeLib.ByteSize.Parse(System.String) or "
            + "M:ByteSizeLib.ByteSize.Parse(System.String,System.IFormatProvider)?");
    }

    [Test]
    public async Task A_member_of_no_declared_type_points_at_the_type()
    {
        var misses = SelectorGuard.Misses("ByteSizeLib.ByteSize.Nothing.Near", null, [ByteSizeLib], Flags);

        await Assert.That(misses.Single()).EndsWith("Did you mean ByteSizeLib.ByteSize?");
    }

    [Test]
    // Every overload, by name, case ignored.
    [Arguments("ByteSizeLib.ByteSize.Parse", "M:ByteSizeLib.ByteSize.Parse(System.String)", true)]
    [Arguments("bytesizelib.bytesize.parse", "M:ByteSizeLib.ByteSize.Parse(System.String,System.IFormatProvider)", true)]
    [Arguments("ByteSizeLib.ByteSize.Parse", "M:ByteSizeLib.ByteSize.ParseExact(System.String)", false)]
    [Arguments("ByteSizeLib.ByteSize", "M:ByteSizeLib.ByteSize.Parse(System.String)", false)]
    [Arguments("ByteSizeLib.Parse", "M:ByteSizeLib.ByteSize.Parse(System.String)", false)]
    // One overload, by the short form: keywords, simple or full names, parameter names and modifiers dropped.
    [Arguments("ByteSizeLib.ByteSize.Parse(string)", "M:ByteSizeLib.ByteSize.Parse(System.String)", true)]
    [Arguments("ByteSizeLib.ByteSize.Parse(String)", "M:ByteSizeLib.ByteSize.Parse(System.String,System.IFormatProvider)", false)]
    [Arguments("ByteSizeLib.ByteSize.Parse(string s, IFormatProvider? p)", "M:ByteSizeLib.ByteSize.Parse(System.String,System.IFormatProvider)", true)]
    [Arguments("Ns.T.Try(string, out int)", "M:Ns.T.Try(System.String,System.Int32@)", true)]
    [Arguments("Ns.T.Try(string, int)", "M:Ns.T.Try(System.String,System.Int32@)", false)]
    [Arguments("Ns.T.Get(int?)", "M:Ns.T.Get(System.Nullable{System.Int32})", true)]
    [Arguments("Ns.T.Sum(List<int>, int[,])", "M:Ns.T.Sum(System.Collections.Generic.List{System.Int32},System.Int32[0:,0:])", true)]
    [Arguments("Ns.T.Sum(List<long>)", "M:Ns.T.Sum(System.Collections.Generic.List{System.Int32})", false)]
    [Arguments("Ns.T.Run()", "M:Ns.T.Run", true)]
    [Arguments("Ns.T.Run()", "M:Ns.T.Run(System.Int32)", false)]
    [Arguments("Ns.T.Pair((int, string))", "M:Ns.T.Pair(System.ValueTuple{System.Int32,System.String})", true)]
    // Generic methods and types: arity by <T> or `N, type parameters stand for any type.
    [Arguments("Ns.T.Sort<T>", "M:Ns.T.Sort``1(``0[])", true)]
    [Arguments("Ns.T.Sort`1(T[])", "M:Ns.T.Sort``1(``0[])", true)]
    [Arguments("Ns.T.Sort<T>", "M:Ns.T.Sort(System.Int32[])", false)]
    [Arguments("Ns.Box<T>.Get", "M:Ns.Box`1.Get(`0)", true)]
    [Arguments("Ns.Box.Get(T)", "M:Ns.Box`1.Get(`0)", true)]
    // Constructors, properties by accessor, indexers, operators, explicit implementations, nested types.
    [Arguments("Ns.T..ctor", "M:Ns.T.#ctor(System.Int64)", true)]
    [Arguments("Ns.T.ctor", "M:Ns.T.#ctor", true)]
    [Arguments("Ns.T.cctor", "M:Ns.T.#cctor", true)]
    [Arguments("Ns.T.ctor", "M:Ns.T.#cctor", false)]
    [Arguments("Ns.T.get_Bytes", "P:Ns.T.Bytes", true)]
    [Arguments("Ns.T.Bytes", "P:Ns.T.Bytes", true)]
    [Arguments("Ns.T.this[]", "P:Ns.T.Item(System.Int32)", true)]
    [Arguments("Ns.T.this[int]", "P:Ns.T.Item(System.Int32)", true)]
    [Arguments("Ns.T.Item", "P:Ns.T.Item(System.Int32)", true)]
    [Arguments("Ns.T.op_Addition", "M:Ns.T.op_Addition(Ns.T,Ns.T)", true)]
    [Arguments("Ns.T.operator +", "M:Ns.T.op_Addition(Ns.T,Ns.T)", true)]
    [Arguments("Ns.T.+", "M:Ns.T.op_Addition(Ns.T,Ns.T)", true)]
    [Arguments("Ns.T.<", "M:Ns.T.op_LessThan(Ns.T,Ns.T)", true)]
    [Arguments("Ns.T.==", "M:Ns.T.op_Addition(Ns.T,Ns.T)", false)]
    [Arguments("Ns.T.System.IConvertible.ToBoolean", "M:Ns.T.System#IConvertible#ToBoolean(System.IFormatProvider)", true)]
    [Arguments("Ns.T.IConvertible.ToBoolean", "M:Ns.T.System#IConvertible#ToBoolean(System.IFormatProvider)", true)]
    [Arguments("Ns.T.ToBoolean", "M:Ns.T.System#IConvertible#ToBoolean(System.IFormatProvider)", false)]
    [Arguments("Ns.T.IEnumerable`1.GetEnumerator", "M:Ns.T.System#Collections#Generic#IEnumerable{System#Int32}#GetEnumerator", true)]
    [Arguments("Ns.Outer.Inner.Run", "M:Ns.Outer.Inner.Run", true)]
    [Arguments("Ns.Outer+Inner.Run", "M:Ns.Outer.Inner.Run", true)]
    [Arguments("Ns.Outer.Run", "M:Ns.Outer.Inner.Run", false)]
    // A signature, compared part by part; dotnet-inspect's spelling of the parameters too.
    [Arguments("M:ByteSizeLib.ByteSize.Parse(System.String)", "M:ByteSizeLib.ByteSize.Parse(System.String)", true)]
    [Arguments("M:ByteSizeLib.ByteSize.Parse(string)", "M:ByteSizeLib.ByteSize.Parse(System.String)", true)]
    [Arguments("M:ByteSizeLib.ByteSize.Parse", "M:ByteSizeLib.ByteSize.Parse(System.String)", false)]
    [Arguments("M:ByteSizeLib.ByteSize.get_Bytes", "P:ByteSizeLib.ByteSize.Bytes", true)]
    [Arguments("P:ByteSizeLib.ByteSize.Parse(System.String)", "M:ByteSizeLib.ByteSize.Parse(System.String)", false)]
    [Arguments("M:Ns.T.Sort``1(``0[])", "M:Ns.T.Sort``1(``0[])", true)]
    [Arguments("m:Ns.T.Run", "M:Ns.T.Run", true)]
    [Arguments("M:Ns.T.set_Bytes(System.Int64)", "P:Ns.T.Bytes", true)]
    // A signature names one member: its arities, return type and interface's type arguments are its own.
    [Arguments("M:Ns.T.Run", "M:Ns.T.Run``1", false)]
    [Arguments("M:Ns.T.F(System.Int32)", "M:Ns.T.F``1(System.Int32)", false)]
    [Arguments("M:Ns.Box`1.Get", "M:Ns.Box`2.Get", false)]
    [Arguments("M:Ns.T.op_Implicit(Ns.T)~System.Int32", "M:Ns.T.op_Implicit(Ns.T)~System.Int32", true)]
    [Arguments("M:Ns.T.op_Implicit(Ns.T)~System.Int32", "M:Ns.T.op_Implicit(Ns.T)~System.Int64", false)]
    [Arguments("M:Ns.C.Ns#IFoo{System#Int32}#Run", "M:Ns.C.Ns#IFoo{System#Int32}#Run", true)]
    [Arguments("M:Ns.C.Ns#IFoo{System#Int32}#Run", "M:Ns.C.Ns#IFoo{System#String}#Run", false)]
    [Arguments("M:Ns.T.F``1(``0)", "M:Ns.T.F``1(``0[])", false)]
    [Arguments("M:Ns.T.F(A.Token)", "M:Ns.T.F(B.Token)", false)]
    [Arguments("M:Ns.T.F(A.Token)", "M:Ns.T.F(Ns.A.Token)", false)]
    [Arguments("M:Ns.T.Ns#IFoo#get_Bytes", "P:Ns.T.Ns#IFoo#Bytes", true)]
    [Arguments("Ns.T.F(string sep = \",\", char c = ',')", "M:Ns.T.F(System.String,System.Char)", true)]
    // A parameter type: a type parameter's marks, a nullable value type, a qualified name, an outer type's arguments.
    [Arguments("Ns.Box<T,U>.Get", "M:Ns.Box`1.Get", false)]
    [Arguments("Ns.T.F(T[])", "M:Ns.T.F``1(``0)", false)]
    [Arguments("Ns.T.F(T[])", "M:Ns.T.F``1(``0[])", true)]
    [Arguments("Ns.T.Get(int?)", "M:Ns.T.Get(System.Int32)", false)]
    [Arguments("Ns.T.Get(string?)", "M:Ns.T.Get(System.String)", true)]
    [Arguments("Ns.T.F(Token)", "M:Ns.T.F(B.Token)", true)]
    [Arguments("Ns.T.F(A.Token)", "M:Ns.T.F(Ns.A.Token)", true)]
    [Arguments("Ns.T.F(A.Token)", "M:Ns.T.F(Ns.B.Token)", false)]
    [Arguments("Ns.T.F(Outer<int>.Inner)", "M:Ns.T.F(Ns.Outer{System.Int32}.Inner)", true)]
    [Arguments("Ns.T.F(Outer<int>.Inner)", "M:Ns.T.F(Ns.Outer{System.String}.Inner)", false)]
    // A concrete type is no type parameter, and type parameters compare by their place.
    [Arguments("M:Ns.Box`1.Add(System.Int32)", "M:Ns.Box`1.Add(`0)", false)]
    [Arguments("Ns.Box.Add(int)", "M:Ns.Box`1.Add(`0)", false)]
    [Arguments("M:Ns.Box`1.F``1(`0)", "M:Ns.Box`1.F``1(``0)", false)]
    [Arguments("Ns.T.Run(Task)", "M:Ns.T.Run(System.Threading.Tasks.Task{System.Int32})", false)]
    [Arguments("Ns.T.Run(Task)", "M:Ns.T.Run(System.Threading.Tasks.Task)", true)]
    // int?[] holds Nullable<int>; int[]? is an array that may be null; C# writes arrays of arrays outside in.
    [Arguments("Ns.T.Get(int[]?)", "M:Ns.T.Get(System.Nullable{System.Int32}[])", false)]
    [Arguments("Ns.T.Get(int[]?)", "M:Ns.T.Get(System.Int32[])", true)]
    [Arguments("Ns.T.Get(int?[])", "M:Ns.T.Get(System.Int32[])", false)]
    [Arguments("Ns.T.Get(int?[])", "M:Ns.T.Get(System.Nullable{System.Int32}[])", true)]
    [Arguments("Ns.T.F(int[][,])", "M:Ns.T.F(System.Int32[0:,0:][])", true)]
    [Arguments("Ns.T.F(int[][,])", "M:Ns.T.F(System.Int32[][0:,0:])", false)]
    [Arguments("M:Ns.T.F(System.Int32[0:,0:][])", "M:Ns.T.F(System.Int32[0:,0:][])", true)]
    // Spellings a reader may use.
    [Arguments("Ns.T.Convert<Dictionary<string, int>>", "M:Ns.T.Convert``1(``0)", true)]
    [Arguments("Ns.T.operator + (Ns.T, Ns.T)", "M:Ns.T.op_Addition(Ns.T,Ns.T)", true)]
    [Arguments("Ns.T.Use(Ns.Outer+Inner)", "M:Ns.T.Use(Ns.Outer.Inner)", true)]
    [Arguments("Ns.T.F(Outer<int>+Inner)", "M:Ns.T.F(Ns.Outer{System.Int32}.Inner)", true)]
    [Arguments("Ns.T.Try(string, OUT int)", "M:Ns.T.Try(System.String,System.Int32@)", true)]
    [Arguments("Ns.T.Dyn(dynamic)", "M:Ns.T.Dyn(System.Object)", true)]
    [Arguments("Ns.T.Sort`9999999999999999", "M:Ns.T.Sort``1(``0[])", false)]
    // this[] is any indexer, by whatever name, and no other member.
    [Arguments("Ns.T.this[]", "P:Ns.T.Item", false)]
    [Arguments("Ns.T.this[int]", "M:Ns.T.Item(System.Int32)", false)]
    [Arguments("Ns.T.this[]", "P:Ns.T.Chars(System.Int32)", true)]
    // F# owners are by name: parameters are never compared.
    [Arguments("Ns.Module.parse", "Ns.Module.parse", true)]
    [Arguments("Ns.Module.parse(string)", "Ns.Module.parse", true)]
    [Arguments("Ns.Module.par", "Ns.Module.parse", false)]
    public async Task A_member_entry_names_its_owners(string entry, string owner, bool named)
    {
        await Assert.That(MemberSelector.Matches(entry, owner)).IsEqualTo(named);
    }

    [Test]
    public async Task A_member_entry_s_type_is_the_longest_declared_one_it_starts_with()
    {
        var named = MemberSelector.For("Ns.Outer.Inner.Run", t => t is "Ns.Outer" or "Ns.Outer.Inner");

        await Assert.That(named("M:Ns.Outer.Inner.Run")).IsTrue();
        await Assert.That(named("M:Ns.Outer.Ns#Outer#Inner#Run")).IsFalse();
        await Assert.That(MemberSelector.Matches("Ns.Outer.Inner.Run", "M:Ns.Outer.Ns#Outer#Inner#Run")).IsTrue();
    }

    [Test]
    public async Task A_member_s_signature_names_no_type()
    {
        await Assert.That(TypeFilter.Selects("M:ByteSizeLib.ByteSize", "ByteSizeLib.ByteSize")).IsFalse();
        await Assert.That(TypeFilter.Selects("t:ByteSizeLib.ByteSize", "ByteSizeLib.ByteSize")).IsTrue();
        await Assert.That(TypeFilter.For("m:ByteSizeLib.ByteSize.Clamp")("ByteSizeLib.ByteSize")).IsTrue();
        await Assert.That(TypeFilter.For("M:ByteSizeLib.ByteSize .Clamp(System.Double)")("ByteSizeLib.ByteSize"))
            .IsTrue();
        await Assert.That(SelectorGuard.Misses("M:ByteSizeLib.ByteSize", null, [ByteSizeLib], Flags)).Count()
            .IsEqualTo(1);
        await Assert.That(SelectorGuard.Misses("m:ByteSizeLib.ByteSize.Parse(System.String)", null, [ByteSizeLib],
            Flags)).IsEmpty();
    }

    [Test]
    public async Task A_signature_with_the_wrong_arity_suggests_the_overloads()
    {
        var misses = SelectorGuard.Misses("M:ByteSizeLib.ByteSize.Parse(System.Int32)", null, [ByteSizeLib], Flags);

        await Assert.That(misses.Single()).EndsWith("Did you mean M:ByteSizeLib.ByteSize.Parse(System.String) or "
            + "M:ByteSizeLib.ByteSize.Parse(System.String,System.IFormatProvider)?");
    }

    [Test]
    [Arguments("M:ByteSizeLib.ByteSize.Clamp(System.Double)", "ByteSizeLib.ByteSize.Clamp")]
    [Arguments("P:ByteSizeLib.ByteSize.Bytes", "ByteSizeLib.ByteSize.Bytes")]
    [Arguments("M:Ns.T.#ctor(System.Int64)", "Ns.T..ctor")]
    [Arguments("M:Ns.T.#cctor", "Ns.T..cctor")]
    [Arguments("P:Ns.T.Item(System.Int32)", "Ns.T.this[]")]
    [Arguments("M:Ns.T.op_Addition(Ns.T,Ns.T)", "Ns.T.op_Addition")]
    [Arguments("M:Ns.T.Sort``1(``0[])", "Ns.T.Sort`1")]
    [Arguments("M:Ns.Box`1.Get(`0)", "Ns.Box`1.Get")]
    [Arguments("M:Ns.T.System#IConvertible#ToBoolean(System.IFormatProvider)", "Ns.T.System.IConvertible.ToBoolean")]
    [Arguments("M:Ns.T.System#Collections#Generic#IEnumerable{System#Int32}#GetEnumerator",
        "Ns.T.System.Collections.Generic.IEnumerable.GetEnumerator")]
    [Arguments("Ns.Module.parse", "Ns.Module.parse")]
    [Arguments("P:Ns.T.Chars(System.Int32)", "Ns.T.this[]")]
    [Arguments("M:Program.{Main}$(System.String[])", "Program.<Main>$")]
    [Arguments("M:Ns.T.op_Implicit(Ns.T)~System.Int32", "Ns.T.op_Implicit")]
    public async Task A_member_is_shown_as_an_entry_that_names_it_again(string owner, string shown)
    {
        await Assert.That(MemberSelector.Display(owner)).IsEqualTo(shown);
        await Assert.That(MemberSelector.Matches(shown, owner)).IsTrue();
        await Assert.That(MemberSelector.Matches(MemberSelector.Signature(owner) ?? shown, owner)).IsTrue();
    }

    [Test]
    public async Task A_short_type_name_suggests_its_full_name()
    {
        var misses = SelectorGuard.Misses("ByteSize", null, [ByteSizeLib], Flags);

        await Assert.That(misses.Single()).EndsWith("Did you mean ByteSizeLib.ByteSize?");
    }

    [Test]
    public async Task Nothing_near_is_suggested_from_nothing()
    {
        var misses = SelectorGuard.Misses("Completely.Unrelated", null, [ByteSizeLib], Flags);

        await Assert.That(misses.Single()).DoesNotContain("Did you mean");
    }

    [Test]
    public async Task Each_files_entry_must_match_a_source_file_and_says_where_it_came_from()
    {
        var misses = SelectorGuard.Misses(null, "Nope*.cs,ByteSize.cs,BinaryBytSize.cs", [ByteSizeLib],
            new SelectorGuard.Origin(false, FilesFromConfig: true));

        await Assert.That(misses).Count().IsEqualTo(2);
        await Assert.That(misses[0]).IsEqualTo(
            "the config's files entry 'Nope*.cs' matches no source file of ByteSizeLib.");
        await Assert.That(misses[1]).StartsWith("the config's files entry 'BinaryBytSize.cs' matches no source file");
        await Assert.That(misses[1]).EndsWith("BinaryByteSize.cs?");
    }

    [Test]
    public async Task A_range_past_the_end_of_every_file_it_matches_is_a_miss()
    {
        int? Lines(string path) => path.EndsWith("ByteSize.cs", StringComparison.Ordinal) ? 687 : 147;

        await Assert.That(SelectorGuard.Misses(null, "ByteSize.cs:400-420", [ByteSizeLib], Flags, Lines)).IsEmpty();
        var misses = SelectorGuard.Misses(null, "ByteSize.cs:900-910", [ByteSizeLib], Flags, Lines);
        await Assert.That(misses.Single()).Contains("starts past the end of every file it matches");
        await Assert.That(misses.Single()).Contains("has 687 lines");
        // A range that fits one of the files a glob matches names lines in it.
        await Assert.That(SelectorGuard.Misses(null, "*.cs:600", [ByteSizeLib], Flags, Lines)).IsEmpty();
    }

    [Test]
    public async Task With_several_targets_an_entry_must_name_something_in_one_of_them()
    {
        var other = Target("Other", ["/repo/src/Other/Thing.cs"], ["Other.Thing"]);

        await Assert.That(SelectorGuard.Misses("Other.Thing,ByteSizeLib", "Thing.cs,ByteSize.cs", [ByteSizeLib, other],
            Flags)).IsEmpty();
        await Assert.That(SelectorGuard.Misses("Other.Thingy", null, [ByteSizeLib, other], Flags).Single())
            .Contains("in ByteSizeLib or Other");
    }

    [Test]
    public async Task A_target_that_recorded_no_types_leaves_the_filter_unchecked()
    {
        // A record without types can't tell a miss: the entry may name that target's code.
        var untyped = Target("Other", ["/repo/src/Other/Thing.cs"]);

        await Assert.That(SelectorGuard.Misses("Other.Thing", null, [ByteSizeLib, untyped], Flags)).IsEmpty();
    }

    [Test]
    public async Task A_recheck_keeps_the_runs_file_entries_that_match_its_mutants_ranges_and_all()
    {
        var repo = Path.Combine(Path.GetTempPath(), "mutato-recheck-" + Guid.NewGuid().ToString("N"));
        // The run's own --files, as it went by them (from its flags or its config).
        var runFiles = $"{repo}/src/Foo.cs:10-20,Bar.cs,*.cs:5";

        // Each file by its own path, with each range an entry of the run names it under, absolute or a glob.
        await Assert.That(MutantQueries.RecheckFiles(runFiles,
                [("src/Foo.cs", 12, 12), ("src/Foo.cs", 5, 5), ("src/Qux.cs", 5, 5)], repo))
            .IsEqualTo("src/Foo.cs:10-20,src/Foo.cs:5-5,src/Qux.cs:5-5");
        // Only the ranges that hold a rechecked mutant: *.cs:5 may be past the end of a file Foo.cs:10-20 took from.
        await Assert.That(MutantQueries.RecheckFiles(runFiles, [("src/Foo.cs", 12, 13)], repo))
            .IsEqualTo("src/Foo.cs:10-20");
        // An entry without a range takes the whole file.
        await Assert.That(MutantQueries.RecheckFiles(runFiles, [("src/Bar.cs", 3, 3)], repo)).IsEqualTo("src/Bar.cs");
        await Assert.That(MutantQueries.RecheckFiles(null, [("src/Foo.cs", 1, 1), ("src/Foo.cs", 2, 2)], repo))
            .IsEqualTo("src/Foo.cs");
    }
}
