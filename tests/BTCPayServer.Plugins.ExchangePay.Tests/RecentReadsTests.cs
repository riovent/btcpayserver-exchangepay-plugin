using BTCPayServer.Plugins.ExchangePay.Services;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>What a service notes about its last read of something, and for how long the note is kept.</summary>
public sealed class RecentReadsTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    [Fact]
    public void A_note_is_found_by_what_was_read_and_the_newest_one_counts()
    {
        var reads = new RecentReads<(string Account, string Asset), DateTimeOffset>(at => at);

        Assert.False(reads.TryGet(("account-1", "USDT"), out _));
        reads.Note(("account-1", "USDT"), Start, Start);
        reads.Note(("account-1", "BTC"), Start + Second, Start + Second);
        reads.Note(("account-1", "USDT"), Start + 2 * Second, Start + 2 * Second);

        Assert.True(reads.TryGet(("account-1", "USDT"), out var usdt));
        Assert.Equal(Start + 2 * Second, usdt);
        Assert.True(reads.TryGet(("account-1", "BTC"), out var btc));
        Assert.Equal(Start + Second, btc);
        Assert.False(reads.TryGet(("account-2", "USDT"), out _));
        Assert.Equal(2, reads.Count);
    }

    [Fact]
    public void A_note_older_than_a_day_is_forgotten_and_one_that_is_read_again_and_again_is_not()
    {
        var reads = new RecentReads<string, DateTimeOffset>(at => at);
        reads.Note("gone", Start, Start);

        // Read every ten minutes for two days; the other was read once.
        var now = Start;
        while (now < Start + TimeSpan.FromDays(2))
        {
            now += TimeSpan.FromMinutes(10);
            reads.Note("in use", now, now);
        }

        Assert.False(reads.TryGet("gone", out _));
        Assert.True(reads.TryGet("in use", out var last));
        Assert.Equal(now, last);
        Assert.Equal(1, reads.Count);
        Assert.Equal(TimeSpan.FromDays(1), RecentReads.Keep);
    }

    [Fact]
    public void The_old_notes_are_looked_for_once_an_hour_at_most()
    {
        var reads = new RecentReads<string, DateTimeOffset>(at => at);
        // The first note looks, and finds nothing old.
        reads.Note("old", Start, Start);
        var day = Start + RecentReads.Keep;

        // Within the hour after a look nothing is looked for.
        reads.Note("early", Start + RecentReads.LookEvery - Second, Start + RecentReads.LookEvery - Second);
        // The next look comes a second before the first note is a day old, and leaves it.
        reads.Note("next", day - Second, day - Second);
        Assert.True(reads.TryGet("old", out _));
        // A second later the note is a day old, but the last look was a second ago.
        reads.Note("just after", day, day);
        Assert.True(reads.TryGet("old", out _));

        reads.Note("an hour on", day + RecentReads.LookEvery, day + RecentReads.LookEvery);
        Assert.False(reads.TryGet("old", out _));
        Assert.False(reads.TryGet("early", out _));
        Assert.True(reads.TryGet("next", out _));
        Assert.Equal(TimeSpan.FromHours(1), RecentReads.LookEvery);
    }

    [Fact]
    public void How_old_a_note_is_is_told_by_the_time_of_its_read()
    {
        var reads = new RecentReads<string, (DateTimeOffset At, DateTimeOffset From)>(read => read.At);
        // What a read covered reaches far back; the read itself is new.
        reads.Note("covers a week", (Start, Start - TimeSpan.FromDays(7)), Start);
        reads.Note("read long ago", (Start - RecentReads.Keep, Start), Start);

        reads.Note("later", (Start + RecentReads.LookEvery, Start), Start + RecentReads.LookEvery);

        Assert.True(reads.TryGet("covers a week", out var kept));
        Assert.Equal(Start - TimeSpan.FromDays(7), kept.From);
        Assert.False(reads.TryGet("read long ago", out _));
    }

    [Fact]
    public void A_clock_that_was_set_back_keeps_the_notes_and_does_not_stop_the_looking()
    {
        var reads = new RecentReads<string, DateTimeOffset>(at => at);
        reads.Note("before", Start, Start);

        var back = Start - TimeSpan.FromDays(3);
        reads.Note("after", back, back);
        Assert.True(reads.TryGet("before", out _));

        // From the new time on, a day is a day again.
        reads.Note("later", back + RecentReads.Keep + RecentReads.LookEvery, back + RecentReads.Keep + RecentReads.LookEvery);
        Assert.False(reads.TryGet("after", out _));
        Assert.True(reads.TryGet("before", out _));
    }

    [Fact]
    public void Everything_can_be_forgotten_at_once()
    {
        var reads = new RecentReads<string, DateTimeOffset>(at => at);
        reads.Note("one", Start, Start);
        reads.Note("two", Start, Start);

        reads.Clear();

        Assert.Equal(0, reads.Count);
        Assert.False(reads.TryGet("one", out _));
    }

    [Fact]
    public async Task Notes_made_at_the_same_moment_are_all_kept()
    {
        var reads = new RecentReads<int, DateTimeOffset>(at => at);

        await Task.WhenAll(Enumerable.Range(0, 64).Select(i => Task.Run(() =>
        {
            for (var n = 0; n < 200; n++)
                reads.Note(i * 1000 + n, Start.AddHours(n % 5), Start.AddHours(n % 5));
        })));

        Assert.Equal(64 * 200, reads.Count);
    }
}
