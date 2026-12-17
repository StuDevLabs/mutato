namespace Rewriter.Tests;

/// <summary>
/// Removing a log call is no mutant when its receiver and arguments are pure (Purity.cs): only
/// listed BCL methods and the author's own <c>[Pure]</c> count as pure calls. A user method that
/// isn't marked, a delegate, and a blocking <c>Task.Result</c> keep the removal, because removing
/// the call would skip them too.
/// </summary>
public class PureLogArgumentTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading.Tasks;
        using Microsoft.Extensions.Logging;

        namespace JetBrains.Annotations
        {
            [AttributeUsage(AttributeTargets.Method)]
            internal sealed class PureAttribute : Attribute { }
        }

        namespace Logs
        {
            public sealed class Sender
            {
                private readonly ILogger _log;
                private int _n;

                public Sender(ILogger log) => _log = log;

                public void Joined(IEnumerable<string> names)
                {
                    _log.LogInformation("Sent to {Names}", string.Join(", ", names));
                }

                public void Linq(List<Item> items)
                {
                    _log.LogInformation("Sent {Names}", string.Join(", ", items.Select(i => i.Name)));
                }

                public void Formatted(object message)
                {
                    _log.LogInformation("At {Now} sent {Type}", DateTime.UtcNow.ToString("o"), message.GetType().Name);
                }

                public void Counted(int count)
                {
                    _log.LogInformation("Sent {Count} ({Id})", count.ToString(), Guid.NewGuid());
                }

                public void ContractsPure(Item item)
                {
                    _log.LogInformation("Sent {Item}", Describe(item));
                }

                public void JetBrainsPure(Item item)
                {
                    _log.LogInformation("Sent {Item}", Summarise(item));
                }

                public void Unmarked(Item item)
                {
                    _log.LogInformation("Sent {Item}", Render(item));
                }

                public void Delegate(Func<string> describe)
                {
                    _log.LogInformation("Sent {Item}", describe());
                }

                public void Blocking(Task<string> pending)
                {
                    _log.LogInformation("Sent {Item}", pending.Result);
                }

                public double OutArgument(string text)
                {
                    double parsed = 0;
                    _log.LogInformation("Parsed {Ok}", double.TryParse(text, out parsed));
                    return parsed;
                }

                public void Queried(IQueryable<Item> items)
                {
                    _log.LogInformation("Sent {Count}", items.Count());
                }

                public void LambdaWritesCapture(List<Item> items)
                {
                    _log.LogInformation("Sent {Names}", string.Join(", ", items.Select(i => { _n++; return i.Name; })));
                }

                [System.Diagnostics.Contracts.Pure]
                private static string Describe(Item item) => item.Name;

                [JetBrains.Annotations.Pure]
                private static string Summarise(Item item) => item.Name;

                private string Render(Item item) => item.Name + ++_n;
            }

            public sealed class Item
            {
                public string Name { get; set; } = "";
            }
        }
        """;

    private static readonly Lazy<Rewritten> R = new(() => Snippets.Rewrite(Source));

    [Test]
    public async Task Mutated_snippet_compiles() => await Snippets.AssertMutatedCompiles(R.Value);

    [Test]
    [Arguments("Joined")]
    [Arguments("Linq")]
    [Arguments("Formatted")]
    [Arguments("Counted")]
    [Arguments("ContractsPure")]
    [Arguments("JetBrainsPure")]
    public async Task A_log_call_with_pure_arguments_is_not_removed(string method) =>
        await Assert.That(R.Value.In(method).Where(m => m.Category == "BlockRemoval"))
            .IsEmpty()
            .Because(R.Value.Dump());

    [Test]
    [Arguments("Unmarked")]
    [Arguments("Delegate")]
    [Arguments("Blocking")]
    [Arguments("OutArgument")]
    [Arguments("Queried")]
    [Arguments("LambdaWritesCapture")]
    public async Task A_log_call_with_an_impure_argument_keeps_its_removal(string method) =>
        await Assert.That(R.Value.In(method)).Contains(m => m.Category == "BlockRemoval").Because(R.Value.Dump());
}
