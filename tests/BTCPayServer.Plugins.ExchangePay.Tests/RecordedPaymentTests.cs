using BTCPayServer.Client.Models;
using BTCPayServer.Events;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using BTCPayServer.Services.Invoices;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using PaymentStatus = BTCPayServer.Data.PaymentStatus;
using StoreData = BTCPayServer.Data.StoreData;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The payment of a deposit on BTCPay Server's own invoices and payments, with BTCPay Server's own watcher
/// of invoices deciding the invoice's state: what the invoice becomes when the payment is written, found,
/// or written by one of two processes, and what the tries after a failed one leave in BTCPay Server's
/// table of payments.
/// </summary>
public sealed class RecordedPaymentTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private static string NewStoreId() => "store-" + Guid.NewGuid().ToString("N")[..16];

    /// <summary>An invoice whose payer opened the method and picked Tron: an account waits for its deposit.</summary>
    private static async Task<Checkout.Created> WaitingAsync(Checkout checkout, StoreData store, decimal price)
    {
        var created = await checkout.CreateInvoiceAsync(store, price);
        Assert.True(await checkout.ActivateAsync(created.Id), await checkout.InvoiceLogTextAsync(created.Id));
        Assert.True((await checkout.PickAsync(created.Id, "tron")).Ok);
        return created;
    }

    /// <summary>The same on a recorder that a test can stop or fail between two steps, in every process.</summary>
    private static Task<Checkout> SteppedAsync(TestDatabase database) => Checkout.CreateAsync(database, configure: services =>
    {
        services.AddSingleton<BTCPayPaymentRecorder>();
        services.AddSingleton(provider => new SteppedRecorder(provider.GetRequiredService<BTCPayPaymentRecorder>()));
        services.AddSingleton<IPaymentRecorder>(provider => provider.GetRequiredService<SteppedRecorder>());
    });

    /// <summary>A deposit that got its invoice while BTCPay Server could not be written: an owner, and no payment.</summary>
    private static async Task<Data.DepositData> OwedAsync(Checkout checkout, TestAccount account, string invoiceId, decimal amount)
    {
        var host = checkout.Host;
        var recorder = host.Get<SteppedRecorder>();
        host.Advance(TimeSpan.FromSeconds(15));
        account.Exchange.Put(host.Deposit("dep-1", amount));
        recorder.BeforeAdd = _ => throw new InvalidOperationException("The database is not available.");
        await host.WatchAsync();
        recorder.BeforeAdd = null;
        var owed = await host.DepositAsync("dep-1");
        Assert.Equal(invoiceId, owed.InvoiceId);
        Assert.Null(owed.PaymentId);
        Assert.Empty((await checkout.InvoiceAsync(invoiceId)).GetPayments(false));
        return owed;
    }

    [Fact]
    public async Task A_write_from_what_is_stored_never_makes_a_payment_count_that_does_not()
    {
        await using var checkout = await SteppedAsync(database);
        checkout.UseRealClock();
        await checkout.StartInvoiceWatcherAsync();
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await host.AddAccountAsync(store.Id);
        var created = await WaitingAsync(checkout, store, 40m);
        var owed = await OwedAsync(checkout, account, created.Id, 40m);
        Assert.Equal(DepositState.Settled, owed.State);
        // Another server learns that the exchange took the deposit back, and writes the payment as one
        // that does not count. This one still has the deposit as it was.
        var other = checkout.Fork();
        Assert.Equal(PaymentRecordOutcome.Added, await other.Host.Get<IPaymentRecorder>().AddAsync(new DepositPayment
        {
            InvoiceId = created.Id,
            PaymentMethodId = owed.PaymentMethodId!,
            PaymentId = DepositPaymentMapping.PaymentId(account.AccountKey, "dep-1"),
            Asset = "USDT",
            Amount = 40m,
            Status = RecordedPaymentStatus.Unaccounted,
            ReceivedAt = owed.Timestamp,
            Destination = owed.Address,
            Details = new() { Exchange = "binance", AccountId = account.Id, DepositId = "dep-1", State = DepositState.Failed }
        }));

        var result = await host.DepositDecisions.WritePaymentAsync(store.Id, owed.Id);

        Assert.Equal(PaymentWriteOutcome.Found, result.Outcome);
        Assert.Equal("Unaccounted", (await host.DepositAsync("dep-1")).PaymentStatus);
        // BTCPay Server is told to look, and finds nothing that counts.
        Assert.Contains(checkout.PublishedOf<InvoiceNeedUpdateEvent>(), e => e.InvoiceId == created.Id);
        var invoice = await checkout.WaitForStatusAsync(created.Id, InvoiceStatus.Settled, TimeSpan.FromSeconds(2));
        Assert.Equal(PaymentStatus.Unaccounted, Assert.Single(invoice.GetPayments(false)).Status);
        Assert.Equal(InvoiceStatus.New, invoice.Status);
    }

    [Fact]
    public async Task A_payment_written_just_before_an_error_is_found_by_the_next_try_and_written_once()
    {
        await using var checkout = await SteppedAsync(database);
        checkout.UseRealClock();
        await checkout.StartInvoiceWatcherAsync();
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await host.AddAccountAsync(store.Id);
        var created = await WaitingAsync(checkout, store, 40m);
        host.Advance(TimeSpan.FromSeconds(15));
        account.Exchange.Put(host.Deposit("dep-1", 40m));
        var recorder = host.Get<SteppedRecorder>();
        // The write goes through, and the answer never arrives.
        recorder.AfterAdd = (_, _) => throw new TimeoutException("The connection was lost.");
        await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"]));
        recorder.AfterAdd = null;

        // Whether anything was written is not known: the deposit keeps its invoice and has no note.
        var unknown = await host.DepositAsync("dep-1");
        Assert.Equal(created.Id, unknown.InvoiceId);
        Assert.Null(unknown.PaymentId);
        Assert.Single((await checkout.InvoiceAsync(created.Id)).GetPayments(false));

        var result = await host.DepositDecisions.WritePaymentAsync(store.Id, unknown.Id);

        Assert.Equal(PaymentWriteOutcome.Found, result.Outcome);
        var invoice = await checkout.WaitForStatusAsync(created.Id, InvoiceStatus.Settled);
        Assert.Equal(InvoiceStatus.Settled, invoice.Status);
        var payment = Assert.Single(invoice.GetPayments(false));
        Assert.Equal(PaymentStatus.Settled, payment.Status);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(payment.Id, row.PaymentId);
        Assert.Equal("Settled", row.PaymentStatus);
        // Announced as received once, by the write that went through.
        Assert.Single(checkout.PublishedOf<InvoiceEvent>(), e => e.Name == InvoiceEvent.ReceivedPayment);
    }

    /// <summary>
    /// BTCPay Server's database refuses every new payment until what is returned is disposed, and answers
    /// everything else: a fault of the one write, as a full disk is.
    /// </summary>
    private Task<IAsyncDisposable> RefuseNewPaymentsAsync() => RefusePaymentsAsync("INSERT");

    /// <summary>The same for every change to a payment that is there.</summary>
    private Task<IAsyncDisposable> RefusePaymentChangesAsync() => RefusePaymentsAsync("UPDATE");

    private async Task<IAsyncDisposable> RefusePaymentsAsync(string operation)
    {
        var name = "refuse_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync(
            $"CREATE FUNCTION {name}() RETURNS trigger AS $$ " +
            "BEGIN RAISE EXCEPTION 'could not extend file: no space left on device'; END $$ LANGUAGE plpgsql; " +
            $"CREATE TRIGGER {name} BEFORE {operation} ON \"Payments\" FOR EACH ROW EXECUTE FUNCTION {name}()");
        return new Undo(() => ExecuteAsync($"DROP TRIGGER IF EXISTS {name} ON \"Payments\"; DROP FUNCTION IF EXISTS {name}()"));
    }

    /// <summary>The rows BTCPay Server's own table of payments holds for an invoice, asked of the database itself.</summary>
    private async Task<long> PaymentRowsAsync(string invoiceId)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT COUNT(*) FROM \"Payments\" WHERE \"InvoiceDataId\" = @invoice", connection);
        command.Parameters.AddWithValue("invoice", invoiceId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static int Received(params Checkout[] processes) =>
        processes.Sum(p => p.PublishedOf<InvoiceEvent>().Count(e => e.Name == InvoiceEvent.ReceivedPayment));

    private static int WriteErrors(TestHost host) =>
        host.Logs.Of<DepositService>().Count(l => l.Level == LogLevel.Error && l.Message.Contains("the payment could not be written"));

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class Undo(Func<Task> undo) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await undo();
    }

    [Fact]
    public async Task A_payment_BTCPay_Server_could_not_store_is_not_taken_for_one_on_another_invoice()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        checkout.UseRealClock();
        await checkout.StartInvoiceWatcherAsync();
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await host.AddAccountAsync(store.Id);
        var created = await WaitingAsync(checkout, store, 40m);
        host.Advance(TimeSpan.FromSeconds(15));
        account.Exchange.Put(host.Deposit("dep-1", 40m));

        Data.DepositData row;
        await using (await RefuseNewPaymentsAsync())
        {
            await host.WatchAsync();

            // Nothing was written, and nothing says where else the payment would be: it is nowhere.
            row = await host.DepositAsync("dep-1");
            Assert.Equal(created.Id, row.InvoiceId);
            Assert.Null(row.PaymentId);
            Assert.Empty((await checkout.InvoiceAsync(created.Id)).GetPayments(false));
            Assert.Contains(host.Logs.Of<DepositService>(), l => l.Level == LogLevel.Error && l.Message.Contains("the payment could not be written"));
            Assert.DoesNotContain(host.Logs.Of<DepositService>(), l => l.Message.Contains("another invoice"));
            // A person who asks while the fault lasts hears of an error, not of another invoice.
            Assert.Equal(PaymentWriteOutcome.Failed, (await host.DepositDecisions.WritePaymentAsync(store.Id, row.Id)).Outcome);
        }

        // The fault is over: the same write goes through.
        var result = await host.DepositDecisions.WritePaymentAsync(store.Id, row.Id);

        Assert.Equal(PaymentWriteOutcome.Written, result.Outcome);
        var invoice = await checkout.WaitForStatusAsync(created.Id, InvoiceStatus.Settled);
        Assert.Equal(InvoiceStatus.Settled, invoice.Status);
        Assert.Equal(result.Deposit!.PaymentId, Assert.Single(invoice.GetPayments(false)).Id);
    }

    [Fact]
    public async Task A_payment_that_is_on_another_invoice_is_a_conflict_and_nothing_is_written()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        checkout.UseRealClock();
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await host.AddAccountAsync(store.Id);
        // An invoice that got the payment of this very deposit before.
        var other = await checkout.CreateInvoiceAsync(store, 40m);
        Assert.True(await checkout.ActivateAsync(other.Id));
        Assert.Equal(PaymentRecordOutcome.Added, await host.Get<IPaymentRecorder>().AddAsync(new DepositPayment
        {
            InvoiceId = other.Id,
            PaymentMethodId = Checkout.Id().ToString(),
            PaymentId = DepositPaymentMapping.PaymentId(account.AccountKey, "dep-1"),
            Asset = "USDT",
            Amount = 40m,
            Status = RecordedPaymentStatus.Settled,
            ReceivedAt = host.Now,
            Details = new() { Exchange = "binance", AccountId = account.Id, DepositId = "dep-1", State = DepositState.Settled }
        }));
        var created = await WaitingAsync(checkout, store, 40m);
        host.Advance(TimeSpan.FromSeconds(15));
        account.Exchange.Put(host.Deposit("dep-1", 40m));

        await host.WatchAsync();

        var row = await host.DepositAsync("dep-1");
        Assert.Equal(created.Id, row.InvoiceId);
        Assert.Null(row.PaymentId);
        Assert.Empty((await checkout.InvoiceAsync(created.Id)).GetPayments(false));
        Assert.Single((await checkout.InvoiceAsync(other.Id)).GetPayments(false));
        Assert.Contains(host.Logs.Of<DepositService>(), l => l.Level == LogLevel.Error &&
            l.Message.Contains("a payment with its id exists on another invoice"));
        Assert.Equal(PaymentWriteOutcome.Conflict, (await host.DepositDecisions.WritePaymentAsync(store.Id, row.Id)).Outcome);
    }

    [Fact]
    public async Task The_deposit_notes_the_status_its_payment_has_not_the_one_that_was_asked_for()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        checkout.UseRealClock();
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await host.AddAccountAsync(store.Id);
        var created = await WaitingAsync(checkout, store, 40m);
        host.Advance(TimeSpan.FromSeconds(15));
        account.Exchange.Put(host.Deposit("dep-1", 40m));
        await host.WatchAsync();
        var settled = await host.DepositAsync("dep-1");
        Assert.Equal("Settled", settled.PaymentStatus);

        // The exchange repeats an older status of the deposit. BTCPay Server keeps the payment settled.
        account.Exchange.Put(host.Deposit("dep-1", 40m, state: DepositState.Processing, timestamp: settled.Timestamp));
        host.Advance(TimeSpan.FromSeconds(30));
        await host.WatchAsync();

        Assert.Equal(PaymentStatus.Settled, Assert.Single((await checkout.InvoiceAsync(created.Id)).GetPayments(false)).Status);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Processing, row.State);
        Assert.Equal("Settled", row.PaymentStatus);
    }

    [Fact]
    public async Task A_payment_found_on_the_invoice_has_BTCPay_Server_look_at_the_invoice_again()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        checkout.UseRealClock();
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await host.AddAccountAsync(store.Id);
        var created = await WaitingAsync(checkout, store, 40m);
        host.Advance(TimeSpan.FromSeconds(15));
        account.Exchange.Put(host.Deposit("dep-1", 40m));

        // The server writes the payment and stops: the deposit got no note of the payment, and BTCPay
        // Server's watcher of invoices, which keeps what it has to look at in memory, never looked.
        await using (await database.RefuseUpdatesAsync("Deposits", "NEW.\"PaymentId\" IS NOT NULL"))
            await host.WatchAsync();
        Assert.Null((await host.DepositAsync("dep-1")).PaymentId);
        var written = Assert.Single((await checkout.InvoiceAsync(created.Id)).GetPayments(false));
        Assert.Equal(PaymentStatus.Settled, written.Status);
        Assert.Equal(InvoiceStatus.New, (await checkout.InvoiceAsync(created.Id)).Status);

        // It starts again and finds the payment under its id.
        var restarted = checkout.Fork();
        await restarted.StartInvoiceWatcherAsync();
        await restarted.Host.WatchAsync();

        var row = await host.DepositAsync("dep-1");
        Assert.Equal(written.Id, row.PaymentId);
        Assert.Equal("Settled", row.PaymentStatus);
        // Nothing but an event makes BTCPay Server decide an invoice's state before the invoice runs out,
        // and then a paid invoice would count as expired and paid late.
        var invoice = await restarted.WaitForStatusAsync(created.Id, InvoiceStatus.Settled);
        Assert.Equal(InvoiceStatus.Settled, invoice.Status);
        Assert.Equal(InvoiceExceptionStatus.None, invoice.ExceptionStatus);
        Assert.Single(invoice.GetPayments(false));
        Assert.Contains(restarted.PublishedOf<InvoiceNeedUpdateEvent>(), e => e.InvoiceId == created.Id);
    }

    [Fact]
    public async Task A_payment_found_updated_already_has_BTCPay_Server_look_at_the_invoice_again()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        checkout.UseRealClock();
        await checkout.StartInvoiceWatcherAsync();
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await host.AddAccountAsync(store.Id);
        var created = await WaitingAsync(checkout, store, 40m);
        host.Advance(TimeSpan.FromSeconds(15));
        account.Exchange.Put(host.Deposit("dep-1", 40m, state: DepositState.Processing));
        await host.WatchAsync();
        // Paid, and not final: BTCPay Server waits for the payment to settle.
        Assert.Equal(InvoiceStatus.Processing, (await checkout.WaitForStatusAsync(created.Id, InvoiceStatus.Processing)).Status);

        // The exchange finishes the deposit. A server that started in the meantime settles the payment
        // and stops before it noted that and before BTCPay Server's watcher of invoices looked.
        account.Exchange.Put(host.Deposit("dep-1", 40m));
        host.Advance(TimeSpan.FromSeconds(30));
        var stopped = checkout.Fork();
        await using (await database.RefuseUpdatesAsync("Deposits", "NEW.\"PaymentStatus\" = 'Settled'"))
            await stopped.Host.WatchAsync();
        Assert.Equal("Processing", (await host.DepositAsync("dep-1")).PaymentStatus);
        Assert.Equal(PaymentStatus.Settled, Assert.Single((await checkout.InvoiceAsync(created.Id)).GetPayments(false)).Status);
        Assert.Equal(InvoiceStatus.Processing, (await checkout.InvoiceAsync(created.Id)).Status);

        // The next one finds nothing to change on the payment, notes it, and has the invoice looked at.
        var restarted = checkout.Fork();
        await restarted.StartInvoiceWatcherAsync();
        host.Advance(TimeSpan.FromSeconds(30));
        await restarted.Host.WatchAsync();

        Assert.Equal("Settled", (await host.DepositAsync("dep-1")).PaymentStatus);
        var invoice = await restarted.WaitForStatusAsync(created.Id, InvoiceStatus.Settled);
        Assert.Equal(InvoiceStatus.Settled, invoice.Status);
        Assert.Contains(restarted.PublishedOf<InvoiceNeedUpdateEvent>(), e => e.InvoiceId == created.Id);
    }

    [Fact]
    public async Task Whichever_of_two_processes_finds_the_payment_written_tells_BTCPay_Server_to_look()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        checkout.UseRealClock();
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await host.AddAccountAsync(store.Id);
        var created = await WaitingAsync(checkout, store, 1000m);
        var other = checkout.Fork();
        var reservation = Assert.Single(await host.AllReservationsAsync());

        DepositPayment Payment(int number) => new()
        {
            InvoiceId = created.Id,
            PaymentMethodId = reservation.PaymentMethodId,
            PaymentId = DepositPaymentMapping.PaymentId(account.AccountKey, "dep-" + number),
            Asset = "USDT",
            Amount = 10m,
            Status = RecordedPaymentStatus.Settled,
            ReceivedAt = host.Now,
            Destination = reservation.Address,
            Details = new() { Exchange = "binance", AccountId = account.Id, DepositId = "dep-" + number, State = DepositState.Settled }
        };

        int Looks(Checkout process) => process.PublishedOf<InvoiceNeedUpdateEvent>().Count(e => e.InvoiceId == created.Id);
        int Received(Checkout process) => process.PublishedOf<InvoiceEvent>().Count(e => e.Name == InvoiceEvent.ReceivedPayment);
        // Opening the method asked for a look already.
        var before = new[] { Looks(checkout), Looks(other) };

        // Both write the same payment at the same moment, again and again: one of them writes it, the
        // other finds it, before it tried or because its own write was refused.
        var found = new[] { 0, 0 };
        for (var number = 1; number <= 20; number++)
        {
            var payment = Payment(number);
            var outcomes = await Task.WhenAll(
                Task.Run(() => host.Get<IPaymentRecorder>().AddAsync(payment)),
                Task.Run(() => other.Host.Get<IPaymentRecorder>().AddAsync(payment)));
            Assert.Equal([PaymentRecordOutcome.Added, PaymentRecordOutcome.AlreadyRecorded], outcomes.Order());
            found[Array.IndexOf(outcomes, PaymentRecordOutcome.AlreadyRecorded)]++;
        }

        Assert.Equal(20, (await checkout.InvoiceAsync(created.Id)).GetPayments(false).Count);
        // The process that wrote a payment announced it as received. The one that found it has no payment
        // to announce and says that the invoice needs a look, once for every payment it found.
        Assert.Equal(found[0], Looks(checkout) - before[0]);
        Assert.Equal(found[1], Looks(other) - before[1]);
        Assert.Equal(20 - found[0], Received(checkout));
        Assert.Equal(20 - found[1], Received(other));
    }

    // ---- The tries that follow a failed one, on BTCPay Server's own payments ---------------------------

    [Fact]
    public async Task The_watcher_tries_a_payment_BTCPay_Server_could_not_store_again_and_writes_it_once()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        checkout.UseRealClock();
        await checkout.StartInvoiceWatcherAsync();
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await host.AddAccountAsync(store.Id);
        var created = await WaitingAsync(checkout, store, 40m);
        host.Advance(TimeSpan.FromSeconds(15));
        account.Exchange.Put(host.Deposit("dep-1", 40m));

        int reads;
        await using (await RefuseNewPaymentsAsync())
        {
            // The read gives the deposit to the invoice and cannot write the payment, and neither can the
            // watcher's look at the payments that are missing, right after it.
            await host.WatchAsync();
            var owed = await host.DepositAsync("dep-1");
            Assert.Equal(created.Id, owed.InvoiceId);
            Assert.Null(owed.PaymentId);
            var errors = WriteErrors(host);
            Assert.True(errors >= 1);
            reads = account.Exchange.DepositQueries.Count;

            // Its next try, from what is stored and without the exchange, while the fault lasts.
            host.Advance(DepositFollowPolicy.FollowInterval);
            Assert.Equal(0, await host.Watcher.WriteOwedPaymentsAsync());
            Assert.Equal(errors + 1, WriteErrors(host));
            // Not due again yet: BTCPay Server is not asked a second time.
            Assert.Equal(0, await host.Watcher.WriteOwedPaymentsAsync());
            Assert.Equal(errors + 1, WriteErrors(host));
            Assert.Equal(0, await PaymentRowsAsync(created.Id));
            Assert.Null((await host.DepositAsync("dep-1")).PaymentId);
        }

        // The fault is over, and the try that is due next writes the payment.
        host.Advance(DepositWatcher.MaxOwedRetry);
        Assert.Equal(1, await host.Watcher.WriteOwedPaymentsAsync());

        var invoice = await checkout.WaitForStatusAsync(created.Id, InvoiceStatus.Settled);
        Assert.Equal(InvoiceStatus.Settled, invoice.Status);
        var payment = Assert.Single(invoice.GetPayments(false));
        Assert.Equal(PaymentStatus.Settled, payment.Status);
        Assert.Equal(40m, payment.Value);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(payment.Id, row.PaymentId);
        Assert.Equal("Settled", row.PaymentStatus);
        Assert.Equal(reads, account.Exchange.DepositQueries.Count);
        // Nothing is left to try, and nothing is written twice.
        host.Advance(DepositWatcher.MaxOwedRetry);
        Assert.Equal(0, await host.Watcher.WriteOwedPaymentsAsync());
        Assert.Equal(1, await PaymentRowsAsync(created.Id));
        Assert.Equal(1, Received(checkout));
    }

    [Fact]
    public async Task A_payment_BTCPay_Server_holds_and_the_deposit_does_not_note_is_found_there_by_every_later_try()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        checkout.UseRealClock();
        await checkout.StartInvoiceWatcherAsync();
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await host.AddAccountAsync(store.Id);
        var created = await WaitingAsync(checkout, store, 40m);
        host.Advance(TimeSpan.FromSeconds(15));
        account.Exchange.Put(host.Deposit("dep-1", 40m));

        string depositId;
        await using (await database.RefuseUpdatesAsync("Deposits", "NEW.\"PaymentId\" IS NOT NULL"))
        {
            // The read writes the payment, and the plugin's database refuses the note of it.
            await host.WatchAsync();
            depositId = (await host.DepositAsync("dep-1")).Id;
            Assert.Equal(1, await PaymentRowsAsync(created.Id));
            // Every try from here on finds the payment in BTCPay Server's table: the watcher's own...
            host.Advance(DepositWatcher.MaxOwedRetry);
            Assert.Equal(0, await host.Watcher.WriteOwedPaymentsAsync());
            // ...a person's, who is told that the payment is there and could not be noted...
            Assert.Equal(PaymentWriteOutcome.NotNoted, (await host.DepositDecisions.WritePaymentAsync(store.Id, depositId)).Outcome);
            // ...and another server's, which never saw the payment being written.
            var other = checkout.Fork();
            Assert.Equal(PaymentWriteOutcome.NotNoted, (await other.Host.DepositDecisions.WritePaymentAsync(store.Id, depositId)).Outcome);
            Assert.Null((await host.DepositAsync("dep-1")).PaymentId);
            Assert.Equal(1, await PaymentRowsAsync(created.Id));
            Assert.Equal(1, Received(checkout, other));
        }

        // The note can be written again: the watcher's next try finds the payment and notes it.
        host.Advance(DepositWatcher.MaxOwedRetry);
        Assert.Equal(1, await host.Watcher.WriteOwedPaymentsAsync());

        var invoice = await checkout.WaitForStatusAsync(created.Id, InvoiceStatus.Settled);
        Assert.Equal(InvoiceStatus.Settled, invoice.Status);
        var payment = Assert.Single(invoice.GetPayments(false));
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(payment.Id, row.PaymentId);
        Assert.Equal("Settled", row.PaymentStatus);
        Assert.Equal(1, await PaymentRowsAsync(created.Id));
        Assert.Equal(1, Received(checkout));
        Assert.Equal(PaymentWriteOutcome.AlreadyWritten, (await host.DepositDecisions.WritePaymentAsync(store.Id, depositId)).Outcome);
    }

    [Fact]
    public async Task However_many_try_at_the_same_moment_BTCPay_Server_holds_the_payment_of_a_deposit_once()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        checkout.UseRealClock();
        await checkout.StartInvoiceWatcherAsync();
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await host.AddAccountAsync(store.Id);
        var created = await WaitingAsync(checkout, store, 40m);
        host.Advance(TimeSpan.FromSeconds(15));
        account.Exchange.Put(host.Deposit("dep-1", 40m));
        await using (await RefuseNewPaymentsAsync())
            await host.WatchAsync();
        var owed = await host.DepositAsync("dep-1");
        Assert.Equal(created.Id, owed.InvoiceId);
        Assert.Null(owed.PaymentId);
        Assert.Equal(0, await PaymentRowsAsync(created.Id));
        var second = checkout.Fork();
        var third = checkout.Fork();
        // Every wait after a failed try is over, on every server.
        host.Advance(DepositWatcher.MaxOwedRetry);

        // People on two servers, the watchers of three, and a read of the account that returns the deposit.
        var people = Enumerable.Range(0, 6)
            .Select(i => Task.Run(() => (i % 2 == 0 ? host : second.Host).DepositDecisions.WritePaymentAsync(store.Id, owed.Id))).ToArray();
        var watchers = new[] { host, second.Host, third.Host }.Select(h => Task.Run(() => h.Watcher.WriteOwedPaymentsAsync())).ToArray();
        var read = Task.Run(() => third.Host.Reader.ReadAsync(new HistoryRead(account.AccountKey, owed.Timestamp.AddMinutes(-5), host.Now, ["USDT"])));
        var results = await Task.WhenAll(people);
        await Task.WhenAll(watchers);
        await read;

        // What keeps it at one is BTCPay Server's table, which holds a payment's id once.
        Assert.Equal(1, await PaymentRowsAsync(created.Id));
        // Nobody is told of a failure: the payment was written, or found written.
        Assert.All(results, r => Assert.True(r.Ok, r.Outcome.ToString()));
        var invoice = await checkout.WaitForStatusAsync(created.Id, InvoiceStatus.Settled);
        Assert.Equal(InvoiceStatus.Settled, invoice.Status);
        var payment = Assert.Single(invoice.GetPayments(false));
        Assert.Equal(40m, payment.Value);
        Assert.Equal(DepositPaymentMapping.PaymentId(account.AccountKey, "dep-1"), payment.Id);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(payment.Id, row.PaymentId);
        Assert.Equal("Settled", row.PaymentStatus);
        // Announced as received by the one that wrote it.
        Assert.Equal(1, Received(checkout, second, third));
    }

    [Fact]
    public async Task A_payment_BTCPay_Server_could_not_change_is_brought_up_to_date_after_the_invoice_is_no_longer_watched()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        checkout.UseRealClock();
        await checkout.StartInvoiceWatcherAsync();
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await host.AddAccountAsync(store.Id);
        var created = await WaitingAsync(checkout, store, 40m);
        host.Advance(TimeSpan.FromSeconds(15));
        account.Exchange.Put(host.Deposit("dep-1", 40m, state: DepositState.Processing));
        await host.WatchAsync();
        var credited = await host.DepositAsync("dep-1");
        Assert.Equal("Processing", credited.PaymentStatus);
        Assert.Equal(InvoiceStatus.Processing, (await checkout.WaitForStatusAsync(created.Id, InvoiceStatus.Processing)).Status);

        // The exchange takes the deposit back while BTCPay Server's database refuses changes to payments.
        account.Exchange.Put(host.Deposit("dep-1", 40m, state: DepositState.Failed, timestamp: credited.Timestamp));
        host.Advance(TimeSpan.FromSeconds(30));
        await using (await RefusePaymentChangesAsync())
            await host.WatchAsync();

        // The deposit is finished, and the payment still says that it waits.
        var failed = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Failed, failed.State);
        Assert.Equal("Processing", failed.PaymentStatus);
        Assert.Equal(PaymentStatus.Processing, Assert.Single((await checkout.InvoiceAsync(created.Id)).GetPayments(false)).Status);

        // BTCPay Server stops watching the invoice. The deposit is still followed, because its payment is
        // not the one its state calls for, and the next read of the account brings the payment in line.
        foreach (var reservation in await host.AllReservationsAsync())
            await host.Reservations.ReleaseAsync(reservation.Id);
        var over = host.Now.AddMinutes(-1);
        await using (var db = database.CreateContext())
            await db.Reservations.ExecuteUpdateAsync(r => r.SetProperty(x => x.LateUntil, over));
        var reads = account.Exchange.DepositQueries.Count;
        host.Advance(DepositFollowPolicy.FollowInterval);
        Assert.Equal(1, await host.WatchAsync());

        Assert.Equal(reads + 1, account.Exchange.DepositQueries.Count);
        var payment = Assert.Single((await checkout.InvoiceAsync(created.Id)).GetPayments(false));
        Assert.Equal(PaymentStatus.Unaccounted, payment.Status);
        Assert.Equal("Unaccounted", (await host.DepositAsync("dep-1")).PaymentStatus);
        Assert.Equal(1, await PaymentRowsAsync(created.Id));
        // Nothing is left to follow.
        host.Advance(DepositFollowPolicy.FollowInterval);
        Assert.Equal(0, await host.WatchAsync());
    }
}
