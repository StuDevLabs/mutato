using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// Code that only feeds a diagnostic gets no mutants (docs/adr/0006). Delete every sink in a
/// member (a log call, an assert, an <c>ignore-methods</c> call, an exception's message), then
/// every local an IDE would grey out as unread, to a fixed point: nothing deleted is mutated. An
/// impure part stays, as the IDE's own fix leaves <c>_ = Next();</c>, and so does all that feeds it.
/// </summary>
public class DiagnosticOnlyTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.Diagnostics;
        using System.Linq;
        using Microsoft.Extensions.Logging;

        namespace Shop
        {
            public sealed class Order
            {
                private readonly ILogger _log;
                private int _n;
                private int _stored;

                public Order(ILogger log) => _log = log;

                public void OperatorsInArguments(string? peer, int n)
                {
                    _log.LogInformation("{Peer} {N} {Big}", peer ?? "unknown", n + 1, n > 10 ? "big" : "small");
                }

                public void Interpolated(int n)
                {
                    Debug.WriteLine($"state {_n + n} of {n * 2}");
                }

                public void ImpureArgument(string? peer, int n)
                {
                    _log.LogInformation("{N} {Peer}", Next(n + 1), peer ?? "unknown");
                }

                public void DecidesAnEffect(int n)
                {
                    _log.LogInformation("{N}", n > 1 ? Next(n) : 0);
                }

                public void ExceptionMessage(int n)
                {
                    throw new InvalidOperationException($"bad {n * 2}");
                }

                public void ExceptionData(int n)
                {
                    throw new CodedException(n * 3, "coded");
                }

                public int Example(List<Item> items, string? peer)
                {
                    var names = string.Join(", ", items.Select(i => i.Name + "!"));
                    var total = items.Sum(i => i.Price * 2);
                    _log.LogInformation("Sent {Names} ({Total}) to {Peer}", names, total, peer ?? "unknown");
                    return total;
                }

                public void Chain(int n)
                {
                    var a = n * 3;
                    var b = a + 1;
                    _log.LogDebug("{B}", b);
                }

                public void Reassigned(int n)
                {
                    var message = "start";
                    if (n > 0)
                    {
                        message += $" then {n * 5}";
                    }

                    _log.LogDebug(message);
                }

                public void Asserted(List<Item> items)
                {
                    var count = items.Count * 2;
                    Debug.Assert(count >= 0);
                }

                public void ImpureInitializer(int n)
                {
                    var c = Next(n) + 1;
                    _log.LogDebug("{C}", c);
                }

                public void ReadElsewhere(int n)
                {
                    var d = n * 4;
                    _log.LogDebug("{D}", d);
                    _stored = d;
                }

                public void Captured(int n)
                {
                    var e = n * 6;
                    Action store = () => _stored = e;
                    _log.LogDebug("{E}", e);
                    store();
                }

                public void Ignored(int n)
                {
                    var f = n * 7;
                    Guard.Check(f > 0);
                }

                private int Next(int by) => _n += by;
            }

            public static class Guard
            {
                public static void Check(bool ok)
                {
                    if (!ok) throw new InvalidOperationException();
                }
            }

            public sealed class CodedException(int code, string message) : Exception(message)
            {
                public int Code { get; } = code;
            }

            public sealed class Item
            {
                public string Name { get; set; } = "";
                public int Price { get; set; }
            }
        }
        """;

    private static readonly Lazy<Rewritten> R = new(() => Snippets.Rewrite(Source, ignoreMethods: ["Guard.Check"]));

    [Test]
    public async Task Mutated_snippet_compiles() => await Snippets.AssertMutatedCompiles(R.Value);

    [Test]
    [Arguments("OperatorsInArguments")]
    [Arguments("Interpolated")]
    [Arguments("ExceptionMessage")]
    [Arguments("Chain")]
    [Arguments("Asserted")]
    [Arguments("Ignored")]
    public async Task Code_that_only_feeds_a_diagnostic_gets_no_mutant(string method) =>
        await Assert.That(R.Value.In(method)).IsEmpty().Because(R.Value.Dump());

    [Test]
    public async Task An_impure_argument_keeps_its_mutants_and_the_removal()
    {
        await Assert.That(R.Value.In("ImpureArgument").Select(m => m.Category).Distinct())
            .IsEquivalentTo(["Arithmetic", "BlockRemoval"])
            .Because(R.Value.Dump());
    }

    [Test]
    public async Task A_condition_that_decides_whether_an_effect_runs_keeps_its_mutants() =>
        await Assert
            .That(R.Value.In("DecidesAnEffect"))
            .Contains(m => m.Category == "Comparison")
            .Because(R.Value.Dump());

    [Test]
    public async Task An_exception_argument_that_is_not_its_message_keeps_its_mutants() =>
        await Assert.That(R.Value.In("ExceptionData")).Contains(m => m.Category == "Arithmetic").Because(R.Value.Dump());

    [Test]
    public async Task A_local_only_the_log_reads_goes_and_one_returned_stays()
    {
        var rows = R.Value.In("Example").ToList();
        await Assert.That(rows.Where(m => m.LineText.Contains("var names") || m.LineText.Contains("LogInformation")))
            .IsEmpty()
            .Because(R.Value.Dump());
        await Assert.That(rows).Contains(m => m.LineText.Contains("var total") && m.Category == "Arithmetic")
            .Because(R.Value.Dump());
    }

    [Test]
    public async Task A_local_written_more_than_once_goes_but_the_branch_stays()
    {
        var rows = R.Value.In("Reassigned").ToList();
        await Assert.That(rows).IsNotEmpty().Because(R.Value.Dump());
        await Assert.That(rows.All(m => m.LineText.Contains("if (n > 0)"))).IsTrue().Because(R.Value.Dump());
    }

    [Test]
    [Arguments("ImpureInitializer")]
    [Arguments("ReadElsewhere")]
    [Arguments("Captured")]
    public async Task A_local_with_an_impure_write_or_another_read_keeps_its_mutants(string method) =>
        await Assert.That(R.Value.In(method)).Contains(m => m.Category == "Arithmetic").Because(R.Value.Dump());

    [Test]
    public async Task The_recovery_record_counts_the_calls_and_locals()
    {
        var rows = R.Value.Recovery.Excluded.Where(x => x.Reason == Exclusions.DiagnosticOnly).ToList();
        await Assert.That(rows).Contains(x => x.Kind == Exclusions.Call && x.Count > 0);
        await Assert.That(rows).Contains(x => x.Kind == Exclusions.Local && x.Count > 0);
    }
}
