namespace XunitV3Four;

// Exercises staged execution in XunitTestDriver on xunit.v3 4.x:
// - OrderedResult is covered by a class with [TestCaseOrderer] + IClassFixture whose faster test
//   depends on the slower test running first (staging must keep that class intact).
// - FastPath is covered by both a 0ms test and a 250ms test in separate collections (staging must
//   kill via the fast test without running the slow one).
public static class Staged
{
    public static int OrderedResult(int x) => x * 2;

    public static int OrderedUnchecked(int x) => x + 1;

    public static int FastPath(int x) => x * 3;
}
