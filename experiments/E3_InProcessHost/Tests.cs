using SampleLib;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace E3_InProcessHost;

// A handful of real tests so each in-process run has something to execute.
public class SmokeTests
{
    [Test]
    public async Task Compute() => await Assert.That(Maths.Compute(10, 3)).IsEqualTo(26);

    [Test]
    public async Task IsPositive() => await Assert.That(Maths.IsPositive(5)).IsTrue();

    [Test]
    public async Task Classify() => await Assert.That(Maths.Classify(60)).IsEqualTo("pass");

    [Test]
    public async Task SumTo() => await Assert.That(Maths.SumTo(5)).IsEqualTo(15);
}
