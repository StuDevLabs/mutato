namespace Rewriter.Tests;

/// <summary>
/// A call that assigns a local through <c>out</c> is what makes that local definitely
/// assigned. Two operators can take that away. BlockRemoval makes the call conditional, and a
/// <c>&amp;&amp;</c> ↔ <c>||</c> swap changes which operand is sure to run; either way a
/// later read is CS0165. The error lands on that later read, where no mutant can be blamed,
/// so the backstop reverts the whole file. Neither operator may offer the mutant unless the
/// local was already definitely assigned on entry, the rule AssignmentRemovable applies to
/// plain assignments. Real-world: Dekaf's RecordAccumulator.cs,
/// <c>_incrementalBuffer.Allocate(size, out encodedBuffer, out encodedOffset, out logicalOffset)</c>
/// in one branch of an if / else-if chain, 2547 mutants lost.
/// </summary>
public class OutAssignmentTests
{
    private const string Source = """
        namespace OutAssignment;

        public sealed class Incremental
        {
            public void Allocate(int size, out byte[] buffer, out int offset)
            {
                buffer = new byte[size];
                offset = 0;
            }
        }

        public sealed class Arena
        {
            public byte[] Buffer = new byte[8];
            public bool TryAllocate(int size, out int offset)
            {
                offset = size;
                return size > 0;
            }
        }

        public sealed class Reserver
        {
            private readonly Incremental? _incremental;
            private readonly Arena? _arena;

            public Reserver(Incremental? incremental, Arena? arena)
            {
                _incremental = incremental;
                _arena = arena;
            }

            public int Reserve(int size)
            {
                byte[] buffer;
                int offset;
                if (_incremental is not null)
                {
                    _incremental.Allocate(size, out buffer, out offset);
                }
                else if (_arena is not null && _arena.TryAllocate(size, out offset))
                {
                    buffer = _arena.Buffer;
                }
                else
                {
                    return -1;
                }

                return buffer.Length + offset;
            }

            // CONTROL: the locals are assigned before the call, so removing it compiles and
            // the mutant stays; so does the && swap with no out write in it.
            public int Refill(int size)
            {
                byte[] buffer = [];
                var offset = 0;
                new Incremental().Allocate(size, out buffer, out offset);
                if (_arena is not null && size > 0)
                {
                    offset++;
                }

                return buffer.Length + offset;
            }
        }
        """;

    [Test]
    public async Task A_call_or_operand_that_first_assigns_a_local_is_not_mutated_away()
    {
        var r = Snippets.Rewrite(Source);
        await Snippets.AssertMutatedCompiles(r);

        await Assert
            .That(r.In("Reserve").Any(m => m.Category is "BlockRemoval" or "Logical"))
            .IsFalse()
            .Because(r.Dump());
        await Assert.That(r.In("Refill")).Contains(m => m.Category == "BlockRemoval");
        await Assert.That(r.In("Refill")).Contains(m => m.Category == "Logical");
    }
}
