using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// After a server was down for long, a great many claims are due at the same moment. The releaser reads
/// them a page at a time, and a claim that has to stay for now does not keep the claims behind it.
/// </summary>
public sealed class ManyDueClaimsTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-a";
    private static readonly CancellationToken Cancel = CancellationToken.None;

    /// <summary>
    /// Claims like <paramref name="pattern"/>, each of an invoice and a part of the account of its own, so
    /// that all of them can be held at once. BTCPay Server knows none of the invoices.
    /// </summary>
    private async Task<List<ReservationData>> CopiesAsync(ReservationData pattern, string name, int count, Func<int, DateTimeOffset> releaseAt)
    {
        await using var db = await database.Factory.CreateDbContextAsync();
        var copies = new List<ReservationData>();
        for (var i = 1; i <= count; i++)
        {
            var copy = (ReservationData)db.Entry(pattern).CurrentValues.ToObject();
            copy.Id = $"{name}-{i:D5}";
            copy.InvoiceId = $"inv-{name}-{i:D5}";
            copy.BucketKey = $"{pattern.BucketKey}|{name}-{i:D5}";
            copy.LockKey = $"{pattern.LockKey}|{name}-{i:D5}";
            copy.ReleaseAt = releaseAt(i);
            copies.Add(copy);
        }
        db.Reservations.AddRange(copies);
        await db.SaveChangesAsync();
        return copies;
    }

    [Fact]
    public async Task One_run_gives_back_more_claims_than_it_reads_at_a_time()
    {
        var recording = new RecordingDatabase(database);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(recording));
        await host.AddAccountAsync(Store);
        var first = await host.ReserveAsync(Store, "inv-1");
        host.Invoices.Remove("inv-1");
        // Two full pages and a few more, many of them due at the very same moment.
        var count = ReservationReleaser.PageSize * 2 + 3;
        var copies = await CopiesAsync(first, "due", count, i => first.ReleaseAt.AddSeconds(-(i % 7)));
        host.Time.Now = first.ReleaseAt;
        recording.Clear();

        Assert.Equal(count + 1, await host.Releaser.RunAsync(Cancel));

        Assert.DoesNotContain(await host.AllReservationsAsync(), r => r.Active);
        // Three reads of what is due, none of them for more than a page.
        var reads = recording.Sent.Where(s => s.Text.Contains("\"ReleaseAt\" <=") && s.Text.TrimStart().StartsWith("SELECT", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, reads.Length);
        Assert.All(reads, read =>
        {
            Assert.Contains("LIMIT", read.Text);
            Assert.Contains(read.Parameters, p => p.Value is int limit && limit == ReservationReleaser.PageSize);
        });
        Assert.Equal(500, ReservationReleaser.PageSize);
        Assert.Empty(host.Logs.Of<ReservationReleaser>().Where(l => l.Level >= LogLevel.Warning));
        Assert.Equal(copies.Count, copies.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task A_run_whose_last_page_is_full_ends_with_a_read_that_finds_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var first = await host.ReserveAsync(Store, "inv-1");
        host.Invoices.Remove("inv-1");
        await CopiesAsync(first, "due", ReservationReleaser.PageSize - 1, i => first.ReleaseAt.AddSeconds(-i));
        host.Time.Now = first.ReleaseAt;

        Assert.Equal(ReservationReleaser.PageSize, await host.Releaser.RunAsync(Cancel));
        Assert.DoesNotContain(await host.AllReservationsAsync(), r => r.Active);
        Assert.Equal(0, await host.Releaser.RunAsync(Cancel));
    }

    [Fact]
    public async Task Claims_that_stay_due_do_not_keep_the_claims_behind_them()
    {
        FaultyInvoiceLookup? lookup = null;
        await using var host = await TestHost.CreateAsync(database, configure: services =>
        {
            lookup = new FaultyInvoiceLookup((IInvoiceLookup)services.Last(d => d.ServiceType == typeof(IInvoiceLookup)).ImplementationInstance!);
            services.AddSingleton<IInvoiceLookup>(lookup);
        });
        await host.AddAccountAsync(Store);
        var first = await host.ReserveAsync(Store, "inv-1");
        host.Invoices.Remove("inv-1");
        // More than a page of claims whose invoices cannot be read, due for longer than every other claim:
        // while a late payment can still count for them they stay, run after run.
        var stuck = await CopiesAsync(first, "stuck", ReservationReleaser.PageSize + 10, i => first.ReleaseAt.AddMinutes(-10).AddSeconds(i % 3));
        foreach (var claim in stuck)
            lookup!.Unreadable.Add(claim.InvoiceId);
        var behind = await CopiesAsync(first, "behind", 5, i => first.ReleaseAt.AddSeconds(-i));
        host.Time.Now = first.ReleaseAt;
        Assert.True(host.Now <= first.LateUntil);

        // The five behind them and the first claim.
        Assert.Equal(6, await host.Releaser.RunAsync(Cancel));

        var rows = await host.AllReservationsAsync();
        Assert.Equal(stuck.Select(c => c.Id).Order(StringComparer.Ordinal), rows.Where(r => r.Active).Select(r => r.Id).Order(StringComparer.Ordinal));
        Assert.All(behind, claim => Assert.False(rows.Single(r => r.Id == claim.Id).Active));

        // Three of them by name, twenty listed, and the others counted: the names of those are not kept.
        var errors = host.Logs.Of<ReservationReleaser>().Where(l => l.Level == LogLevel.Error).ToArray();
        Assert.Equal(ReservationReleaser.MaxFaultLines + 1, errors.Length);
        var more = stuck.Count - ReservationReleaser.MaxFaultLines;
        Assert.StartsWith($"{more} more claim(s) could not be dealt with in this run and stay as they are for now: invoice inv-stuck-", errors[^1].Message);
        Assert.EndsWith($", and {more - ReservationReleaser.MaxFaultNames} more. They are tried again with every run, and what went wrong with each of them is logged at debug level.", errors[^1].Message);
        Assert.Equal(ReservationReleaser.MaxFaultNames, errors[^1].Message.Split("invoice inv-stuck-").Length - 1);
        Assert.Equal(more, host.Logs.Of<ReservationReleaser>().Count(l => l.Level == LogLevel.Debug));

        // The next run finds only those that stay, and none of them is news.
        host.Advance(ReservationReleaser.Interval);
        Assert.Equal(0, await host.Releaser.RunAsync(Cancel));
        Assert.Equal(ReservationReleaser.MaxFaultLines + 1, host.Logs.Of<ReservationReleaser>().Count(l => l.Level == LogLevel.Error));
        Assert.Equal(stuck.Count, (await host.AllReservationsAsync()).Count(r => r.Active));
    }

    [Fact]
    public async Task A_page_starts_right_after_the_last_claim_of_the_page_before()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var first = await host.ReserveAsync(Store, "inv-1");
        // Seven claims in three moments: the place a page ends at is told by the time and, among those
        // of one moment, by the id.
        await CopiesAsync(first, "due", 6, i => first.ReleaseAt.AddSeconds(-(i % 3)));
        host.Time.Now = first.ReleaseAt;

        var whole = await host.Reservations.GetDueAsync(null, 100, Cancel);
        Assert.Equal(7, whole.Count);
        Assert.Equal(whole.OrderBy(r => r.ReleaseAt).ThenBy(r => r.Id, StringComparer.Ordinal).Select(r => r.Id), whole.Select(r => r.Id));

        var paged = new List<string>();
        DuePosition? after = null;
        while (true)
        {
            var page = await host.Reservations.GetDueAsync(after, 2, Cancel);
            paged.AddRange(page.Select(r => r.Id));
            if (page.Count < 2)
                break;
            after = new DuePosition(page[^1].ReleaseAt, page[^1].Id);
        }
        Assert.Equal(whole.Select(r => r.Id), paged);

        // What is not due yet is on no page.
        host.Time.Now = first.ReleaseAt.AddSeconds(-1);
        Assert.Equal(4, (await host.Reservations.GetDueAsync(null, 100, Cancel)).Count);
    }
}
