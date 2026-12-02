namespace Rewriter.Tests;

/// <summary>
/// An instance field or auto-property initializer that holds a literal table is data, like a static
/// one (#770). sqids' <c>SqidsOptions.BlockList</c> is a settable instance
/// <c>HashSet&lt;string&gt; { get; set; } = [ "0rgasm", … ]</c>: its words were 559 of the run's 575
/// survivors, and each one ran the library's slow uniqueness tests. The initializer runs once per
/// instance rather than once per type, but its entries are the same reference data.
/// </summary>
public class InstanceTableTests
{
    private const string Tables = """
        using System.Collections.Generic;

        namespace Probe;

        public class Options
        {
            // sqids' shape: a settable auto-property with a collection expression.
            public HashSet<string> BlockList { get; set; } = ["a", "b", "c", "d", "e", "f", "g", "h", "i"];

            // A get-only auto-property with an array.
            public string[] Names { get; } = new[] { "a", "b", "c", "d", "e", "f", "g", "h", "i" };

            // A mutable instance field with a target-typed new.
            private List<string> _seed = new() { "a", "b", "c", "d", "e", "f", "g", "h", "i" };

            // A read-only instance field with a dictionary initializer.
            private readonly Dictionary<string, int> _ranks = new Dictionary<string, int>
            {
                ["a"] = 1, ["b"] = 2, ["c"] = 3, ["d"] = 4, ["e"] = 5,
                ["f"] = 6, ["g"] = 7, ["h"] = 8, ["i"] = 9,
            };

            public int Count() => BlockList.Count + Names.Length + _seed.Count + _ranks.Count;
        }

        // A primary-constructor class: its instance initializers sit beside the parameters.
        public class Alphabet(int start)
        {
            public int Start { get; } = start;
            public char[] Letters { get; } = ['a', 'b', 'c', 'd', 'e', 'f', 'g', 'h', 'i'];
        }
        """;

    // Each shape keeps its per-element mutants: the table is not an instance initializer's data.
    private const string NotInitializers = """
        using System;
        using System.Collections.Generic;

        namespace Probe;

        public class Logic
        {
            private readonly string[] _assigned;

            // A constructor body is code, not an initializer: out of scope.
            public Logic()
            {
                _assigned = new[] { "a", "b", "c", "d", "e", "f", "g", "h", "i" };
            }

            // A lambda in an initializer runs later, over whatever it captures.
            private readonly Func<string[]> _later = () => new[] { "a", "b", "c", "d", "e", "f", "g", "h", "i" };

            // A table with a computed entry is logic wherever it lives.
            private readonly string[] _computed =
                new[] { "a", "b", "c", "d", "e", "f", "g", "h", Environment.NewLine + "i" };

            // An attribute argument is a constant, whatever member it decorates.
            [Tag(new[] { "a", "b", "c", "d", "e", "f", "g", "h", "i" })]
            private int _tagged;

            public int Count() => _assigned.Length + _later().Length + _computed.Length + _tagged;
        }

        [AttributeUsage(AttributeTargets.All)]
        public sealed class TagAttribute(string[] names) : Attribute
        {
            public string[] Names { get; } = names;
        }
        """;

    [Test]
    public async Task An_instance_initializer_table_collapses_to_one_data_table_mutant()
    {
        var r = Snippets.Rewrite(Tables);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(5).Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.Category is "String" or "Literal")).IsEmpty().Because(r.Dump());
    }

    [Test]
    public async Task Data_detail_restores_an_instance_tables_entries_as_data()
    {
        var r = Snippets.Rewrite(Tables, dataDetail: true);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(5).Because(r.Dump());
        // BlockList, Names and _seed hold 9 strings each, _ranks 9 keys; the ints and chars are not
        // String mutants.
        await Assert.That(r.Catalog.Count(m => m.Category == "String" && m.Data)).IsEqualTo(36).Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.Category == "String" && !m.Data)).IsEmpty().Because(r.Dump());
    }

    [Test]
    public async Task A_table_outside_an_instance_initializer_keeps_its_per_element_mutants()
    {
        var r = Snippets.Rewrite(NotInitializers);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Where(m => m.Category == "DataTable")).IsEmpty().Because(r.Dump());
        // 9 strings in the constructor, 9 in the lambda, and the computed table's 9; none in the attribute.
        await Assert.That(r.Catalog.Count(m => m.Category == "String")).IsEqualTo(27).Because(r.Dump());
    }
}
