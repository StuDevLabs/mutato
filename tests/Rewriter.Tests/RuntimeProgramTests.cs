using System.Reflection;

namespace Rewriter.Tests;

/// <summary>Programs that check their own results, from the .NET runtime's tests: each must do the same with its
/// mutants woven in and none active as it does untouched. Their authors wrote them to break a compiler, so they hold
/// shapes the snippets beside this file don't. <c>RuntimePrograms/README.md</c> says how they were chosen.</summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class RuntimeProgramTests
{
    private const string Folder = "RuntimePrograms/";

    // All the programs use of xUnit: the attribute that marks an entry point.
    private const string Xunit = """
        namespace Xunit;

        [AttributeUsage(AttributeTargets.Method)]
        public sealed class FactAttribute : Attribute;
        """;

    public static IEnumerable<string> Programs() =>
        typeof(RuntimeProgramTests).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(Folder, StringComparison.Ordinal))
            .Select(n => n[Folder.Length..])
            .Order(StringComparer.Ordinal);

    [Test]
    [MethodDataSource(nameof(Programs))]
    public async Task A_program_behaves_the_same_with_its_mutants_inactive(string program)
    {
        var sources = new Dictionary<string, string> { [program] = Source(program), ["Xunit.cs"] = Xunit };
        var shipped = Snippets.Rewrite(sources, scopeFiles: [program]);
        var everyOperator = Snippets.Rewrite(sources, scopeFiles: [program], numericLiterals: true,
            gated: Snippets.CscGatedOperators);

        var untouched = Run(shipped.LoadPristine());
        await Assert.That(untouched).IsNotEmpty();
        foreach (var r in new[] { shipped, everyOperator })
        {
            await Assert.That(r.Catalog).IsNotEmpty();
            await Assert.That(Run(r.LoadMutated())).IsEqualTo(untouched);
        }
    }

    private static string Source(string program)
    {
        using var reader = new StreamReader(
            typeof(RuntimeProgramTests).Assembly.GetManifestResourceStream(Folder + program)!);
        return reader.ReadToEnd();
    }

    /// <summary>What each entry point returned, or the exception it threw. A program reports success as 100.</summary>
    private static string Run(Assembly program) => string.Join("\n", program.GetTypes()
        .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
        .Where(m => m.GetCustomAttributes().Any(a => a.GetType().Name == "FactAttribute"))
        .Select(m => $"{m.DeclaringType}.{m.Name}: {Outcome(m)}"));

    private static object? Outcome(MethodInfo entryPoint)
    {
        try
        {
            return entryPoint.Invoke(null, null);
        }
        catch (TargetInvocationException e)
        {
            return e.InnerException!.GetType();
        }
    }
}
