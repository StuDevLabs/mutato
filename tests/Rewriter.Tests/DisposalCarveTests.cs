namespace Rewriter.Tests;

/// <summary>
/// Disposal is carved like a declared invariant: a call to <c>Dispose()</c>, the pattern's
/// <c>Dispose(bool)</c> or <c>DisposeAsync()</c> on a disposable type is never removed and
/// nothing inside it is mutated (no <c>Dispose(true)</c> → <c>false</c>). Releasing a resource
/// is hygiene a suite rarely sees, so its survivors punish code for following the pattern. A
/// <c>Dispose</c> on a type that isn't disposable, or an extension of that name, is still mutated.
/// </summary>
public class DisposalCarveTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Threading.Tasks;

        namespace Disposal
        {
            public class Resource : IDisposable, IAsyncDisposable
            {
                private readonly Stream _stream = new MemoryStream();
                private IDisposable? _maybe;
                protected int Count;

                public void Dispose()
                {
                    Dispose(true);
                    GC.SuppressFinalize(this);
                }

                protected virtual void Dispose(bool disposing)
                {
                    if (disposing)
                    {
                        _stream.Dispose();
                        _maybe?.Dispose();
                    }
                }

                public async ValueTask DisposeAsync()
                {
                    await _stream.DisposeAsync();
                    Dispose(false);
                    GC.SuppressFinalize(this);
                }
            }

            public sealed class Derived : Resource
            {
                // Only the `Count++` line is left to mutate.
                protected override void Dispose(bool disposing)
                {
                    Count++;
                    base.Dispose(disposing);
                }
            }

            public static class Release
            {
                // Through the interface, a cast, a generic constraint and a concrete type.
                public static void Many<T>(IDisposable d, Resource r, T item, StreamWriter w) where T : IDisposable
                {
                    d.Dispose();
                    ((IDisposable)r).Dispose();
                    item.Dispose();
                    w.Dispose();
                }
            }

            // Look-alikes: a Dispose that isn't IDisposable's, and an extension named Dispose.
            public sealed class Door
            {
                public readonly List<string> Log = new();
                public void Dispose() => Log.Add("closed");
                public void Dispose(bool hard) => Log.Add(hard ? "slammed" : "closed");
            }

            public sealed class Gate
            {
                public readonly List<string> Log = new();
            }

            public static class GateExtensions
            {
                public static void Dispose(this Gate g) => g.Log.Add("shut");
            }

            public static class Users
            {
                public static void CloseDoor(Door d) => d.Dispose();

                public static void CloseDoorStatement(Door d)
                {
                    d.Dispose();
                }

                public static void SlamDoor(Door d)
                {
                    d.Dispose(true);
                }

                public static void ShutGate(Gate g)
                {
                    g.Dispose();
                }
            }
        }
        """;

    private static readonly Lazy<Rewritten> R = new(() => Snippets.Rewrite(Source));

    [Test]
    public async Task Mutated_snippet_compiles() => await Snippets.AssertMutatedCompiles(R.Value);

    [Test]
    public async Task The_dispose_pattern_gets_no_mutant()
    {
        await Assert.That(R.Value.Catalog.Where(m => m.DeclaringType.EndsWith("Resource", StringComparison.Ordinal)))
            .IsEmpty()
            .Because(R.Value.Dump());
    }

    [Test]
    public async Task A_base_Dispose_call_is_not_removed()
    {
        var rows = R.Value.Catalog.Where(m => m.DeclaringType.EndsWith("Derived", StringComparison.Ordinal)).ToList();
        await Assert.That(rows).IsNotEmpty().Because(R.Value.Dump());
        await Assert.That(rows.All(m => m.LineText.Contains("Count++"))).IsTrue().Because(R.Value.Dump());
    }

    [Test]
    public async Task Every_spelling_of_a_disposable_Dispose_is_carved()
    {
        await Assert.That(R.Value.In("Many")).IsEmpty().Because(R.Value.Dump());
    }

    [Test]
    [Arguments("CloseDoorStatement")]
    [Arguments("SlamDoor")]
    [Arguments("ShutGate")]
    public async Task A_look_alike_Dispose_is_still_removed(string method)
    {
        await Assert.That(R.Value.In(method)).Contains(m => m.Category == "BlockRemoval").Because(R.Value.Dump());
    }

    [Test]
    public async Task A_look_alike_Dispose_flag_is_still_flipped()
    {
        await Assert.That(R.Value.In("SlamDoor")).Contains(m => m.Category == "Boolean").Because(R.Value.Dump());
    }
}
