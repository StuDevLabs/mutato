using System.Diagnostics;

namespace Cli.Tests;

public class FirstTouchShelfTests
{
    [Test]
    [Arguments(0, 0, 0, false)]
    [Arguments(FirstTouchShelf.ShelveAfter - 1, 0, FirstTouchShelf.ShelveAfter - 1, false)]
    [Arguments(FirstTouchShelf.ShelveAfter, 0, FirstTouchShelf.ShelveAfter, true)]
    [Arguments(FirstTouchShelf.ShelveAfter + 5, 0, FirstTouchShelf.ShelveAfter + 5, true)]
    [Arguments(FirstTouchShelf.ShelveAfter, 1, FirstTouchShelf.ShelveAfter, false)]
    [Arguments(10, 7, 4, false)]
    [Arguments(50, 5, FirstTouchShelf.StreakToShelve - 1, false)]
    [Arguments(50, 5, FirstTouchShelf.StreakToShelve, true)]
    public async Task Shelving_trips_on_zero_kills_or_a_long_miss_streak(int misses, int kills, int missStreak,
        bool shelved)
    {
        await Assert.That(FirstTouchShelf.Shelved(misses, kills, missStreak)).IsEqualTo(shelved);
    }

    [Test]
    public async Task Shelving_is_isolated_per_file()
    {
        var shelf = new FirstTouchShelf();
        for (var i = 0; i < FirstTouchShelf.ShelveAfter - 1; i++)
        {
            shelf.RecordMiss("A.cs");
            await Assert.That(shelf.IsShelved("A.cs")).IsFalse();
        }

        shelf.RecordMiss("A.cs");
        await Assert.That(shelf.IsShelved("A.cs")).IsTrue();
        await Assert.That(shelf.IsShelved("B.cs")).IsFalse();
    }

    [Test]
    public async Task Kills_reset_the_miss_streak_and_keep_a_productive_file_open()
    {
        var shelf = new FirstTouchShelf();
        shelf.RecordKill("Valuable.cs");
        for (var i = 0; i < FirstTouchShelf.StreakToShelve - 1; i++)
        {
            shelf.RecordMiss("Valuable.cs");
        }

        await Assert.That(shelf.IsShelved("Valuable.cs")).IsFalse();

        // Another kill resets the streak before it reaches StreakToShelve.
        shelf.RecordKill("Valuable.cs");
        for (var i = 0; i < FirstTouchShelf.StreakToShelve - 1; i++)
        {
            shelf.RecordMiss("Valuable.cs");
        }

        await Assert.That(shelf.IsShelved("Valuable.cs")).IsFalse();

        // One more miss reaches StreakToShelve consecutive misses and shelves the file.
        shelf.RecordMiss("Valuable.cs");
        await Assert.That(shelf.IsShelved("Valuable.cs")).IsTrue();
    }

    [Test]
    public async Task A_late_kill_from_an_in_flight_read_reopens_the_file()
    {
        var shelf = new FirstTouchShelf();
        for (var i = 0; i < FirstTouchShelf.ShelveAfter; i++)
        {
            shelf.RecordMiss("Race.cs");
        }

        await Assert.That(shelf.IsShelved("Race.cs")).IsTrue();
        shelf.RecordKill("Race.cs");
        await Assert.That(shelf.IsShelved("Race.cs")).IsFalse();
    }

    [Test]
    public async Task A_pending_file_control_prevents_shelving_until_it_finishes()
    {
        var shelf = new FirstTouchShelf();
        shelf.BeginControl("Vetting.cs");
        for (var i = 0; i < FirstTouchShelf.ShelveAfter; i++)
        {
            shelf.RecordMiss("Vetting.cs");
        }

        await Assert.That(shelf.IsShelved("Vetting.cs")).IsFalse();

        shelf.EndControl("Vetting.cs");
        await Assert.That(shelf.IsShelved("Vetting.cs")).IsTrue();
    }

    [Test]
    public async Task Recording_a_kill_before_ending_control_never_exposes_a_shelved_window()
    {
        var shelf = new FirstTouchShelf();
        shelf.BeginControl("Vetting.cs");
        for (var i = 0; i < FirstTouchShelf.ShelveAfter; i++)
        {
            shelf.RecordMiss("Vetting.cs");
        }

        await Assert.That(shelf.IsShelved("Vetting.cs")).IsFalse();
        shelf.RecordKill("Vetting.cs");
        shelf.EndControl("Vetting.cs");
        await Assert.That(shelf.IsShelved("Vetting.cs")).IsFalse();
    }

    [Test]
    public async Task A_voided_file_shelves_immediately_even_while_a_control_is_pending()
    {
        var shelf = new FirstTouchShelf();
        shelf.BeginControl("BrokenOrder.cs");
        shelf.RecordVoided("BrokenOrder.cs");

        await Assert.That(shelf.IsShelved("BrokenOrder.cs")).IsTrue();
        shelf.EndControl("BrokenOrder.cs");
        await Assert.That(shelf.IsShelved("BrokenOrder.cs")).IsTrue();
        await Assert.That(shelf.IsShelved("Healthy.cs")).IsFalse();
    }

    [Test]
    public async Task Concurrent_misses_trip_shelving_safely()
    {
        var shelf = new FirstTouchShelf();
        Parallel.For(0, FirstTouchShelf.ShelveAfter * 4, i =>
        {
            shelf.RecordMiss(i % 2 == 0 ? "Even.cs" : "Odd.cs");
        });

        await Assert.That(shelf.IsShelved("Even.cs")).IsTrue();
        await Assert.That(shelf.IsShelved("Odd.cs")).IsTrue();
    }

    [Test]
    public async Task FirstTouchReads_sums_shelved_and_reports_it_in_notes_and_tags()
    {
        var a = new FreshReadStats.FirstTouchReads
        {
            Reads = 10,
            Widened = 9,
            Never = 1,
            Kills = 2,
            ToCold = 1,
            Voided = 0,
            Shelved = 12,
        };
        var b = new FreshReadStats.FirstTouchReads
        {
            Reads = 5,
            Widened = 4,
            Never = 2,
            Kills = 1,
            ToCold = 0,
            Voided = 1,
            Shelved = 30,
        };

        var sum = a.Plus(b);
        await Assert.That(sum.Reads).IsEqualTo(15);
        await Assert.That(sum.Widened).IsEqualTo(13);
        await Assert.That(sum.Never).IsEqualTo(3);
        await Assert.That(sum.Kills).IsEqualTo(3);
        await Assert.That(sum.ToCold).IsEqualTo(1);
        await Assert.That(sum.Voided).IsEqualTo(1);
        await Assert.That(sum.Shelved).IsEqualTo(42);

        var noteWithShelved = string.Join("\n", sum.Notes());
        await Assert.That(noteWithShelved)
            .Contains("42 not tried, their files shelved after repeated misses or a failed file control");

        var noteWithoutShelved = string.Join("\n", (a with { Shelved = 0 }).Notes());
        await Assert.That(noteWithoutShelved).DoesNotContain("not tried");

        var shelvedOnly = string.Join("\n",
            new FreshReadStats.FirstTouchReads { Shelved = 5, Voided = 1 }.Notes());
        await Assert.That(shelvedOnly).Contains("5 survivor(s)");
        await Assert.That(shelvedOnly).Contains("1 voided");
        await Assert.That(shelvedOnly).Contains("they stay unverified");

        using var activity = new Activity("test");
        sum.Tag(activity);
        await Assert.That(activity.GetTagItem("first_touch_reads")).IsEqualTo(15);
        await Assert.That(activity.GetTagItem("first_touch_read_killed")).IsEqualTo(3);
        await Assert.That(activity.GetTagItem("first_touch_read_shelved")).IsEqualTo(42);
    }
}
