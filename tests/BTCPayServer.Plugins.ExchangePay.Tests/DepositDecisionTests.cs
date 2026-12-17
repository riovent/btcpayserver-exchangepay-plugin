using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Payments;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using ExchangePay.Core.Reservations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>What only a person decides about a deposit: which invoice it goes to, or that it is not a payment.</summary>
public sealed class DepositDecisionTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-decide";
    private const string Other = "store-decide-other";
    private const string ByHand = "Credited to the invoice by hand.";
    private const string WaitsAgain = "Crediting it to an invoice by hand failed, so it waits for a decision again.";

    /// <summary>A deposit on an account no invoice waits on, found by reading the account.</summary>
    private static async Task<DepositData> StrayAsync(TestHost host, TestAccount account, string id = "dep-1", decimal amount = 25m,
        DepositState state = DepositState.Settled, string? networkId = "tron")
    {
        account.Exchange.Put(host.Deposit(id, amount, networkId: networkId, state: state));
        await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"]));
        return await host.DepositAsync(id);
    }

    private static async Task AssertWaitsAsync(TestHost host, string exchangeDepositId, string? reason = null)
    {
        var row = await host.DepositAsync(exchangeDepositId);
        Assert.Null(row.InvoiceId);
        Assert.Null(row.StoreId);
        Assert.Null(row.PaymentMethodId);
        Assert.Null(row.PaymentId);
        Assert.Null(row.ReservationId);
        Assert.False(row.AssignedManually);
        Assert.Equal(AttributionKind.Unmatched, row.Attribution);
        if (reason is not null)
            Assert.Equal(reason, row.Reason);
    }

    // ---- Crediting by hand ------------------------------------------------------------------------

    [Fact]
    public async Task A_final_deposit_goes_to_the_invoice_a_person_chose()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        await AssertWaitsAsync(host, "dep-1", "No invoice that is open or still watched has used this account for this asset.");
        Assert.Empty(host.Payments.Added);

        var result = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1");

        Assert.True(result.Ok, result.Error);
        Assert.Equal("inv-1", result.Deposit!.InvoiceId);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Equal(Store, row.StoreId);
        Assert.True(row.AssignedManually);
        Assert.Equal(AttributionKind.Matched, row.Attribution);
        Assert.Equal(ByHand, row.Reason);
        Assert.Equal(ExchangePayAssets.IdOf("USDT"), row.PaymentMethodId);

        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal("inv-1", payment.InvoiceId);
        Assert.Equal(ExchangePayAssets.IdOf("USDT"), payment.PaymentMethodId);
        Assert.Equal("USDT", payment.Asset);
        Assert.Equal(25m, payment.Amount);
        Assert.Equal(0m, payment.AmountOffset);
        Assert.Equal(RecordedPaymentStatus.Settled, payment.Status);
        Assert.True(payment.Details.AssignedManually);
        Assert.False(payment.Details.Late);
        Assert.Equal("dep-1", payment.Details.DepositId);
        Assert.Equal(account.Id, payment.Details.AccountId);
        Assert.Equal(payment.PaymentId, row.PaymentId);
        Assert.Equal("Settled", row.PaymentStatus);

        // The invoice's own log says how the payment got there.
        var log = Assert.Single(host.Payments.Logs);
        Assert.Equal("inv-1", log.InvoiceId);
        Assert.Contains("dep-1", log.Message);
        Assert.Contains("by hand", log.Message);
        Assert.False(log.Warning);

        Assert.Empty(await host.DepositQueries.ListUnmatchedAsync(Store));
    }

    [Theory]
    [InlineData(DepositState.Pending, "has not finished this deposit yet")]
    [InlineData(DepositState.Processing, "has not finished this deposit yet")]
    [InlineData(DepositState.Held, "is holding this deposit")]
    [InlineData(DepositState.Failed, "rejected or returned this deposit")]
    public async Task A_deposit_the_exchange_does_not_count_as_final_is_refused(DepositState state, string why)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account, state: state);

        var result = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1");

        Assert.False(result.Ok);
        Assert.Contains(why, result.Error);
        Assert.Equal(DepositDecisions.WhyNotAssignable(deposit), result.Error);
        Assert.Equal(0, host.Payments.AddCalls);
        Assert.Empty(host.Payments.Logs);
        await AssertWaitsAsync(host, "dep-1");
    }

    [Fact]
    public async Task A_deposit_that_was_refused_can_be_credited_once_the_exchange_calls_it_final()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account, state: DepositState.Processing);
        Assert.False((await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1")).Ok);

        await StrayAsync(host, account, state: DepositState.Settled);
        var result = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1");

        Assert.True(result.Ok, result.Error);
        Assert.Equal(RecordedPaymentStatus.Settled, Assert.Single(host.Payments.Added).Status);
    }

    [Fact]
    public async Task A_deposit_whose_amount_is_not_the_one_the_person_was_shown_is_not_credited()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        // The exchange corrects the amount between the page that asked and the confirmation.
        await using (var db = database.CreateContext())
            Assert.Equal(1, await db.Deposits.Where(d => d.Id == deposit.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Amount, 2500m)));

        var result = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1", 25m);

        Assert.False(result.Ok);
        Assert.Equal(DepositDecisions.AmountChangedText, result.Error);
        Assert.Equal(0, host.Payments.AddCalls);
        await AssertWaitsAsync(host, "dep-1");

        // Decided on the amount as it is now, the deposit is credited with that amount.
        var now = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1", 2500m);
        Assert.True(now.Ok, now.Error);
        Assert.Equal(2500m, Assert.Single(host.Payments.Added).Amount);
    }

    [Fact]
    public async Task A_deposit_without_an_amount_is_refused()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account, amount: 0m);

        var result = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1");

        Assert.False(result.Ok);
        Assert.Equal("The deposit has no amount.", result.Error);
        Assert.Equal(0, host.Payments.AddCalls);
    }

    [Fact]
    public async Task The_invoice_has_to_be_one_of_the_store_that_takes_the_asset()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Other, "inv-other");
        host.OpenInvoice(Store, "inv-eth", "ETH");
        var deposit = await StrayAsync(host, account);

        var unknown = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-none");
        var foreign = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-other");
        var wrongAsset = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-eth");

        Assert.Equal("The invoice was not found in this store.", unknown.Error);
        Assert.Equal("The invoice was not found in this store.", foreign.Error);
        Assert.Equal("The invoice does not accept USDT through ExchangePay.", wrongAsset.Error);
        Assert.Equal(0, host.Payments.AddCalls);
        await AssertWaitsAsync(host, "dep-1", "No invoice that is open or still watched has used this account for this asset.");
    }

    [Fact]
    public async Task A_store_decides_only_about_deposits_on_its_own_accounts()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var theirs = await host.AddAccountAsync(Other);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, theirs);

        var result = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1");

        Assert.Equal("The deposit was not found.", result.Error);
        Assert.False(await host.DepositDecisions.SetAsideAsync(Store, deposit.Id, true));
        Assert.Null(await host.DepositQueries.GetAsync(Store, deposit.Id));
        Assert.Empty(await host.DepositQueries.FindCandidatesAsync(Store, deposit));
        Assert.Equal(0, host.Payments.AddCalls);
        Assert.Null((await host.DepositAsync("dep-1")).SetAsideAt);
        await AssertWaitsAsync(host, "dep-1");
    }

    [Fact]
    public async Task A_deposit_is_credited_to_one_invoice_and_stays_there()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        host.OpenInvoice(Store, "inv-2");
        var deposit = await StrayAsync(host, account);
        Assert.True((await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1")).Ok);

        var again = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-2");
        var same = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1");

        Assert.Equal("The deposit already belongs to invoice inv-1.", again.Error);
        Assert.Equal("The deposit already belongs to invoice inv-1.", same.Error);
        Assert.Equal("inv-1", Assert.Single(host.Payments.Added).InvoiceId);
        Assert.Equal("inv-1", (await host.DepositAsync("dep-1")).InvoiceId);
        // A later read of the account leaves it where the person put it.
        await StrayAsync(host, account);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.True(row.AssignedManually);
        Assert.Single(host.Payments.Added);
    }

    [Fact]
    public async Task Two_decisions_at_the_same_moment_credit_one_invoice()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        for (var i = 1; i <= 6; i++)
            host.OpenInvoice(Store, "inv-" + i);
        var deposit = await StrayAsync(host, account);

        var results = await Task.WhenAll(Enumerable.Range(1, 6)
            .Select(i => Task.Run(() => host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-" + i))));

        var won = Assert.Single(results, r => r.Ok);
        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal(won.Deposit!.InvoiceId, payment.InvoiceId);
        Assert.Equal(payment.InvoiceId, (await host.DepositAsync("dep-1")).InvoiceId);
        Assert.Single(host.Payments.Payments);
    }

    [Fact]
    public async Task An_invoice_that_cannot_take_the_payment_leaves_the_deposit_waiting()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        host.Payments.UnavailableInvoices.Add("inv-1");

        var result = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1");

        Assert.False(result.Ok);
        Assert.False(result.PaymentOwed);
        Assert.Equal("Invoice inv-1 can't take the payment: it no longer exists, or it can no longer be paid with USDT through ExchangePay.", result.Error);
        Assert.Empty(host.Payments.Added);
        Assert.Empty(host.Payments.Logs);
        await AssertWaitsAsync(host, "dep-1", WaitsAgain);
        Assert.Single(await host.DepositQueries.ListUnmatchedAsync(Store));

        // Nothing is left behind that would stop a second try.
        host.Payments.UnavailableInvoices.Clear();
        Assert.True((await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1")).Ok);
        Assert.Equal("inv-1", Assert.Single(host.Payments.Added).InvoiceId);
    }

    [Fact]
    public async Task When_writing_the_payment_ends_in_an_error_the_deposit_stays_with_the_invoice_and_gets_its_payment_later()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        host.Payments.Failure = new InvalidOperationException("The database is not reachable.");

        var result = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1");

        // An error is no answer: the invoice may have the payment. The deposit is the invoice's, and
        // its payment is owed.
        Assert.True(result.Ok, result.Error);
        Assert.True(result.PaymentOwed);
        Assert.Equal("inv-1", result.Deposit!.InvoiceId);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Equal(Store, row.StoreId);
        Assert.True(row.AssignedManually);
        Assert.Equal(ByHand, row.Reason);
        Assert.Null(row.PaymentId);
        Assert.Empty(host.Payments.Payments);
        Assert.Empty(await host.DepositQueries.ListUnmatchedAsync(Store));
        Assert.Equal(row.Id, Assert.Single(await host.Deposits.ListOwedAsync(host.Now.AddDays(-1))).Id);

        // Made up for like every payment that was never written, without a person and without the exchange.
        host.Payments.Failure = null;
        var reads = account.Exchange.DepositQueries.Count;
        await host.WatchAsync();

        Assert.Equal(reads, account.Exchange.DepositQueries.Count);
        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal("inv-1", payment.InvoiceId);
        Assert.Equal(25m, payment.Amount);
        Assert.Equal(RecordedPaymentStatus.Settled, payment.Status);
        row = await host.DepositAsync("dep-1");
        Assert.Equal(payment.PaymentId, row.PaymentId);
        Assert.Equal("Settled", row.PaymentStatus);
        Assert.True(row.AssignedManually);
    }

    [Fact]
    public async Task A_payment_that_was_written_before_the_error_is_never_left_on_an_invoice_without_its_deposit()
    {
        await using var host = await TestHost.CreateAsync(database, configure: services =>
        {
            var payments = (IPaymentRecorder)services.Last(d => d.ServiceType == typeof(IPaymentRecorder)).ImplementationInstance!;
            services.AddSingleton(_ => new SteppedRecorder(payments));
            services.AddSingleton<IPaymentRecorder>(provider => provider.GetRequiredService<SteppedRecorder>());
        });
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        host.OpenInvoice(Store, "inv-2");
        var deposit = await StrayAsync(host, account);
        // BTCPay Server stores the payment, and the answer never arrives.
        host.Get<SteppedRecorder>().AfterAdd = (_, _) => throw new TimeoutException("The connection was lost.");

        var result = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1");

        host.Get<SteppedRecorder>().AfterAdd = null;
        Assert.True(result.Ok, result.Error);
        Assert.True(result.PaymentOwed);
        Assert.Equal("inv-1", host.Payments.Single().InvoiceId);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Null(row.PaymentId);
        // The invoice has been paid with this deposit, so nobody credits it a second time or sets it aside.
        Assert.Empty(await host.DepositQueries.ListUnmatchedAsync(Store));
        var again = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-2");
        Assert.False(again.Ok);
        Assert.Equal("The deposit already belongs to invoice inv-1.", again.Error);
        Assert.False(await host.DepositDecisions.SetAsideAsync(Store, deposit.Id, true));

        // The next try finds the payment under its id and notes it. Nothing is written twice.
        await host.WatchAsync();

        var payment = Assert.Single(host.Payments.Added);
        Assert.Single(host.Payments.Payments);
        row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Equal(payment.PaymentId, row.PaymentId);
        Assert.Equal("Settled", row.PaymentStatus);
    }

    [Fact]
    public async Task A_request_that_is_given_up_once_the_deposit_has_its_invoice_still_writes_the_payment()
    {
        var stepped = new SteppedDatabase(database);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(stepped));
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        using var request = new CancellationTokenSource();
        // The person closes the page at the moment the deposit has become the invoice's.
        stepped.AfterNextStatement(text => text.Contains("\"AssignedManually\"", StringComparison.Ordinal), () => request.CancelAsync());

        var result = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1", request.Token);

        Assert.True(request.IsCancellationRequested);
        Assert.True(result.Ok, result.Error);
        Assert.False(result.PaymentOwed);
        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal("inv-1", payment.InvoiceId);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Equal(payment.PaymentId, row.PaymentId);
        Assert.Contains(host.Payments.Logs, l => l.InvoiceId == "inv-1" && l.Message.Contains("was assigned to this invoice by hand"));
    }

    [Fact]
    public async Task A_payment_that_exists_on_another_invoice_is_not_written_a_second_time()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        host.Payments.Seed(new DepositPayment
        {
            InvoiceId = "inv-elsewhere",
            PaymentMethodId = ExchangePayAssets.IdOf("USDT"),
            PaymentId = DepositPaymentMapping.PaymentId(account.AccountKey, "dep-1"),
            Asset = "USDT",
            Amount = 25m,
            Status = RecordedPaymentStatus.Settled,
            ReceivedAt = host.Now,
            Details = new ExchangePayPaymentDetails { DepositId = "dep-1" }
        });

        var result = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1");

        Assert.False(result.Ok);
        Assert.Equal("A payment for this deposit already exists on another invoice.", result.Error);
        Assert.Empty(host.Payments.Added);
        Assert.Equal("inv-elsewhere", host.Payments.Single().InvoiceId);
        await AssertWaitsAsync(host, "dep-1", WaitsAgain);
    }

    [Fact]
    public async Task The_payment_carries_the_address_the_invoice_showed()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        await host.Reservations.ReleaseAsync(reservation.Id);
        // Long after BTCPay Server stopped watching the invoice.
        host.Time.Now = reservation.LateUntil.AddDays(1);
        host.SetStage("inv-1", InvoiceStage.Expired);
        var deposit = await StrayAsync(host, account);
        await AssertWaitsAsync(host, "dep-1", "No invoice that is open or still watched has used this account for this asset.");

        var result = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1");

        Assert.True(result.Ok, result.Error);
        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal(reservation.Address, payment.Destination);
        Assert.Equal("tron", payment.Details.NetworkId);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(reservation.Id, row.ReservationId);
        Assert.True(row.AssignedManually);
    }

    [Fact]
    public async Task A_deposit_credited_by_hand_counts_in_full_also_where_invoices_are_told_apart_by_the_amount()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.Mode = MatchMode.ExactAmount);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1", amount: 10m);
        var second = await host.ReserveAsync(Store, "inv-2", amount: 10m);
        Assert.Equal(10.01m, second.ExpectedAmount);
        // The payer of the second invoice sent a round number instead of the amount shown.
        account.Exchange.Put(host.Deposit("dep-1", 12m));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        await AssertWaitsAsync(host, "dep-1", "No open or recent invoice fits this deposit.");

        var result = await host.DepositDecisions.AssignDepositAsync(Store, (await host.DepositAsync("dep-1")).Id, "inv-2");

        Assert.True(result.Ok, result.Error);
        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal("inv-2", payment.InvoiceId);
        Assert.Equal(12m, payment.Amount);
        Assert.Equal(0m, payment.AmountOffset);
        Assert.Equal(second.Id, (await host.DepositAsync("dep-1")).ReservationId);
    }

    // ---- Not a payment ----------------------------------------------------------------------------

    [Fact]
    public async Task A_deposit_set_aside_leaves_the_list_and_comes_back_when_it_is_put_back()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await StrayAsync(host, account);
        var asideList = new DepositFilter { Owned = false, SetAside = true };
        var setAsideAt = host.Now;

        Assert.True(await host.DepositDecisions.SetAsideAsync(Store, deposit.Id, true));

        Assert.Equal(setAsideAt, (await host.DepositAsync("dep-1")).SetAsideAt);
        Assert.Empty(await host.DepositQueries.ListUnmatchedAsync(Store));
        Assert.Equal(deposit.Id, Assert.Single(await host.DepositQueries.ListAsync(Store, asideList)).Id);
        Assert.Equal(1, await host.DepositQueries.CountAsync(Store, asideList));
        Assert.Equal(0, await host.DepositQueries.CountAsync(Store, new DepositFilter { Owned = false, SetAside = false }));
        Assert.Empty(host.Payments.Added);

        // Saying it twice keeps the first time.
        host.Advance(TimeSpan.FromHours(2));
        Assert.True(await host.DepositDecisions.SetAsideAsync(Store, deposit.Id, true));
        Assert.Equal(setAsideAt, (await host.DepositAsync("dep-1")).SetAsideAt);

        Assert.True(await host.DepositDecisions.SetAsideAsync(Store, deposit.Id, false));

        Assert.Null((await host.DepositAsync("dep-1")).SetAsideAt);
        Assert.Equal(deposit.Id, Assert.Single(await host.DepositQueries.ListUnmatchedAsync(Store)).Id);
        Assert.Empty(await host.DepositQueries.ListAsync(Store, asideList));
        await AssertWaitsAsync(host, "dep-1");
    }

    [Fact]
    public async Task A_deposit_an_invoice_owns_cannot_be_set_aside()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        account.Exchange.Put(host.Deposit("dep-1", 25m));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        var deposit = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", deposit.InvoiceId);

        Assert.False(await host.DepositDecisions.SetAsideAsync(Store, deposit.Id, true));

        Assert.Null((await host.DepositAsync("dep-1")).SetAsideAt);
        Assert.False(await host.DepositDecisions.SetAsideAsync(Store, "no-such-deposit", true));
    }

    [Fact]
    public async Task The_rules_leave_a_deposit_alone_while_it_is_set_aside()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.LockScope = LockScope.Network);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-tron", networkId: "tron");
        await host.ReserveAsync(Store, "inv-eth", networkId: "ethereum");
        // The exchange does not say yet on which network the deposit came in.
        account.Exchange.Put(host.Deposit("dep-1", 25m, networkId: null));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        var deposit = await host.DepositAsync("dep-1");
        Assert.Equal(AttributionKind.Ambiguous, deposit.Attribution);
        Assert.Null(deposit.InvoiceId);

        Assert.True(await host.DepositDecisions.SetAsideAsync(Store, deposit.Id, true));
        // Now the exchange names the network. Without the person's word the deposit would go to the invoice on Tron.
        account.Exchange.Put(host.Deposit("dep-1", 25m, networkId: "tron", timestamp: deposit.Timestamp));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();

        var aside = await host.DepositAsync("dep-1");
        Assert.Equal("tron", aside.NetworkId);
        Assert.Null(aside.InvoiceId);
        Assert.NotNull(aside.SetAsideAt);
        Assert.Equal(AttributionKind.Ambiguous, aside.Attribution);
        Assert.Empty(host.Payments.Added);

        Assert.True(await host.DepositDecisions.SetAsideAsync(Store, deposit.Id, false));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();

        var back = await host.DepositAsync("dep-1");
        Assert.Equal("inv-tron", back.InvoiceId);
        Assert.False(back.AssignedManually);
        Assert.Equal("inv-tron", Assert.Single(host.Payments.Added).InvoiceId);
    }

    [Fact]
    public async Task Crediting_a_deposit_that_was_set_aside_takes_it_out_of_that_list()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        Assert.True(await host.DepositDecisions.SetAsideAsync(Store, deposit.Id, true));

        var result = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1");

        Assert.True(result.Ok, result.Error);
        var row = await host.DepositAsync("dep-1");
        Assert.Null(row.SetAsideAt);
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Equal(0, await host.DepositQueries.CountAsync(Store, new DepositFilter { Owned = false, SetAside = true }));
        Assert.Equal(1, await host.DepositQueries.CountAsync(Store, new DepositFilter { Owned = true }));
    }

    // ---- The invoices that are suggested ------------------------------------------------------------

    [Fact]
    public async Task The_invoices_suggested_asked_for_the_asset_in_the_week_before_the_deposit()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store,
            configure: e => e.Offer("USDT", "tron", "TRX").Offer("USDT", "ethereum", "ETH").Offer("USDC", "tron", "TRX"));
        await host.AddAccountAsync(Other);

        async Task HeldAsync(string store, string invoiceId, string asset = "USDT", params string[] networks)
        {
            foreach (var network in networks.Length == 0 ? ["tron"] : networks)
            {
                var result = await host.Reservations.ReserveAsync(host.Request(store, invoiceId, asset, network));
                Assert.True(result.Ok, $"{invoiceId} on {network}: {result.Outcome}");
            }
            foreach (var row in (await host.AllReservationsAsync()).Where(r => r.InvoiceId == invoiceId && r.Active))
                await host.Reservations.ReleaseAsync(row.Id);
        }

        await HeldAsync(Store, "inv-too-old");
        host.Advance(TimeSpan.FromDays(3));
        await HeldAsync(Store, "inv-a");
        await HeldAsync(Store, "inv-usdc", "USDC");
        await HeldAsync(Other, "inv-other-store");
        host.Advance(TimeSpan.FromDays(3));
        // The payer of this one looked at two networks.
        await HeldAsync(Store, "inv-b", "USDT", "tron", "ethereum");
        host.Advance(TimeSpan.FromDays(2.5));
        var deposit = await StrayAsync(host, account);
        Assert.Null(deposit.InvoiceId);

        var candidates = await host.DepositQueries.FindCandidatesAsync(Store, deposit);

        Assert.Equal(["inv-b", "inv-a"], candidates.Select(r => r.InvoiceId).ToArray());
        Assert.All(candidates, r => Assert.Equal(account.AccountKey, r.AccountKey));
        Assert.Equal("inv-b", Assert.Single(await host.DepositQueries.FindCandidatesAsync(Store, deposit, take: 1)).InvoiceId);
        Assert.Equal(["USDC", "USDT"], (await host.DepositQueries.ReservedAssetsAsync(Store)).ToArray());
        Assert.Equal(["USDT"], (await host.DepositQueries.ReservedAssetsAsync(Other)).ToArray());
        Assert.Empty(await host.DepositQueries.ReservedAssetsAsync("store-without-invoices"));
    }

    [Fact]
    public async Task An_invoice_that_asked_after_the_deposit_arrived_is_not_suggested()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await StrayAsync(host, account);
        host.Advance(TimeSpan.FromMinutes(10));
        await host.ReserveAsync(Store, "inv-later");

        Assert.Empty(await host.DepositQueries.FindCandidatesAsync(Store, deposit));
    }
}
