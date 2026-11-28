using OwnStackGuard;
using TUnit.Core;

namespace OwnStackGuard.Tests;

// The suite's only test, on a small stack like NCalc's StackDepthTests. It kills the mutant that removes the
// library's stack check (the recursion overflows) and the one that ends it early. It can't see the mutants
// that keep the recursion unbounded, so those survive: the woven guard must not throw ahead of the
// library's own check.
public class NestingTests
{
    [Test]
    public async Task A_deep_input_fails_with_the_library_s_own_exception()
    {
        Exception? caught = null;
        var thread = new Thread(
            () =>
            {
                try
                {
                    Nesting.Depth(int.MaxValue);
                }
                catch (Exception e)
                {
                    caught = e;
                }
            },
            512 * 1024);
        thread.Start();
        thread.Join();

        await Assert.That(caught).IsTypeOf<InsufficientExecutionStackException>();
    }
}
