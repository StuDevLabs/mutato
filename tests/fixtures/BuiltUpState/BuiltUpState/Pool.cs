using System.Diagnostics.CodeAnalysis;

namespace BuiltUpState;

// BUILT-UP-STATE fixture (#683).
//
// Recycle gives the pool's items back. Its removal mutant leaves them in the pool, which no test that covers Recycle
// sees, but a later test that only reads the pool does: the whole suite kills it, its covering test alone doesn't. Like
// Handlebars' pooled dictionary that is never cleared, whose damage shows in tests that never reach the clear.
//
// Unmark's removal mutant leaves marks behind. Its covering tests take a while, so its budget is the longest and it
// runs first in a lane (the queue is longest budget first), and it fails the next run of Recycle_leaves_no_marks in that worker whatever mutant is active. So the Recycle
// mutant's warm kill fails its clean replay too, and is re-decided in a fresh worker, where its covering test passes.
public static class Pool
{
    private static readonly List<int> s_items = [];
    private static readonly List<int> s_marks = [];

    [ExcludeFromCodeCoverage]
    public static int Count => s_items.Count;

    [ExcludeFromCodeCoverage]
    public static int Marks => s_marks.Count;

    [ExcludeFromCodeCoverage]
    public static void Mark(int x)
    {
        s_marks.Add(x);
        Unmark();
    }

    private static void Unmark()
    {
        s_marks.Clear();
    }

    [ExcludeFromCodeCoverage]
    public static void Add(int x) => s_items.Add(x);

    public static void Recycle()
    {
        s_items.Clear();
    }
}
