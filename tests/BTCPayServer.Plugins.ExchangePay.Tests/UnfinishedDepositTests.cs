using System.Net;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Matching;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// A deposit that was credited to an invoice before the exchange had finished it is followed until the
/// exchange finishes it, also after BTCPay Server stopped watching the invoice: by whom, how often, for
/// which stretch of the history and for how long.
/// </summary>
public sealed class UnfinishedDepositTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-unfinished";
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan WindowMargin = DepositAttributor.ClockSkew + HistoryRead.Margin;

    private static int Reads(TestAccount account) => account.Exchange.DepositQueries.Count;

    /// <summary>A deposit the rules credited to an invoice that waited on the account.</summary>
    private static async Task<DepositData> CreditedAsync(TestHost host, TestAccount account, string invoiceId, string id,
        DepositState state, string store = Store, string asset = "USDT")
    {
        await host.ReserveAsync(store, invoiceId, asset);
        account.Exchange.Put(host.Deposit(id, 40m, asset, state: state));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        var deposit = await host.DepositAsync(id);
        Assert.Equal(invoiceId, deposit.InvoiceId);
        return deposit;
    }

    /// <summary>Every invoice ran out and BTCPay Server stopped watching it this very moment.</summary>
    private static async Task StopWatchingAsync(TestHost host)
    {
        var reservations = await host.AllReservationsAsync();
        foreach (var reservation in reservations.Where(r => r.ReleasedAt is null))
            await host.Reservations.ReleaseAsync(reservation.Id);
        var end = reservations.Max(r => r.LateUntil);
        if (end > host.Now)
            host.Time.Now = end;
    }

    /// <summary>The exchange reports the deposit in another state, everything else as before.</summary>
    private static void Report(TestHost host, TestAccount account, DepositData deposit, DepositState state) =>
        account.Exchange.Put(host.Deposit(deposit.DepositId, deposit.Amount, deposit.Asset, state: state, timestamp: deposit.Timestamp));

    // ---- What following does ------------------------------------------------------------------------

    [Theory]
    [InlineData(DepositState.Pending)]
    [InlineData(DepositState.Processing)]
    [InlineData(DepositState.Held)]
    public async Task A_deposit_the_exchange_finishes_after_the_late_window_settles_its_payment_by_itself(DepositState credited)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", credited);
        Assert.Equal(RecordedPaymentStatus.Processing, host.Payments.Single().Status);
        await StopWatchingAsync(host);

        // BTCPay Server no longer watches the invoice, and the account is still read: the exchange is not done.
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(RecordedPaymentStatus.Processing, host.Payments.Single().Status);
        Report(host, account, deposit, DepositState.Settled);
        host.Advance(DepositFollowPolicy.FollowInterval);
        Assert.Equal(1, await host.WatchAsync());

        var payment = host.Payments.Single();
        Assert.Equal(RecordedPaymentStatus.Settled, payment.Status);
        Assert.Equal("inv-1", payment.InvoiceId);
        Assert.Equal(40m, payment.Amount);
        Assert.Equal(DepositState.Settled, payment.Details.State);
        // The payment was changed, never written a second time.
        Assert.Equal(1, host.Payments.AddCalls);
        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Updated[^1].Status);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Settled, row.State);
        Assert.Equal("Settled", row.PaymentStatus);
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Contains(host.Logs.Of<DepositWatcher>(), l => l.Message.Contains("0 payment(s) recorded, 1 updated"));

        // Nothing is left to ask about: the account is left alone.
        var reads = Reads(account);
        Assert.Empty(await host.Watcher.LoadTargetsAsync());
        host.Advance(TimeSpan.FromHours(6));
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(reads, Reads(account));
    }

    [Fact]
    public async Task A_deposit_the_exchange_rejects_after_the_late_window_no_longer_counts()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Held);
        await StopWatchingAsync(host);
        await host.WatchAsync();

        Report(host, account, deposit, DepositState.Failed);
        host.Advance(DepositFollowPolicy.FollowInterval);
        Assert.Equal(1, await host.WatchAsync());

        var payment = host.Payments.Single();
        Assert.Equal(RecordedPaymentStatus.Unaccounted, payment.Status);
        Assert.Equal(DepositState.Failed, payment.Details.State);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Failed, row.State);
        Assert.Equal("Unaccounted", row.PaymentStatus);
        // It stays the invoice's deposit, as a payment that does not count.
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Empty(await host.Watcher.LoadTargetsAsync());
        host.Advance(TimeSpan.FromHours(6));
        Assert.Equal(0, await host.WatchAsync());
    }

    [Fact]
    public async Task A_deposit_that_is_still_open_changes_nothing_however_often_it_is_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Pending);
        await StopWatchingAsync(host);

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(1, await host.WatchAsync());
            host.Advance(DepositFollowPolicy.FollowInterval);
        }

        Assert.Equal(1, host.Payments.AddCalls);
        Assert.Equal(0, host.Payments.UpdateCalls);
        Assert.Equal(RecordedPaymentStatus.Processing, host.Payments.Single().Status);
        Assert.Equal(DepositState.Pending, (await host.DepositAsync("dep-1")).State);
    }

    [Fact]
    public async Task A_payment_that_could_not_be_brought_up_to_date_is_followed_until_it_is()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Processing);
        await StopWatchingAsync(host);
        await host.WatchAsync();

        // The exchange finishes the deposit while BTCPay Server's database can't be written.
        Report(host, account, deposit, DepositState.Settled);
        host.Payments.Failure = new InvalidOperationException("The database is not available.");
        host.Advance(DepositFollowPolicy.FollowInterval);
        Assert.Equal(1, await host.WatchAsync());
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Settled, row.State);
        Assert.Equal("Processing", row.PaymentStatus);
        Assert.Equal(RecordedPaymentStatus.Processing, host.Payments.Single().Status);

        // The deposit is final now, its payment is not: the account is read again.
        host.Payments.Failure = null;
        Assert.Single(await host.Watcher.LoadTargetsAsync());
        host.Advance(DepositFollowPolicy.FollowInterval);
        Assert.Equal(1, await host.WatchAsync());

        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);
        Assert.Equal("Settled", (await host.DepositAsync("dep-1")).PaymentStatus);
        Assert.Empty(await host.Watcher.LoadTargetsAsync());
    }

    [Theory]
    // The exchange takes a settled deposit back: the payment must stop counting.
    [InlineData(DepositState.Settled, DepositState.Failed, RecordedPaymentStatus.Unaccounted)]
    // The exchange settles a deposit it had rejected: the payment must count.
    [InlineData(DepositState.Failed, DepositState.Settled, RecordedPaymentStatus.Settled)]
    public async Task A_payment_that_is_not_what_a_finished_deposit_calls_for_is_followed_until_it_is(
        DepositState credited, DepositState later, RecordedPaymentStatus wanted)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", credited);
        var before = host.Payments.Single().Status;

        // The exchange changes its mind while BTCPay Server's database can't be written, and the invoice
        // stops being watched before that is over.
        Report(host, account, deposit, later);
        host.Payments.Failure = new InvalidOperationException("The database is not available.");
        host.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(1, await host.WatchAsync());
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(later, row.State);
        Assert.Equal(before.ToString(), row.PaymentStatus);
        await StopWatchingAsync(host);
        host.Payments.Failure = null;

        // The deposit is final and its payment says something else: the account is read for it.
        Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.Equal(1, await host.WatchAsync());

        Assert.Equal(wanted, host.Payments.Single().Status);
        Assert.Equal(wanted.ToString(), (await host.DepositAsync("dep-1")).PaymentStatus);
        Assert.Empty(await host.Watcher.LoadTargetsAsync());
        host.Advance(TimeSpan.FromHours(6));
        Assert.Equal(0, await host.WatchAsync());
    }

    // ---- Which accounts -----------------------------------------------------------------------------

    [Fact]
    public async Task An_account_whose_credited_deposits_are_all_final_is_not_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var settled = await host.AddAccountAsync(Store);
        await CreditedAsync(host, settled, "inv-1", "dep-settled", DepositState.Settled);
        var failed = await host.AddAccountAsync(Store);
        await CreditedAsync(host, failed, "inv-2", "dep-failed", DepositState.Failed);
        var idle = await host.AddAccountAsync(Store);
        await StopWatchingAsync(host);
        var reads = (Reads(settled), Reads(failed), Reads(idle));

        Assert.Empty(await host.Watcher.LoadTargetsAsync());
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(0, await host.WatchAsync());
            host.Advance(TimeSpan.FromHours(3));
        }

        Assert.Equal(reads, (Reads(settled), Reads(failed), Reads(idle)));
        Assert.Equal(0, Reads(idle));
    }

    [Fact]
    public async Task Only_the_account_with_the_unfinished_deposit_is_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var open = await host.AddAccountAsync(Store);
        await CreditedAsync(host, open, "inv-1", "dep-open", DepositState.Pending);
        var done = await host.AddAccountAsync(Store);
        await CreditedAsync(host, done, "inv-2", "dep-done", DepositState.Settled);
        await StopWatchingAsync(host);
        var before = Reads(done);

        var target = Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.Equal(1, await host.WatchAsync());

        Assert.Equal(open.AccountKey, target.AccountKey);
        Assert.False(target.Waiting);
        Assert.Equal(before, Reads(done));
    }

    [Fact]
    public async Task A_deposit_no_invoice_owns_does_not_cause_reads()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        // Found by a read a person asked for, on an account no invoice waits on.
        account.Exchange.Put(host.Deposit("dep-stray", 25m, state: DepositState.Pending));
        account.Exchange.Put(host.Deposit("dep-aside", 30m, state: DepositState.Processing));
        account.Exchange.Put(host.Deposit("dep-held", 35m, state: DepositState.Held));
        await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"]));
        var aside = await host.DepositAsync("dep-aside");
        Assert.True(await host.DepositDecisions.SetAsideAsync(Store, aside.Id, true));
        Assert.All(await host.AllDepositsAsync(), d => Assert.Null(d.InvoiceId));
        Assert.NotNull((await host.DepositAsync("dep-aside")).SetAsideAt);

        Assert.Empty(await host.Watcher.LoadTargetsAsync());
        for (var i = 0; i < 4; i++)
        {
            host.Advance(DepositFollowPolicy.FollowInterval);
            Assert.Equal(0, await host.WatchAsync());
        }

        Assert.Equal(1, Reads(account));
        Assert.Empty(host.Payments.Payments);
    }

    [Fact]
    public async Task An_account_whose_key_was_rejected_is_not_read_until_the_key_is_saved_again()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Pending);
        await StopWatchingAsync(host);
        account.Exchange.FailNextRead(new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key."));

        Assert.Equal(1, await host.WatchAsync());
        Assert.NotNull((await host.AccountRowAsync(account.Id)).AuthFailedAt);
        var reads = Reads(account);

        Assert.Empty(await host.Watcher.LoadTargetsAsync());
        foreach (var wait in new[] { DepositFollowPolicy.FollowInterval, DepositWatcher.MaxBackoff, TimeSpan.FromHours(20) })
        {
            host.Advance(wait);
            host.Watcher.RequestRead(account.AccountKey, TimeSpan.Zero);
            Assert.Equal(0, await host.WatchAsync());
        }
        Assert.Equal(reads, Reads(account));

        // The merchant saves the account again: the deposit is asked about at once.
        Report(host, account, deposit, DepositState.Settled);
        Assert.True((await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Label = "Checked" })).Ok);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);
    }

    [Fact]
    public async Task An_account_that_was_removed_is_not_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Pending);
        await StopWatchingAsync(host);
        Assert.Single(await host.Watcher.LoadTargetsAsync());
        var reads = Reads(account);

        Assert.True((await host.Accounts.DeleteAsync(Store, account.Id)).Ok);

        Assert.Empty(await host.Watcher.LoadTargetsAsync());
        host.Advance(DepositFollowPolicy.FollowInterval);
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(reads, Reads(account));
    }

    [Fact]
    public async Task An_exchange_account_two_stores_connected_is_read_through_the_key_that_still_works()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountAsync(Store, uid: "4242");
        host.Advance(Second);
        var second = await host.AddAccountAsync("store-other", uid: "4242");
        var deposit = await CreditedAsync(host, first, "inv-1", "dep-1", DepositState.Pending);
        await StopWatchingAsync(host);
        await host.AccountMarks.MarkErrorAsync(first.Id, "Invalid API-key.", true);
        second.Exchange.Put(host.Deposit(deposit.DepositId, deposit.Amount, state: DepositState.Settled, timestamp: deposit.Timestamp));
        var through = Reads(first);

        Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.Equal(1, await host.WatchAsync());

        Assert.Equal(through, Reads(first));
        Assert.Equal(1, Reads(second));
        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);
    }

    // ---- How often ----------------------------------------------------------------------------------

    [Fact]
    public async Task The_deposit_is_asked_about_every_ten_minutes()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Pending);
        await StopWatchingAsync(host);
        Assert.Equal(TimeSpan.FromMinutes(10), DepositFollowPolicy.FollowInterval);
        Assert.True(DepositFollowPolicy.FollowInterval > DepositWatcher.LateInterval);

        var target = Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.Equal(DepositFollowPolicy.FollowInterval, target.Interval);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(0, await host.WatchAsync());
        var reads = Reads(account);

        host.Advance(DepositFollowPolicy.FollowInterval - Second);
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());
        host.Advance(DepositFollowPolicy.FollowInterval - Second);
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(reads + 2, Reads(account));
    }

    [Fact]
    public async Task While_its_invoice_is_still_watched_the_deposit_costs_no_read_of_its_own()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Pending);
        var reads = Reads(account);

        // The read for the invoice starts before the deposit and asks for its asset.
        var target = Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.True(target.Waiting);
        Assert.Null(target.Unfinished);
        Assert.Equal(0, await host.WatchAsync());

        Report(host, account, deposit, DepositState.Settled);
        host.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(reads + 1, Reads(account));
        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);
    }

    [Fact]
    public async Task A_waiting_invoice_is_read_at_its_own_pace_and_the_older_deposit_at_the_slow_one()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Pending);
        await StopWatchingAsync(host);
        var waiting = await host.ReserveAsync(Store, "inv-2");

        var target = Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.True(target.Waiting);
        Assert.Equal(TimeSpan.FromSeconds(15), target.Interval);
        Assert.Equal(waiting.From, target.From);
        Assert.Equal(["USDT"], target.Unfinished!.Assets.ToArray());
        Assert.Equal(deposit.Timestamp, target.Unfinished.From);

        // The first read reaches back to the deposit; the reads for the invoice after it do not.
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(deposit.Timestamp - WindowMargin, account.Exchange.DepositQueries[^1].From);
        var followedAt = host.Now;
        for (var i = 0; i < 3; i++)
        {
            host.Advance(TimeSpan.FromSeconds(15));
            Assert.Equal(1, await host.WatchAsync());
            Assert.Equal(waiting.From - WindowMargin, account.Exchange.DepositQueries[^1].From);
        }

        // Ten minutes after the wide read both are due, and one read serves both.
        var before = Reads(account);
        host.Time.Now = followedAt + DepositFollowPolicy.FollowInterval;
        Report(host, account, deposit, DepositState.Settled);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(before + 1, Reads(account));
        Assert.Equal(deposit.Timestamp - WindowMargin, account.Exchange.DepositQueries[^1].From);
        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);

        // With the deposit finished only the invoice is left to read for.
        host.Advance(TimeSpan.FromSeconds(15));
        target = Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.Null(target.Unfinished);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(waiting.From - WindowMargin, account.Exchange.DepositQueries[^1].From);
    }

    [Fact]
    public async Task After_a_restart_the_deposit_is_asked_about_at_once()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Pending);
        await StopWatchingAsync(host);
        Assert.Equal(1, await host.WatchAsync());
        Report(host, account, deposit, DepositState.Settled);
        host.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(0, await host.WatchAsync());

        var restarted = host.Fork();

        Assert.Equal(1, await restarted.WatchAsync());
        Assert.Equal(0, await restarted.WatchAsync());
        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);
    }

    [Fact]
    public async Task A_call_from_the_exchange_makes_the_deposit_be_asked_about_at_once()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Pending);
        await StopWatchingAsync(host);
        Assert.Equal(1, await host.WatchAsync());
        Report(host, account, deposit, DepositState.Settled);

        host.Advance(TimeSpan.FromMinutes(1));
        host.Watcher.RequestRead(account.AccountKey, TimeSpan.Zero);

        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(deposit.Timestamp - WindowMargin, account.Exchange.DepositQueries[^1].From);
        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);
    }

    [Fact]
    public async Task A_read_that_fails_is_tried_again_after_a_pause()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Pending);
        await StopWatchingAsync(host);
        account.Exchange.FailNextRead(new HttpRequestException("connection refused"));

        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(host.Now + DepositFollowPolicy.FollowInterval, host.Watcher.NotBefore(account.AccountKey));
        Report(host, account, deposit, DepositState.Settled);
        host.Advance(DepositFollowPolicy.FollowInterval - Second);
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());

        Assert.Null(host.Watcher.NotBefore(account.AccountKey));
        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);
    }

    // ---- What is asked ------------------------------------------------------------------------------

    [Fact]
    public async Task The_read_asks_for_the_deposits_asset_from_just_before_the_deposit_until_now()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, configure: e => e
            .Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX").Offer("ETH", "ethereum", "ETH"));
        host.OpenInvoice(Store, "inv-1", "USDT", "USDC");
        await CreditedAsync(host, account, "inv-1", "dep-usdc", DepositState.Settled, asset: "USDC");
        host.Advance(TimeSpan.FromMinutes(4));
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-usdt", DepositState.Pending);
        await StopWatchingAsync(host);

        var target = Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.Empty(target.Assets);
        Assert.Equal(1, await host.WatchAsync());

        var query = account.Exchange.DepositQueries[^1];
        // The margin a person's "ask the exchange again" uses, and not the whole day the invoice was watched.
        Assert.Equal(deposit.Timestamp - WindowMargin, query.From);
        Assert.Equal(host.Now, query.To);
        Assert.Equal(TimeSpan.Zero, query.From.Offset);
        // Not the asset whose deposit is final, and not what the account offers besides.
        Assert.Equal(["USDT"], query.Assets!.ToArray());
    }

    [Fact]
    public async Task The_read_reaches_back_to_the_oldest_unfinished_deposit_of_every_asset()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, configure: e => e
            .Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX"));
        host.OpenInvoice(Store, "inv-1", "USDT", "USDC");
        var first = await CreditedAsync(host, account, "inv-1", "dep-usdc", DepositState.Held, asset: "USDC");
        host.Advance(TimeSpan.FromMinutes(4));
        await CreditedAsync(host, account, "inv-1", "dep-usdt", DepositState.Pending);
        await StopWatchingAsync(host);

        Assert.Equal(1, await host.WatchAsync());

        var query = account.Exchange.DepositQueries[^1];
        Assert.Equal(first.Timestamp - WindowMargin, query.From);
        Assert.Equal(["USDC", "USDT"], query.Assets!.ToArray());
    }

    [Fact]
    public async Task A_deposit_the_exchange_dates_before_it_was_seen_is_asked_for_from_the_exchanges_time()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        // The server was busy for a while: the deposit is ten minutes old when it is first read.
        var arrived = host.Now.AddSeconds(20);
        account.Exchange.Put(host.Deposit("dep-1", 40m, state: DepositState.Pending, timestamp: arrived));
        host.Advance(TimeSpan.FromMinutes(10));
        await host.WatchAsync();
        var deposit = await host.DepositAsync("dep-1");
        Assert.Equal(reservation.InvoiceId, deposit.InvoiceId);
        Assert.Equal(host.Now, deposit.FirstSeen);
        await StopWatchingAsync(host);

        Assert.Equal(1, await host.WatchAsync());

        Assert.Equal(arrived - WindowMargin, account.Exchange.DepositQueries[^1].From);
    }

    // ---- For how long -------------------------------------------------------------------------------

    [Fact]
    public async Task After_two_weeks_the_deposit_is_no_longer_followed()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Held);
        await StopWatchingAsync(host);
        Assert.Equal(TimeSpan.FromDays(14), DepositFollowPolicy.FollowLimit);
        var end = deposit.FirstSeen + DepositFollowPolicy.FollowLimit;

        // A day before the end, and one second before it: still asked about.
        host.Time.Now = end - TimeSpan.FromDays(1);
        Assert.Equal(1, await host.WatchAsync());
        host.Time.Now = end - Second;
        Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.Equal(1, await host.WatchAsync());
        var reads = Reads(account);

        host.Time.Now = end;
        Assert.Empty(await host.Watcher.LoadTargetsAsync());
        foreach (var wait in new[] { TimeSpan.Zero, DepositFollowPolicy.FollowInterval, TimeSpan.FromDays(3) })
        {
            host.Advance(wait);
            host.Watcher.RequestRead(account.AccountKey, TimeSpan.Zero);
            Assert.Equal(0, await host.WatchAsync());
        }

        Assert.Equal(reads, Reads(account));
        // Nothing was decided for the merchant: the deposit stays the invoice's, unfinished.
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Held, row.State);
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Equal(RecordedPaymentStatus.Processing, host.Payments.Single().Status);
    }

    [Fact]
    public async Task The_limit_counts_from_the_first_sighting_not_from_the_last_change()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Pending);
        await StopWatchingAsync(host);

        // Ten days later the exchange starts holding it: that is news, not a new deposit.
        host.Time.Now = deposit.FirstSeen + TimeSpan.FromDays(10);
        Report(host, account, deposit, DepositState.Held);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(DepositState.Held, (await host.DepositAsync("dep-1")).State);
        Assert.Contains(host.Payments.Logs, l => l.InvoiceId == "inv-1" && l.Warning && l.Message.Contains("is holding deposit dep-1"));

        host.Time.Now = deposit.FirstSeen + DepositFollowPolicy.FollowLimit;
        Assert.Empty(await host.Watcher.LoadTargetsAsync());
        Assert.Equal(0, await host.WatchAsync());
    }

    [Fact]
    public async Task A_deposit_whose_time_at_the_exchange_lies_too_far_back_is_left_to_a_person()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Pending);
        await StopWatchingAsync(host);
        Assert.Equal(1, await host.WatchAsync());
        var reads = Reads(account);
        Assert.Equal(TimeSpan.FromDays(30), DepositFollowPolicy.FollowReach);
        Assert.True(DepositFollowPolicy.FollowReach > DepositFollowPolicy.FollowLimit);

        // An exchange that suddenly dates the deposit years back must not make every read ask for years.
        await using (var db = database.CreateContext())
            await db.Deposits.Where(d => d.Id == deposit.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Timestamp, new DateTimeOffset(2019, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        host.Advance(DepositFollowPolicy.FollowInterval);

        Assert.Empty(await host.Watcher.LoadTargetsAsync());
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(reads, Reads(account));
    }

    [Fact]
    public async Task A_deposit_at_the_edge_of_the_reach_is_still_asked_for_within_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Pending);
        await StopWatchingAsync(host);
        var dated = host.Now - DepositFollowPolicy.FollowReach + TimeSpan.FromHours(1);
        await using (var db = database.CreateContext())
            await db.Deposits.Where(d => d.Id == deposit.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Timestamp, dated));

        Assert.Equal(1, await host.WatchAsync());

        var query = account.Exchange.DepositQueries[^1];
        Assert.Equal(dated - WindowMargin, query.From);
        Assert.True(query.To - query.From <= DepositFollowPolicy.FollowReach + WindowMargin);
    }
}
