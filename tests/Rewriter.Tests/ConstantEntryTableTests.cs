namespace Rewriter.Tests;

/// <summary>
/// A static table whose entries are constant expressions (enum flags OR-ed together, a shifted constant) is data,
/// like a table of literals: one collapsed DataTable mutant, not a Bitwise mutant per entry. AsmArm64's generated
/// register table (<c>Arm64SystemRegisterKind.MRS | Arm64SystemRegisterKind.MSR</c> ×1,375) produced one cold .cctor
/// mutant per row, 1,731 of the run's 3,263 survivors (#827).
/// </summary>
public class ConstantEntryTableTests
{
    private const string Tables = """
        using System;

        namespace Probe;

        [Flags]
        public enum Kind { Unknown = 0, Read = 1, Write = 2 }

        public static class Registers
        {
            private const int Base = 4;

            private static readonly Kind[] Kinds =
            [
                Kind.Unknown,
                Kind.Read | Kind.Write,
                Kind.Read,
                Kind.Read | Kind.Write,
                Kind.Write,
                Kind.Read | Kind.Write,
                Kind.Read | Kind.Write,
                Kind.Read,
                Kind.Read | Kind.Write,
            ];

            private static readonly int[] Masks = new int[]
            {
                1 << 0, 1 << 1, 1 << 2, Base << 3, Base | 1, Base + 2, ~Base, -(Base), (int)Kind.Write,
            };

            public static Kind KindOf(int id) => Kinds[id];
            public static int MaskOf(int id) => Masks[id];
        }
        """;

    [Test]
    public async Task Constant_expression_entries_collapse_into_one_data_table_mutant_per_table()
    {
        var r = Snippets.Rewrite(Tables);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(2).Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.MethodName == ".cctor" && m.Category != "DataTable")).IsEmpty()
            .Because(r.Dump());
    }

    [Test]
    public async Task Data_detail_restores_the_per_entry_operator_mutants_as_data()
    {
        var r = Snippets.Rewrite(Tables, dataDetail: true);
        await Snippets.AssertMutatedCompiles(r);
        var entries = r.Catalog.Where(m => m.MethodName == ".cctor" && m.Category != "DataTable").ToList();
        await Assert.That(entries.Count(m => m.Category == "Bitwise")).IsGreaterThanOrEqualTo(5).Because(r.Dump());
        await Assert.That(entries.All(m => m.Data)).IsTrue().Because(r.Dump());
    }

    // An entry that reads a static readonly field is a runtime value, not a constant: the table is logic over that
    // state, so it keeps its per-entry mutants.
    private const string NotConstant = """
        using System;

        namespace Probe;

        [Flags]
        public enum Kind { Unknown = 0, Read = 1, Write = 2 }

        public static class Registers
        {
            private static readonly Kind Both = Kind.Read | Kind.Write;

            private static readonly Kind[] Kinds =
            [
                Kind.Unknown, Both | Kind.Read, Kind.Read, Kind.Write, Kind.Read | Kind.Write,
                Kind.Write, Kind.Read, Kind.Read | Kind.Write, Kind.Read,
            ];

            public static Kind KindOf(int id) => Kinds[id];
        }
        """;

    [Test]
    public async Task An_entry_that_reads_a_readonly_field_keeps_the_per_entry_mutants()
    {
        var r = Snippets.Rewrite(NotConstant);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(0).Because(r.Dump());
        await Assert.That(r.Catalog.Count(m => m.MethodName == ".cctor" && m.Category == "Bitwise"))
            .IsGreaterThanOrEqualTo(3).Because(r.Dump());
    }
}
