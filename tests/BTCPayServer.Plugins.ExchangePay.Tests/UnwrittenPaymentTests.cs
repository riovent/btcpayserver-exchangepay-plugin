using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Payments;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// A deposit that got its owner while its payment could not be written to BTCPay Server: who writes the
/// payment afterwards, when, from what, for how long, and what can never happen on the way (a second
/// payment, a credit for a deposit the exchange rejected, another invoice).
/// </summary>
public sealed class UnwrittenPaymentTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-unwritten";
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static int Reads(TestAccount account) => account.Exchange.DepositQueries.Count;

    /// <summary>
    /// A deposit the rules gave to an invoice while BTCPay Server could not be written: it has its owner and
    /// no payment. The fault is over when this returns.
    /// </summary>
    private static async Task<DepositData> OwedAsync(TestHost host, TestAccount account, string invoiceId, string id,
        DepositState state = DepositState.Settled, decimal amount = 40m)
    {
        await host.ReserveAsync(Store, invoiceId);
        account.Exchange.Put(host.Deposit(id, amount, state: state));
        host.Payments.Failure = new InvalidOperationException("The database is not available.");
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        host.Payments.Failure = null;
        var deposit = await host.DepositAsync(id);
        Assert.Equal(invoiceId, deposit.InvoiceId);
        Assert.Null(deposit.PaymentId);
        Assert.Null(deposit.PaymentStatus);
        Assert.Empty(host.Payments.Payments);
        return deposit;
    }

    /// <summary>Every invoice ran out and BTCPay Server stopped watching it an hour ago: no account is read for one.</summary>
    private static async Task StopWatchingAsync(TestHost host)
    {
        var reservations = await host.AllReservationsAsync();
        foreach (var reservation in reservations.Where(r => r.ReleasedAt is null))
            await host.Reservations.ReleaseAsync(reservation.Id);
        var end = reservations.Max(r => r.LateUntil).AddHours(1);
        if (end > host.Now)
            host.Time.Now = end;
    }

    /// <summary>The fault between the two writes: BTCPay Server keeps the payment, the deposit loses its note of it.</summary>
    private async Task ForgetPaymentNoteAsync(string exchangeDepositId)
    {
        await using var db = database.CreateContext();
        Assert.Equal(1, await db.Deposits.Where(d => d.DepositId == exchangeDepositId).ExecuteUpdateAsync(s => s
            .SetProperty(d => d.PaymentId, (string?)null)
            .SetProperty(d => d.PaymentStatus, (string?)null)));
    }

    /// <summary>A second server process that starts now, while BTCPay Server cannot be written or can.</summary>
    private static TestHost Restarted(TestHost host) => host.Fork();

    private static DepositPayment PaymentElsewhere(TestHost host, TestAccount account, string depositId, string invoiceId) => new()
    {
        InvoiceId = invoiceId,
        PaymentMethodId = ExchangePayAssets.IdOf("USDT"),
        PaymentId = DepositPaymentMapping.PaymentId(account.AccountKey, depositId),
        Asset = "USDT",
        Amount = 40m,
        Status = RecordedPaymentStatus.Settled,
        ReceivedAt = host.Now,
        Details = new ExchangePayPaymentDetails { DepositId = depositId }
    };

    // ---- The watcher, by itself ---------------------------------------------------------------------

    [Fact]
    public async Task While_its_invoice_is_watched_the_next_read_writes_the_payment()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await OwedAsync(host, account, "inv-1", "dep-1");

        host.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(1, await host.WatchAsync());

        var payment = host.Payments.Single();
        Assert.Equal("inv-1", payment.InvoiceId);
        Assert.Equal(RecordedPaymentStatus.Settled, payment.Status);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(payment.PaymentId, row.PaymentId);
        Assert.Equal("Settled", row.PaymentStatus);
    }

    [Fact]
    public async Task After_the_late_window_a_final_deposit_still_gets_its_payment_and_no_exchange_is_asked()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        account.Exchange.Put(host.Deposit("dep-1", 40m));
        // BTCPay Server's database is away from the moment the deposit is found until after its invoice
        // is no longer watched.
        host.Payments.Failure = new InvalidOperationException("The database is not available.");
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        var owed = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", owed.InvoiceId);
        Assert.Null(owed.PaymentId);
        await StopWatchingAsync(host);
        host.Payments.Failure = null;
        var reads = Reads(account);
        var tries = host.Payments.AddCalls;

        // No account is read any more: nothing waits on one, and the deposit is final.
        Assert.Empty(await host.Watcher.LoadTargetsAsync());
        host.Advance(DepositFollowPolicy.FollowInterval);
        Assert.Equal(0, await host.WatchAsync());

        Assert.Equal(reads, Reads(account));
        Assert.Equal(tries + 1, host.Payments.AddCalls);
        var payment = host.Payments.Single();
        Assert.Equal("inv-1", payment.InvoiceId);
        Assert.Equal(40m, payment.Amount);
        Assert.Equal(RecordedPaymentStatus.Settled, payment.Status);
        Assert.Equal(DepositPaymentMapping.PaymentId(account.AccountKey, "dep-1"), payment.PaymentId);
        Assert.Equal(owed.Timestamp, payment.ReceivedAt);
        Assert.Equal("dep-1", payment.Details.DepositId);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(payment.PaymentId, row.PaymentId);
        Assert.Equal("Settled", row.PaymentStatus);
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Equal(owed.ReservationId, row.ReservationId);
        Assert.Contains(host.Logs.Of<DepositWatcher>(), l => l.Message.Contains("1 payment(s) written for deposits that belonged to an invoice and had none on record"));

        // Done: nothing is tried or written again.
        tries = host.Payments.AddCalls;
        host.Advance(TimeSpan.FromHours(7));
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(tries, host.Payments.AddCalls);
        Assert.Single(host.Payments.Added);
    }

    [Fact]
    public async Task A_payment_that_was_written_and_never_noted_is_found_and_not_written_again()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        account.Exchange.Put(host.Deposit("dep-1", 40m));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        var written = host.Payments.Single();
        await ForgetPaymentNoteAsync("dep-1");
        await StopWatchingAsync(host);
        var restarted = Restarted(host);

        Assert.Equal(0, await restarted.WatchAsync());

        Assert.Same(written, Assert.Single(host.Payments.Added));
        var payment = host.Payments.Single();
        Assert.Equal(written.PaymentId, payment.PaymentId);
        Assert.Equal(40m, payment.Amount);
        Assert.Equal(RecordedPaymentStatus.Settled, payment.Status);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(written.PaymentId, row.PaymentId);
        Assert.Equal("Settled", row.PaymentStatus);
    }

    [Fact]
    public async Task A_payment_that_is_written_and_cannot_be_noted_does_not_end_the_read_and_is_noted_later()
    {
        const string schema = ExchangePayConstants.DatabaseSchema;
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        account.Exchange.Put(host.Deposit("dep-1", 40m));
        host.Advance(Second);
        account.Exchange.Put(host.Deposit("dep-2", 15m));
        // The plugin's database refuses the one write that notes the payment of the first deposit.
        await using (var db = database.CreateContext())
        {
            await db.Database.ExecuteSqlRawAsync($"""
                CREATE FUNCTION "{schema}".refuse_note() RETURNS trigger AS $$
                BEGIN
                    IF NEW."PaymentId" IS NOT NULL AND NEW."DepositId" = 'dep-1' THEN
                        RAISE EXCEPTION 'could not extend file: no space left on device';
                    END IF;
                    RETURN NEW;
                END $$ LANGUAGE plpgsql;
                CREATE TRIGGER refuse_note BEFORE UPDATE ON "{schema}"."Deposits"
                    FOR EACH ROW EXECUTE FUNCTION "{schema}".refuse_note();
                """);
        }
        try
        {
            host.Advance(TimeSpan.FromSeconds(15));
            Assert.Equal(1, await host.WatchAsync());

            // The invoice has both payments, and the read went on to the second deposit.
            Assert.Equal(["dep-1", "dep-2"], host.Payments.Added.Select(p => p.Details.DepositId).ToArray());
            Assert.Null((await host.DepositAsync("dep-1")).PaymentId);
            Assert.NotNull((await host.DepositAsync("dep-2")).PaymentId);
            Assert.Null(host.Watcher.NotBefore(account.AccountKey));
            Assert.Contains(host.Logs.Of<DepositService>(), l => l.Level == LogLevel.Error &&
                l.Message.Contains("the payment is on the invoice, but that could not be noted on the deposit"));
            // A person who asks while the fault lasts is told that the invoice has the payment and that it
            // could not be noted, and nothing is written twice.
            var deposit = await host.DepositAsync("dep-1");
            Assert.Equal(PaymentWriteOutcome.NotNoted, (await host.DepositDecisions.WritePaymentAsync(Store, deposit.Id)).Outcome);
            Assert.Equal(2, host.Payments.Added.Count);
        }
        finally
        {
            await using var db = database.CreateContext();
            await db.Database.ExecuteSqlRawAsync($"""
                DROP TRIGGER IF EXISTS refuse_note ON "{schema}"."Deposits";
                DROP FUNCTION IF EXISTS "{schema}".refuse_note();
                """);
        }

        await StopWatchingAsync(host);
        Assert.Equal(0, await host.WatchAsync());

        Assert.Equal(2, host.Payments.Added.Count);
        Assert.Equal(2, host.Payments.Payments.Count);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(DepositPaymentMapping.PaymentId(account.AccountKey, "dep-1"), row.PaymentId);
        Assert.Equal("Settled", row.PaymentStatus);
    }

    [Fact]
    public async Task A_deposit_the_exchange_rejected_gets_a_payment_that_does_not_count()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await OwedAsync(host, account, "inv-1", "dep-1", DepositState.Failed);
        await StopWatchingAsync(host);

        Assert.Equal(0, await host.WatchAsync());

        var payment = host.Payments.Single();
        Assert.Equal(RecordedPaymentStatus.Unaccounted, payment.Status);
        Assert.Equal(DepositState.Failed, payment.Details.State);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("Unaccounted", row.PaymentStatus);
        Assert.Equal("inv-1", row.InvoiceId);
    }

    [Theory]
    [InlineData(DepositState.Pending, DepositState.Settled, RecordedPaymentStatus.Settled)]
    [InlineData(DepositState.Processing, DepositState.Failed, RecordedPaymentStatus.Unaccounted)]
    [InlineData(DepositState.Held, DepositState.Held, RecordedPaymentStatus.Processing)]
    public async Task A_deposit_the_exchange_has_not_finished_gets_its_payment_only_from_a_read_that_returns_it(
        DepositState stored, DepositState now, RecordedPaymentStatus expected)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1", stored);
        await StopWatchingAsync(host);
        var reads = Reads(account);

        // Nothing is written from what is stored: what the exchange said then may no longer hold.
        Assert.Empty(await host.Deposits.ListOwedAsync(host.Now - DepositFollowPolicy.FollowLimit));
        Assert.Equal(0, await host.Watcher.WriteOwedPaymentsAsync());
        Assert.Equal(PaymentWriteOutcome.NotFinal, (await host.DepositDecisions.WritePaymentAsync(Store, deposit.Id)).Outcome);
        Assert.Empty(host.Payments.Payments);

        // The account is read because the deposit is not finished, and that read writes the payment with
        // what the exchange says at that moment.
        account.Exchange.Put(host.Deposit("dep-1", 40m, state: now, timestamp: deposit.Timestamp));
        Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.Equal(1, await host.WatchAsync());

        Assert.Equal(reads + 1, Reads(account));
        var payment = host.Payments.Single();
        Assert.Equal(expected, payment.Status);
        Assert.Equal("inv-1", payment.InvoiceId);
        Assert.Single(host.Payments.Added);
        Assert.Equal(expected.ToString(), (await host.DepositAsync("dep-1")).PaymentStatus);
    }

    [Fact]
    public async Task A_deposit_nobody_owns_or_that_has_its_payment_is_not_touched()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        account.Exchange.Put(host.Deposit("dep-paid", 40m));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        await StopWatchingAsync(host);
        // Found by a read a person asked for, on an account no invoice waits on.
        account.Exchange.Put(host.Deposit("dep-stray", 25m));
        await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"]));
        var stray = await host.DepositAsync("dep-stray");
        var paid = await host.DepositAsync("dep-paid");
        Assert.Null(stray.InvoiceId);
        var calls = (host.Payments.AddCalls, host.Payments.UpdateCalls);

        Assert.Empty(await host.Deposits.ListOwedAsync(DateTimeOffset.MinValue));
        Assert.Equal(0, await host.Watcher.WriteOwedPaymentsAsync());
        Assert.Equal(PaymentWriteOutcome.NoOwner, (await host.DepositDecisions.WritePaymentAsync(Store, stray.Id)).Outcome);
        Assert.Equal(PaymentWriteOutcome.AlreadyWritten, (await host.DepositDecisions.WritePaymentAsync(Store, paid.Id)).Outcome);
        Assert.Equal(PaymentWriteOutcome.NotFound, (await host.DepositDecisions.WritePaymentAsync(Store, "no-such-deposit")).Outcome);
        Assert.Equal(PaymentWriteOutcome.NotFound, (await host.DepositDecisions.WritePaymentAsync("store-other", paid.Id)).Outcome);

        Assert.Equal(calls, (host.Payments.AddCalls, host.Payments.UpdateCalls));
        Assert.Single(host.Payments.Payments);
        Assert.Null((await host.DepositAsync("dep-stray")).InvoiceId);
    }

    // ---- What can never happen ----------------------------------------------------------------------

    [Fact]
    public async Task The_payment_is_written_once_however_many_try_at_the_same_moment()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        var second = Restarted(host);

        var people = Enumerable.Range(0, 6).Select(_ => Task.Run(() => host.DepositDecisions.WritePaymentAsync(Store, deposit.Id))).ToArray();
        var watchers = new[] { Task.Run(() => host.Watcher.WriteOwedPaymentsAsync()), Task.Run(() => second.Watcher.WriteOwedPaymentsAsync()) };
        var results = await Task.WhenAll(people);
        await Task.WhenAll(watchers);

        Assert.All(results, r => Assert.True(r.Ok));
        Assert.Single(host.Payments.Added);
        var payment = host.Payments.Single();
        Assert.Equal("inv-1", payment.InvoiceId);
        Assert.Equal(40m, payment.Amount);
        Assert.Equal(payment.PaymentId, (await host.DepositAsync("dep-1")).PaymentId);
    }

    [Fact]
    public async Task A_payment_with_the_deposits_id_on_another_invoice_is_never_doubled_and_the_deposit_keeps_its_invoice()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        host.Payments.Seed(PaymentElsewhere(host, account, "dep-1", "inv-elsewhere"));

        Assert.Equal(0, await host.WatchAsync());
        var byHand = await host.DepositDecisions.WritePaymentAsync(Store, deposit.Id);

        Assert.Equal(PaymentWriteOutcome.Conflict, byHand.Outcome);
        Assert.False(byHand.Ok);
        Assert.Empty(host.Payments.Added);
        Assert.Equal("inv-elsewhere", host.Payments.Single().InvoiceId);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Null(row.PaymentId);
        Assert.Contains(host.Logs.Of<DepositService>(), l => l.Message.Contains("a payment with its id exists on another invoice"));
    }

    [Fact]
    public async Task An_invoice_that_cannot_take_the_payment_keeps_the_deposit_and_gets_it_when_it_can()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-other");
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        host.Payments.UnavailableInvoices.Add("inv-1");

        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(PaymentWriteOutcome.InvoiceUnavailable, (await host.DepositDecisions.WritePaymentAsync(Store, deposit.Id)).Outcome);

        Assert.Empty(host.Payments.Payments);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Null(row.PaymentId);
        // It is no deposit to decide on either: no rule and no person can give it to another invoice.
        Assert.Empty(await host.DepositQueries.ListUnmatchedAsync(Store));
        Assert.False((await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-other")).Ok);
        Assert.Equal("inv-1", (await host.DepositAsync("dep-1")).InvoiceId);

        host.Payments.UnavailableInvoices.Clear();
        var result = await host.DepositDecisions.WritePaymentAsync(Store, deposit.Id);
        Assert.Equal(PaymentWriteOutcome.Written, result.Outcome);
        Assert.Equal("inv-1", host.Payments.Single().InvoiceId);
        Assert.Equal(host.Payments.Single().PaymentId, result.Deposit!.PaymentId);
    }

    [Fact]
    public async Task A_read_and_a_write_from_what_is_stored_never_work_on_the_same_account_at_once()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        // The exchange takes the deposit back. A read learns that while a person asks for the payment.
        account.Exchange.Put(host.Deposit("dep-1", 40m, state: DepositState.Failed, timestamp: deposit.Timestamp));
        var held = new Pause();
        var recording = new SteppedRecorder(host.Payments) { BeforeAdd = _ => held.HoldAsync() };
        var locks = new DepositLocks();
        var deposits = new DepositService(database.Factory, recording, host.Assets, host.Time, host.Logs.For<DepositService>(), host.Get<SettlementLedger>(), locks);
        var decisions = new DepositDecisions(database.Factory, deposits, locks, host.Invoices, recording, host.Time, host.Logs.For<DepositDecisions>());
        var records = account.Exchange.Read(new DepositQuery { From = host.Now.AddHours(-1), To = host.Now, Assets = ["USDT"] });

        var read = Task.Run(async () => await deposits.ProcessAsync(await host.AccountRowAsync(account.Id), ["USDT"], records, host.Now));
        await held.WaitUntilHeldAsync();
        var byHand = Task.Run(() => decisions.WritePaymentAsync(Store, deposit.Id));
        // The read is in the middle of its write: the person's request has to wait for it.
        await Task.Delay(200);
        Assert.False(byHand.IsCompleted);
        held.Release.SetResult();
        await read;
        var result = await byHand;

        // The request found the payment written, with what the read had learnt, and changed nothing.
        Assert.Equal(PaymentWriteOutcome.AlreadyWritten, result.Outcome);
        Assert.Equal(RecordedPaymentStatus.Unaccounted, host.Payments.Single().Status);
        Assert.Single(host.Payments.Added);
        Assert.Empty(host.Payments.Updated);
        Assert.Equal("Unaccounted", (await host.DepositAsync("dep-1")).PaymentStatus);
    }

    [Fact]
    public async Task The_server_as_it_is_put_together_gives_a_read_and_a_person_one_turn_at_an_account()
    {
        // The same moment, with the objects the plugin itself hands out: the turn only holds when what
        // takes deposits in and what a person decides through were given the same one.
        await using var host = await SteppedAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        account.Exchange.Put(host.Deposit("dep-1", 40m, state: DepositState.Failed, timestamp: deposit.Timestamp));
        var held = new Pause();
        host.Get<SteppedRecorder>().BeforeAdd = _ => held.HoldAsync();
        var records = account.Exchange.Read(new DepositQuery { From = host.Now.AddHours(-1), To = host.Now, Assets = ["USDT"] });

        var read = Task.Run(async () => await host.Deposits.ProcessAsync(await host.AccountRowAsync(account.Id), ["USDT"], records, host.Now));
        await held.WaitUntilHeldAsync();
        var byHand = Task.Run(() => host.DepositDecisions.WritePaymentAsync(Store, deposit.Id));
        var otherInvoice = Task.Run(() => host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-other"));
        await Task.Delay(200);
        Assert.False(byHand.IsCompleted);
        Assert.False(otherInvoice.IsCompleted);
        held.Release.SetResult();
        await read;

        Assert.Equal(PaymentWriteOutcome.AlreadyWritten, (await byHand).Outcome);
        Assert.False((await otherInvoice).Ok);
        Assert.Equal(RecordedPaymentStatus.Unaccounted, host.Payments.Single().Status);
        Assert.Single(host.Payments.Added);
        Assert.Equal("inv-1", (await host.DepositAsync("dep-1")).InvoiceId);
    }

    // ---- A write from what is stored ----------------------------------------------------------------

    [Theory]
    [InlineData(RecordedPaymentStatus.Unaccounted)]
    [InlineData(RecordedPaymentStatus.Processing)]
    public async Task A_write_from_what_is_stored_leaves_a_payment_that_is_there_as_it_is(RecordedPaymentStatus onInvoice)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        // The invoice has the payment, with a status the stored deposit does not call for: written by a
        // server that knew more about the deposit, or less, than is stored here, and never noted.
        host.Payments.Seed(PaymentElsewhere(host, account, "dep-1", "inv-1") with { Status = onInvoice });

        var result = await host.DepositDecisions.WritePaymentAsync(Store, deposit.Id);

        // What is stored was true when it was read and may be out of date since. It may write a payment
        // that is missing. It never changes one, least of all into one that counts.
        Assert.Equal(PaymentWriteOutcome.Found, result.Outcome);
        Assert.True(result.Ok);
        Assert.Equal(onInvoice, host.Payments.Single().Status);
        Assert.Empty(host.Payments.Updated);
        Assert.Empty(host.Payments.Added);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(host.Payments.Single().PaymentId, row.PaymentId);
        // The note says what the payment is, not what the stored deposit would have made it.
        Assert.Equal(onInvoice.ToString(), row.PaymentStatus);
        Assert.Equal(DepositState.Settled, row.State);
    }

    [Fact]
    public async Task What_a_read_has_just_learnt_does_change_a_payment_that_is_found()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await OwedAsync(host, account, "inv-1", "dep-1");
        host.Payments.Seed(PaymentElsewhere(host, account, "dep-1", "inv-1") with { Status = RecordedPaymentStatus.Processing });

        // The invoice is still watched: the next read returns the deposit, settled.
        host.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(1, await host.WatchAsync());

        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);
        Assert.Single(host.Payments.Updated);
        Assert.Empty(host.Payments.Added);
        Assert.Equal("Settled", (await host.DepositAsync("dep-1")).PaymentStatus);
    }

    [Fact]
    public async Task The_payment_is_not_noted_on_a_deposit_that_is_no_longer_the_invoices()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        var recording = new SteppedRecorder(host.Payments)
        {
            // Between the write to the invoice and the note of it the deposit stops being the invoice's:
            // what this server knows of the row is out of date.
            AfterAdd = async (_, _) =>
            {
                await using var db = database.CreateContext();
                Assert.Equal(1, await db.Deposits.Where(d => d.Id == deposit.Id).ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.InvoiceId, (string?)null)
                    .SetProperty(d => d.StoreId, (string?)null)));
            }
        };
        var locks = new DepositLocks();
        var deposits = new DepositService(database.Factory, recording, host.Assets, host.Time, host.Logs.For<DepositService>(), host.Get<SettlementLedger>(), locks);
        var decisions = new DepositDecisions(database.Factory, deposits, locks, host.Invoices, recording, host.Time, host.Logs.For<DepositDecisions>());

        var result = await decisions.WritePaymentAsync(Store, deposit.Id);

        Assert.Equal(PaymentWriteOutcome.NotNoted, result.Outcome);
        Assert.False(result.Ok);
        var row = await host.DepositAsync("dep-1");
        Assert.Null(row.InvoiceId);
        Assert.Null(row.PaymentId);
        Assert.Null(row.PaymentStatus);
        Assert.Contains(host.Logs.Of<DepositService>(), l => l.Level == LogLevel.Error &&
            l.Message.Contains("the deposit no longer belongs to that invoice"));
    }

    [Fact]
    public async Task A_note_another_server_wrote_in_the_meantime_is_kept()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        var paymentId = DepositPaymentMapping.PaymentId(account.AccountKey, "dep-1");
        var recording = new SteppedRecorder(host.Payments)
        {
            // Another server reads the account right after this one's write, learns that the exchange took
            // the deposit back, corrects the payment and notes it.
            AfterAdd = async (payment, _) =>
            {
                host.Payments.Seed(payment with { Status = RecordedPaymentStatus.Unaccounted });
                await using var db = database.CreateContext();
                await db.Deposits.Where(d => d.Id == deposit.Id).ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.State, DepositState.Failed)
                    .SetProperty(d => d.PaymentId, paymentId)
                    .SetProperty(d => d.PaymentStatus, "Unaccounted"));
            }
        };
        var locks = new DepositLocks();
        var deposits = new DepositService(database.Factory, recording, host.Assets, host.Time, host.Logs.For<DepositService>(), host.Get<SettlementLedger>(), locks);
        var decisions = new DepositDecisions(database.Factory, deposits, locks, host.Invoices, recording, host.Time, host.Logs.For<DepositDecisions>());

        var result = await decisions.WritePaymentAsync(Store, deposit.Id);

        // What this server knew was older: its note does not replace the other one's.
        Assert.True(result.Ok);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(paymentId, row.PaymentId);
        Assert.Equal("Unaccounted", row.PaymentStatus);
        Assert.Equal("Unaccounted", result.Deposit!.PaymentStatus);
        Assert.Equal(RecordedPaymentStatus.Unaccounted, host.Payments.Single().Status);
    }

    // ---- How often, and for how long ----------------------------------------------------------------

    [Fact]
    public async Task The_watcher_looks_at_once_after_a_start_and_then_once_per_follow_interval()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        var watcher = Restarted(host).Watcher;

        // A server that starts does not wait for anything.
        Assert.Equal(1, await watcher.WriteOwedPaymentsAsync());
        var payment = host.Payments.Single();

        // The same deposit lacks its payment's note a moment later. Nothing looks before the interval is over.
        await ForgetPaymentNoteAsync("dep-1");
        var calls = host.Payments.AddCalls;
        Assert.Equal(0, await watcher.WriteOwedPaymentsAsync());
        host.Advance(DepositFollowPolicy.FollowInterval - Second);
        Assert.Equal(0, await watcher.WriteOwedPaymentsAsync());
        Assert.Equal(calls, host.Payments.AddCalls);
        Assert.Null((await host.DepositAsync("dep-1")).PaymentId);

        host.Advance(Second);
        Assert.Equal(1, await watcher.WriteOwedPaymentsAsync());

        Assert.Equal(calls + 1, host.Payments.AddCalls);
        Assert.Equal(payment.PaymentId, (await host.DepositAsync("dep-1")).PaymentId);
        Assert.Same(payment, Assert.Single(host.Payments.Added));
    }

    [Fact]
    public async Task A_write_that_keeps_failing_is_tried_less_and_less_often()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        host.Payments.UnavailableInvoices.Add("inv-1");
        var watcher = Restarted(host).Watcher;
        var start = host.Now;
        var tries = new List<TimeSpan>();
        var before = host.Payments.AddCalls;

        // Two days, looked at every ten minutes like the watcher does.
        for (var at = TimeSpan.Zero; at <= TimeSpan.FromDays(2); at += DepositFollowPolicy.FollowInterval)
        {
            host.Time.Now = start + at;
            await watcher.WriteOwedPaymentsAsync();
            if (host.Payments.AddCalls > before)
                tries.Add(at);
            before = host.Payments.AddCalls;
        }

        var minutes = tries.Select(t => (int)t.TotalMinutes).ToArray();
        // At once, then after 10, 20, 40... minutes, then every six hours.
        Assert.Equal([0, 10, 30, 70, 150, 310, 630, 990, 1350, 1710, 2070, 2430, 2790], minutes);
        Assert.Empty(host.Payments.Payments);

        // The invoice can take it again: the next try that is due writes it.
        host.Payments.UnavailableInvoices.Clear();
        host.Time.Now = start + TimeSpan.FromMinutes(2790) + DepositWatcher.MaxOwedRetry;
        Assert.Equal(1, await watcher.WriteOwedPaymentsAsync());
        Assert.Equal("inv-1", host.Payments.Single().InvoiceId);
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(2, 20)]
    [InlineData(3, 40)]
    [InlineData(6, 320)]
    [InlineData(7, 360)]
    [InlineData(40, 360)]
    public void The_wait_after_a_failed_try_doubles_up_to_six_hours(int failures, int minutes)
    {
        Assert.Equal(TimeSpan.FromHours(6), DepositWatcher.MaxOwedRetry);
        Assert.Equal(TimeSpan.FromMinutes(minutes), DepositWatcher.OwedRetry(failures));
    }

    [Fact]
    public async Task After_two_weeks_the_watcher_no_longer_tries_and_a_person_still_can()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        host.Payments.UnavailableInvoices.Add("inv-1");
        var end = deposit.FirstSeen + DepositFollowPolicy.FollowLimit;
        var reads = Reads(account);

        // One second before the end a new server still tries; at the end none does.
        host.Time.Now = end - Second;
        var before = host.Payments.AddCalls;
        await Restarted(host).Watcher.WriteOwedPaymentsAsync();
        Assert.Equal(before + 1, host.Payments.AddCalls);
        host.Time.Now = end;
        host.Payments.UnavailableInvoices.Clear();
        foreach (var wait in new[] { TimeSpan.Zero, DepositFollowPolicy.FollowInterval, TimeSpan.FromDays(3) })
        {
            host.Advance(wait);
            Assert.Equal(0, await Restarted(host).Watcher.WriteOwedPaymentsAsync());
        }
        Assert.Equal(before + 1, host.Payments.AddCalls);
        Assert.Empty(host.Payments.Payments);
        Assert.Equal(reads, Reads(account));

        var result = await host.DepositDecisions.WritePaymentAsync(Store, deposit.Id);

        Assert.Equal(PaymentWriteOutcome.Written, result.Outcome);
        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);
    }

    [Fact]
    public async Task More_missing_payments_than_one_pass_takes_are_written_by_the_passes_that_follow_soon()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        var count = DepositWatcher.OwedBatch + 7;
        for (var i = 0; i < count; i++)
            account.Exchange.Put(host.Deposit($"dep-{i:D3}", 1m + i));
        host.Payments.Failure = new InvalidOperationException("The database is not available.");
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        host.Payments.Failure = null;
        await StopWatchingAsync(host);
        Assert.Equal(count, (await host.Deposits.ListOwedAsync(host.Now - DepositFollowPolicy.FollowLimit)).Count);
        var watcher = Restarted(host).Watcher;

        Assert.Equal(DepositWatcher.OwedBatch, await watcher.WriteOwedPaymentsAsync());
        Assert.Equal(0, await watcher.WriteOwedPaymentsAsync());
        host.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(7, await watcher.WriteOwedPaymentsAsync());

        Assert.Equal(count, host.Payments.Payments.Count);
        Assert.Equal(count, host.Payments.Added.Count);
        Assert.All(await host.AllDepositsAsync(), d => Assert.NotNull(d.PaymentId));
        Assert.Empty(await host.Deposits.ListOwedAsync(DateTimeOffset.MinValue));
    }

    // ---- The watcher as it runs: nothing it starts is waited for ------------------------------------

    /// <summary>A host whose every process writes payments through a recorder of its own that a test can stop.</summary>
    private static Task<TestHost> SteppedAsync(TestDatabase database) => TestHost.CreateAsync(database, configure: services =>
    {
        var payments = (IPaymentRecorder)services.Last(d => d.ServiceType == typeof(IPaymentRecorder)).ImplementationInstance!;
        services.AddSingleton(_ => new SteppedRecorder(payments));
        services.AddSingleton<IPaymentRecorder>(provider => provider.GetRequiredService<SteppedRecorder>());
    });

    private static async Task UntilAsync(Func<bool> reached, string what)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!reached())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting until " + what);
            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task A_read_of_the_account_that_is_under_way_goes_before_a_payment_written_from_what_is_stored()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        // The exchange took the deposit back since. The server starts again: the account is read at
        // once, and the payments that were never written are looked at at once.
        account.Exchange.Put(host.Deposit("dep-1", 40m, state: DepositState.Failed, timestamp: deposit.Timestamp));
        var restarted = Restarted(host);
        var held = new Pause();
        account.Exchange.BeforeRead = (_, _) => held.HoldAsync();
        var tries = host.Payments.AddCalls;

        var look = await restarted.Watcher.LookAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await held.WaitUntilHeldAsync();

        // The exchange has not answered yet. What is stored says "settled", and nothing is written from it.
        _ = Assert.Single(look.Reads);
        await Task.Delay(300);
        Assert.False(look.Owed.IsCompleted);
        Assert.Equal(tries, host.Payments.AddCalls);

        held.Release.SetResult();
        await Task.WhenAll(look.Reads).WaitAsync(TimeSpan.FromSeconds(30));
        await look.Owed.WaitAsync(TimeSpan.FromSeconds(30));

        // The invoice never had a payment that counts.
        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal(RecordedPaymentStatus.Unaccounted, payment.Status);
        Assert.Equal(tries + 1, host.Payments.AddCalls);
        Assert.Equal(0, host.Payments.UpdateCalls);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(payment.PaymentId, row.PaymentId);
        Assert.Equal("Unaccounted", row.PaymentStatus);
    }

    [Fact]
    public async Task What_a_read_leaves_is_written_from_what_is_stored_once_the_read_is_over()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await OwedAsync(host, account, "inv-1", "dep-1");
        // The exchange no longer returns the deposit, and its account is still read for the invoice.
        account.Exchange.Forget("dep-1");
        var restarted = Restarted(host);
        var held = new Pause();
        account.Exchange.BeforeRead = (_, _) => held.HoldAsync();

        var look = await restarted.Watcher.LookAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await held.WaitUntilHeldAsync();
        Assert.Empty(host.Payments.Payments);
        held.Release.SetResult();
        await look.Owed.WaitAsync(TimeSpan.FromSeconds(30));

        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal("inv-1", payment.InvoiceId);
        Assert.Equal(RecordedPaymentStatus.Settled, payment.Status);
        Assert.Equal(payment.PaymentId, (await host.DepositAsync("dep-1")).PaymentId);
    }

    [Fact]
    public async Task The_watcher_goes_on_reading_accounts_while_a_payment_that_was_never_written_takes_its_time()
    {
        const string otherStore = Store + "-other";
        await using var host = await SteppedAsync(database);
        var slow = await host.AddAccountAsync(Store);
        await OwedAsync(host, slow, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        var fast = await host.AddAccountAsync(otherStore);
        var restarted = Restarted(host);
        // BTCPay Server's database takes its time with the payment that was never written.
        var held = new Pause();
        restarted.Get<SteppedRecorder>().BeforeAdd = _ => held.HoldAsync();

        await restarted.Watcher.StartAsync(CancellationToken.None);
        try
        {
            await held.WaitUntilHeldAsync();
            // A payer of another invoice, on another account, pays meanwhile.
            await host.ReserveAsync(otherStore, "inv-2");
            host.Advance(Second);
            fast.Exchange.Put(host.Deposit("dep-2", 15m));
            host.Advance(TimeSpan.FromSeconds(15));
            restarted.Watcher.RequestRead(fast.AccountKey, TimeSpan.Zero);

            await UntilAsync(() => host.Payments.Payments.Count > 0, "the other invoice has its payment");

            Assert.Equal("inv-2", host.Payments.Single().InvoiceId);
            Assert.Null((await host.DepositAsync("dep-1")).PaymentId);

            held.Release.SetResult();
            await UntilAsync(() => host.Payments.Payments.Count == 2, "the payment that was never written is there");
            Assert.Equal(["inv-1", "inv-2"], host.Payments.Payments.Values.Select(p => p.InvoiceId).Order().ToArray());
        }
        finally
        {
            held.Release.TrySetResult();
            await restarted.Watcher.StopAsync(CancellationToken.None);
            // The payment is there before its pass has noted it on the deposit and counted it in the
            // settlement ledger. The next test empties the tables; the pass must not be at work then.
            await restarted.Watcher.StartedWorkAsync();
        }
    }

    [Fact]
    public async Task One_pass_over_the_payments_that_were_never_written_is_at_work_at_a_time()
    {
        await using var host = await SteppedAsync(database);
        var account = await host.AddAccountAsync(Store);
        await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        var restarted = Restarted(host);
        var held = new Pause();
        restarted.Get<SteppedRecorder>().BeforeAdd = _ => held.HoldAsync();

        var first = await restarted.Watcher.LookAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await held.WaitUntilHeldAsync();
        var second = await restarted.Watcher.LookAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(first.Owed.IsCompleted);
        Assert.Same(first.Owed, second.Owed);
        held.Release.SetResult();
        await first.Owed.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Single(host.Payments.Added);
        // The next look starts a pass of its own again.
        var third = await restarted.Watcher.LookAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotSame(first.Owed, third.Owed);
        await third.Owed.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Single(host.Payments.Added);
    }

    [Fact]
    public async Task An_error_in_the_pass_over_the_payments_that_were_never_written_is_logged_and_a_later_look_tries_again()
    {
        var stepped = new SteppedDatabase(database);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(stepped));
        var account = await host.AddAccountAsync(Store);
        await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        var restarted = Restarted(host);
        // The database fails at the moment the pass asks which payments are missing, with an error that
        // no second try of the query cures.
        stepped.BeforeNextQuery(
            text => text.Contains("\"PaymentId\" IS NULL", StringComparison.Ordinal) && text.Contains("ORDER BY", StringComparison.Ordinal),
            () => throw new InvalidOperationException("The database is out of memory."));

        var look = await restarted.Watcher.LookAsync().WaitAsync(TimeSpan.FromSeconds(30));
        // Nobody waits for the pass, so it has to end without an error of its own and say what happened.
        await look.Owed.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(look.Owed.IsCompletedSuccessfully);
        Assert.Empty(host.Payments.Payments);
        var line = Assert.Single(host.Logs.Of<DepositWatcher>(), l => l.Level == LogLevel.Error);
        Assert.Contains("Looking for deposits whose payment was never written failed", line.Message);
        Assert.Contains("The database is out of memory.", line.Everything);

        // Not on every look of the watcher, and not an interval later either.
        var again = await restarted.Watcher.LookAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await again.Owed.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Empty(host.Payments.Payments);
        host.Advance(TimeSpan.FromSeconds(30));
        var later = await restarted.Watcher.LookAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await later.Owed.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("inv-1", host.Payments.Single().InvoiceId);
    }

    [Fact]
    public async Task One_payment_that_cannot_be_written_does_not_hold_up_the_others()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountAsync(Store);
        var second = await host.AddAccountAsync(Store);
        await OwedAsync(host, first, "inv-1", "dep-1");
        host.Advance(Second);
        await OwedAsync(host, second, "inv-2", "dep-2");
        await StopWatchingAsync(host);
        host.Payments.UnavailableInvoices.Add("inv-1");

        Assert.Equal(1, await Restarted(host).Watcher.WriteOwedPaymentsAsync());

        Assert.Equal("inv-2", host.Payments.Single().InvoiceId);
        Assert.Null((await host.DepositAsync("dep-1")).PaymentId);
        Assert.NotNull((await host.DepositAsync("dep-2")).PaymentId);
    }

    [Fact]
    public async Task A_payment_whose_write_breaks_off_does_not_hold_up_the_others_and_is_tried_again_later()
    {
        var stepped = new SteppedDatabase(database);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(stepped));
        var first = await host.AddAccountAsync(Store);
        var second = await host.AddAccountAsync(Store);
        await OwedAsync(host, first, "inv-1", "dep-1");
        host.Advance(Second);
        await OwedAsync(host, second, "inv-2", "dep-2");
        await StopWatchingAsync(host);
        var restarted = Restarted(host);
        // The plugin's database fails while the older of the two deposits is worked on, before anything
        // is written for it.
        stepped.BeforeNextQuery(
            text => text.Contains(".\"Accounts\"", StringComparison.Ordinal),
            () => throw new InvalidOperationException("The database is out of memory."));

        Assert.Equal(1, await restarted.Watcher.WriteOwedPaymentsAsync());

        Assert.Equal("inv-2", host.Payments.Single().InvoiceId);
        Assert.Null((await host.DepositAsync("dep-1")).PaymentId);
        Assert.NotNull((await host.DepositAsync("dep-2")).PaymentId);
        var line = Assert.Single(host.Logs.Of<DepositWatcher>(), l => l.Level == LogLevel.Error);
        Assert.Contains("writing its missing payment broke off", line.Message);
        Assert.Contains("The database is out of memory.", line.Everything);

        // Tried again like every write that failed: an interval later, and not before.
        host.Advance(DepositFollowPolicy.FollowInterval - Second);
        Assert.Equal(0, await restarted.Watcher.WriteOwedPaymentsAsync());
        host.Advance(Second);
        Assert.Equal(1, await restarted.Watcher.WriteOwedPaymentsAsync());
        Assert.Equal(2, host.Payments.Payments.Count);
        Assert.NotNull((await host.DepositAsync("dep-1")).PaymentId);
    }
}
