using System.Runtime.CompilerServices;

namespace SnapshotCollision.Tests;

public class SnapshotTests
{
    [Fact]
    public void Everything() =>
        Approve(
            string.Join(
                ' ',
                Shapes.Size(5),
                Shapes.Width(5),
                Shapes.Depth(5),
                Shapes.Mass(5),
                Shapes.Pace(5),
                Shapes.Heat(5),
                Shapes.Unit));

    // Discovery reads Unit, so a worker that activates a mutant only after discovering has already
    // built it unmutated, and Everything would pass alone under a mutant that really kills it.
    public static TheoryData<int> Rows()
    {
        _ = Shapes.Unit;
        return new TheoryData<int> { 1 };
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public void Row(int x) => Assert.Equal(1, x);

    // What Shouldly's ShouldMatchApproved does, with a pause wide enough to collide every time.
    private static void Approve(string actual, [CallerMemberName] string name = "", [CallerFilePath] string path = "")
    {
        var stem = Path.Combine(Path.GetDirectoryName(path)!, $"{nameof(SnapshotTests)}.{name}");
        var received = stem + ".received.txt";
        File.WriteAllText(received, actual);
        Thread.Sleep(200);
        var read = File.ReadAllText(received);
        var approved = File.ReadAllText(stem + ".approved.txt");
        if (read != approved)
        {
            throw new InvalidOperationException($"{received} doesn't match: {read}");
        }

        File.Delete(received);
    }
}
