using OutputFolderWrites;

namespace OutputFolderWrites.Tests;

public class StoreTests
{
    // Relative to the working directory: the tests' output folder, as under `dotnet test`.
    const string Marker = "store-marker.txt";

    // Fails when a file an earlier process left is still there: in a folder the run's processes share, every mutant
    // this test covers that runs after Clear's survivor would be scored Killed for it.
    [Fact]
    public void Saves_and_clears_its_file()
    {
        Assert.False(File.Exists(Marker), $"{Marker} was left in {Environment.CurrentDirectory} by an earlier run");
        Store.Save(Marker);
        Assert.True(File.Exists(Marker));
        Store.Clear(Marker);
    }
}
