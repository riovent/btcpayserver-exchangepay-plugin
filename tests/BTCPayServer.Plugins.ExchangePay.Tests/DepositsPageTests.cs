using System.Net;
using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Matching;
using ExchangePay.Core.Reservations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>The deposits pages: the lists, reading an account on request, and the decisions a person takes there.</summary>
public sealed class DepositsPageTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-deposits";
    private const string Other = "store-deposits-other";
    private const string NobodyWaited = "No invoice that is open or still watched has used this account for this asset.";

    private static UIExchangePayDepositsController Controller(TestHost host, string store = Store, StoreData? data = null) =>
        Pages.Arm(new UIExchangePayDepositsController(host.Deposits, host.Accounts, host.Reader, host.Invoices, host.Assets, host.Time,
            new PlainLocalizer()), store, data);

    /// <summary>A store that has settings for the given assets.</summary>
    private static StoreData Accepting(params string[] assets)
    {
        var store = new StoreData { Id = Store, StoreName = "Test store" };
        foreach (var asset in assets)
            store.SetPaymentMethodConfig(ExchangePayAssets.GetPaymentMethodId(asset), new JObject());
        return store;
    }

    /// <summary>A deposit on an account no invoice waits on, found by reading the account.</summary>
    private static async Task<DepositData> StrayAsync(TestHost host, TestAccount account, string id = "dep-1", decimal amount = 25m,
        DepositState state = DepositState.Settled, string? networkId = "tron")
    {
        account.Exchange.Put(host.Deposit(id, amount, networkId: networkId, state: state));
        await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"]));
        return await host.DepositAsync(id);
    }

    /// <summary>A deposit the rules credited to an invoice that waited on the account.</summary>
    private static async Task<DepositData> CreditedAsync(TestHost host, TestAccount account, string invoiceId, string id,
        DepositState state = DepositState.Settled)
    {
        await host.ReserveAsync(Store, invoiceId);
        account.Exchange.Put(host.Deposit(id, 40m, state: state));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        var deposit = await host.DepositAsync(id);
        Assert.Equal(invoiceId, deposit.InvoiceId);
        return deposit;
    }

    /// <summary>Every invoice ran out and BTCPay Server stopped watching it: nothing waits on any account.</summary>
    private static async Task StopWatchingAsync(TestHost host)
    {
        foreach (var reservation in await host.AllReservationsAsync())
        {
            await host.Reservations.ReleaseAsync(reservation.Id);
            if (reservation.LateUntil >= host.Now)
                host.Time.Now = reservation.LateUntil.AddHours(1);
        }
    }

    private static async Task<DepositsViewModel> ListAsync(TestHost host, string? show = null, int skip = 0, string store = Store,
        StoreData? data = null)
    {
        var result = await Controller(host, store, data).Deposits(show, skip);
        Assert.Equal("/Views/ExchangePay/Deposits.cshtml", Pages.ViewName(result));
        return Pages.Model<DepositsViewModel>(result);
    }

    private static async Task<DepositViewModel> OpenAsync(TestHost host, string depositId, string store = Store)
    {
        var result = await Controller(host, store).Deposit(depositId);
        Assert.Equal("/Views/ExchangePay/Deposit.cshtml", Pages.ViewName(result));
        return Pages.Model<DepositViewModel>(result);
    }

    private static int Reads(TestAccount account) => account.Exchange.DepositQueries.Count;

    // ---- The lists --------------------------------------------------------------------------------

    [Fact]
    public async Task A_store_without_deposits_sees_empty_lists_and_nothing_to_read()
    {
        await using var host = await TestHost.CreateAsync(database);

        var model = await ListAsync(host);

        Assert.Equal(DepositLists.Open, model.Show);
        Assert.Empty(model.Deposits);
        Assert.Equal((0, 0, 0), (model.OpenCount, model.AsideCount, model.CreditedCount));
        Assert.False(model.HasNewer);
        Assert.False(model.HasOlder);
        Assert.Empty(model.LookAccounts);
        Assert.Empty(model.LookAssets);
        Assert.False(model.CanLook);
    }

    [Fact]
    public async Task A_deposit_no_invoice_was_credited_with_waits_for_a_decision()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var deposit = await StrayAsync(host, account);

        var model = await ListAsync(host);

        var row = Assert.Single(model.Deposits);
        Assert.Equal(deposit.Id, row.Id);
        Assert.Equal("dep-1", row.ExchangeDepositId);
        Assert.Equal("Main account", row.AccountLabel);
        Assert.Equal(account.Id, row.AccountId);
        Assert.Equal("Binance", row.ExchangeName);
        Assert.Equal("USDT", row.Asset);
        Assert.Equal(25m, row.Amount);
        Assert.Equal(DepositState.Settled, row.State);
        Assert.Equal("tx-dep-1", row.TxId);
        Assert.Equal(NobodyWaited, row.Reason);
        Assert.False(row.HasOwner);
        Assert.NotNull(row.NetworkName);
        Assert.Equal((1, 0, 0), (model.OpenCount, model.AsideCount, model.CreditedCount));
        Assert.Equal(1, model.Total);
    }

    [Fact]
    public async Task Each_deposit_is_to_decide_set_aside_or_with_an_invoice()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await CreditedAsync(host, account, "inv-1", "dep-credited");
        await StopWatchingAsync(host);
        var open = await StrayAsync(host, account, "dep-open");
        var aside = await StrayAsync(host, account, "dep-aside");
        Assert.True(await host.Deposits.SetAsideAsync(Store, aside.Id, true));

        var toDecide = await ListAsync(host);
        var setAside = await ListAsync(host, "aside");
        var credited = await ListAsync(host, "CREDITED ");
        var unknown = await ListAsync(host, "everything");

        Assert.Equal("dep-open", Assert.Single(toDecide.Deposits).ExchangeDepositId);
        Assert.Equal(open.Id, toDecide.Deposits[0].Id);
        Assert.Equal(DepositLists.Aside, setAside.Show);
        var asideRow = Assert.Single(setAside.Deposits);
        Assert.Equal("dep-aside", asideRow.ExchangeDepositId);
        Assert.NotNull(asideRow.SetAsideAt);
        Assert.Equal(DepositLists.Credited, credited.Show);
        var creditedRow = Assert.Single(credited.Deposits);
        Assert.Equal("dep-credited", creditedRow.ExchangeDepositId);
        Assert.Equal("inv-1", creditedRow.InvoiceId);
        Assert.False(creditedRow.AssignedManually);
        // A list that does not exist is the list of deposits to decide on.
        Assert.Equal(DepositLists.Open, unknown.Show);
        Assert.Equal("dep-open", Assert.Single(unknown.Deposits).ExchangeDepositId);
        foreach (var model in new[] { toDecide, setAside, credited })
            Assert.Equal((1, 1, 1), (model.OpenCount, model.AsideCount, model.CreditedCount));
    }

    [Fact]
    public async Task Another_stores_deposits_are_neither_listed_nor_opened_nor_changed()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var theirs = await host.AddAccountAsync(Other);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, theirs);

        Assert.Empty((await ListAsync(host)).Deposits);
        Assert.Single((await ListAsync(host, store: Other)).Deposits);
        Assert.IsType<NotFoundResult>(await Controller(host).Deposit(deposit.Id));
        Assert.IsType<NotFoundResult>(await Controller(host).ReadAgain(deposit.Id));
        Assert.IsType<NotFoundResult>(await Controller(host).Assign(deposit.Id, "inv-1", true));
        Assert.IsType<NotFoundResult>(await Controller(host).SetAside(deposit.Id, true));
        Assert.IsType<NotFoundResult>(await Controller(host).Deposit("no-such-deposit"));

        var row = await host.DepositAsync("dep-1");
        Assert.Null(row.InvoiceId);
        Assert.Null(row.SetAsideAt);
        Assert.Empty(host.Payments.Added);
        // Reading again would have asked the exchange.
        Assert.Equal(1, Reads(theirs));
    }

    [Fact]
    public async Task A_long_list_comes_in_pages_newest_first()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        const int count = DepositsViewModel.PageSize + 3;
        for (var i = 1; i <= count; i++)
        {
            host.Advance(TimeSpan.FromMinutes(1));
            await StrayAsync(host, account, $"dep-{i:D3}");
        }

        var first = await ListAsync(host);
        var second = await ListAsync(host, skip: DepositsViewModel.PageSize);
        var negative = await ListAsync(host, skip: -20);

        Assert.Equal(DepositsViewModel.PageSize, first.Deposits.Count);
        Assert.Equal($"dep-{count:D3}", first.Deposits[0].ExchangeDepositId);
        Assert.False(first.HasNewer);
        Assert.True(first.HasOlder);
        Assert.Equal(DepositsViewModel.PageSize, first.OlderSkip);
        Assert.Equal(count, first.Total);
        Assert.Equal(3, second.Deposits.Count);
        Assert.Equal("dep-001", second.Deposits[^1].ExchangeDepositId);
        Assert.True(second.HasNewer);
        Assert.False(second.HasOlder);
        Assert.Equal(0, second.NewerSkip);
        Assert.Equal(0, negative.Skip);
        Assert.Empty(first.Deposits.Select(d => d.Id).Intersect(second.Deposits.Select(d => d.Id)));
    }

    // ---- Reading an account on request ----------------------------------------------------------------

    [Fact]
    public async Task What_can_be_read_are_accounts_with_a_working_key_and_assets_invoices_can_hold()
    {
        await using var host = await TestHost.CreateAsync(database);
        var working = await host.AddAccountAsync(Store, label: "Working",
            configure: e => e.Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX"));
        var disabled = await host.AddAccountAsync(Store, label: "Disabled", enabled: false);
        var rejected = await host.AddAccountAsync(Store, label: "Rejected");
        await host.AddAccountAsync(Other, label: "Elsewhere");
        // One asset because an earlier invoice asked for it, one because the store has settings for it.
        var reservation = await host.ReserveAsync(Store, "inv-1", "USDC");
        await host.Reservations.ReleaseAsync(reservation.Id);
        rejected.Exchange.DepositsError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");
        await Assert.ThrowsAnyAsync<Exception>(() =>
            host.Reader.ReadAsync(new HistoryRead(rejected.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"])));

        var model = await ListAsync(host, data: Accepting("USDT"));

        Assert.Equal(["Working", "Disabled"], model.LookAccounts.Select(a => a.Label).ToArray());
        Assert.Equal(working.Id, model.LookAccounts[0].Id);
        Assert.Equal(disabled.Id, model.LookAccounts[1].Id);
        Assert.Equal(["USDT", "USDC"], model.LookAssets.OrderBy(a => a == "USDT" ? 0 : 1).ToArray());
        Assert.True(model.CanLook);
    }

    [Fact]
    public async Task Reading_an_account_finds_a_payment_that_came_after_the_watching_ended()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var reservation = await host.ReserveAsync(Store, "inv-1");
        await host.Reservations.ReleaseAsync(reservation.Id);
        host.SetStage("inv-1", InvoiceStage.Expired);
        // Two days after BTCPay Server stopped watching the invoice the payer sends the money after all.
        host.Time.Now = reservation.LateUntil.AddDays(2);
        account.Exchange.Put(host.Deposit("dep-late", 25m, timestamp: host.Now.AddHours(-3)));
        Assert.Equal(0, await host.WatchAsync());
        var before = Reads(account);
        Assert.Empty(await host.AllDepositsAsync());
        var controller = Controller(host);

        var result = await controller.Look(account.Id, "usdt", 1);

        Pages.Redirect(result, "Deposits");
        Assert.Equal("\"Main account\" was read for USDT over the last 24 hours. Deposits found: 1. New here: 1. Matched to an invoice by the usual rules: 0.",
            Pages.StatusText(controller));
        Assert.Equal(before + 1, Reads(account));
        var query = account.Exchange.DepositQueries[^1];
        Assert.Equal(host.Now.AddDays(-1), query.From);
        Assert.Equal(host.Now, query.To);
        Assert.Equal(["USDT"], query.Assets!.ToArray());

        var deposit = await host.DepositAsync("dep-late");
        Assert.Null(deposit.InvoiceId);
        Assert.Empty(host.Payments.Added);
        var row = Assert.Single((await ListAsync(host)).Deposits);
        Assert.Equal(deposit.Id, row.Id);
        Assert.Equal(NobodyWaited, row.Reason);

        // The page of the deposit offers the invoice that asked for the asset on this account.
        var page = await OpenAsync(host, deposit.Id);
        Assert.True(page.CanAssign);
        Assert.Null(page.Obstacle);
        Assert.True(page.CanRead);
        var candidate = Assert.Single(page.Candidates);
        Assert.Equal("inv-1", candidate.InvoiceId);
        Assert.Equal(InvoiceStage.Expired, candidate.Stage);
        Assert.Equal(reservation.From, candidate.AskedAt);
        Assert.True(candidate.SameAccount);
        Assert.NotNull(candidate.NetworkName);
    }

    [Fact]
    public async Task A_read_credits_by_the_usual_rules_what_arrived_while_its_invoice_was_watched()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var reservation = await host.ReserveAsync(Store, "inv-1");
        // The server was not running while the payment came in and the invoice ran out.
        var paidAt = host.Now.AddMinutes(5);
        await host.Reservations.ReleaseAsync(reservation.Id);
        host.Time.Now = reservation.LateUntil.AddDays(1);
        account.Exchange.Put(host.Deposit("dep-missed", 25m, timestamp: paidAt));
        var controller = Controller(host);

        Pages.Redirect(await controller.Look(account.Id, "USDT", 3), "Deposits");

        Assert.Contains("over the last 3 days. Deposits found: 1. New here: 1. Matched to an invoice by the usual rules: 1.", Pages.StatusText(controller));
        var deposit = await host.DepositAsync("dep-missed");
        Assert.Equal("inv-1", deposit.InvoiceId);
        Assert.False(deposit.AssignedManually);
        Assert.Equal("inv-1", Assert.Single(host.Payments.Added).InvoiceId);
        Assert.Empty((await ListAsync(host)).Deposits);
        Assert.Single((await ListAsync(host, "credited")).Deposits);
    }

    [Fact]
    public async Task A_read_that_finds_nothing_says_so()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        account.Exchange.Put(host.Deposit("dep-old", 25m, timestamp: host.Now.AddDays(-10)));
        var controller = Controller(host, data: Accepting("USDT"));

        Pages.Redirect(await controller.Look(account.Id, "USDT", 7), "Deposits");

        Assert.Equal("\"Main account\" reports no USDT deposit in the last 7 days.", Pages.StatusText(controller));
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Equal(host.Now.AddDays(-7), account.Exchange.DepositQueries[^1].From);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(30)]
    public async Task Every_period_on_offer_can_be_read(int days)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        account.Exchange.Put(host.Deposit("dep-1", 25m, timestamp: host.Now.AddDays(-days).AddMinutes(1)));
        account.Exchange.Put(host.Deposit("dep-before", 25m, timestamp: host.Now.AddDays(-days).AddMinutes(-1)));
        var controller = Controller(host, data: Accepting("USDT"));

        Pages.Redirect(await controller.Look(account.Id, "USDT", days), "Deposits");

        Assert.Contains("Deposits found: 1.", Pages.StatusText(controller));
        Assert.Equal("dep-1", Assert.Single(await host.AllDepositsAsync()).DepositId);
    }

    [Fact]
    public async Task A_read_needs_an_account_an_asset_and_a_period_from_the_list()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var theirs = await host.AddAccountAsync(Other);
        var store = Accepting("USDT");
        const string choose = "Choose the account, the asset and the period to read.";

        foreach (var (accountId, asset, days) in new[] { ((string?)null, (string?)"USDT", 1), (" ", "USDT", 1), (account.Id, null, 1), (account.Id, " ", 1),
                     (account.Id, "USDT", 0), (account.Id, "USDT", 2), (account.Id, "USDT", 365), (account.Id, "USDT", -1) })
        {
            var controller = Controller(host, data: store);
            Pages.Redirect(await controller.Look(accountId, asset, days), "Deposits");
            Assert.Equal(choose, Pages.StatusText(controller));
        }
        Assert.IsType<NotFoundResult>(await Controller(host, data: store).Look("no-such-account", "USDT", 1));
        Assert.IsType<NotFoundResult>(await Controller(host, data: store).Look(theirs.Id, "USDT", 1));
        // An asset no invoice of the store can hold a payment for is not read.
        Assert.IsType<NotFoundResult>(await Controller(host, data: store).Look(account.Id, "BTC", 1));
        Assert.IsType<NotFoundResult>(await Controller(host, data: store).Look(account.Id, "NOSUCHASSET", 1));
        Assert.IsType<NotFoundResult>(await Controller(host).Look(account.Id, "USDT", 1));

        Assert.Equal(0, Reads(account));
        Assert.Equal(0, Reads(theirs));
    }

    [Fact]
    public async Task An_account_whose_key_was_rejected_is_not_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        account.Exchange.DepositsError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");
        await Assert.ThrowsAnyAsync<Exception>(() =>
            host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"])));
        Assert.NotNull((await host.AccountRowAsync(account.Id)).AuthFailedAt);
        var before = Reads(account);
        var controller = Controller(host, data: Accepting("USDT"));

        Pages.Redirect(await controller.Look(account.Id, "USDT", 1), "Deposits");

        Assert.Equal("\"Main account\" can't be read: its key does not work. Check the key on the account's page first.", Pages.StatusText(controller));
        Assert.Equal(before, Reads(account));
        Assert.Empty((await ListAsync(host, data: Accepting("USDT"))).LookAccounts);
    }

    [Fact]
    public async Task A_read_the_exchange_refuses_says_why_and_shows_no_key()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        account.Exchange.DepositsError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.TooManyRequests, "-1003",
            $"Too many requests for key {account.ApiKey}.");
        var controller = Controller(host, data: Accepting("USDT"));

        var result = await controller.Look(account.Id, "USDT", 1);

        Pages.Redirect(result, "Deposits");
        var text = Pages.StatusText(controller);
        Assert.StartsWith("\"Main account\" could not be read: ", text);
        Assert.Contains("Too many requests", text);
        Assert.DoesNotContain(account.ApiKey, Pages.Everything(controller, result));
        Assert.Empty(await host.AllDepositsAsync());
    }

    [Fact]
    public async Task A_read_the_exchange_does_not_answer_ends_with_a_warning()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        account.Exchange.Put(host.Deposit("dep-1", 25m));
        account.Exchange.BeforeRead = (_, token) => Task.Delay(Timeout.Infinite, token);
        var controller = Controller(host, data: Accepting("USDT"));
        controller.ExchangeTimeout = TimeSpan.FromMilliseconds(100);

        Pages.Redirect(await controller.Look(account.Id, "USDT", 1), "Deposits");

        Assert.Equal("\"Main account\" did not answer in time, so the list may be incomplete. Try again, or choose a shorter period.",
            Pages.Warning(controller));
        Assert.Empty(await host.AllDepositsAsync());
        // A slow answer is not a rejected key: the account can be read again.
        Assert.Null((await host.AccountRowAsync(account.Id)).AuthFailedAt);
        account.Exchange.BeforeRead = null;
        var again = Controller(host, data: Accepting("USDT"));
        Pages.Redirect(await again.Look(account.Id, "USDT", 1), "Deposits");
        Assert.Contains("Deposits found: 1.", Pages.StatusText(again));
    }

    // ---- The page of one deposit ------------------------------------------------------------------

    [Theory]
    [InlineData(DepositState.Pending, "has not finished this deposit yet")]
    [InlineData(DepositState.Processing, "has not finished this deposit yet")]
    [InlineData(DepositState.Held, "is holding this deposit")]
    [InlineData(DepositState.Failed, "rejected or returned this deposit")]
    public async Task A_deposit_that_is_not_final_says_why_it_cannot_be_credited_yet(DepositState state, string why)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account, state: state);

        var page = await OpenAsync(host, deposit.Id);

        Assert.False(page.CanAssign);
        Assert.Contains(why, page.Obstacle);
        Assert.True(page.CanRead);
        Assert.Equal(state, page.Deposit.State);

        // The form is not on the page, and a request that arrives anyway is refused.
        var controller = Controller(host);
        var redirect = Pages.Redirect(await controller.Assign(deposit.Id, "inv-1", true), "Deposit");
        Assert.Equal(deposit.Id, redirect.RouteValues!["depositId"]);
        Assert.Contains(why, Pages.StatusText(controller));
        Assert.Equal(0, host.Payments.AddCalls);
        Assert.Null((await host.DepositAsync("dep-1")).InvoiceId);
    }

    [Fact]
    public async Task Only_invoices_of_the_store_that_still_exist_and_take_the_asset_are_offered()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        foreach (var invoiceId in new[] { "inv-gone", "inv-moved", "inv-no-usdt", "inv-good" })
        {
            var reservation = await host.ReserveAsync(Store, invoiceId);
            await host.Reservations.ReleaseAsync(reservation.Id);
            host.Advance(TimeSpan.FromHours(1));
        }
        host.Invoices.Remove("inv-gone");
        host.Invoices.Set((await host.Invoices.GetAsync("inv-moved"))! with { StoreId = Other });
        host.Invoices.Set((await host.Invoices.GetAsync("inv-no-usdt"))! with { PaymentMethodIds = [ExchangePayAssets.IdOf("ETH")] });
        host.Invoices.Set((await host.Invoices.GetAsync("inv-good"))! with
        {
            Stage = InvoiceStage.Expired, Price = 25m, Currency = "USD", CreatedAt = host.Now.AddHours(-1)
        });
        host.Advance(TimeSpan.FromDays(3));
        var deposit = await StrayAsync(host, account);
        Assert.Null(deposit.InvoiceId);

        var page = await OpenAsync(host, deposit.Id);

        var candidate = Assert.Single(page.Candidates);
        Assert.Equal("inv-good", candidate.InvoiceId);
        Assert.Equal(InvoiceStage.Expired, candidate.Stage);
        Assert.Equal(25m, candidate.Price);
        Assert.Equal("USD", candidate.Currency);
        Assert.NotNull(candidate.CreatedAt);
        Assert.Null(candidate.ExpectedAmount);
    }

    [Fact]
    public async Task A_credited_deposit_shows_its_invoice_and_offers_no_decision()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1");

        var page = await OpenAsync(host, deposit.Id);

        Assert.True(page.Deposit.HasOwner);
        Assert.Equal("inv-1", page.Deposit.InvoiceId);
        Assert.False(page.CanAssign);
        Assert.Null(page.Obstacle);
        Assert.Empty(page.Candidates);

        var controller = Controller(host);
        host.OpenInvoice(Store, "inv-2");
        Pages.Redirect(await controller.Assign(deposit.Id, "inv-2", true), "Deposit");
        Assert.Equal("The deposit already belongs to invoice inv-1.", Pages.StatusText(controller));
        var aside = Controller(host);
        Pages.Redirect(await aside.SetAside(deposit.Id, true), "Deposit");
        Assert.Equal("Nothing was changed: the deposit belongs to invoice inv-1.", Pages.StatusText(aside));
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Null(row.SetAsideAt);
        Assert.Single(host.Payments.Added);
    }

    [Fact]
    public async Task A_credited_deposit_stays_visible_after_its_account_was_removed()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        Assert.True((await host.Accounts.DeleteAsync(Store, account.Id)).Ok);

        var page = await OpenAsync(host, deposit.Id);

        Assert.Null(page.Deposit.AccountLabel);
        Assert.Null(page.Deposit.AccountId);
        Assert.Equal("Binance", page.Deposit.ExchangeName);
        Assert.Equal("inv-1", page.Deposit.InvoiceId);
        Assert.False(page.CanRead);
        Assert.Single((await ListAsync(host, "credited")).Deposits);
        var controller = Controller(host);
        Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");
        Assert.Equal("The exchange can't be asked: this store has no account with a working key for this deposit.", Pages.StatusText(controller));
    }

    // ---- Crediting by hand ------------------------------------------------------------------------

    [Fact]
    public async Task Choosing_an_invoice_first_shows_what_is_about_to_happen_and_writes_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        host.Invoices.Set(host.OpenInvoice(Store, "inv-1") with
        {
            Stage = InvoiceStage.Expired, Price = 24.5m, Currency = "EUR", CreatedAt = host.Now.AddDays(-1)
        });
        var deposit = await StrayAsync(host, account);
        var controller = Controller(host);

        var result = await controller.Assign(deposit.Id, "  inv-1 ");

        Assert.Equal("/Views/ExchangePay/AssignDeposit.cshtml", Pages.ViewName(result));
        var model = Pages.Model<AssignDepositViewModel>(result);
        Assert.Equal(Store, model.StoreId);
        Assert.Equal("inv-1", model.InvoiceId);
        Assert.Equal(InvoiceStage.Expired, model.Stage);
        Assert.Equal(24.5m, model.Price);
        Assert.Equal("EUR", model.Currency);
        Assert.Equal(host.Now.AddDays(-1), model.CreatedAt);
        Assert.Equal(deposit.Id, model.Deposit.Id);
        Assert.Equal(25m, model.Deposit.Amount);
        Assert.Equal("Main account", model.Deposit.AccountLabel);
        Assert.Equal("", Pages.StatusText(controller));

        Assert.Equal(0, host.Payments.AddCalls);
        Assert.Empty(host.Payments.Logs);
        var row = await host.DepositAsync("dep-1");
        Assert.Null(row.InvoiceId);
        Assert.False(row.AssignedManually);
    }

    [Fact]
    public async Task Confirming_credits_the_deposit_to_the_invoice()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account, amount: 25.50m);
        var controller = Controller(host);

        var result = await controller.Assign(deposit.Id, "inv-1", true);

        var redirect = Pages.Redirect(result, "Deposit");
        Assert.Equal(deposit.Id, redirect.RouteValues!["depositId"]);
        Assert.Equal(Store, redirect.RouteValues["storeId"]);
        Assert.Equal("25.5 USDT was credited to invoice inv-1.", Pages.StatusText(controller));
        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal("inv-1", payment.InvoiceId);
        Assert.Equal(25.5m, payment.Amount);
        Assert.Equal(RecordedPaymentStatus.Settled, payment.Status);
        Assert.True(payment.Details.AssignedManually);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.True(row.AssignedManually);

        Assert.Empty((await ListAsync(host)).Deposits);
        var credited = Assert.Single((await ListAsync(host, "credited")).Deposits);
        Assert.True(credited.AssignedManually);
        Assert.Equal("inv-1", credited.InvoiceId);
        var page = await OpenAsync(host, deposit.Id);
        Assert.True(page.Deposit.HasOwner);
        Assert.False(page.CanAssign);
    }

    [Fact]
    public async Task An_invoice_that_cannot_be_credited_is_named_as_such_and_nothing_is_written()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Other, "inv-other");
        host.OpenInvoice(Store, "inv-eth", "ETH");
        var deposit = await StrayAsync(host, account);
        const string choose = "Choose an invoice from the list or enter its id.";
        const string unknown = "This store has no invoice with the id you entered. Copy the id from the invoice's page.";
        var cases = new (string? InvoiceId, string Expected)[]
        {
            (null, choose),
            ("   ", choose),
            ("inv-none", unknown),
            ("inv-other", unknown),
            (new string('x', UIExchangePayDepositsController.MaxInvoiceIdLength + 1), unknown),
            ("inv-eth", "Invoice inv-eth can't be paid with USDT through ExchangePay, so this deposit can't be credited to it.")
        };

        foreach (var confirmed in new[] { false, true })
        foreach (var (invoiceId, expected) in cases)
        {
            var controller = Controller(host);
            var redirect = Pages.Redirect(await controller.Assign(deposit.Id, invoiceId, confirmed), "Deposit");
            Assert.Equal(deposit.Id, redirect.RouteValues!["depositId"]);
            Assert.Equal(expected, Pages.StatusText(controller));
        }

        Assert.Equal(0, host.Payments.AddCalls);
        Assert.Null((await host.DepositAsync("dep-1")).InvoiceId);
    }

    [Fact]
    public async Task When_the_invoice_cannot_take_the_payment_the_page_says_so_and_the_deposit_waits_again()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        host.Payments.UnavailableInvoices.Add("inv-1");
        var controller = Controller(host);

        Pages.Redirect(await controller.Assign(deposit.Id, "inv-1", true), "Deposit");

        Assert.Equal("The deposit was not credited: Invoice inv-1 can't take the payment: it no longer exists, or it can no longer be paid with USDT through ExchangePay.",
            Pages.StatusText(controller));
        var row = Assert.Single((await ListAsync(host)).Deposits);
        Assert.Equal(deposit.Id, row.Id);
        Assert.Equal("Crediting it to an invoice by hand failed, so it waits for a decision again.", row.Reason);
        Assert.True((await OpenAsync(host, deposit.Id)).CanAssign);
    }

    [Fact]
    public async Task When_writing_the_payment_ends_in_an_error_the_page_says_that_the_deposit_is_the_invoices_without_a_payment_on_record()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        host.Payments.Failure = new InvalidOperationException("The database is not reachable.");
        var controller = Controller(host);

        Pages.Redirect(await controller.Assign(deposit.Id, "inv-1", true), "Deposit");

        host.Payments.Failure = null;
        Assert.Equal("The deposit of 25 USDT belongs to invoice inv-1 now, but its payment is not on record: writing it to the invoice, or noting it on the deposit, failed with an error on this server. The deposit stays with the invoice. This page shows where its payment stands.",
            Pages.Warning(controller));
        // Nothing to decide is left, and the page of the deposit offers to write the payment.
        Assert.Empty((await ListAsync(host)).Deposits);
        var page = await OpenAsync(host, deposit.Id);
        Assert.Equal("inv-1", page.Deposit.InvoiceId);
        Assert.False(page.CanAssign);
        Assert.True(page.CanWritePayment);
    }

    [Fact]
    public async Task A_deposit_the_exchange_took_back_while_it_was_credited_is_not_called_credited()
    {
        var stepped = new SteppedDatabase(database);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(stepped));
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        // Another server process saves that the exchange took the deposit back, right after the deposit
        // became the invoice's and before its payment is written.
        stepped.AfterNextStatement(text => text.Contains("\"AssignedManually\"", StringComparison.Ordinal), async () =>
        {
            await using var db = database.CreateContext();
            Assert.Equal(1, await db.Deposits.Where(d => d.Id == deposit.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, DepositState.Failed)));
        });
        var controller = Controller(host);

        Pages.Redirect(await controller.Assign(deposit.Id, "inv-1", true), "Deposit");

        Assert.Equal("The exchange rejected or returned the deposit while it was being credited. It belongs to invoice inv-1 now as a payment that does not count. Nothing was credited.",
            Pages.Warning(controller));
        Assert.Equal(RecordedPaymentStatus.Unaccounted, host.Payments.Single().Status);
    }

    // ---- Not a payment ----------------------------------------------------------------------------

    [Fact]
    public async Task Setting_a_deposit_aside_moves_it_to_its_own_list_and_putting_it_back_returns_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await StrayAsync(host, account, amount: 3m);
        var controller = Controller(host);

        Pages.Redirect(await controller.SetAside(deposit.Id, true), "Deposits");

        Assert.Equal("The deposit of 3 USDT was set aside. It stays listed under \"Set aside\" and can be put back from there.", Pages.StatusText(controller));
        Assert.Empty((await ListAsync(host)).Deposits);
        var aside = Assert.Single((await ListAsync(host, "aside")).Deposits);
        Assert.Equal(host.Now, aside.SetAsideAt);
        var page = await OpenAsync(host, deposit.Id);
        Assert.NotNull(page.Deposit.SetAsideAt);
        // Still the person's to credit, should it turn out to be a payment after all.
        Assert.True(page.CanAssign);
        Assert.Empty(host.Payments.Added);

        var back = Controller(host);
        Pages.Redirect(await back.SetAside(deposit.Id, false), "Deposits");

        Assert.Equal("The deposit of 3 USDT waits for a decision again.", Pages.StatusText(back));
        Assert.Single((await ListAsync(host)).Deposits);
        Assert.Empty((await ListAsync(host, "aside")).Deposits);
        Assert.Null((await OpenAsync(host, deposit.Id)).Deposit.SetAsideAt);
    }

    // ---- Asking the exchange again ------------------------------------------------------------------

    [Fact]
    public async Task Reading_a_deposit_again_shows_where_it_stands_now()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account, state: DepositState.Processing);
        Assert.False((await OpenAsync(host, deposit.Id)).CanAssign);
        // Days later the exchange counts it as final. Nobody reads the account by itself.
        host.Advance(TimeSpan.FromDays(4));
        Assert.Equal(0, await host.WatchAsync());
        account.Exchange.Put(host.Deposit("dep-1", 25m, timestamp: deposit.Timestamp));
        var before = Reads(account);
        var controller = Controller(host);

        var redirect = Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");

        Assert.Equal(deposit.Id, redirect.RouteValues!["depositId"]);
        Assert.Equal("The deposit was read again from \"Main account\".", Pages.StatusText(controller));
        Assert.Equal(before + 1, Reads(account));
        var query = account.Exchange.DepositQueries[^1];
        Assert.Equal(deposit.Timestamp - DepositAttributor.ClockSkew - DepositWatcher.HistoryMargin, query.From);
        Assert.Equal(host.Now, query.To);
        Assert.Equal(["USDT"], query.Assets!.ToArray());
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Settled, row.State);
        Assert.Equal(host.Now, row.LastSeen);
        Assert.Null(row.InvoiceId);
        var page = await OpenAsync(host, deposit.Id);
        Assert.True(page.CanAssign);
        Assert.Null(page.Obstacle);

        // Now the person's decision goes through.
        var assign = Controller(host);
        Pages.Redirect(await assign.Assign(deposit.Id, "inv-1", true), "Deposit");
        Assert.Equal("25 USDT was credited to invoice inv-1.", Pages.StatusText(assign));
    }

    [Fact]
    public async Task Reading_again_says_when_the_exchange_no_longer_returns_the_deposit()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var deposit = await StrayAsync(host, account, state: DepositState.Pending);
        host.Advance(TimeSpan.FromHours(1));
        account.Exchange.Forget("dep-1");
        var controller = Controller(host);

        Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");

        Assert.Equal("\"Main account\" did not return this deposit, so this read changed nothing about it.", Pages.Warning(controller));
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Pending, row.State);
        Assert.Equal(deposit.LastSeen, row.LastSeen);
    }

    [Fact]
    public async Task Reading_a_credited_deposit_again_brings_its_payment_up_to_date()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Processing);
        Assert.Equal(RecordedPaymentStatus.Processing, host.Payments.Single().Status);
        // The exchange takes longer than BTCPay Server watches the invoice. The server still asks about the
        // deposit, but only every few minutes, and the exchange finishes it right after such a read.
        await StopWatchingAsync(host);
        Assert.Equal(1, await host.WatchAsync());
        account.Exchange.Put(host.Deposit("dep-1", 40m, timestamp: deposit.Timestamp));
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(RecordedPaymentStatus.Processing, host.Payments.Single().Status);
        Assert.True((await OpenAsync(host, deposit.Id)).CanRead);
        var controller = Controller(host);

        Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");

        Assert.Equal("The deposit was read again from \"Main account\".", Pages.StatusText(controller));
        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);
        Assert.Equal(RecordedPaymentStatus.Settled, Assert.Single(host.Payments.Updated).Status);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Settled, row.State);
        Assert.Equal("Settled", row.PaymentStatus);
        Assert.Equal("inv-1", row.InvoiceId);
    }

    [Fact]
    public async Task Reading_again_reports_when_the_usual_rules_credit_the_deposit()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.LockScope = LockScope.Network);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        await host.ReserveAsync(Store, "inv-tron", networkId: "tron");
        await host.ReserveAsync(Store, "inv-eth", networkId: "ethereum");
        account.Exchange.Put(host.Deposit("dep-1", 25m, networkId: null));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        var deposit = await host.DepositAsync("dep-1");
        Assert.Equal(AttributionKind.Ambiguous, deposit.Attribution);
        // The exchange now names the network, which settles whose payment it is.
        account.Exchange.Put(host.Deposit("dep-1", 25m, networkId: "tron", timestamp: deposit.Timestamp));
        var controller = Controller(host);

        Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");

        Assert.Equal("The deposit was read again, and the usual rules credited it to invoice inv-tron.", Pages.StatusText(controller));
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-tron", row.InvoiceId);
        Assert.False(row.AssignedManually);
    }

    [Fact]
    public async Task Reading_again_that_fails_or_takes_too_long_changes_nothing_and_shows_no_key()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var deposit = await StrayAsync(host, account, state: DepositState.Pending);
        account.Exchange.FailNextRead(new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.ServiceUnavailable, "-1001",
            $"Internal error; key {account.ApiKey}."));
        var failing = Controller(host);

        var failed = await failing.ReadAgain(deposit.Id);

        Pages.Redirect(failed, "Deposit");
        Assert.StartsWith("\"Main account\" could not be read: ", Pages.StatusText(failing));
        Assert.DoesNotContain(account.ApiKey, Pages.Everything(failing, failed));

        account.Exchange.BeforeRead = (_, token) => Task.Delay(Timeout.Infinite, token);
        var slow = Controller(host);
        slow.ExchangeTimeout = TimeSpan.FromMilliseconds(100);
        Pages.Redirect(await slow.ReadAgain(deposit.Id), "Deposit");
        Assert.Equal("\"Main account\" did not answer in time, so nothing about this deposit changed. Try again in a moment.", Pages.Warning(slow));

        var row = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Pending, row.State);
        Assert.Equal(deposit.LastSeen, row.LastSeen);
    }

    // ---- A payment that was never written -----------------------------------------------------------

    /// <summary>A deposit the rules gave to an invoice while BTCPay Server could not be written. The fault is over.</summary>
    private static async Task<DepositData> OwedAsync(TestHost host, TestAccount account, string invoiceId, string id,
        DepositState state = DepositState.Settled)
    {
        host.Payments.Failure = new InvalidOperationException("The database is not available.");
        var deposit = await CreditedAsync(host, account, invoiceId, id, state);
        host.Payments.Failure = null;
        Assert.Null(deposit.PaymentId);
        Assert.Empty(host.Payments.Payments);
        return deposit;
    }

    [Fact]
    public async Task A_deposit_whose_payment_was_never_written_says_so_and_offers_to_write_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);

        var page = await OpenAsync(host, deposit.Id);

        Assert.True(page.Deposit.HasOwner);
        Assert.False(page.Deposit.HasPayment);
        Assert.True(page.Deposit.PaymentMissing);
        Assert.True(page.CanWritePayment);
        Assert.Equal(new DepositOutlook(DepositNeed.Payment, deposit.FirstSeen + DepositWatcher.FollowLimit, false, null), page.Deposit.Outlook);
        // The payment is written from what is stored, so the page does not offer to ask the exchange.
        Assert.True(page.CanRead);
        Assert.False(page.OffersRead);
        Assert.False(page.CanAssign);
        var row = Assert.Single((await ListAsync(host, "credited")).Deposits);
        Assert.True(row.PaymentMissing);
        // Looking at the pages writes nothing.
        Assert.Empty(host.Payments.Payments);

        // Once the server no longer tries by itself the page says so, and the button stays.
        host.Time.Now = deposit.FirstSeen + DepositWatcher.FollowLimit;
        var later = await OpenAsync(host, deposit.Id);
        Assert.Equal(new DepositOutlook(DepositNeed.Payment, null, false, DepositLeftAlone.FirstReadTooLongAgo), later.Deposit.Outlook);
        Assert.False(later.Deposit.Outlook.ByItself);
        Assert.True(later.CanWritePayment);
    }

    [Fact]
    public async Task A_deposit_that_has_its_payment_offers_nothing_to_write()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var credited = await CreditedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        var stray = await StrayAsync(host, account, "dep-2");
        Assert.Null(stray.InvoiceId);

        foreach (var deposit in new[] { credited, stray })
        {
            var page = await OpenAsync(host, deposit.Id);
            Assert.False(page.Deposit.PaymentMissing);
            Assert.False(page.CanWritePayment);
            Assert.Equal(DepositOutlook.Nothing, page.Deposit.Outlook);
        }
        Assert.True((await OpenAsync(host, credited.Id)).Deposit.HasPayment);
        Assert.False(Assert.Single((await ListAsync(host, "credited")).Deposits).PaymentMissing);

        var paid = Controller(host);
        Pages.Redirect(await paid.WritePayment(credited.Id), "Deposit");
        Assert.Equal("Invoice inv-1 already has the payment of this deposit. Nothing was written again.", Pages.StatusText(paid));
        var ownerless = Controller(host);
        Pages.Redirect(await ownerless.WritePayment(stray.Id), "Deposit");
        Assert.Equal("No invoice owns this deposit, so there is no payment to write.", Pages.StatusText(ownerless));
        Assert.Single(host.Payments.Added);
        Assert.Empty(host.Payments.Updated);
        Assert.Null((await host.DepositAsync("dep-2")).InvoiceId);
    }

    [Fact]
    public async Task Writing_the_payment_from_the_page_writes_it_once_however_often_it_is_pressed()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        // Long after the server stopped trying by itself.
        host.Advance(DepositWatcher.FollowLimit + TimeSpan.FromDays(30));
        Assert.Equal(0, await host.WatchAsync());
        Assert.Empty(host.Payments.Payments);
        var reads = Reads(account);
        var controller = Controller(host);

        var redirect = Pages.Redirect(await controller.WritePayment(deposit.Id), "Deposit");

        Assert.Equal(deposit.Id, redirect.RouteValues!["depositId"]);
        Assert.Equal("The payment of 40 USDT was written to invoice inv-1.", Pages.StatusText(controller));
        var payment = host.Payments.Single();
        Assert.Equal("inv-1", payment.InvoiceId);
        Assert.Equal(40m, payment.Amount);
        Assert.Equal(RecordedPaymentStatus.Settled, payment.Status);
        Assert.Equal(DepositPaymentMapping.PaymentId(account.AccountKey, "dep-1"), payment.PaymentId);
        // Written from what is stored: no exchange was asked.
        Assert.Equal(reads, Reads(account));
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(payment.PaymentId, row.PaymentId);
        Assert.Equal("inv-1", row.InvoiceId);
        var page = await OpenAsync(host, deposit.Id);
        Assert.False(page.Deposit.PaymentMissing);
        Assert.False(page.CanWritePayment);

        var again = Controller(host);
        Pages.Redirect(await again.WritePayment(deposit.Id), "Deposit");
        Assert.Equal("Invoice inv-1 already has the payment of this deposit. Nothing was written again.", Pages.StatusText(again));
        Assert.Single(host.Payments.Added);
        Assert.Empty(host.Payments.Updated);
    }

    [Fact]
    public async Task Writing_the_payment_of_a_deposit_the_exchange_rejected_credits_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1", DepositState.Failed);
        await StopWatchingAsync(host);
        host.Advance(DepositWatcher.FollowLimit);
        Assert.True((await OpenAsync(host, deposit.Id)).CanWritePayment);
        var controller = Controller(host);

        Pages.Redirect(await controller.WritePayment(deposit.Id), "Deposit");

        Assert.Equal("The deposit was noted on invoice inv-1 as a payment that does not count, because the exchange rejected or returned it. Nothing was credited.",
            Pages.StatusText(controller));
        Assert.Equal(RecordedPaymentStatus.Unaccounted, host.Payments.Single().Status);
        Assert.Equal("Unaccounted", (await host.DepositAsync("dep-1")).PaymentStatus);
    }

    [Theory]
    [InlineData(DepositState.Pending)]
    [InlineData(DepositState.Processing)]
    [InlineData(DepositState.Held)]
    public async Task The_payment_of_a_deposit_the_exchange_has_not_finished_is_not_written_from_the_page(DepositState state)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1", state);
        await StopWatchingAsync(host);

        var page = await OpenAsync(host, deposit.Id);
        Assert.True(page.Deposit.PaymentMissing);
        Assert.False(page.CanWritePayment);
        // What the page offers instead: asking the exchange, which writes the payment with what it says now.
        // The server asks by itself too, for as long as it follows the deposit.
        Assert.Equal(new DepositOutlook(DepositNeed.Read, deposit.FirstSeen + DepositWatcher.FollowLimit, false, null), page.Deposit.Outlook);
        Assert.True(page.OffersRead);
        var controller = Controller(host);
        Pages.Redirect(await controller.WritePayment(deposit.Id), "Deposit");
        Assert.Equal("Nothing was written: the exchange had not finished this deposit when it was last read, and the payment of such a deposit is never written from what is stored. A read of the account that returns the deposit writes it, with what the exchange says then.",
            Pages.StatusText(controller));
        Assert.Empty(host.Payments.Payments);

        account.Exchange.Put(host.Deposit("dep-1", 40m, timestamp: deposit.Timestamp));
        var read = Controller(host);
        Pages.Redirect(await read.ReadAgain(deposit.Id), "Deposit");
        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);
        Assert.False((await OpenAsync(host, deposit.Id)).Deposit.PaymentMissing);
    }

    [Fact]
    public async Task A_payment_that_cannot_be_written_says_why_and_the_deposit_keeps_its_invoice()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);

        host.Payments.UnavailableInvoices.Add("inv-1");
        var gone = Controller(host);
        Pages.Redirect(await gone.WritePayment(deposit.Id), "Deposit");
        Assert.Equal("Invoice inv-1 can't take the payment: it no longer exists, or it can no longer be paid with USDT through ExchangePay. Nothing was written.",
            Pages.StatusText(gone));
        host.Payments.UnavailableInvoices.Clear();

        host.Payments.Failure = new InvalidOperationException($"Connection refused; key {account.ApiKey}.");
        var failing = Controller(host);
        var failed = await failing.WritePayment(deposit.Id);
        Pages.Redirect(failed, "Deposit");
        Assert.Equal("Writing the payment to invoice inv-1 ended in an error on this server, so it is not certain whether the invoice has it. Trying again is safe: a payment that is on the invoice is found, not written a second time. The server's log says what went wrong.",
            Pages.StatusText(failing));
        Assert.DoesNotContain(account.ApiKey, Pages.Everything(failing, failed));
        Assert.DoesNotContain("Connection refused", Pages.Everything(failing, failed));
        host.Payments.Failure = null;

        host.Payments.Seed(new DepositPayment
        {
            InvoiceId = "inv-elsewhere",
            PaymentMethodId = ExchangePayAssets.IdOf("USDT"),
            PaymentId = DepositPaymentMapping.PaymentId(account.AccountKey, "dep-1"),
            Asset = "USDT",
            Amount = 40m,
            Status = RecordedPaymentStatus.Settled,
            ReceivedAt = host.Now,
            Details = new BTCPayServer.Plugins.ExchangePay.Payments.ExchangePayPaymentDetails { DepositId = "dep-1" }
        });
        var conflict = Controller(host);
        Pages.Redirect(await conflict.WritePayment(deposit.Id), "Deposit");
        Assert.Equal("BTCPay Server already has a payment for this deposit on another invoice, so nothing was written to invoice inv-1.",
            Pages.StatusText(conflict));

        Assert.Empty(host.Payments.Added);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Null(row.PaymentId);
        var page = await OpenAsync(host, deposit.Id);
        Assert.True(page.Deposit.PaymentMissing);
        Assert.True(page.CanWritePayment);
    }

    [Fact]
    public async Task Another_store_cannot_have_the_payment_written()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        await host.AddAccountAsync(Other);

        Assert.IsType<NotFoundResult>(await Controller(host, Other).WritePayment(deposit.Id));
        Assert.IsType<NotFoundResult>(await Controller(host).WritePayment("no-such-deposit"));

        Assert.Empty(host.Payments.Payments);
        Assert.Null((await host.DepositAsync("dep-1")).PaymentId);
    }

    // ---- What the pages say about a deposit of an invoice ---------------------------------------------

    [Fact]
    public async Task A_payment_that_is_on_the_invoice_and_could_not_be_noted_is_not_called_unwritten()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        var controller = Controller(host);

        // The plugin's database refuses the note of the payment on the deposit; the invoice takes the payment.
        await using (await database.RefuseUpdatesAsync("Deposits", "NEW.\"PaymentId\" IS NOT NULL"))
            Pages.Redirect(await controller.WritePayment(deposit.Id), "Deposit");

        Assert.Equal("Invoice inv-1 has the payment of this deposit, but that could not be noted on the deposit, so this page still shows no payment. Trying again is safe: the payment is found on the invoice, not written a second time. The server's log says what kept it from being noted.",
            Pages.Warning(controller));
        Assert.Equal("inv-1", Assert.Single(host.Payments.Added).InvoiceId);
        Assert.Null((await host.DepositAsync("dep-1")).PaymentId);
        var page = await OpenAsync(host, deposit.Id);
        Assert.True(page.Deposit.PaymentMissing);
        Assert.True(page.CanWritePayment);

        var again = Controller(host);
        Pages.Redirect(await again.WritePayment(deposit.Id), "Deposit");
        Assert.Equal("Invoice inv-1 had the payment of this deposit already; only the deposit's note of it was missing, and that is written now. The payment itself was not changed.",
            Pages.StatusText(again));
        Assert.Single(host.Payments.Added);
        Assert.False((await OpenAsync(host, deposit.Id)).Deposit.PaymentMissing);
    }

    [Theory]
    [InlineData(DepositState.Settled, RecordedPaymentStatus.Settled, true)]
    [InlineData(DepositState.Failed, RecordedPaymentStatus.Unaccounted, false)]
    [InlineData(DepositState.Processing, RecordedPaymentStatus.Processing, false)]
    [InlineData(DepositState.Held, RecordedPaymentStatus.Processing, false)]
    public async Task A_deposit_is_called_credited_only_when_its_payment_counts(DepositState state, RecordedPaymentStatus status, bool credited)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", state);
        await StopWatchingAsync(host);

        var page = await OpenAsync(host, deposit.Id);

        Assert.True(page.Deposit.HasPayment);
        Assert.Equal(status, page.Deposit.PaymentStatus);
        Assert.Equal(credited, page.Deposit.Credited);
        Assert.False(page.Deposit.PaymentOutOfLine);
        var row = Assert.Single((await ListAsync(host, "credited")).Deposits);
        Assert.Equal(credited, row.Credited);
        if (DepositService.IsFinal(state))
        {
            // Nothing about it can change any more, so there is nothing to ask the exchange for.
            Assert.Equal(DepositOutlook.Nothing, page.Deposit.Outlook);
            Assert.False(page.OffersRead);
        }
        else
        {
            Assert.Equal(new DepositOutlook(DepositNeed.Read, deposit.FirstSeen + DepositWatcher.FollowLimit, false, null), page.Deposit.Outlook);
            Assert.True(page.OffersRead);
        }
    }

    [Fact]
    public async Task A_payment_that_could_not_be_brought_up_to_date_is_shown_as_such_and_a_read_on_request_brings_it_in_line()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Processing);
        await StopWatchingAsync(host);
        // The exchange takes the deposit back while BTCPay Server cannot be written: the deposit is
        // finished, and the payment on the invoice still waits.
        account.Exchange.Put(host.Deposit("dep-1", 40m, state: DepositState.Failed, timestamp: deposit.Timestamp));
        host.Payments.Failure = new InvalidOperationException("The database is not available.");
        host.Advance(DepositWatcher.FollowInterval);
        await host.WatchAsync();
        var stored = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Failed, stored.State);
        Assert.Equal("Processing", stored.PaymentStatus);
        // The fault outlasts the time the server follows the deposit by itself.
        host.Time.Now = deposit.FirstSeen + DepositWatcher.FollowLimit;
        Assert.Equal(0, await host.WatchAsync());

        var page = await OpenAsync(host, deposit.Id);

        Assert.True(page.Deposit.PaymentOutOfLine);
        Assert.False(page.Deposit.Credited);
        Assert.False(page.CanWritePayment);
        Assert.Equal(new DepositOutlook(DepositNeed.Read, null, false, DepositLeftAlone.FirstReadTooLongAgo), page.Deposit.Outlook);
        // The exchange has finished the deposit, and the page still offers the one thing that helps.
        Assert.True(page.OffersRead);

        var failing = Controller(host);
        Pages.Redirect(await failing.ReadAgain(deposit.Id), "Deposit");
        Assert.Equal("The deposit was read again from \"Main account\", but this server has no record that the payment on invoice inv-1 is what the exchange's answer calls for: bringing the payment up to date, or noting that on the deposit, failed. The server's log says what happened.",
            Pages.Warning(failing));
        Assert.Equal(RecordedPaymentStatus.Processing, host.Payments.Single().Status);

        host.Payments.Failure = null;
        var controller = Controller(host);
        Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");
        Assert.Equal("The deposit was read again from \"Main account\".", Pages.StatusText(controller));
        Assert.Equal(RecordedPaymentStatus.Unaccounted, host.Payments.Single().Status);
        var after = await OpenAsync(host, deposit.Id);
        Assert.False(after.Deposit.PaymentOutOfLine);
        Assert.Equal(RecordedPaymentStatus.Unaccounted, after.Deposit.PaymentStatus);
        Assert.Equal(DepositOutlook.Nothing, after.Deposit.Outlook);
        Assert.False(after.OffersRead);
    }

    [Theory]
    [InlineData(DepositState.Processing, false, "The deposit was read again, and the usual rules matched it to invoice inv-tron. Its payment is on the invoice and does not count yet, because the exchange has not finished the deposit.")]
    [InlineData(DepositState.Failed, false, "The deposit was read again, and the usual rules matched it to invoice inv-tron. The exchange rejected or returned the deposit, so its payment does not count. Nothing was credited.")]
    [InlineData(DepositState.Settled, true, "The deposit was read again from \"Main account\". It belongs to invoice inv-tron, but its payment is not on record: writing it failed or was refused, or it was written and could not be noted on the deposit. This page shows where it stands.")]
    public async Task Reading_again_calls_a_deposit_credited_only_when_it_is(DepositState state, bool paymentFails, string message)
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.LockScope = LockScope.Network);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        await host.ReserveAsync(Store, "inv-tron", networkId: "tron");
        await host.ReserveAsync(Store, "inv-eth", networkId: "ethereum");
        account.Exchange.Put(host.Deposit("dep-1", 25m, networkId: null, state: state));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        var deposit = await host.DepositAsync("dep-1");
        Assert.Equal(AttributionKind.Ambiguous, deposit.Attribution);
        // The exchange now names the network, which settles whose payment it is.
        account.Exchange.Put(host.Deposit("dep-1", 25m, networkId: "tron", state: state, timestamp: deposit.Timestamp));
        if (paymentFails)
            host.Payments.Failure = new InvalidOperationException("The database is not available.");
        var controller = Controller(host);

        Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");

        Assert.Equal(message, Pages.Warning(controller));
        Assert.Equal("inv-tron", (await host.DepositAsync("dep-1")).InvoiceId);
    }

    [Fact]
    public async Task Reading_again_says_so_when_a_person_credited_the_deposit_in_the_meantime()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        // Someone else credits the deposit by hand while this read waits for the exchange.
        account.Exchange.BeforeRead = async (_, _) =>
        {
            account.Exchange.BeforeRead = null;
            Assert.True((await host.Deposits.AssignDepositAsync(Store, deposit.Id, "inv-1")).Ok);
        };
        host.Advance(TimeSpan.FromMinutes(1));
        var controller = Controller(host);

        Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");

        Assert.Equal("The deposit was read again from \"Main account\". In the meantime a person gave it to invoice inv-1.", Pages.StatusText(controller));
    }

    [Fact]
    public async Task Setting_aside_a_deposit_that_got_its_invoice_a_moment_ago_names_that_invoice()
    {
        var stepped = new SteppedDatabase(database);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(stepped));
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        // The deposit is credited by hand between this request reading it and setting it aside.
        stepped.BeforeNextStatement(text => text.Contains("\"SetAsideAt\"", StringComparison.Ordinal), async () =>
            Assert.True((await host.Deposits.AssignDepositAsync(Store, deposit.Id, "inv-1")).Ok));
        var controller = Controller(host);

        Pages.Redirect(await controller.SetAside(deposit.Id, true), "Deposit");

        Assert.Equal("Nothing was changed: the deposit belongs to invoice inv-1.", Pages.StatusText(controller));
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Null(row.SetAsideAt);
    }

    // ---- The lists of deposits that still wait for something -----------------------------------------

    [Fact]
    public async Task The_deposits_that_still_wait_keep_their_own_lists_after_the_server_stopped_working_on_them()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await CreditedAsync(host, account, "inv-paid", "dep-paid");
        await StopWatchingAsync(host);
        await StrayAsync(host, account, "dep-open");
        host.Advance(TimeSpan.FromMinutes(10));
        await CreditedAsync(host, account, "inv-unfinished", "dep-unfinished", DepositState.Processing);
        await StopWatchingAsync(host);
        var turned = await CreditedAsync(host, account, "inv-turned", "dep-turned", DepositState.Processing);
        await StopWatchingAsync(host);
        // From here on BTCPay Server takes nothing: no payment is written or brought up to date.
        host.Payments.Failure = new InvalidOperationException("The database is not available.");
        // The exchange takes one deposit back: it is finished, and its payment still waits on the invoice.
        account.Exchange.Put(host.Deposit("dep-turned", 40m, state: DepositState.Failed, timestamp: turned.Timestamp));
        host.Advance(DepositWatcher.FollowInterval);
        await host.WatchAsync();
        await CreditedAsync(host, account, "inv-pending", "dep-pending", DepositState.Pending);
        await StopWatchingAsync(host);
        await CreditedAsync(host, account, "inv-unwritten", "dep-unwritten");
        await StopWatchingAsync(host);
        host.Payments.Failure = null;
        Assert.Equal(3, host.Payments.Payments.Count);

        var unwritten = await ListAsync(host, "unwritten");
        var unfinished = await ListAsync(host, " Unfinished");
        var withInvoice = await ListAsync(host, "credited");

        Assert.Equal(DepositLists.Unwritten, unwritten.Show);
        Assert.True(unwritten.SaysWhatTheServerDoes);
        var owed = Assert.Single(unwritten.Deposits);
        Assert.Equal("dep-unwritten", owed.ExchangeDepositId);
        Assert.Equal("inv-unwritten", owed.InvoiceId);
        Assert.True(owed.PaymentMissing);
        Assert.Equal(new DepositOutlook(DepositNeed.Payment, owed.FirstSeen + DepositWatcher.FollowLimit, false, null), owed.Outlook);
        Assert.Equal(DepositLists.Unfinished, unfinished.Show);
        Assert.True(unfinished.SaysWhatTheServerDoes);
        var waiting = unfinished.Deposits.ToDictionary(d => d.ExchangeDepositId);
        Assert.Equal(["dep-pending", "dep-turned", "dep-unfinished"], waiting.Keys.Order());
        // No payment on record, and none is written from what is stored while the exchange has not finished it.
        Assert.True(waiting["dep-pending"].PaymentMissing);
        // Finished at the exchange, with a payment that says something else.
        Assert.Equal(DepositState.Failed, waiting["dep-turned"].State);
        Assert.True(waiting["dep-turned"].PaymentOutOfLine);
        Assert.Equal(RecordedPaymentStatus.Processing, waiting["dep-unfinished"].PaymentStatus);
        Assert.False(waiting["dep-unfinished"].PaymentOutOfLine);
        Assert.All(unfinished.Deposits, d =>
            Assert.Equal(new DepositOutlook(DepositNeed.Read, d.FirstSeen + DepositWatcher.FollowLimit, false, null), d.Outlook));
        // Both are parts of the list of deposits with an invoice, and every list's page counts all five.
        Assert.False(withInvoice.SaysWhatTheServerDoes);
        Assert.Equal(["dep-paid", "dep-pending", "dep-turned", "dep-unfinished", "dep-unwritten"], withInvoice.Deposits.Select(d => d.ExchangeDepositId).Order());
        Assert.True(withInvoice.Deposits.Single(d => d.ExchangeDepositId == "dep-paid").Credited);
        foreach (var model in new[] { unwritten, unfinished, withInvoice, await ListAsync(host) })
            Assert.Equal((1, 0, 5, 1, 3), (model.OpenCount, model.AsideCount, model.CreditedCount, model.UnwrittenCount, model.UnfinishedCount));
        Assert.Equal((1, 3, 5), (unwritten.Total, unfinished.Total, withInvoice.Total));

        // Two weeks after the last of them was first read the server does nothing about any of them by
        // itself. They are still listed, each with the reason.
        host.Time.Now = (await host.AllDepositsAsync()).Max(d => d.FirstSeen) + DepositWatcher.FollowLimit;
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(3, host.Payments.Payments.Count);

        unwritten = await ListAsync(host, "unwritten");
        unfinished = await ListAsync(host, "unfinished");

        owed = Assert.Single(unwritten.Deposits);
        Assert.Equal(new DepositOutlook(DepositNeed.Payment, null, false, DepositLeftAlone.FirstReadTooLongAgo), owed.Outlook);
        Assert.False(owed.Outlook.ByItself);
        Assert.Equal(3, unfinished.Deposits.Count);
        Assert.All(unfinished.Deposits, d =>
            Assert.Equal(new DepositOutlook(DepositNeed.Read, null, false, DepositLeftAlone.FirstReadTooLongAgo), d.Outlook));
        Assert.Equal((1, 3), (unwritten.UnwrittenCount, unwritten.UnfinishedCount));

        // What a person does on a deposit's page takes the deposit off its list.
        Pages.Redirect(await Controller(host).WritePayment(owed.Id), "Deposit");
        account.Exchange.Put(host.Deposit("dep-pending", 40m, timestamp: (await host.DepositAsync("dep-pending")).Timestamp));
        account.Exchange.Put(host.Deposit("dep-unfinished", 40m, timestamp: (await host.DepositAsync("dep-unfinished")).Timestamp));
        foreach (var row in unfinished.Deposits)
            Pages.Redirect(await Controller(host).ReadAgain(row.Id), "Deposit");

        var after = await ListAsync(host, "unwritten");
        Assert.Empty(after.Deposits);
        Assert.Empty((await ListAsync(host, "unfinished")).Deposits);
        Assert.Equal((1, 0, 5, 0, 0), (after.OpenCount, after.AsideCount, after.CreditedCount, after.UnwrittenCount, after.UnfinishedCount));
        Assert.Equal(5, host.Payments.Payments.Count);
        Assert.Equal(RecordedPaymentStatus.Unaccounted, host.Payments.Payments.Values.Single(p => p.InvoiceId == "inv-turned").Status);
    }

    [Fact]
    public async Task The_list_says_when_no_key_is_left_to_ask_the_exchange_with()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Processing);
        await StopWatchingAsync(host);
        Assert.NotNull(Assert.Single((await ListAsync(host, "unfinished")).Deposits).Outlook.Until);

        await host.Accounts.MarkErrorAsync(account.Id, "The key was refused.", true);

        var row = Assert.Single((await ListAsync(host, "unfinished")).Deposits);
        Assert.Equal(new DepositOutlook(DepositNeed.Read, null, false, DepositLeftAlone.NoWorkingKey), row.Outlook);
        Assert.Empty(await host.Watcher.LoadTargetsAsync());
    }

    [Fact]
    public async Task The_list_says_when_only_the_reads_for_an_invoice_still_reach_a_deposit()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        // The invoice is still watched when the time for the server's own tries is over.
        host.Time.Now = deposit.FirstSeen + DepositWatcher.FollowLimit;
        await using (var db = database.CreateContext())
            await db.Reservations.ExecuteUpdateAsync(s => s.SetProperty(r => r.LateUntil, host.Now.AddDays(1)));

        var row = Assert.Single((await ListAsync(host, "unwritten")).Deposits);

        Assert.Equal(new DepositOutlook(DepositNeed.Payment, null, true, DepositLeftAlone.FirstReadTooLongAgo), row.Outlook);
        Assert.True(row.Outlook.ByItself);
        // And that read does write the payment.
        host.Advance(DepositWatcher.FollowInterval);
        await host.WatchAsync();
        Assert.Equal("inv-1", host.Payments.Single().InvoiceId);
        Assert.Empty((await ListAsync(host, "unwritten")).Deposits);
    }
}
