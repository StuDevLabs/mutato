using System.Diagnostics.CodeAnalysis;

namespace GeneratedCodeExclusion;

// Hand-written, but its author took it out of coverage: no mutant, and the run says why.
[ExcludeFromCodeCoverage]
public sealed class Counter
{
    public int Calls;

    public void Touch()
    {
        if (Calls < 10)
        {
            Calls++;
        }
    }
}
