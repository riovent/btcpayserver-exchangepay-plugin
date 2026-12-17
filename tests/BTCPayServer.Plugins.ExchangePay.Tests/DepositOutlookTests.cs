using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What the pages say the server still does by itself about a deposit of an invoice
/// (<see cref="DepositOutlook"/>) is what the watcher does: which missing payments it still tries to write
/// and which accounts it reads for which stretch.
/// </summary>
public sealed class DepositOutlookTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string StoreA = "store-outlook-a";
    private const string StoreB = "store-outlook-b";
    private const string StoreC = "store-outlook-c";
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    /// <summary>A deposit the rules gave to an invoice of its own, which BTCPay Server stopped watching right after.</summary>
    private async Task<DepositData> CreditedAsync(TestHost host, string store, TestAccount account, string id, DepositState state)
    {
        var reservation = await host.ReserveAsync(store, "inv-" + id);
        account.Exchange.Put(host.Deposit(id, 40m, state: state));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        var deposit = await host.DepositAsync(id);
        Assert.Equal("inv-" + id, deposit.InvoiceId);
        await EndAsync(host, reservation.Id);
        return deposit;
    }

    /// <summary>The invoice ran out and BTCPay Server stopped watching it a while ago.</summary>
    private async Task EndAsync(TestHost host, string reservationId)
    {
        await host.Reservations.ReleaseAsync(reservationId);
        var over = host.Now - TimeSpan.FromHours(1);
        await using var db = database.CreateContext();
        await db.Reservations.Where(r => r.Id == reservationId).ExecuteUpdateAsync(s => s.SetProperty(r => r.LateUntil, over));
    }

    private async Task DateAsync(string depositId, DateTimeOffset? timestamp = null, DateTimeOffset? firstSeen = null)
    {
        await using var db = database.CreateContext();
        if (timestamp is { } dated)
            await db.Deposits.Where(d => d.DepositId == depositId).ExecuteUpdateAsync(s => s.SetProperty(d => d.Timestamp, dated));
        if (firstSeen is { } seen)
            await db.Deposits.Where(d => d.DepositId == depositId).ExecuteUpdateAsync(s => s.SetProperty(d => d.FirstSeen, seen));
    }

    private static DateTimeOffset Arrived(DepositData deposit) => deposit.Timestamp < deposit.FirstSeen ? deposit.Timestamp : deposit.FirstSeen;

    /// <summary>
    /// Holds what the pages say about every stored deposit against what the watcher is about to do, and
    /// returns what the pages say, by the exchange's id of the deposit.
    /// </summary>
    private static async Task<Dictionary<string, DepositOutlook>> SameAsTheWatcherAsync(TestHost host)
    {
        var rows = await host.AllDepositsAsync();
        var outlooks = await host.DepositQueries.OutlookAsync(rows);
        var targets = (await host.Watcher.LoadTargetsAsync()).ToDictionary(t => t.AccountKey, StringComparer.Ordinal);
        var tried = (await host.Deposits.ListOwedAsync(host.Now - DepositFollowPolicy.FollowLimit)).Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var outlook = outlooks[row.Id];
            var target = targets.GetValueOrDefault(row.AccountKey);
            // The read for the invoices that can still be paid on the account returns the deposit.
            var withInvoices = target is not null && target.Assets.Contains(row.Asset) &&
                               Arrived(row) >= target.From - DepositAttributor.ClockSkew;
            // The read for the deposits that are not finished returns it.
            var followed = target?.Unfinished is { } window && window.Assets.Contains(row.Asset) && Arrived(row) >= window.From;
            switch (outlook.Need)
            {
                case DepositNeed.Nothing:
                    Assert.Equal(DepositOutlook.Nothing, outlook);
                    Assert.DoesNotContain(row.Id, tried);
                    break;
                case DepositNeed.Payment:
                    Assert.True(tried.Contains(row.Id) == outlook.Until is not null, row.DepositId);
                    Assert.True(withInvoices == outlook.WithInvoiceReads, row.DepositId);
                    break;
                default:
                    Assert.DoesNotContain(row.Id, tried);
                    Assert.True(withInvoices == outlook.WithInvoiceReads, row.DepositId);
                    Assert.True((withInvoices || followed) == outlook.ByItself, row.DepositId);
                    Assert.True(outlook.Until is null || withInvoices || followed, row.DepositId);
                    break;
            }
            Assert.Equal(outlook.Until is null && outlook.Need != DepositNeed.Nothing, outlook.LeftAlone is not null);
        }
        // What a page counts in the database is what is worked out here for one deposit at a time.
        foreach (var store in rows.Where(r => r.StoreId is not null).GroupBy(r => r.StoreId!, StringComparer.Ordinal))
        foreach (var need in Enum.GetValues<DepositNeed>())
        {
            var leftAlone = store.Count(r => outlooks[r.Id].Need == need && outlooks[r.Id].LeftAlone is not null);
            Assert.Equal(leftAlone, await host.DepositQueries.CountLeftAloneAsync(store.Key, need));
        }
        return rows.ToDictionary(r => r.DepositId, r => outlooks[r.Id], StringComparer.Ordinal);
    }

    [Fact]
    public async Task The_pages_say_what_the_watcher_does_about_a_deposit_of_an_invoice()
    {
        await using var host = await TestHost.CreateAsync(database);
        var a = await host.AddAccountAsync(StoreA);
        var b = await host.AddAccountAsync(StoreB);
        var c = await host.AddAccountAsync(StoreC);
        await CreditedAsync(host, StoreA, a, "unfinished", DepositState.Processing);
        await CreditedAsync(host, StoreA, a, "unfinished-old", DepositState.Processing);
        await CreditedAsync(host, StoreA, a, "unfinished-dated-back", DepositState.Held);
        await CreditedAsync(host, StoreA, a, "paid", DepositState.Settled);
        await CreditedAsync(host, StoreB, b, "no-key", DepositState.Pending);
        await CreditedAsync(host, StoreC, c, "unfinished-dated", DepositState.Processing);
        // A deposit nobody owns, for which the server does nothing.
        host.Advance(5 * Minute);
        c.Exchange.Put(host.Deposit("stray", 7m));
        await host.Reader.ReadAsync(new HistoryRead(c.AccountKey, host.Now.AddMinutes(-1), host.Now, ["USDT"]));
        Assert.Null((await host.DepositAsync("stray")).InvoiceId);
        // From here on BTCPay Server takes no payment, and no account is read again: a read that returns a
        // deposit of an invoice would write the payment that is missing.
        host.Payments.Failure = new InvalidOperationException("The database is not available.");
        await CreditedAsync(host, StoreA, a, "unwritten", DepositState.Settled);
        await CreditedAsync(host, StoreA, a, "unwritten-old", DepositState.Failed);
        await CreditedAsync(host, StoreB, b, "unwritten-no-key", DepositState.Settled);
        host.Payments.Failure = null;
        await host.AccountMarks.MarkErrorAsync(b.View.Id, "The key was refused.", true);

        var now = host.Now + Minute;
        await DateAsync("unfinished-old", now - 15 * Day, now - 15 * Day);
        await DateAsync("unwritten-old", now - 15 * Day, now - 15 * Day);
        await DateAsync("unfinished-dated-back", timestamp: now - 31 * Day);
        await DateAsync("unfinished-dated", timestamp: now - 25 * Day);
        // An invoice of twenty days ago can still be paid on the first account.
        var open = await host.ReserveAsync(StoreA, "inv-open");
        await using (var db = database.CreateContext())
            await db.Reservations.Where(r => r.Id == open.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.From, now - 20 * Day));
        host.Time.Now = now;
        var stored = (await host.AllDepositsAsync()).ToDictionary(d => d.DepositId, StringComparer.Ordinal);
        DateTimeOffset Limit(string id) => stored[id].FirstSeen + DepositFollowPolicy.FollowLimit;

        var says = await SameAsTheWatcherAsync(host);

        Assert.Equal(new DepositOutlook(DepositNeed.Read, Limit("unfinished"), true, null), says["unfinished"]);
        Assert.Equal(new DepositOutlook(DepositNeed.Read, null, true, DepositLeftAlone.FirstReadTooLongAgo), says["unfinished-old"]);
        Assert.Equal(new DepositOutlook(DepositNeed.Read, null, false, DepositLeftAlone.DatedTooFarBack), says["unfinished-dated-back"]);
        Assert.Equal(new DepositOutlook(DepositNeed.Read, null, false, DepositLeftAlone.NoWorkingKey), says["no-key"]);
        // Followed until the exchange's date is out of the reads' reach, which comes first here.
        Assert.Equal(new DepositOutlook(DepositNeed.Read, now + 5 * Day, false, null), says["unfinished-dated"]);
        Assert.Equal(new DepositOutlook(DepositNeed.Payment, Limit("unwritten"), true, null), says["unwritten"]);
        Assert.Equal(new DepositOutlook(DepositNeed.Payment, null, true, DepositLeftAlone.FirstReadTooLongAgo), says["unwritten-old"]);
        // Writing a payment from what is stored needs no key.
        Assert.Equal(new DepositOutlook(DepositNeed.Payment, Limit("unwritten-no-key"), false, null), says["unwritten-no-key"]);
        Assert.Equal(DepositOutlook.Nothing, says["paid"]);
        Assert.Equal(DepositOutlook.Nothing, says["stray"]);
        // The pages count the ones the watcher leaves alone: two that wait for a read and one that waits for its payment.
        Assert.Equal((2, 1, 0), (await host.DepositQueries.CountLeftAloneAsync(StoreA, DepositNeed.Read),
            await host.DepositQueries.CountLeftAloneAsync(StoreA, DepositNeed.Payment), await host.DepositQueries.CountLeftAloneAsync(StoreA, DepositNeed.Nothing)));
        Assert.Equal((1, 0), (await host.DepositQueries.CountLeftAloneAsync(StoreB, DepositNeed.Read), await host.DepositQueries.CountLeftAloneAsync(StoreB, DepositNeed.Payment)));
        Assert.Equal(0, await host.DepositQueries.CountLeftAloneAsync(StoreC, DepositNeed.Read));

        // The last invoice that could be paid there is over: only the server's own follow is left.
        await EndAsync(host, open.Id);
        host.Advance(Minute);

        says = await SameAsTheWatcherAsync(host);

        Assert.Equal(new DepositOutlook(DepositNeed.Read, Limit("unfinished"), false, null), says["unfinished"]);
        Assert.Equal(new DepositOutlook(DepositNeed.Read, null, false, DepositLeftAlone.FirstReadTooLongAgo), says["unfinished-old"]);
        Assert.False(says["unfinished-old"].ByItself);
        Assert.Equal(new DepositOutlook(DepositNeed.Payment, Limit("unwritten"), false, null), says["unwritten"]);
        Assert.Equal(new DepositOutlook(DepositNeed.Payment, null, false, DepositLeftAlone.FirstReadTooLongAgo), says["unwritten-old"]);
        Assert.False(says["unwritten-old"].ByItself);

        // The key is saved again and works: the deposit on that account is followed like the others.
        await using (var db = database.CreateContext())
            await db.Accounts.Where(x => x.Id == b.View.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.AuthFailedAt, (DateTimeOffset?)null));
        host.Advance(Minute);

        says = await SameAsTheWatcherAsync(host);

        Assert.Equal(new DepositOutlook(DepositNeed.Read, Limit("no-key"), false, null), says["no-key"]);
    }

    [Theory]
    [InlineData(DepositState.Processing, false)]
    [InlineData(DepositState.Processing, true)]
    [InlineData(DepositState.Settled, false)]
    [InlineData(DepositState.Settled, true)]
    public async Task The_time_the_pages_name_ends_when_the_watcher_stops(DepositState state, bool over)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(StoreA);
        // A settled deposit whose payment was not written, or one the exchange has not finished.
        host.Payments.Failure = state == DepositState.Settled ? new InvalidOperationException("The database is not available.") : null;
        await CreditedAsync(host, StoreA, account, "dep-1", state);
        host.Payments.Failure = null;
        host.Advance(Minute);
        // First read exactly the watcher's limit ago, or a moment less.
        var firstSeen = host.Now - DepositFollowPolicy.FollowLimit + (over ? TimeSpan.Zero : Tick);
        await DateAsync("dep-1", firstSeen, firstSeen);

        var says = (await SameAsTheWatcherAsync(host))["dep-1"];

        Assert.Equal(over ? null : firstSeen + DepositFollowPolicy.FollowLimit, says.Until);
        Assert.Equal(over ? DepositLeftAlone.FirstReadTooLongAgo : null, says.LeftAlone);
        Assert.Equal(!over, says.ByItself);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deposit_dated_further_back_than_the_watcher_reaches_is_said_to_be_left_alone(bool beyond)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(StoreA);
        await CreditedAsync(host, StoreA, account, "dep-1", DepositState.Processing);
        host.Advance(Minute);
        var dated = host.Now - DepositFollowPolicy.FollowReach - (beyond ? Tick : TimeSpan.Zero);
        await DateAsync("dep-1", timestamp: dated);

        var says = (await SameAsTheWatcherAsync(host))["dep-1"];

        Assert.Equal(beyond ? null : dated + DepositFollowPolicy.FollowReach, says.Until);
        Assert.Equal(beyond ? DepositLeftAlone.DatedTooFarBack : null, says.LeftAlone);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_read_for_an_invoice_is_named_only_when_it_reaches_back_to_the_deposit(bool reached)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(StoreA);
        await CreditedAsync(host, StoreA, account, "dep-1", DepositState.Processing);
        host.Advance(Minute);
        var deposit = await host.DepositAsync("dep-1");
        var open = await host.ReserveAsync(StoreA, "inv-open");
        // The read for an invoice starts the clock tolerance before the invoice asked for its payment.
        var from = Arrived(deposit) + DepositAttributor.ClockSkew + (reached ? TimeSpan.Zero : Tick);
        await using (var db = database.CreateContext())
            await db.Reservations.Where(r => r.Id == open.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.From, from));

        var says = (await SameAsTheWatcherAsync(host))["dep-1"];

        Assert.Equal(new DepositOutlook(DepositNeed.Read, deposit.FirstSeen + DepositFollowPolicy.FollowLimit, reached, null), says);
    }

    [Fact]
    public async Task A_deposit_the_server_no_longer_follows_is_not_said_to_be_followed_when_a_read_for_another_one_reaches_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(StoreA);
        await CreditedAsync(host, StoreA, account, "old", DepositState.Processing);
        await CreditedAsync(host, StoreA, account, "dated", DepositState.Processing);
        var now = host.Now + Minute;
        await DateAsync("old", now - 15 * Day, now - 15 * Day);
        await DateAsync("dated", timestamp: now - 25 * Day);
        host.Time.Now = now;
        var rows = await host.AllDepositsAsync();

        var says = await host.DepositQueries.OutlookAsync(rows);

        // The account is read from 25 days back for the second deposit, which happens to return the first.
        var target = Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.Equal(now - 25 * Day, target.Unfinished!.From);
        var old = rows.Single(r => r.DepositId == "old");
        Assert.Equal(new DepositOutlook(DepositNeed.Read, null, false, DepositLeftAlone.FirstReadTooLongAgo), says[old.Id]);
        // What the page says is that no read is made for its sake. A read that returns it still counts.
        account.Exchange.Put(host.Deposit("old", 40m, timestamp: old.Timestamp));
        account.Exchange.Put(host.Deposit("dated", 40m, state: DepositState.Processing, timestamp: now - 25 * Day));
        host.Advance(DepositFollowPolicy.FollowInterval);
        await host.WatchAsync();
        Assert.Equal(DepositState.Settled, (await host.DepositAsync("old")).State);
        Assert.Equal(DepositOutlook.Nothing, (await host.DepositQueries.OutlookAsync([await host.DepositAsync("old")]))[old.Id]);
    }

    [Fact]
    public async Task The_lists_ask_the_database_what_the_pages_work_out_for_one_deposit()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(StoreA);
        var template = await CreditedAsync(host, StoreA, account, "template", DepositState.Settled);
        // Every state, with and without an invoice, with every payment on record and with none.
        await using (var db = database.CreateContext())
        {
            var n = 0;
            foreach (var state in Enum.GetValues<DepositState>())
            foreach (var owned in new[] { false, true })
            foreach (var status in new RecordedPaymentStatus?[] { null, RecordedPaymentStatus.Settled, RecordedPaymentStatus.Processing, RecordedPaymentStatus.Unaccounted })
            {
                if (!owned && status is not null)
                    continue;
                n++;
                var row = (DepositData)db.Entry(template).CurrentValues.ToObject();
                row.Id = $"row-{n}";
                row.DepositId = $"copy-{n}";
                row.State = state;
                row.InvoiceId = owned ? template.InvoiceId : null;
                row.StoreId = owned ? template.StoreId : null;
                row.PaymentId = status is null ? null : $"payment-{n}";
                row.PaymentStatus = status?.ToString();
                db.Deposits.Add(row);
            }
            await db.SaveChangesAsync();
        }
        var rows = await host.AllDepositsAsync();
        Assert.Equal(26, rows.Count);

        foreach (var need in Enum.GetValues<DepositNeed>())
        {
            var expected = rows.Where(r => DepositOutlook.NeedOf(r) == need).Select(r => r.Id).Order().ToArray();
            Assert.NotEmpty(expected);

            var listed = await host.DepositQueries.ListAsync(StoreA, new DepositFilter { Need = need, Take = DepositQueries.MaxPageSize });

            Assert.Equal(expected, listed.Select(r => r.Id).Order());
            Assert.Equal(expected.Length, await host.DepositQueries.CountAsync(StoreA, new DepositFilter { Need = need }));
        }
    }

    private static DepositData Row(DepositState state, string? invoiceId = "inv-1", string? paymentId = "pay-1",
        RecordedPaymentStatus? status = null) => new()
    {
        Id = "row-1",
        AccountKey = "binance:uid-1",
        Asset = "USDT",
        State = state,
        InvoiceId = invoiceId,
        PaymentId = paymentId,
        PaymentStatus = paymentId is null ? null : (status ?? DepositPaymentMapping.ToPaymentStatus(state)).ToString(),
        Timestamp = TestHost.Start,
        FirstSeen = TestHost.Start
    };

    [Theory]
    // Nobody owns it: a person decides, the server does nothing.
    [InlineData(DepositState.Settled, false, false, null, DepositNeed.Nothing)]
    [InlineData(DepositState.Processing, false, false, null, DepositNeed.Nothing)]
    // Final, with the payment its state calls for.
    [InlineData(DepositState.Settled, true, true, RecordedPaymentStatus.Settled, DepositNeed.Nothing)]
    [InlineData(DepositState.Failed, true, true, RecordedPaymentStatus.Unaccounted, DepositNeed.Nothing)]
    // Final, no payment on record: written from what is stored.
    [InlineData(DepositState.Settled, true, false, null, DepositNeed.Payment)]
    [InlineData(DepositState.Failed, true, false, null, DepositNeed.Payment)]
    // Not finished, with or without a payment: only a read helps.
    [InlineData(DepositState.Pending, true, false, null, DepositNeed.Read)]
    [InlineData(DepositState.Processing, true, true, RecordedPaymentStatus.Processing, DepositNeed.Read)]
    [InlineData(DepositState.Held, true, true, RecordedPaymentStatus.Processing, DepositNeed.Read)]
    // Final, and the payment on record says something else.
    [InlineData(DepositState.Settled, true, true, RecordedPaymentStatus.Processing, DepositNeed.Read)]
    [InlineData(DepositState.Settled, true, true, RecordedPaymentStatus.Unaccounted, DepositNeed.Read)]
    [InlineData(DepositState.Failed, true, true, RecordedPaymentStatus.Processing, DepositNeed.Read)]
    [InlineData(DepositState.Failed, true, true, RecordedPaymentStatus.Settled, DepositNeed.Read)]
    public void What_a_deposit_waits_for(DepositState state, bool owned, bool paid, RecordedPaymentStatus? status, DepositNeed need)
    {
        var row = Row(state, owned ? "inv-1" : null, paid ? "pay-1" : null, status);

        Assert.Equal(need, DepositOutlook.NeedOf(row));
        Assert.Equal(need, DepositOutlook.Of(row, TestHost.Start, true, null).Need);
        if (need == DepositNeed.Nothing)
            Assert.Equal(DepositOutlook.Nothing, DepositOutlook.Of(row, TestHost.Start, true, new InvoiceReads(new HashSet<string> { "USDT" }, TestHost.Start)));
    }

    [Fact]
    public void A_read_for_invoices_counts_only_for_its_own_assets_and_with_a_working_key()
    {
        var row = Row(DepositState.Processing);
        var now = TestHost.Start + Day;
        var usdt = new InvoiceReads(new HashSet<string> { "USDT" }, TestHost.Start);

        Assert.True(DepositOutlook.Of(row, now, true, usdt).WithInvoiceReads);
        Assert.False(DepositOutlook.Of(row, now, true, new InvoiceReads(new HashSet<string> { "USDC" }, TestHost.Start)).WithInvoiceReads);
        Assert.False(DepositOutlook.Of(row, now, true, null).WithInvoiceReads);
        // Without a key the account is not read at all, whatever waits there.
        Assert.Equal(new DepositOutlook(DepositNeed.Read, null, false, DepositLeftAlone.NoWorkingKey), DepositOutlook.Of(row, now, false, usdt));
        // A payment that is missing is written from what is stored, with or without a key.
        var unwritten = Row(DepositState.Settled, paymentId: null);
        Assert.Equal(new DepositOutlook(DepositNeed.Payment, TestHost.Start + DepositFollowPolicy.FollowLimit, false, null),
            DepositOutlook.Of(unwritten, now, false, usdt));
    }
}
