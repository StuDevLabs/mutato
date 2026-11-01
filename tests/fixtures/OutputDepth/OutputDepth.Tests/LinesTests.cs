using OutputDepth;

namespace OutputDepth.Tests;

public class LinesTests
{
    // Walks up from bin/<config>/<tfm> to the project directory, the way ChebyshevSharp's and
    // GloSharp's fixture lookups do. It only finds the file at that exact depth.
    [Fact]
    public void Reads_a_file_found_by_walking_up_from_the_output_directory()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "data", "sample.txt");

        Assert.Equal(2, Lines.Count(File.ReadAllText(path)));
    }
}
