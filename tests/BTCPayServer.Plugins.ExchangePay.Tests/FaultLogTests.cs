using BTCPayServer.Plugins.ExchangePay.Hosting;
using ExchangePay.Core.Tests;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>When a fault that a periodic job runs into again and again is worth a line in the log.</summary>
public sealed class FaultLogTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    [Fact]
    public void A_fault_is_news_when_it_starts_and_once_an_hour_while_it_lasts()
    {
        var clock = new FixedTime(Start);
        var faults = new FaultLog(clock);

        Assert.True(faults.IsNews("claim-1"));
        Assert.False(faults.IsNews("claim-1"));
        clock.Now += FaultLog.RemindAfter - Second;
        Assert.False(faults.IsNews("claim-1"));
        clock.Now += Second;
        Assert.True(faults.IsNews("claim-1"));
        // The hour counts from the last line, not from the first.
        clock.Now += FaultLog.RemindAfter - Second;
        Assert.False(faults.IsNews("claim-1"));
        Assert.Equal(TimeSpan.FromHours(1), FaultLog.RemindAfter);
    }

    [Fact]
    public void Faults_are_kept_apart_by_what_is_at_fault()
    {
        var faults = new FaultLog(new FixedTime(Start));

        Assert.True(faults.IsNews("claim-1"));
        Assert.True(faults.IsNews("claim-2"));
        Assert.True(faults.IsNews("Claim-1"));
        Assert.False(faults.IsNews("claim-2"));
    }

    [Fact]
    public void A_fault_that_is_over_is_news_when_it_comes_back()
    {
        var faults = new FaultLog(new FixedTime(Start));
        Assert.True(faults.IsNews("claim-1"));
        Assert.True(faults.IsNews("claim-2"));
        Assert.True(faults.IsNews("claim-3"));

        // The end of a fault that was logged is worth saying; the end of one nobody heard of is not.
        Assert.True(faults.Clear("claim-1"));
        Assert.False(faults.Clear("claim-1"));
        Assert.False(faults.Clear("never-at-fault"));
        Assert.True(faults.IsNews("claim-1"));

        // What the last run did not run into is over as well.
        faults.KeepOnly(new HashSet<string> { "claim-2" });
        Assert.False(faults.IsNews("claim-2"));
        Assert.True(faults.IsNews("claim-1"));
        Assert.True(faults.IsNews("claim-3"));
        faults.KeepOnly(new HashSet<string>());
        Assert.True(faults.IsNews("claim-2"));
    }

    [Fact]
    public void A_clock_that_was_set_back_does_not_keep_a_fault_quiet_for_longer()
    {
        var clock = new FixedTime(Start);
        var faults = new FaultLog(clock);
        Assert.True(faults.IsNews("claim-1"));

        clock.Now -= TimeSpan.FromDays(2);

        Assert.True(faults.IsNews("claim-1"));
        Assert.False(faults.IsNews("claim-1"));
        clock.Now += FaultLog.RemindAfter;
        Assert.True(faults.IsNews("claim-1"));
    }

    [Fact]
    public void What_a_line_that_only_counts_would_pass_over_is_listed_up_to_a_number_and_counted_beyond_it()
    {
        Assert.Equal("", FaultLog.Names([], 3));
        Assert.Equal("a", FaultLog.Names(["a"], 3));
        Assert.Equal("a, b, c", FaultLog.Names(["a", "b", "c"], 3));
        Assert.Equal("a, b, c, and 1 more", FaultLog.Names(["a", "b", "c", "d"], 3));
        Assert.Equal("a, and 4 more", FaultLog.Names(["a", "b", "c", "d", "e"], 1));
    }
}
