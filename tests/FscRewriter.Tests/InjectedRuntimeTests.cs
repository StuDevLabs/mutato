using Fs = Mutato.FscWrapper.RewriteCore;

namespace FscRewriter.Tests;

public class InjectedRuntimeTests
{
    /// <summary>A target built with a documentation file would document the injected runtime in its own XML file, and
    /// an ASP.NET Core app that reads that file resolves the IDs to its own copy of the runtime and adds each key
    /// twice.</summary>
    [Test]
    public async Task The_injected_runtime_has_no_doc_comments()
    {
        using var reader = new StreamReader(
            typeof(Fs).Assembly.GetManifestResourceStream("InjectedMutantContext.fs")!);
        var docLines = reader
            .ReadToEnd()
            .Split('\n')
            .Where(l => l.TrimStart().StartsWith("///", StringComparison.Ordinal))
            .ToList();

        await Assert.That(docLines).IsEmpty();
    }
}
