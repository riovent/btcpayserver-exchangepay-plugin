using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// Two server processes on one database, as during a restart that overlaps or a server started twice:
/// what one of them knows about a deposit can be older than what the other has just learnt, and neither
/// sees the other's locks.
/// </summary>
public sealed class TwoServerProcessesTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-two-processes";

    private static int Reads(TestAccount account) => account.Exchange.DepositQueries.Count;

    /// <summary>A host whose every process writes payments through a recorder of its own that a test can stop.</summary>
    private static Task<TestHost> SteppedAsync(TestDatabase database) => TestHost.CreateAsync(database, configure: services =>
    {
        var payments = (IPaymentRecorder)services.Last(d => d.ServiceType == typeof(IPaymentRecorder)).ImplementationInstance!;
        services.AddSingleton(_ => new SteppedRecorder(payments));
        services.AddSingleton<IPaymentRecorder>(provider => provider.GetRequiredService<SteppedRecorder>());
    });

    private static HistoryRead ReadOf(TestHost host, TestAccount account) =>
        new(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"]);

    /// <summary>A deposit that got its invoice while BTCPay Server could not be written, with its invoice no longer watched.</summary>
    private static async Task<DepositData> OwedAsync(TestHost host, TestAccount account)
    {
        var reservation = await host.ReserveAsync(Store, "inv-1");
        account.Exchange.Put(host.Deposit("dep-1", 40m));
        host.Payments.Failure = new InvalidOperationException("The database is not available.");
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        host.Payments.Failure = null;
        await host.Reservations.ReleaseAsync(reservation.Id);
        host.Time.Now = (await host.AllReservationsAsync()).Max(r => r.LateUntil).AddHours(1);
        var owed = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", owed.InvoiceId);
        Assert.Null(owed.PaymentId);
        return owed;
    }

    /// <summary>The exchange takes the deposit back.</summary>
    private static void Reject(TestHost host, TestAccount account, DepositData deposit) =>
        account.Exchange.Put(host.Deposit(deposit.DepositId, deposit.Amount, state: DepositState.Failed, timestamp: deposit.Timestamp));

    private static HistoryRead ReadOf(TestHost host, TestAccount account, DepositData deposit) =>
        new(account.AccountKey, deposit.Timestamp.AddMinutes(-5), host.Now, ["USDT"]);

    // ---- What is stored in one process, what the exchange says in the other --------------------------

    [Fact]
    public async Task A_write_from_what_is_stored_does_not_undo_what_the_other_process_has_just_learnt()
    {
        await using var host = await SteppedAsync(database);
        var account = await host.AddAccountAsync(Store);
        var owed = await OwedAsync(host, account);
        var other = host.Fork();
        var held = new Pause();
        host.Get<SteppedRecorder>().BeforeAdd = _ => held.HoldAsync();

        // The first process has the deposit as settled and is about to write its payment from that.
        var write = Task.Run(() => host.DepositDecisions.WritePaymentAsync(Store, owed.Id));
        await held.WaitUntilHeldAsync();
        // The second one learns that the exchange took the deposit back, and writes the payment by that.
        Reject(host, account, owed);
        await other.Reader.ReadAsync(ReadOf(other, account, owed)).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(RecordedPaymentStatus.Unaccounted, host.Payments.Single().Status);
        held.Release.SetResult();
        var result = await write;

        // The first one finds the payment and leaves it as it is.
        Assert.Equal(PaymentWriteOutcome.Found, result.Outcome);
        Assert.Equal(RecordedPaymentStatus.Unaccounted, host.Payments.Single().Status);
        Assert.Single(host.Payments.Added);
        Assert.Empty(host.Payments.Updated);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Failed, row.State);
        Assert.Equal("Unaccounted", row.PaymentStatus);
    }

    [Fact]
    public async Task What_the_other_process_learns_right_after_a_write_from_what_is_stored_corrects_it()
    {
        await using var host = await SteppedAsync(database);
        var account = await host.AddAccountAsync(Store);
        var owed = await OwedAsync(host, account);
        var other = host.Fork();
        var held = new Pause();
        // The first process has written the payment as settled and has not noted it yet.
        host.Get<SteppedRecorder>().AfterAdd = (_, _) => held.HoldAsync();

        var write = Task.Run(() => host.DepositDecisions.WritePaymentAsync(Store, owed.Id));
        await held.WaitUntilHeldAsync();
        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);
        Reject(host, account, owed);
        await other.Reader.ReadAsync(ReadOf(other, account, owed)).WaitAsync(TimeSpan.FromSeconds(30));
        held.Release.SetResult();
        var result = await write;

        // The note of the first one, which knew less, does not replace the second one's.
        Assert.True(result.Ok);
        Assert.Equal(RecordedPaymentStatus.Unaccounted, host.Payments.Single().Status);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Failed, row.State);
        Assert.Equal("Unaccounted", row.PaymentStatus);
        Assert.Equal("Unaccounted", result.Deposit!.PaymentStatus);
    }

    [Fact]
    public async Task Two_processes_that_make_up_for_the_same_payment_write_it_once()
    {
        await using var host = await SteppedAsync(database);
        var account = await host.AddAccountAsync(Store);
        var owed = await OwedAsync(host, account);
        // Inside the two weeks in which the watcher still tries by itself.
        var other = host.Fork();

        var passes = await Task.WhenAll(
            Task.Run(() => host.Watcher.WriteOwedPaymentsAsync()),
            Task.Run(() => other.Watcher.WriteOwedPaymentsAsync()),
            Task.Run(async () => (await host.DepositDecisions.WritePaymentAsync(Store, owed.Id)).Ok ? 1 : 0),
            Task.Run(async () => (await other.DepositDecisions.WritePaymentAsync(Store, owed.Id)).Ok ? 1 : 0));

        Assert.Single(host.Payments.Added);
        Assert.Empty(host.Payments.Updated);
        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(host.Payments.Single().PaymentId, row.PaymentId);
        Assert.Equal("Settled", row.PaymentStatus);
        Assert.Equal(1, passes[2]);
        Assert.Equal(1, passes[3]);
    }

    // ---- A credit by hand ---------------------------------------------------------------------------

    /// <summary>An invoice lookup that lets a test act at the moment a decision by hand looks its invoice up.</summary>
    private sealed class SteppedInvoices(IInvoiceLookup inner) : IInvoiceLookup
    {
        public Func<Task>? BeforeGet { get; set; }

        public async Task<InvoiceSnapshot?> GetAsync(string invoiceId, CancellationToken cancellationToken = default)
        {
            if (BeforeGet is { } before)
                await before();
            return await inner.GetAsync(invoiceId, cancellationToken);
        }

        public Task<IReadOnlyDictionary<string, InvoiceSnapshot>> GetManyAsync(IReadOnlyCollection<string> invoiceIds, CancellationToken cancellationToken = default) =>
            inner.GetManyAsync(invoiceIds, cancellationToken);
    }

    /// <summary>A settled deposit nobody owns, found by a read a person asked for, and an open invoice to credit it to.</summary>
    private static async Task<DepositData> StrayAsync(TestHost host, TestAccount account)
    {
        account.Exchange.Put(host.Deposit("dep-1", 40m));
        await host.Reader.ReadAsync(ReadOf(host, account));
        var stray = await host.DepositAsync("dep-1");
        Assert.Null(stray.InvoiceId);
        host.OpenInvoice(Store, "inv-1");
        return stray;
    }

    [Fact]
    public async Task A_credit_by_hand_does_not_go_by_a_state_the_other_process_has_just_replaced()
    {
        await using var host = await SteppedAsync(database);
        var account = await host.AddAccountAsync(Store);
        var stray = await StrayAsync(host, account);
        var other = host.Fork();
        var invoices = new SteppedInvoices(host.Invoices)
        {
            // The person's request has read the deposit as settled. Before it takes the deposit for the
            // invoice, the other process learns that the exchange took the deposit back.
            BeforeGet = async () =>
            {
                Reject(host, account, stray);
                await other.Reader.ReadAsync(ReadOf(other, account, stray)).WaitAsync(TimeSpan.FromSeconds(30));
            }
        };
        var decisions = new DepositDecisions(database.Factory, host.Deposits, host.Get<DepositLocks>(), invoices,
            host.Get<IPaymentRecorder>(), host.Time, host.Logs.For<DepositDecisions>());

        var result = await decisions.AssignDepositAsync(Store, stray.Id, "inv-1");

        Assert.False(result.Ok);
        Assert.Contains("rejected or returned this deposit", result.Error);
        Assert.Empty(host.Payments.Payments);
        var row = await host.DepositAsync("dep-1");
        Assert.Null(row.InvoiceId);
        Assert.Equal(DepositState.Failed, row.State);
    }

    [Fact]
    public async Task What_the_other_process_learns_while_a_credit_by_hand_is_written_decides_the_payment()
    {
        await using var host = await SteppedAsync(database);
        var account = await host.AddAccountAsync(Store);
        var stray = await StrayAsync(host, account);
        var other = host.Fork();
        var held = new Pause();
        host.Get<SteppedRecorder>().BeforeAdd = _ => held.HoldAsync();

        // The deposit is the invoice's; its payment is about to be written from what was stored.
        var credit = Task.Run(() => host.DepositDecisions.AssignDepositAsync(Store, stray.Id, "inv-1"));
        await held.WaitUntilHeldAsync();
        Reject(host, account, stray);
        await other.Reader.ReadAsync(ReadOf(other, account, stray)).WaitAsync(TimeSpan.FromSeconds(30));
        held.Release.SetResult();
        await credit;

        // The payment says what the exchange said last: it does not count.
        var payment = host.Payments.Single();
        Assert.Equal("inv-1", payment.InvoiceId);
        Assert.Equal(RecordedPaymentStatus.Unaccounted, payment.Status);
        Assert.Empty(host.Payments.Updated);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Equal(DepositState.Failed, row.State);
        Assert.Equal("Unaccounted", row.PaymentStatus);
    }

    /// <summary>A host whose every process writes to the database through contexts a test can stop before a write.</summary>
    private static async Task<(TestHost Host, SteppedDatabase Database)> SteppedWritesAsync(TestDatabase database)
    {
        var stepped = new SteppedDatabase(database);
        var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(stepped));
        return (host, stepped);
    }

    [Fact]
    public async Task A_credit_by_hand_that_falls_into_a_read_of_the_other_process_ends_as_that_read_was_told()
    {
        var (host, stepped) = await SteppedWritesAsync(database);
        await using var disposing = host;
        var account = await host.AddAccountAsync(Store);
        var stray = await StrayAsync(host, account);
        var other = host.Fork();
        Reject(host, account, stray);
        AssignResult? credit = null;
        // The other process has loaded the deposit, which nobody owns, and is about to save that the
        // exchange took it back. The person's decision falls in between: it goes by the settled deposit
        // that is still stored, and its payment is written as one that counts.
        stepped.BeforeNextSave(async () => credit = await host.DepositDecisions.AssignDepositAsync(Store, stray.Id, "inv-1"));

        await other.Reader.ReadAsync(ReadOf(other, account, stray)).WaitAsync(TimeSpan.FromSeconds(30));

        // The read sees the decision it did not load, and brings the payment in line with what it was told.
        Assert.True(credit!.Ok, credit.Error);
        var payment = host.Payments.Single();
        Assert.Equal("inv-1", payment.InvoiceId);
        Assert.Equal(RecordedPaymentStatus.Unaccounted, payment.Status);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Equal(DepositState.Failed, row.State);
        Assert.Equal("Unaccounted", row.PaymentStatus);
    }

    /// <summary>
    /// A deposit the exchange first reported without an amount, so that no invoice fitted, although one
    /// waits at its address: the next read, which is told the amount, would credit that invoice.
    /// </summary>
    private static async Task<DepositData> NotYetCreditedAsync(TestHost host, TestAccount account)
    {
        await host.ReserveAsync(Store, "inv-1");
        host.Advance(TimeSpan.FromSeconds(15));
        account.Exchange.Put(host.Deposit("dep-1", 0m));
        await host.Reader.ReadAsync(ReadOf(host, account));
        var stray = await host.DepositAsync("dep-1");
        Assert.Null(stray.InvoiceId);
        account.Exchange.Put(host.Deposit("dep-1", 40m, timestamp: stray.Timestamp));
        return stray;
    }

    [Fact]
    public async Task The_rules_leave_a_deposit_alone_that_a_person_sets_aside_while_the_other_process_reads_it()
    {
        var (host, stepped) = await SteppedWritesAsync(database);
        await using var disposing = host;
        var account = await host.AddAccountAsync(Store);
        var stray = await NotYetCreditedAsync(host, account);
        var other = host.Fork();
        // The other process has loaded the deposit as one to decide on, and has not saved yet.
        stepped.BeforeNextSave(async () => Assert.True(await host.DepositDecisions.SetAsideAsync(Store, stray.Id, true)));

        await other.Reader.ReadAsync(ReadOf(other, account, stray)).WaitAsync(TimeSpan.FromSeconds(30));

        var row = await host.DepositAsync("dep-1");
        Assert.Equal(40m, row.Amount);
        Assert.NotNull(row.SetAsideAt);
        Assert.Null(row.InvoiceId);
        Assert.Empty(host.Payments.Payments);
    }

    [Fact]
    public async Task The_rules_do_not_take_a_deposit_that_a_person_sets_aside_at_the_very_moment_they_would()
    {
        var (host, stepped) = await SteppedWritesAsync(database);
        await using var disposing = host;
        var account = await host.AddAccountAsync(Store);
        var stray = await NotYetCreditedAsync(host, account);
        var other = host.Fork();
        // The other process has decided that the deposit is the invoice's, and is about to write that.
        stepped.BeforeNextStatement(text => text.Contains("\"AssignedManually\"", StringComparison.Ordinal),
            async () => Assert.True(await host.DepositDecisions.SetAsideAsync(Store, stray.Id, true)));

        await other.Reader.ReadAsync(ReadOf(other, account, stray)).WaitAsync(TimeSpan.FromSeconds(30));

        var row = await host.DepositAsync("dep-1");
        Assert.NotNull(row.SetAsideAt);
        Assert.Null(row.InvoiceId);
        Assert.Empty(host.Payments.Payments);
    }

    // ---- One process at a time at an account ---------------------------------------------------------

    [Fact]
    public async Task The_turn_at_an_account_is_one_processs_at_a_time_and_free_again_when_it_is_given_up()
    {
        await database.ResetAsync();
        await using var first = database.CreateContext();
        await using var second = database.CreateContext();

        var turn = await AccountTurn.TakeAsync(first, "binance:one", TimeSpan.FromSeconds(5), CancellationToken.None);
        // Another account is nobody's business.
        await using (await AccountTurn.TakeAsync(second, "binance:two", TimeSpan.FromSeconds(5), CancellationToken.None))
        {
        }
        var waited = await Assert.ThrowsAsync<AccountBusyException>(() =>
            AccountTurn.TakeAsync(second, "binance:one", TimeSpan.FromMilliseconds(500), CancellationToken.None));
        // What the account's page and the log then say is the cause, not "unexpected error".
        Assert.Equal("Another server process is still at work on the deposits of this exchange account.", ErrorText.Describe(waited));
        await turn.EnsureHeldAsync(CancellationToken.None);

        await turn.DisposeAsync();

        await using var next = await AccountTurn.TakeAsync(second, "binance:one", TimeSpan.FromSeconds(5), CancellationToken.None);
        await next.EnsureHeldAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_turn_whose_connection_is_gone_is_known_to_be_lost_and_free_for_the_next()
    {
        await database.ResetAsync();
        await using var first = database.CreateContext();
        await using var second = database.CreateContext();
        var turn = await AccountTurn.TakeAsync(first, "binance:one", TimeSpan.FromSeconds(5), CancellationToken.None);
        var session = await first.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync();

        // The database ends the session, as it does for a process that is gone.
        await database.ScalarAsync<bool>($"SELECT pg_terminate_backend({session})");

        await Assert.ThrowsAnyAsync<Exception>(() => turn.EnsureHeldAsync(CancellationToken.None));
        await using (await AccountTurn.TakeAsync(second, "binance:one", TimeSpan.FromSeconds(5), CancellationToken.None))
        {
        }
        await turn.DisposeAsync();
    }

    [Fact]
    public async Task A_process_does_not_ask_the_exchange_while_another_still_acts_on_what_it_was_told()
    {
        await using var host = await SteppedAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        account.Exchange.Put(host.Deposit("dep-1", 40m));
        host.Advance(TimeSpan.FromSeconds(15));
        var other = host.Fork();
        var held = new Pause();
        host.Get<SteppedRecorder>().BeforeAdd = _ => held.HoldAsync();
        var reads = Reads(account);

        // The first process was told that the deposit is settled and is about to write its payment.
        var first = Task.Run(() => host.Reader.ReadAsync(ReadOf(host, account)));
        await held.WaitUntilHeldAsync();
        // The exchange takes the deposit back, and the second process reads the account.
        account.Exchange.Put(host.Deposit("dep-1", 40m, state: DepositState.Failed, timestamp: host.Now));
        var second = Task.Run(() => other.Reader.ReadAsync(ReadOf(other, account)));
        await Task.Delay(600);

        // It waits before it asks: what it is told is then newer than what the first one acts on, and
        // it is acted on later. Asked now, the answer could be overtaken by the first one's older one.
        Assert.False(second.IsCompleted);
        Assert.Equal(reads + 1, Reads(account));

        held.Release.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(reads + 2, Reads(account));
        var payment = host.Payments.Single();
        Assert.Equal(RecordedPaymentStatus.Unaccounted, payment.Status);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Failed, row.State);
        Assert.Equal("Unaccounted", row.PaymentStatus);
        Assert.Equal("inv-1", row.InvoiceId);
    }

    [Fact]
    public async Task Different_accounts_are_read_by_two_processes_at_the_same_time()
    {
        await using var host = await SteppedAsync(database);
        var one = await host.AddAccountAsync(Store);
        var two = await host.AddAccountAsync(Store);
        var other = host.Fork();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        one.Exchange.BeforeRead = async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(60));
        };

        var first = Task.Run(() => host.Reader.ReadAsync(ReadOf(host, one)));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var reads = Reads(two);
        await other.Reader.ReadAsync(ReadOf(other, two)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(reads + 1, Reads(two));
        release.SetResult();
        await first;
    }

    [Fact]
    public async Task A_process_that_stopped_in_the_middle_of_a_read_does_not_keep_the_account_from_the_next()
    {
        await using var host = await SteppedAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        account.Exchange.Put(host.Deposit("dep-1", 40m));
        host.Advance(TimeSpan.FromSeconds(15));
        using var stop = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        account.Exchange.BeforeRead = async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };

        // The first process is stopped while the exchange has not answered.
        var first = Task.Run(() => host.Reader.ReadAsync(ReadOf(host, account), stop.Token));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        account.Exchange.BeforeRead = null;

        var other = host.Fork();
        var result = await other.Reader.ReadAsync(ReadOf(other, account)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, result.Summary.PaymentsAdded);
        Assert.Equal("inv-1", host.Payments.Single().InvoiceId);
    }
}
