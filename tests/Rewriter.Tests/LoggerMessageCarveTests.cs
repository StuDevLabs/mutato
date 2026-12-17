namespace Rewriter.Tests;

/// <summary>
/// A call to a <c>[LoggerMessage]</c> method is carved like <c>ILogger.LogX</c>: it only writes a log
/// line, so its string arguments get no String mutant and, when its receiver and arguments do no work
/// of their own, removing it gets no BlockRemoval mutant. The source generator writes the body; the
/// call site is keyed on the attribute of the resolved method, whatever the method is called and
/// however it is declared (static, extension or instance). The snippet spells out the generated half
/// of each partial by hand, as the generator would. A user's own attribute named
/// <c>LoggerMessage</c>, or a plain static <c>Log</c> class, is still mutated.
/// </summary>
public class LoggerMessageCarveTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using Microsoft.Extensions.Logging;

        namespace Generated
        {
            public sealed partial class Consumer
            {
                private static readonly ILogger s_logger = null!;
                private readonly ILogger _logger;
                private int _n;

                public Consumer(ILogger logger) => _logger = logger;

                public void StaticClassForm(string topic, int count)
                {
                    Log.Received(s_logger, topic, count);
                    Log.Stopping(s_logger);
                }

                public void LiteralArgument()
                {
                    Log.Received(s_logger, "orders", 3);
                }

                public void ExtensionForm(string topic)
                {
                    _logger.Acknowledged(topic);
                    LogExtensions.Acknowledged(_logger, topic);
                }

                public void InstanceForm(int count)
                {
                    LogDrained(count);
                }

                // Removing the call would also skip Next(): the removal stays a real mutant.
                public void SideEffectingArgument()
                {
                    Log.Received(s_logger, "orders", Next());
                }

                private int Next() => ++_n;

                // A `?.` read does no work, as a `.` read doesn't: the removal is carved.
                public void ConditionalReadArgument(Route? route)
                {
                    Log.Received(s_logger, route?.Topic!, route?.Partitions[0] ?? 0);
                }

                // A `?.` call might: the removal stays a real mutant.
                public void ConditionalCallArgument(Route? route)
                {
                    Log.Received(s_logger, route?.Describe()!, 1);
                }

                [LoggerMessage(LogLevel.Information, "Drained {Count} messages")]
                private partial void LogDrained(int count);

                private partial void LogDrained(int count) { }

                private static partial class Log
                {
                    [LoggerMessage(LogLevel.Information, "Received {Count} on {Topic}")]
                    public static partial void Received(ILogger logger, string topic, int count);

                    [LoggerMessage(LogLevel.Debug, "Stopping")]
                    public static partial void Stopping(ILogger logger);

                    public static partial void Received(ILogger logger, string topic, int count) { }

                    public static partial void Stopping(ILogger logger) { }
                }
            }

            public sealed class Route
            {
                public string Topic { get; } = "orders";
                public int[] Partitions { get; } = [1];
                public string Describe() => Topic;
            }

            public static partial class LogExtensions
            {
                [LoggerMessage(LogLevel.Warning, "Acknowledged {Topic}")]
                public static partial void Acknowledged(this ILogger logger, string topic);

                public static partial void Acknowledged(this ILogger logger, string topic) { }
            }
        }

        // Look-alikes: a user attribute that shares the name, and a static Log class without the
        // attribute. A test can read either back, so both keep their mutants.
        namespace LookAlike
        {
            [AttributeUsage(AttributeTargets.Method)]
            public sealed class LoggerMessageAttribute : Attribute
            {
                public LoggerMessageAttribute(string message) { }
            }

            public static class Log
            {
                public static readonly List<string> Lines = new();

                [LoggerMessage("audited {Topic}")]
                public static void Audited(string topic) => Lines.Add(topic);

                public static void Received(string topic) => Lines.Add(topic);
            }

            public static class Users
            {
                public static void UserAttribute()
                {
                    Log.Audited("orders");
                }

                public static void UserLog()
                {
                    Log.Received("orders");
                }
            }
        }
        """;

    private static readonly Lazy<Rewritten> R = new(() => Snippets.Rewrite(Source));

    [Test]
    public async Task Mutated_snippet_compiles() => await Snippets.AssertMutatedCompiles(R.Value);

    [Test]
    [Arguments("StaticClassForm")]
    [Arguments("LiteralArgument")]
    [Arguments("ExtensionForm")]
    [Arguments("InstanceForm")]
    [Arguments("ConditionalReadArgument")]
    public async Task A_LoggerMessage_call_gets_neither_a_String_nor_a_BlockRemoval_mutant(string method)
    {
        await Assert.That(R.Value.In(method).Where(m => m.Category is "String" or "BlockRemoval"))
            .IsEmpty()
            .Because(R.Value.Dump());
    }

    [Test]
    [Arguments("SideEffectingArgument")]
    [Arguments("ConditionalCallArgument")]
    public async Task A_LoggerMessage_call_with_a_side_effecting_argument_keeps_its_removal(string method)
    {
        var rows = R.Value.In(method).ToList();
        await Assert.That(rows.Where(m => m.Category == "String")).IsEmpty().Because(R.Value.Dump());
        await Assert.That(rows).Contains(m => m.Category == "BlockRemoval").Because(R.Value.Dump());
    }

    [Test]
    [Arguments("UserAttribute")]
    [Arguments("UserLog")]
    public async Task A_look_alike_keeps_both_mutants(string method)
    {
        var rows = R.Value.In(method).ToList();
        await Assert.That(rows).Contains(m => m.Category == "String").Because(R.Value.Dump());
        await Assert.That(rows).Contains(m => m.Category == "BlockRemoval").Because(R.Value.Dump());
    }
}
