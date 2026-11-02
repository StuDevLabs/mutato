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
