using System.Reflection;
using System.Text;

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

    /// <summary>What each entry point printed, and what it returned or the exception it threw. A program reports
    /// success as 100, but some only print what they did.</summary>
    private static string Run(Assembly program) => string.Join("\n", program.GetTypes()
        .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
        .Where(m => m.GetCustomAttributes().Any(a => a.GetType().Name == "FactAttribute"))
        .Select(m => $"{m.DeclaringType}.{m.Name}: {Outcome(m)}"));

    private static string Outcome(MethodInfo entryPoint)
    {
        var console = Console.Out;
        var printed = new ThisThreadsOutput(console);
        Console.SetOut(printed);
        try
        {
            var returned = entryPoint.Invoke(null, null);
            return $"{printed}{returned}";
        }
        catch (TargetInvocationException e)
        {
            return $"{printed}{e.InnerException!.GetType()}";
        }
        finally
        {
            Console.SetOut(console);
        }
    }

    /// <summary>Keeps what the thread that made it writes and passes on the rest: a finalizer in one program prints,
    /// at no fixed time, and other tests run beside these.</summary>
    private sealed class ThisThreadsOutput(TextWriter others) : TextWriter
    {
        private readonly int _thread = Environment.CurrentManagedThreadId;
        private readonly StringBuilder _written = new();

        public override Encoding Encoding => others.Encoding;

        // Every other Write and WriteLine of TextWriter ends here.
        public override void Write(char value)
        {
            if (Environment.CurrentManagedThreadId == _thread)
            {
                _written.Append(value);
            }
            else
            {
                others.Write(value);
            }
        }

        public override string ToString() => _written.ToString();
    }
}
