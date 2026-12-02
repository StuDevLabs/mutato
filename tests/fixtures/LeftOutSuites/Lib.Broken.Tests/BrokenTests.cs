using Lib;
using TUnit.Core;

namespace Lib.Broken.Tests;

// A suite that doesn't build: Mapster's CS7027 suite, as far as a run can tell.
public class BrokenTests
{
    [Test]
    public void Does_not_compile()
    {
        int scaled = "not a number";
        _ = Calc.Scale(scaled, 1);
    }
}
