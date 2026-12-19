using System.Net;
using System.Security.Claims;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Payments;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using BTCPayServer.Services.Invoices;
using ExchangePay.Core;
using ExchangePay.Core.Reservations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NicolasDorier.RateLimits;
using StoreData = BTCPayServer.Data.StoreData;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The payment method as BTCPay Server uses it, on BTCPay Server's own invoices: creating an invoice, opening
/// the method, picking a network, and what is written into the invoice and its payments on the way.
/// </summary>
public sealed class CheckoutTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string BusyText = "All accounts are busy for USDT right now. Please try again in a moment or pick another asset.";
    private const string LimitText = "This invoice can't take another asset or network any more. Please pay to an address it already showed, or ask the merchant for a new invoice.";
    private const string PaidText = "A payment was already received for this invoice, so the network can't be changed any more.";
    private const string NoAmountText = "USDT can't be used for an invoice without a fixed amount.";

    private static string NewStoreId() => "store-" + Guid.NewGuid().ToString("N")[..16];

    /// <summary>An invoice whose payer opened the method: BTCPay Server has asked the handler for the prompt.</summary>
    private static async Task<Checkout.Created> OpenedAsync(Checkout checkout, StoreData store, decimal price = 100m, string asset = "USDT")
    {
        var created = await checkout.CreateInvoiceAsync(store, price);
        Assert.True(await checkout.ActivateAsync(created.Id, asset), await checkout.InvoiceLogTextAsync(created.Id));
        return created;
    }

    private static int ExchangeCalls(TestAccount account) =>
        account.Exchange.AddressRequests.Count + account.Exchange.DepositQueries.Count;

    // ---- Creating an invoice ------------------------------------------------------------------------

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Creating_an_invoice_calls_no_exchange_and_reserves_nothing(bool storeIsLazy, bool singleNetwork)
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId(), change: blob => blob.LazyPaymentMethods = storeIsLazy);
        var account = await checkout.Host.AddAccountAsync(store.Id, configure: singleNetwork ? e => e.Offer("USDT", "tron", "TRX") : null);
        var before = (account.Exchange.AccountCalls, account.Exchange.NetworkCalls, ExchangeCalls(account));

        var created = await checkout.CreateInvoiceAsync(store, 250m, rates: new Dictionary<string, decimal> { ["USDT"] = 0.5m });

        // The method is on the invoice, waiting for a payer to open it, whatever the store's own setting says.
        Assert.Equal(PaymentMethodContext.ContextStatus.WaitingForActivation, created.StatusOf());
        var prompt = await checkout.PromptAsync(created.Id);
        Assert.False(prompt.Activated);
        Assert.Equal("USDT", prompt.Currency);
        Assert.Null(prompt.Destination);
        Assert.Equal(0m, prompt.PaymentMethodFee);
        Assert.Equal(0m, prompt.TweakFee);
        // The rate was fixed with the invoice all the same: 250 USD at 0.5 USD for one USDT.
        Assert.Equal(500m, prompt.Calculate().Due);
        Assert.Equal(before, (account.Exchange.AccountCalls, account.Exchange.NetworkCalls, ExchangeCalls(account)));
        Assert.Empty(await checkout.Host.AllReservationsAsync());
        Assert.DoesNotContain("unavailable", created.LogText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_decimals_of_the_prompt_follow_the_mode()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var asset = checkout.Handler().Asset;
        Assert.NotEqual(asset.Decimals, asset.ExactDecimals);
        var plain = await checkout.AddStoreAsync(NewStoreId());
        var exact = await checkout.AddStoreAsync(NewStoreId());
        await checkout.Host.SaveSettingsAsync(exact.Id, s => s.Mode = MatchMode.ExactAmount);
        await checkout.Host.AddAccountAsync(plain.Id);
        await checkout.Host.AddAccountAsync(exact.Id);

        var first = await checkout.CreateInvoiceAsync(plain, 10.123456789m);
        var second = await checkout.CreateInvoiceAsync(exact, 10.123456789m);

        Assert.Equal(asset.Decimals, (await checkout.PromptAsync(first.Id)).Divisibility);
        Assert.Equal(asset.ExactDecimals, (await checkout.PromptAsync(second.Id)).Divisibility);
        Assert.Null((await checkout.PromptAsync(second.Id)).RateDivisibility);
    }

    [Fact]
    public async Task Settings_that_can_not_be_read_fail_only_this_method_and_only_when_it_is_opened()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await checkout.Host.AddAccountAsync(store.Id);
        const string schema = ExchangePayConstants.DatabaseSchema;
        await database.ScalarAsync<object?>($"ALTER TABLE \"{schema}\".\"StoreSettings\" RENAME TO \"StoreSettingsAway\"");
        Checkout.Created created;
        bool opened;
        try
        {
            // BTCPay Server asks every method of the store at once: an exception here would fail the invoice.
            created = await checkout.CreateInvoiceAsync(store);
            opened = await checkout.ActivateAsync(created.Id);
        }
        finally
        {
            await database.ScalarAsync<object?>($"ALTER TABLE \"{schema}\".\"StoreSettingsAway\" RENAME TO \"StoreSettings\"");
        }

        Assert.Equal(PaymentMethodContext.ContextStatus.WaitingForActivation, created.StatusOf());
        Assert.Equal("USDT", created.Invoice.GetPaymentPrompt(Checkout.Id())!.Currency);
        Assert.False(opened);
        Assert.False((await checkout.PromptAsync(created.Id)).Activated);
        Assert.Equal(0, ExchangeCalls(account));
        // Once the settings can be read again the same invoice can be paid with the method.
        Assert.True(await checkout.ActivateAsync(created.Id));
        Assert.True((await checkout.PickAsync(created.Id, "tron")).Ok);
    }

    // ---- Opening the method -------------------------------------------------------------------------

    [Fact]
    public async Task Opening_the_method_lists_the_networks_and_reserves_nothing_while_there_is_a_choice()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await checkout.Host.AddAccountAsync(store.Id, configure: e => e
            .Offer("USDT", "tron", "TRX", minDeposit: 1.5m)
            .Offer("USDT", "ton", "TON", memoRequired: true)
            .Offer("USDT", "bsc", "BSC", depositEnabled: false)
            .Offer("USDC", "ethereum", "ETH"));
        var created = await checkout.CreateInvoiceAsync(store);

        Assert.True(await checkout.ActivateAsync(created.Id));

        var prompt = await checkout.PromptAsync(created.Id);
        Assert.True(prompt.Activated);
        // An open method without an address is a normal state: the payer has to pick the network first.
        Assert.Null(prompt.Destination);
        var details = ExchangePayJson.ParsePromptDetails(prompt.Details);
        Assert.False(details.HasSelection);
        Assert.Equal("USDT", details.Asset);
        Assert.Equal(["ton", "tron"], details.Networks.Select(n => n.Id).Order());
        var tron = details.Networks.Single(n => n.Id == "tron");
        Assert.Equal("Tron (TRC20)", tron.Name);
        Assert.Equal(1.5m, tron.MinDeposit);
        Assert.False(tron.MemoRequired);
        Assert.True(details.Networks.Single(n => n.Id == "ton").MemoRequired);
        Assert.Null(details.Exchange);
        Assert.Null(details.AccountId);
        Assert.Null(details.AccountLabel);
        Assert.Equal(0, ExchangeCalls(account));
        Assert.Empty(await checkout.Host.AllReservationsAsync());
        Assert.Single(checkout.PublishedOf<InvoicePaymentMethodActivated>());
    }

    [Fact]
    public async Task With_a_single_network_the_address_is_there_as_soon_as_the_method_is_opened()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await checkout.Host.AddAccountAsync(store.Id, configure: e => e.Offer("USDT", "tron", "TRX"));
        var created = await checkout.CreateInvoiceAsync(store);

        Assert.True(await checkout.ActivateAsync(created.Id));

        var prompt = await checkout.PromptAsync(created.Id);
        var details = ExchangePayJson.ParsePromptDetails(prompt.Details);
        var reservation = Assert.Single(await checkout.Host.AllReservationsAsync());
        Assert.Equal(created.Id, reservation.InvoiceId);
        Assert.Equal(reservation.Address, prompt.Destination);
        Assert.Equal(reservation.Address, details.Address);
        Assert.Equal("tron", details.NetworkId);
        Assert.Equal(reservation.Id, details.ReservationId);
        Assert.Equal([("USDT", "TRX")], account.Exchange.AddressRequests);
        // The merchant finds the invoice by the address it was paid to.
        await using var db = checkout.BTCPayDatabase.CreateContext();
        Assert.Contains(reservation.Address, db.InvoiceSearches.Where(s => s.InvoiceDataId == created.Id).Select(s => s.Value).ToList());
    }

    [Fact]
    public async Task Without_an_account_for_the_asset_the_method_fails_with_words_for_the_payer()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId(), ["USDT", "USDC"]);
        await checkout.Host.AddAccountAsync(store.Id, configure: e => e.Offer("USDC", "tron", "TRX").Offer("USDC", "ethereum", "ETH"));
        var created = await checkout.CreateInvoiceAsync(store);

        var opening = await checkout.OpenAsync(created.Id, "USDT");

        Assert.False(opening.Ok);
        Assert.Contains("USDT-EXCHANGEPAY: Payment method unavailable (No exchange account takes USDT right now. Please pick another payment method.)", opening.Log);
        Assert.False((await checkout.PromptAsync(created.Id, "USDT")).Activated);
        // The other asset of the same invoice is not touched by it.
        Assert.True(await checkout.ActivateAsync(created.Id, "USDC"));
        Assert.True((await checkout.PickAsync(created.Id, "tron", "USDC")).Ok);
    }

    [Fact]
    public async Task With_a_single_network_and_no_free_account_opening_the_method_says_that_all_accounts_are_busy()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await checkout.Host.AddAccountAsync(store.Id, configure: e => e.Offer("USDT", "tron", "TRX"));
        var first = await OpenedAsync(checkout, store);
        var second = await checkout.CreateInvoiceAsync(store);

        var opening = await checkout.OpenAsync(second.Id);

        Assert.False(opening.Ok);
        Assert.Contains("Payment method unavailable (" + BusyText + ")", opening.Log);
        var prompt = await checkout.PromptAsync(second.Id);
        Assert.False(prompt.Activated);
        Assert.Null(prompt.Destination);
        Assert.Equal(first.Id, Assert.Single(await checkout.Host.AllReservationsAsync()).InvoiceId);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"tron\"")]
    [InlineData("{\"networks\":\"tron\"}")]
    [InlineData("{\"networks\":[\"no such network!\"]}")]
    public async Task A_configuration_of_the_asset_that_can_not_be_read_fails_the_method_and_nothing_else(string config)
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await checkout.Host.AddAccountAsync(store.Id);
        store.SetPaymentMethodConfig(Checkout.Id(), JToken.Parse(config));
        await checkout.SaveStoreAsync(store);
        var created = await checkout.CreateInvoiceAsync(store);

        var opening = await checkout.OpenAsync(created.Id);

        Assert.False(opening.Ok);
        Assert.Contains("Payment method unavailable (The store's USDT settings can't be read.)", opening.Log);
        Assert.Equal(0, ExchangeCalls(account));
    }

    [Fact]
    public async Task The_networks_of_the_assets_configuration_are_the_only_ones_offered_and_accepted()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId(), config: new ExchangePayAssetConfig { Networks = ["ethereum", "bsc"] });
        await checkout.Host.AddAccountAsync(store.Id, configure: e => e
            .Offer("USDT", "tron", "TRX").Offer("USDT", "ethereum", "ETH").Offer("USDT", "bsc", "BSC"));
        var created = await OpenedAsync(checkout, store);

        Assert.Equal(["bsc", "ethereum"], (await checkout.DetailsAsync(created.Id)).Networks.Select(n => n.Id).Order());
        var refused = await checkout.PickAsync(created.Id, "tron");
        Assert.Equal(SelectNetworkStatus.Unavailable, refused.Status);
        Assert.Equal("This network is not available for USDT right now. Please pick another network.", refused.Message);
        Assert.Empty(await checkout.Host.AllReservationsAsync());
        // The name every exchange uses for a network is understood as well.
        Assert.Equal("ethereum", (await checkout.PickAsync(created.Id, "ERC20")).Details!.NetworkId);
    }

    // ---- Picking a network --------------------------------------------------------------------------

    [Fact]
    public async Task Picking_a_network_reserves_an_account_and_stores_the_address_in_the_invoice()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId(), change: blob => blob.PaymentTolerance = 2.5);
        var account = await checkout.Host.AddAccountAsync(store.Id, label: "Main account", configure: e =>
        {
            e.Offer("USDT", "tron", "TRX").Offer("USDT", "ton", "TON", minDeposit: 3m, memoRequired: true);
            e.AddressFor = (asset, chain) => new DepositAddress
            {
                Asset = asset, Chain = chain, NetworkId = chain == "TON" ? "ton" : "tron",
                Address = "address-" + chain, Memo = chain == "TON" ? "memo-4711" : null
            };
        });
        var created = await OpenedAsync(checkout, store);
        var publishedBefore = checkout.Published.Count;

        var picked = await checkout.PickAsync(created.Id, "ton");

        Assert.Equal(SelectNetworkStatus.Selected, picked.Status);
        Assert.Null(picked.Message);
        var reservation = Assert.Single(await checkout.Host.AllReservationsAsync());
        Assert.True(reservation.Active);
        Assert.Equal((created.Id, store.Id, account.Id, "USDT", "ton"),
            (reservation.InvoiceId, reservation.StoreId, reservation.AccountId, reservation.Asset, reservation.NetworkId));
        Assert.Equal(Checkout.Id().ToString(), reservation.PaymentMethodId);
        Assert.Equal(MatchMode.ReservedAddress, reservation.Mode);
        // The claim lasts as long as the invoice and the store's grace time; a late payment is still found
        // while BTCPay Server watches the invoice; the store's tolerance goes with the claim.
        Assert.Equal(created.Invoice.ExpirationTime.AddMinutes(10), reservation.ReleaseAt);
        Assert.Equal(created.Invoice.MonitoringExpiration, reservation.LateUntil);
        Assert.Equal(2.5m, reservation.TolerancePercent);

        // What the payer is shown, and what the invoice holds from now on.
        var prompt = await checkout.PromptAsync(created.Id);
        Assert.Equal("address-TON", prompt.Destination);
        Assert.Equal(100m, prompt.Calculate().Due);
        Assert.Equal(0m, prompt.PaymentMethodFee);
        var stored = ExchangePayJson.ParsePromptDetails(prompt.Details);
        Assert.Equal(JsonConvert.SerializeObject(picked.Details), JsonConvert.SerializeObject(stored));
        Assert.True(stored.HasSelection);
        Assert.Equal(("ton", "TON", "address-TON", "memo-4711", 3m),
            (stored.NetworkId, stored.NetworkName, stored.Address, stored.Memo, stored.MinDeposit));
        Assert.Equal(MatchMode.ReservedAddress, stored.Mode);
        Assert.Null(stored.ExpectedAmount);
        Assert.Equal((reservation.Id, "binance", account.Id, "Main account"),
            (stored.ReservationId, stored.Exchange, stored.AccountId, stored.AccountLabel));
        Assert.Equal(["ton", "tron"], stored.Networks.Select(n => n.Id).Order());
        Assert.Equal([("USDT", "TON")], account.Exchange.AddressRequests);

        // The open checkout page refreshes on these.
        var published = checkout.Published.Skip(publishedBefore).ToList();
        Assert.Equal(created.Id, Assert.Single(published.OfType<InvoiceNeedUpdateEvent>()).InvoiceId);
        var news = Assert.Single(published.OfType<InvoiceNewPaymentDetailsEvent>());
        Assert.Equal((created.Id, Checkout.Id()), (news.InvoiceId, news.PaymentMethodId));
        Assert.Equal("address-TON", Assert.IsType<ExchangePayPromptDetails>(news.Details).Address);
        await using var db = checkout.BTCPayDatabase.CreateContext();
        Assert.Contains("address-TON", db.InvoiceSearches.Where(s => s.InvoiceDataId == created.Id).Select(s => s.Value).ToList());
        // Nothing is tracked as a destination: the next invoice is paid to the same address.
        Assert.Empty(db.AddressInvoices.Where(a => a.InvoiceDataId == created.Id).ToList());
    }

    [Fact]
    public async Task Picking_the_same_network_again_changes_nothing_and_costs_nothing()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await checkout.Host.AddAccountAsync(store.Id);
        var created = await OpenedAsync(checkout, store);
        var first = await checkout.PickAsync(created.Id, "tron");
        var (calls, published) = (ExchangeCalls(account), checkout.Published.Count);
        var asked = 0;

        for (var i = 0; i < 25; i++)
        {
            // Spelled as the page would, or as anyone else might.
            var again = await checkout.Prompts.SelectNetworkAsync(created.Id, ExchangePayAssets.IdOf("USDT"), i % 2 == 0 ? "tron" : " TRC20 ",
                () => Task.FromResult(Interlocked.Increment(ref asked) < 0));
            Assert.Equal(SelectNetworkStatus.Unchanged, again.Status);
            Assert.Equal(first.Details!.Address, again.Details!.Address);
            Assert.Equal(first.Details.ReservationId, again.Details.ReservationId);
        }

        // The answer that costs nothing is given before the rate limit is even asked.
        Assert.Equal(0, asked);
        Assert.Equal(calls, ExchangeCalls(account));
        Assert.Equal(published, checkout.Published.Count);
        Assert.Single(await checkout.Host.AllReservationsAsync());
    }

    [Fact]
    public async Task A_pick_over_the_rate_limit_is_refused_before_anything_is_reserved()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await checkout.Host.AddAccountAsync(store.Id);
        var created = await OpenedAsync(checkout, store);

        var refused = await checkout.Prompts.SelectNetworkAsync(created.Id, ExchangePayAssets.IdOf("USDT"), "tron", () => Task.FromResult(false));

        Assert.Equal(SelectNetworkStatus.Throttled, refused.Status);
        Assert.Equal("Too many requests. Please wait a moment and try again.", refused.Message);
        Assert.Null(refused.Details);
        Assert.Equal(0, ExchangeCalls(account));
        Assert.Empty(await checkout.Host.AllReservationsAsync());
        Assert.Null((await checkout.PromptAsync(created.Id)).Destination);
    }

    [Fact]
    public async Task Changing_the_network_shows_the_other_address_and_takes_no_second_claim()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await checkout.Host.AddAccountAsync(store.Id);
        var created = await OpenedAsync(checkout, store);
        var tron = await checkout.PickAsync(created.Id, "tron");

        var ethereum = await checkout.PickAsync(created.Id, "ethereum");

        Assert.Equal(SelectNetworkStatus.Selected, ethereum.Status);
        Assert.NotEqual(tron.Details!.Address, ethereum.Details!.Address);
        var prompt = await checkout.PromptAsync(created.Id);
        Assert.Equal(ethereum.Details.Address, prompt.Destination);
        Assert.Equal("ethereum", ExchangePayJson.ParsePromptDetails(prompt.Details).NetworkId);
        Assert.Single(await checkout.Host.AllReservationsAsync(), r => r.Active);
        // And back again.
        var back = await checkout.PickAsync(created.Id, "tron");
        Assert.Equal(tron.Details.Address, back.Details!.Address);
        Assert.Equal(tron.Details.Address, (await checkout.PromptAsync(created.Id)).Destination);
    }

    [Fact]
    public async Task Beyond_the_stores_limit_of_claims_a_pick_is_refused_and_the_invoice_keeps_what_it_showed()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        string[] assets = ["USDT", "USDC", "DAI"];
        var store = await checkout.AddStoreAsync(NewStoreId(), assets);
        await checkout.Host.SaveSettingsAsync(store.Id, s => s.MaxReservationsPerInvoice = 2);
        await checkout.Host.AddAccountAsync(store.Id, configure: e =>
        {
            foreach (var asset in assets)
                e.Offer(asset, "tron", "TRX").Offer(asset, "ethereum", "ETH");
        });
        var created = await checkout.CreateInvoiceAsync(store);
        foreach (var asset in assets)
            Assert.True(await checkout.ActivateAsync(created.Id, asset));

        var first = await checkout.PickAsync(created.Id, "tron", "USDT");
        var second = await checkout.PickAsync(created.Id, "tron", "USDC");
        var third = await checkout.PickAsync(created.Id, "tron", "DAI");

        Assert.Equal(SelectNetworkStatus.Selected, first.Status);
        Assert.Equal(SelectNetworkStatus.Selected, second.Status);
        Assert.Equal(SelectNetworkStatus.Rejected, third.Status);
        Assert.Equal(LimitText, third.Message);
        Assert.Null(third.Details);
        Assert.Equal(2, (await checkout.Host.AllReservationsAsync()).Count);
        Assert.Null((await checkout.PromptAsync(created.Id, "DAI")).Destination);
        // What it already showed stays usable, as the text says.
        Assert.Equal(first.Details!.Address, (await checkout.PromptAsync(created.Id, "USDT")).Destination);
        Assert.Equal(SelectNetworkStatus.Unchanged, (await checkout.PickAsync(created.Id, "tron", "USDT")).Status);
        Assert.Equal(SelectNetworkStatus.Selected, (await checkout.PickAsync(created.Id, "ethereum", "USDC")).Status);
        Assert.Equal(2, (await checkout.Host.AllReservationsAsync()).Count);
    }

    [Fact]
    public async Task After_a_payment_arrived_the_network_can_not_be_changed()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await host.AddAccountAsync(store.Id);
        var created = await OpenedAsync(checkout, store);
        var tron = await checkout.PickAsync(created.Id, "tron");
        host.Advance(TimeSpan.FromSeconds(20));
        account.Exchange.Put(host.Deposit("dep-1", 40m));
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(40m, Assert.Single((await checkout.InvoiceAsync(created.Id)).GetPayments(false)).Value);

        var refused = await checkout.PickAsync(created.Id, "ethereum");

        Assert.Equal(SelectNetworkStatus.Rejected, refused.Status);
        Assert.Equal(PaidText, refused.Message);
        var prompt = await checkout.PromptAsync(created.Id);
        Assert.Equal(tron.Details!.Address, prompt.Destination);
        Assert.Equal(60m, prompt.Calculate().Due);
        // The address the rest is paid to is still answered.
        Assert.Equal(SelectNetworkStatus.Unchanged, (await checkout.PickAsync(created.Id, "tron")).Status);
    }

    [Fact]
    public async Task When_every_account_is_taken_the_payer_is_told_that_all_accounts_are_busy()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await checkout.Host.AddAccountAsync(store.Id);
        await checkout.Host.AddAccountAsync(store.Id);
        var invoices = new List<Checkout.Created>();
        for (var i = 0; i < 3; i++)
            invoices.Add(await OpenedAsync(checkout, store));
        Assert.True((await checkout.PickAsync(invoices[0].Id, "tron")).Ok);
        Assert.True((await checkout.PickAsync(invoices[1].Id, "ethereum")).Ok);

        var busy = await checkout.PickAsync(invoices[2].Id, "tron");

        Assert.Equal(SelectNetworkStatus.Unavailable, busy.Status);
        Assert.Equal(BusyText, busy.Message);
        Assert.Null(busy.Details);
        var prompt = await checkout.PromptAsync(invoices[2].Id);
        Assert.Null(prompt.Destination);
        Assert.False(ExchangePayJson.ParsePromptDetails(prompt.Details).HasSelection);
        Assert.Equal(2, (await checkout.Host.AllReservationsAsync()).Count);
        // Trying again later works: the first invoice's claim was given back.
        await checkout.Host.Reservations.ReleaseAsync((await checkout.DetailsAsync(invoices[0].Id)).ReservationId!);
        Assert.Equal(SelectNetworkStatus.Selected, (await checkout.PickAsync(invoices[2].Id, "tron")).Status);
    }

    [Fact]
    public async Task Two_picks_at_the_same_moment_take_one_claim()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await checkout.Host.AddAccountAsync(store.Id);
        var created = await OpenedAsync(checkout, store);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => checkout.PickAsync(created.Id, "tron"))));

        Assert.All(results, r => Assert.True(r.Ok, r.Message));
        Assert.Single(results, r => r.Status == SelectNetworkStatus.Selected);
        Assert.Single(results.Select(r => r.Details!.Address).Distinct());
        Assert.Single(await checkout.Host.AllReservationsAsync());
        Assert.Single(account.Exchange.AddressRequests);
    }

    public static TheoryData<string?> NoNetworks() => [(string?)null, "", "   ", "no such network!", "<script>", new string('t', 65), "tron\u0000", "../tron"];

    [Theory]
    [MemberData(nameof(NoNetworks))]
    public async Task What_is_not_a_network_is_refused_before_anything_is_looked_up(string? network)
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await checkout.Host.AddAccountAsync(store.Id);
        var created = await OpenedAsync(checkout, store);
        var asked = 0;

        var refused = await checkout.Prompts.SelectNetworkAsync(created.Id, ExchangePayAssets.IdOf("USDT"), network,
            () => Task.FromResult(Interlocked.Increment(ref asked) > 0));

        Assert.Equal(SelectNetworkStatus.Rejected, refused.Status);
        Assert.Equal("Unknown network.", refused.Message);
        Assert.Equal(0, asked);
        Assert.Equal(0, ExchangeCalls(account));
        Assert.Empty(await checkout.Host.AllReservationsAsync());
    }

    [Fact]
    public async Task A_network_no_account_of_the_store_offers_is_not_available()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await checkout.Host.AddAccountAsync(store.Id);
        var created = await OpenedAsync(checkout, store);

        var refused = await checkout.PickAsync(created.Id, "solana");

        Assert.Equal(SelectNetworkStatus.Unavailable, refused.Status);
        Assert.Equal("This network is not available for USDT right now. Please pick another network.", refused.Message);
        Assert.Equal(0, ExchangeCalls(account));
    }

    [Fact]
    public async Task Only_an_open_invoice_with_the_method_opened_can_pick()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId(), ["USDT", "USDC"]);
        var account = await host.AddAccountAsync(store.Id, configure: e => e
            .Offer("USDT", "tron", "TRX").Offer("USDT", "ethereum", "ETH").Offer("USDC", "tron", "TRX").Offer("USDC", "ethereum", "ETH"));
        var created = await OpenedAsync(checkout, store);
        var usdt = ExchangePayAssets.IdOf("USDT");

        // Nothing that is not an invoice of this payment method.
        foreach (var (invoiceId, method) in new[]
                 {
                     ("no-such-invoice", usdt), ("", usdt), (new string('i', 129), usdt), (created.Id, "BTC-CHAIN"),
                     (created.Id, "NOPE-EXCHANGEPAY"), (created.Id, ""), (created.Id + "x", usdt)
                 })
        {
            var unknown = await checkout.Prompts.SelectNetworkAsync(invoiceId, method, "tron");
            Assert.Equal(SelectNetworkStatus.NotFound, unknown.Status);
            Assert.Null(unknown.Message);
        }

        // The other asset of the invoice was never opened by the payer.
        var notOpened = await checkout.PickAsync(created.Id, "tron", "USDC");
        Assert.Equal(SelectNetworkStatus.Rejected, notOpened.Status);
        Assert.Equal("This payment method is not active for the invoice.", notOpened.Message);

        // An invoice that is not waiting for its payment any more.
        foreach (var status in new[] { InvoiceStatus.Processing, InvoiceStatus.Settled, InvoiceStatus.Expired, InvoiceStatus.Invalid })
        {
            await checkout.SetStatusAsync(created.Id, status);
            var over = await checkout.PickAsync(created.Id, "tron");
            Assert.Equal(SelectNetworkStatus.Rejected, over.Status);
            Assert.Equal("This invoice can no longer be paid.", over.Message);
        }
        await checkout.SetStatusAsync(created.Id, InvoiceStatus.New);

        // An invoice whose time is up, even when BTCPay Server has not marked it yet.
        host.Advance(TimeSpan.FromMinutes(15));
        var late = await checkout.PickAsync(created.Id, "tron");
        Assert.Equal(SelectNetworkStatus.Rejected, late.Status);
        Assert.Equal("This invoice can no longer be paid.", late.Message);

        Assert.Equal(0, ExchangeCalls(account));
        Assert.Empty(await host.AllReservationsAsync());
    }

    [Fact]
    public async Task An_archived_invoice_and_a_method_the_store_removed_can_not_pick()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await checkout.Host.AddAccountAsync(store.Id);
        var archived = await OpenedAsync(checkout, store);
        var removed = await OpenedAsync(checkout, store);
        Assert.True(await checkout.Invoices.ToggleInvoiceArchival(store.Id, archived.Id, true));
        store.SetPaymentMethodConfig(Checkout.Id(), null);
        await checkout.SaveStoreAsync(store);

        var first = await checkout.PickAsync(archived.Id, "tron");
        var second = await checkout.PickAsync(removed.Id, "tron");

        Assert.Equal(SelectNetworkStatus.NotFound, first.Status);
        Assert.Equal(SelectNetworkStatus.Rejected, second.Status);
        Assert.Equal("USDT is not available for this invoice any more.", second.Message);
        Assert.Empty(await checkout.Host.AllReservationsAsync());
    }

    // ---- Exact-amount mode --------------------------------------------------------------------------

    private static async Task<StoreData> ExactStoreAsync(Checkout checkout, Action<StoreBlob>? change = null)
    {
        var store = await checkout.AddStoreAsync(NewStoreId(), change: change);
        await checkout.Host.SaveSettingsAsync(store.Id, s => s.Mode = MatchMode.ExactAmount);
        return store;
    }

    [Fact]
    public async Task In_exact_amount_mode_the_payer_is_shown_the_amount_of_the_claim()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await ExactStoreAsync(checkout);
        await checkout.Host.AddAccountAsync(store.Id);
        var unit = SlotAllocator.Unit(checkout.Handler().Asset.ExactDecimals);
        var invoices = new List<Checkout.Created>();
        for (var i = 0; i < 3; i++)
            invoices.Add(await OpenedAsync(checkout, store, 100m));

        var picks = new List<SelectNetworkResult>();
        foreach (var invoice in invoices)
            picks.Add(await checkout.PickAsync(invoice.Id, "tron"));

        // One account serves them all: each is asked for an amount of its own, to the last digit.
        Assert.All(picks, p => Assert.Equal(SelectNetworkStatus.Selected, p.Status));
        Assert.Single(picks.Select(p => p.Details!.Address).Distinct());
        Assert.Equal([100m, 100m + unit, 100m + 2 * unit], picks.Select(p => p.Details!.ExpectedAmount!.Value));
        for (var i = 0; i < invoices.Count; i++)
        {
            var prompt = await checkout.PromptAsync(invoices[i].Id);
            var details = ExchangePayJson.ParsePromptDetails(prompt.Details);
            var reservation = (await checkout.Host.AllReservationsAsync()).Single(r => r.InvoiceId == invoices[i].Id);
            // What the checkout shows as due, what the prompt says and what the claim waits for are one amount.
            Assert.Equal(100m + i * unit, prompt.Calculate().Due);
            Assert.Equal(prompt.Calculate().Due, details.ExpectedAmount);
            Assert.Equal(prompt.Calculate().Due, reservation.ExpectedAmount);
            Assert.Equal((MatchMode.ExactAmount, i), (details.Mode, details.AmountSlot));
            // The extra units are the only "fee" there ever is, so BTCPay Server's own totals come out right.
            Assert.Equal(i * unit, prompt.TweakFee);
            Assert.Equal(i * unit, prompt.PaymentMethodFee);
            Assert.Equal(100m + i * unit, prompt.Calculate().TotalDue);
            Assert.Equal(checkout.Handler().Asset.ExactDecimals, prompt.Divisibility);
        }
    }

    [Fact]
    public async Task In_exact_amount_mode_an_invoice_without_a_fixed_amount_can_not_use_the_method()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var exact = await ExactStoreAsync(checkout);
        var plain = await checkout.AddStoreAsync(NewStoreId());
        var account = await checkout.Host.AddAccountAsync(exact.Id);
        await checkout.Host.AddAccountAsync(plain.Id);

        var topUp = await checkout.CreateInvoiceAsync(exact, 0m, type: InvoiceType.TopUp);
        var opening = await checkout.OpenAsync(topUp.Id);

        Assert.False(opening.Ok);
        Assert.Contains("Payment method unavailable (" + NoAmountText + ")", opening.Log);
        Assert.Equal(0, ExchangeCalls(account));
        Assert.Empty(await checkout.Host.AllReservationsAsync());
        // With reserved addresses any amount belongs to the invoice, so the same invoice is fine there.
        var open = await checkout.CreateInvoiceAsync(plain, 0m, type: InvoiceType.TopUp);
        Assert.True(await checkout.ActivateAsync(open.Id));
        Assert.Equal(SelectNetworkStatus.Selected, (await checkout.PickAsync(open.Id, "tron")).Status);
    }

    [Fact]
    public async Task Switching_the_store_to_exact_amounts_refuses_the_pick_of_an_open_invoice_without_an_amount()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await checkout.Host.AddAccountAsync(store.Id);
        var topUp = await checkout.CreateInvoiceAsync(store, 0m, type: InvoiceType.TopUp);
        Assert.True(await checkout.ActivateAsync(topUp.Id));
        await checkout.Host.SaveSettingsAsync(store.Id, s => s.Mode = MatchMode.ExactAmount);

        var refused = await checkout.PickAsync(topUp.Id, "tron");

        Assert.Equal(SelectNetworkStatus.Rejected, refused.Status);
        Assert.Equal(NoAmountText, refused.Message);
        Assert.Empty(await checkout.Host.AllReservationsAsync());
    }

    private static DepositPayment Payment(Checkout checkout, string invoiceId, ExchangePayPromptDetails details, decimal amount, string depositId = "dep-1") => new()
    {
        InvoiceId = invoiceId,
        PaymentMethodId = ExchangePayAssets.IdOf("USDT"),
        PaymentId = "pay-" + depositId + "-" + invoiceId,
        Asset = "USDT",
        Amount = amount,
        Status = RecordedPaymentStatus.Settled,
        ReceivedAt = checkout.Host.Now,
        Destination = details.Address,
        Details = new ExchangePayPaymentDetails
        {
            Exchange = details.Exchange, AccountId = details.AccountId, AccountLabel = details.AccountLabel, NetworkId = details.NetworkId,
            NetworkName = details.NetworkName, DepositId = depositId, TxId = "tx-" + depositId, State = DepositState.Settled,
            RawStatus = "success", AssignedManually = true
        }
    };

    [Fact]
    public async Task After_a_partial_payment_the_claim_is_renewed_for_the_amount_still_due()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var store = await ExactStoreAsync(checkout);
        // The tightest limit there is: the claim for the rest must not count as "one more network".
        await host.SaveSettingsAsync(store.Id, s => s.MaxReservationsPerInvoice = 1);
        var account = await host.AddAccountAsync(store.Id);
        var other = await OpenedAsync(checkout, store, 60m);
        var created = await OpenedAsync(checkout, store, 100m);
        // Another invoice already waits for 60.00 on the account: the amount still due may not collide with it.
        Assert.Equal(60m, (await checkout.PickAsync(other.Id, "tron")).Details!.ExpectedAmount);
        var first = (await checkout.PickAsync(created.Id, "tron")).Details!;
        Assert.Equal(100m, first.ExpectedAmount);
        var unit = SlotAllocator.Unit(checkout.Handler().Asset.ExactDecimals);
        // 40 arrive, which no invoice asked for. The merchant gives the deposit to the invoice: it is partly paid now.
        host.Advance(TimeSpan.FromSeconds(20));
        account.Exchange.Put(host.Deposit("dep-40", 40m));
        Assert.Equal(1, await host.WatchAsync());
        var deposit = await host.DepositAsync("dep-40");
        Assert.Null(deposit.InvoiceId);
        var assigned = await host.DepositDecisions.AssignDepositAsync(store.Id, deposit.Id, created.Id);
        Assert.True(assigned.Ok, assigned.Error);
        Assert.Contains(checkout.PublishedOf<InvoiceEvent>(), e => e.Name == InvoiceEvent.ReceivedPayment && e.InvoiceId == created.Id);
        Assert.True((await checkout.InvoiceAsync(created.Id)).IsUnderPaid);
        var published = checkout.Published.Count;

        await checkout.Prompts.RenewExactAmountClaimsAsync(created.Id);

        var prompt = await checkout.PromptAsync(created.Id);
        var details = ExchangePayJson.ParsePromptDetails(prompt.Details);
        Assert.Equal(60m + unit, details.ExpectedAmount);
        Assert.Equal(60m + unit, prompt.Calculate().Due);
        Assert.Equal(1, details.AmountSlot);
        Assert.Equal(first.Address, details.Address);
        Assert.Equal(first.Address, prompt.Destination);
        Assert.NotEqual(first.ReservationId, details.ReservationId);
        var reservations = (await host.AllReservationsAsync()).Where(r => r.InvoiceId == created.Id).ToList();
        Assert.Equal(2, reservations.Count);
        Assert.False(reservations.Single(r => r.Id == first.ReservationId).Active);
        var renewed = reservations.Single(r => r.Id == details.ReservationId);
        Assert.True(renewed.Active);
        Assert.Equal(60m + unit, renewed.ExpectedAmount);
        Assert.Equal(account.Id, renewed.AccountId);
        Assert.Contains($"USDT-EXCHANGEPAY: partly paid. The payer is now asked for {60m + unit} USDT.", await checkout.InvoiceLogTextAsync(created.Id));
        Assert.Contains(checkout.Published.Skip(published), e => e is InvoiceNewPaymentDetailsEvent news && news.InvoiceId == created.Id);

        // Asked again without a new payment, nothing changes any more.
        await checkout.Prompts.RenewExactAmountClaimsAsync(created.Id);
        Assert.Equal(details.ReservationId, (await checkout.DetailsAsync(created.Id)).ReservationId);
        Assert.Equal(2, (await host.AllReservationsAsync()).Count(r => r.InvoiceId == created.Id));
        // The other invoice was never touched.
        Assert.Equal(60m, (await checkout.DetailsAsync(other.Id)).ExpectedAmount);

        // The rest arrives with the amount of the new claim and pays the invoice.
        host.Advance(TimeSpan.FromSeconds(30));
        account.Exchange.Put(host.Deposit("dep-rest", 60m + unit));
        Assert.Equal(1, await host.WatchAsync());
        var paid = await checkout.InvoiceAsync(created.Id);
        Assert.Equal(2, paid.GetPayments(false).Count);
        Assert.False(paid.IsUnderPaid);
        Assert.Equal(0m, paid.GetPaymentPrompt(Checkout.Id())!.Calculate().Due);
        Assert.Empty((await checkout.InvoiceAsync(other.Id)).GetPayments(false));
    }

    [Fact]
    public async Task When_no_account_is_free_for_the_amount_still_due_the_payer_has_to_pick_again()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var store = await ExactStoreAsync(checkout);
        var account = await host.AddAccountAsync(store.Id);
        var created = await OpenedAsync(checkout, store, 100m);
        var first = (await checkout.PickAsync(created.Id, "tron")).Details!;
        Assert.Equal(PaymentRecordOutcome.Added, await host.Get<IPaymentRecorder>().AddAsync(Payment(checkout, created.Id, first, 40m)));
        // The merchant switched the account off in the meantime.
        Assert.True((await host.Accounts.UpdateAsync(store.Id, account.Id, new AccountUpdate { Enabled = false })).Ok);

        await checkout.Prompts.RenewExactAmountClaimsAsync(created.Id);

        // Showing the old amount would ask the payer for money nothing waits for.
        var prompt = await checkout.PromptAsync(created.Id);
        var details = ExchangePayJson.ParsePromptDetails(prompt.Details);
        Assert.Null(prompt.Destination);
        Assert.False(details.HasSelection);
        Assert.Null(details.ExpectedAmount);
        Assert.Null(details.ReservationId);
        Assert.Equal(["ethereum", "tron"], details.Networks.Select(n => n.Id).Order());
        Assert.DoesNotContain(await host.AllReservationsAsync(), r => r.Active);
        Assert.Contains("USDT-EXCHANGEPAY: a payment left the invoice partly paid and no account was free for the amount still due. The payer has to pick the network again.",
            await checkout.InvoiceLogTextAsync(created.Id));
        Assert.Equal(60m, prompt.Calculate().Due);
    }

    [Fact]
    public async Task After_a_renewal_that_found_no_account_the_payer_can_pick_again_even_at_a_limit_of_one()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var store = await ExactStoreAsync(checkout);
        await host.SaveSettingsAsync(store.Id, s => s.MaxReservationsPerInvoice = 1);
        var account = await host.AddAccountAsync(store.Id);
        var created = await OpenedAsync(checkout, store, 100m);
        var first = (await checkout.PickAsync(created.Id, "tron")).Details!;
        Assert.Equal(PaymentRecordOutcome.Added, await host.Get<IPaymentRecorder>().AddAsync(Payment(checkout, created.Id, first, 40m)));
        Assert.True((await host.Accounts.UpdateAsync(store.Id, account.Id, new AccountUpdate { Enabled = false })).Ok);
        await checkout.Prompts.RenewExactAmountClaimsAsync(created.Id);
        Assert.False((await checkout.DetailsAsync(created.Id)).HasSelection);

        // The account is back. The claim the invoice had was given back, so the invoice holds nothing and the
        // payer is not told that it "can't take another asset or network any more".
        Assert.True((await host.Accounts.UpdateAsync(store.Id, account.Id, new AccountUpdate { Enabled = true })).Ok);
        var again = await checkout.PickAsync(created.Id, "tron");

        Assert.True(again.Ok, again.Message);
        Assert.NotNull((await checkout.PromptAsync(created.Id)).Destination);
        Assert.Equal(60m, Math.Floor(again.Details!.ExpectedAmount!.Value));
        Assert.Single(await host.AllReservationsAsync(), r => r.Active);
    }

    [Fact]
    public async Task A_payment_within_the_stores_tolerance_asks_the_payer_for_nothing_more()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var store = await ExactStoreAsync(checkout, blob => blob.PaymentTolerance = 5);
        await host.AddAccountAsync(store.Id);
        var created = await OpenedAsync(checkout, store, 100m);
        var first = (await checkout.PickAsync(created.Id, "tron")).Details!;
        Assert.Equal(PaymentRecordOutcome.Added, await host.Get<IPaymentRecorder>().AddAsync(Payment(checkout, created.Id, first, 96m)));

        await checkout.Prompts.RenewExactAmountClaimsAsync(created.Id);

        var details = await checkout.DetailsAsync(created.Id);
        Assert.Equal(first.ReservationId, details.ReservationId);
        Assert.Equal(100m, details.ExpectedAmount);
        Assert.Single(await host.AllReservationsAsync());
    }

    [Fact]
    public async Task With_reserved_addresses_a_partial_payment_leaves_the_claim_as_it_is()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await host.AddAccountAsync(store.Id);
        var created = await OpenedAsync(checkout, store, 100m);
        var first = (await checkout.PickAsync(created.Id, "tron")).Details!;
        host.Advance(TimeSpan.FromSeconds(20));
        account.Exchange.Put(host.Deposit("dep-1", 40m));
        Assert.Equal(1, await host.WatchAsync());

        await checkout.Prompts.RenewExactAmountClaimsAsync(created.Id);

        var prompt = await checkout.PromptAsync(created.Id);
        Assert.Equal(first.ReservationId, ExchangePayJson.ParsePromptDetails(prompt.Details).ReservationId);
        Assert.Equal(first.Address, prompt.Destination);
        Assert.Equal(60m, prompt.Calculate().Due);
        Assert.True(Assert.Single(await host.AllReservationsAsync()).Active);
    }

    // ---- What is stored -----------------------------------------------------------------------------

    [Fact]
    public async Task The_payment_of_a_deposit_reads_back_from_the_invoice_as_it_was_written()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var store = await ExactStoreAsync(checkout);
        var account = await host.AddAccountAsync(store.Id, label: "Till 1");
        var earlier = await OpenedAsync(checkout, store, 25m);
        var created = await OpenedAsync(checkout, store, 25m);
        // An earlier invoice already waits for the plain amount on the account.
        Assert.True((await checkout.PickAsync(earlier.Id, "tron")).Ok);
        var picked = (await checkout.PickAsync(created.Id, "tron")).Details!;
        var unit = SlotAllocator.Unit(checkout.Handler().Asset.ExactDecimals);
        Assert.Equal(25m + unit, picked.ExpectedAmount);
        host.Advance(TimeSpan.FromSeconds(20));
        account.Exchange.Put(host.Deposit("dep-77", 25m + unit, state: DepositState.Processing, txId: "0xabc") with { From = "TSender" });

        Assert.Equal(1, await host.WatchAsync());

        var invoice = await checkout.InvoiceAsync(created.Id);
        var payment = Assert.Single(invoice.GetPayments(false));
        Assert.Equal(BTCPayServer.Data.PaymentStatus.Processing, payment.Status);
        Assert.Equal(Checkout.Id(), payment.PaymentMethodId);
        Assert.Equal("USDT", payment.Currency);
        // The extra units that told the payment apart are not payment for the invoice.
        Assert.Equal(25m + unit, payment.Value);
        Assert.Equal(unit, payment.PaymentMethodFee);
        Assert.Equal(picked.Address, payment.Destination);
        var details = checkout.Handler().ParsePaymentDetails(payment.Details);
        Assert.Equal(("binance", account.Id, "Till 1", "tron", "Tron (TRC20)", "dep-77", "0xabc", "TSender"),
            (details.Exchange, details.AccountId, details.AccountLabel, details.NetworkId, details.NetworkName, details.DepositId, details.TxId, details.Sender));
        Assert.Equal((DepositState.Processing, "processing", false, false, false),
            (details.State, details.RawStatus, details.IsInternal, details.Late, details.AssignedManually));
        // The state is stored as its name, so a later version that orders the states differently reads it right.
        Assert.Equal("Processing", payment.Details["state"]!.Value<string>());

        // The exchange finishes the deposit: the same payment, updated.
        account.Exchange.Put(host.Deposit("dep-77", 25m + unit, txId: "0xabc") with { From = "TSender" });
        host.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(1, await host.WatchAsync());
        var settled = Assert.Single((await checkout.InvoiceAsync(created.Id)).GetPayments(false));
        Assert.Equal(BTCPayServer.Data.PaymentStatus.Settled, settled.Status);
        Assert.Equal(DepositState.Settled, checkout.Handler().ParsePaymentDetails(settled.Details).State);
        Assert.False((await checkout.InvoiceAsync(created.Id)).IsUnderPaid);
    }

    [Fact]
    public void Prompt_details_and_payment_details_survive_the_way_through_the_invoice()
    {
        var prompt = new ExchangePayPromptDetails
        {
            Asset = "USDT",
            Networks =
            [
                new PromptNetwork { Id = "tron", Name = "Tron (TRC20)", MinDeposit = 0.000001m, MemoRequired = false },
                new PromptNetwork { Id = "ton", Name = "TON", MemoRequired = true }
            ],
            ReservationId = "res-1", NetworkId = "ton", NetworkName = "TON", Address = "UQaddress", Memo = "0047",
            Mode = MatchMode.ExactAmount, AmountSlot = 7, ExpectedAmount = 1234567.89012345m, MinDeposit = 0.5m,
            Exchange = "okx", AccountId = "acc-1", AccountLabel = "Größe \"1\" <b>"
        };
        var payment = new ExchangePayPaymentDetails
        {
            Exchange = "okx", AccountId = "acc-1", AccountLabel = "Größe \"1\" <b>", NetworkId = "ton", NetworkName = "TON",
            DepositId = "dep/1?x=1", TxId = "", Sender = "UQsender", IsInternal = true, State = DepositState.Held, RawStatus = "8",
            Late = true, AssignedManually = true
        };

        // Through the text BTCPay Server stores, not only through the token.
        var promptBack = ExchangePayJson.ParsePromptDetails(JToken.Parse(ExchangePayJson.ToToken(prompt).ToString(Formatting.None)));
        var paymentBack = ExchangePayJson.ParsePaymentDetails(JToken.Parse(ExchangePayJson.ToToken(payment).ToString(Formatting.None)));

        Assert.Equal(JsonConvert.SerializeObject(prompt), JsonConvert.SerializeObject(promptBack));
        Assert.Equal(JsonConvert.SerializeObject(payment), JsonConvert.SerializeObject(paymentBack));
        Assert.Equal(1234567.89012345m, promptBack.ExpectedAmount);
        Assert.Equal("0047", promptBack.Memo);
        Assert.Equal(DepositState.Held, paymentBack.State);
        // Modes and states are stored by name.
        Assert.Equal("ExactAmount", ExchangePayJson.ToToken(prompt)["mode"]!.Value<string>());
        Assert.Equal("Held", ExchangePayJson.ToToken(payment)["state"]!.Value<string>());
    }

    [Fact]
    public void Details_from_an_invoice_that_has_none_or_other_ones_are_read_without_harm()
    {
        foreach (var nothing in new JToken?[] { null, JValue.CreateNull(), JValue.CreateUndefined(), new JObject() })
        {
            var prompt = ExchangePayJson.ParsePromptDetails(nothing);
            Assert.False(prompt.HasSelection);
            Assert.Empty(prompt.Networks);
            Assert.Null(ExchangePayJson.ParsePaymentDetails(nothing).DepositId);
        }
        // Written by a later version, or with a field emptied.
        var newer = ExchangePayJson.ParsePromptDetails(JToken.Parse(
            "{\"asset\":\"USDT\",\"networks\":null,\"address\":\"a\",\"networkId\":\"tron\",\"somethingNew\":{\"x\":1}}"));
        Assert.True(newer.HasSelection);
        Assert.Empty(newer.Networks);
        Assert.Equal("d", ExchangePayJson.ParsePaymentDetails(JToken.Parse("{\"depositId\":\"d\",\"somethingNew\":[1]}")).DepositId);
        // What is no object at all is not taken for details.
        foreach (var wrong in new[] { "[]", "\"text\"", "5", "true" })
        {
            Assert.Throws<FormatException>(() => ExchangePayJson.ParsePromptDetails(JToken.Parse(wrong)));
            Assert.Throws<FormatException>(() => ExchangePayJson.ParsePaymentDetails(JToken.Parse(wrong)));
        }
    }

    [Fact]
    public async Task No_key_secret_or_token_reaches_the_invoice_its_payments_or_the_checkout()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await host.AddAccountAsync(store.Id, "whitebit", label: "Shop account");
        Assert.True((await host.Accounts.UpdateAsync(store.Id, account.Id, new AccountUpdate { WebhookSecret = "webhook-secret-9d1f" })).Ok);
        var row = await host.AccountRowAsync(account.Id);
        Assert.True(host.Secrets.TryUnprotectCredentials(row.Credentials, out var credentials));
        var token = await host.Accounts.GetWebhookTokenAsync(store.Id, account.Id);
        var created = await OpenedAsync(checkout, store);
        var picked = await checkout.PickAsync(created.Id, "tron");
        host.Advance(TimeSpan.FromSeconds(20));
        account.Exchange.Put(host.Deposit("dep-1", 100m));
        Assert.Equal(1, await host.WatchAsync());
        Assert.Single((await checkout.InvoiceAsync(created.Id)).GetPayments(false));

        var stored = string.Join("\n",
            await database.ScalarAsync<string>($"SELECT \"Blob2\"::text FROM \"Invoices\" WHERE \"Id\" = '{created.Id}'"),
            await database.ScalarAsync<string>($"SELECT string_agg(\"Blob2\"::text, ' ') FROM \"Payments\" WHERE \"InvoiceDataId\" = '{created.Id}'"),
            await database.ScalarAsync<string>($"SELECT string_agg(\"Value\", ' ') FROM \"InvoiceSearches\" WHERE \"InvoiceDataId\" = '{created.Id}'"),
            await checkout.InvoiceLogTextAsync(created.Id),
            JsonConvert.SerializeObject(picked),
            JsonConvert.SerializeObject(checkout.PublishedOf<InvoiceNewPaymentDetailsEvent>().Select(e => e.Details)),
            host.Logs.Everything);

        Assert.Contains(picked.Details!.Address!, stored);
        foreach (var secret in new[]
                 {
                     account.ApiKey, credentials.ApiSecret, credentials.Passphrase!, token!, "webhook-secret-9d1f",
                     row.Credentials, row.WebhookToken!, row.WebhookSecret!
                 })
            Assert.DoesNotContain(secret, stored);
    }

    [Fact]
    public async Task What_the_payers_page_gets_says_nothing_about_the_merchants_accounts()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await checkout.Host.AddAccountAsync(store.Id, label: "Private label 5c1e", configure: e =>
        {
            e.Offer("USDT", "ton", "TON", minDeposit: 3m, memoRequired: true).Offer("USDT", "tron", "TRX");
            e.AddressFor = (asset, chain) => new DepositAddress { Asset = asset, Chain = chain, NetworkId = chain.ToLowerInvariant(), Address = "address-" + chain, Memo = "memo-1" };
        });
        var created = await OpenedAsync(checkout, store);
        Assert.True((await checkout.PickAsync(created.Id, "ton")).Ok);
        var details = await checkout.DetailsAsync(created.Id);
        var handler = checkout.Handler();

        // What BTCPay Server hands to anyone who is not the store's owner.
        var stripped = handler.ParsePaymentPromptDetails((await checkout.PromptAsync(created.Id)).Details);
        handler.StripDetailsForNonOwner(stripped);
        Assert.Null(stripped.Exchange);
        Assert.Null(stripped.AccountId);
        Assert.Null(stripped.AccountLabel);
        Assert.Null(stripped.ReservationId);
        Assert.Equal(("ton", "address-TON", "memo-1", 3m), (stripped.NetworkId, stripped.Address, stripped.Memo, stripped.MinDeposit));
        handler.StripDetailsForNonOwner(new object());

        // The data of the checkout page.
        var data = new ExchangePayCheckoutModelExtension(handler.Asset).BuildData(created.Id, details);
        var text = data.ToString(Formatting.None);
        foreach (var hidden in new[] { account.Id, "Private label 5c1e", "binance", details.ReservationId!, account.ApiKey, store.Id })
            Assert.DoesNotContain(hidden, text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal($"i/{created.Id}/exchangepay/USDT-EXCHANGEPAY/network", data["selectPath"]!.Value<string>());
        var selected = Assert.IsType<JObject>(data["selected"]);
        Assert.Equal(("ton", "TON", "address-TON", "memo-1", true, "3", false),
            (selected["networkId"]!.Value<string>(), selected["networkName"]!.Value<string>(), selected["address"]!.Value<string>(),
                selected["memo"]!.Value<string>(), selected["memoRequired"]!.Value<bool>(), selected["minDeposit"]!.Value<string>(),
                selected["exactAmount"]!.Value<bool>()));
        Assert.Equal(["ton", "tron"], data["networks"]!.Select(n => n["id"]!.Value<string>()).Order());
        // Before a network is picked there is no selection at all.
        Assert.Null(new ExchangePayCheckoutModelExtension(handler.Asset).BuildData(created.Id, new ExchangePayPromptDetails { Networks = details.Networks })["selected"]);
    }

    // ---- The endpoint and the configuration ---------------------------------------------------------

    private static string Json(IActionResult result) => CheckoutEndpoint.Json(result);

    private static ExchangePayCheckoutController Endpoint(Checkout checkout, IRateLimitService limits, IStringLocalizer? localizer = null,
        CheckoutRateLimit? callers = null, string caller = "203.0.113.7") => CheckoutEndpoint.For(checkout, limits, localizer, callers, caller);

    [Fact]
    public async Task The_endpoint_answers_the_page_with_the_address_and_nothing_about_the_account()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await checkout.Host.AddAccountAsync(store.Id, label: "Private label 5c1e");
        var created = await OpenedAsync(checkout, store);
        var limits = new CheckoutLimits(true);
        var controller = Endpoint(checkout, limits);
        var method = ExchangePayAssets.IdOf("USDT");

        var picked = await controller.SelectNetwork(created.Id, method, new ExchangePayCheckoutController.NetworkRequest { Network = "tron" }, CancellationToken.None);
        var again = await controller.SelectNetwork(created.Id, method, new ExchangePayCheckoutController.NetworkRequest { Network = "tron" }, CancellationToken.None);

        var details = await checkout.DetailsAsync(created.Id);
        Assert.Equal(200, Assert.IsType<OkObjectResult>(picked).StatusCode);
        Assert.Equal(JsonConvert.SerializeObject(new { networkId = "tron", networkName = "Tron (TRC20)", address = details.Address, memo = (string?)null }), Json(picked));
        Assert.Equal(Json(picked), Json(again));
        Assert.DoesNotContain(account.Id, Json(picked));
        Assert.DoesNotContain("Private label", Json(picked));
        // One rate limit per invoice, asked only for the pick that had to reserve.
        Assert.Equal([(ZoneLimits.PublicInvoices, $"{ExchangePayConstants.NetworkThrottleScope}:{created.Id}")], limits.Asked);

        // What can go wrong, as the page is told.
        Assert.IsType<NotFoundResult>(await controller.SelectNetwork("no-such-invoice", method, new() { Network = "tron" }, CancellationToken.None));
        var noBody = await controller.SelectNetwork(created.Id, method, null, CancellationToken.None);
        Assert.Equal(400, Assert.IsType<BadRequestObjectResult>(noBody).StatusCode);
        Assert.Equal("{\"error\":\"Unknown network.\"}", Json(noBody));
        var unavailable = await controller.SelectNetwork(created.Id, method, new() { Network = "solana" }, CancellationToken.None);
        Assert.Equal(409, Assert.IsType<ObjectResult>(unavailable).StatusCode);
        Assert.Equal("{\"error\":\"This network is not available for USDT right now. Please pick another network.\"}", Json(unavailable));
        var throttled = await Endpoint(checkout, new CheckoutLimits(false))
            .SelectNetwork(created.Id, method, new() { Network = "ethereum" }, CancellationToken.None);
        Assert.Equal(StatusCodes.Status429TooManyRequests, Assert.IsType<ObjectResult>(throttled).StatusCode);
        Assert.Equal("{\"error\":\"Too many requests. Please wait a moment and try again.\"}", Json(throttled));
        Assert.Equal("tron", (await checkout.DetailsAsync(created.Id)).NetworkId);
    }

    [Fact]
    public async Task A_caller_over_its_limit_is_turned_away_before_an_invoice_is_looked_up_and_the_other_callers_are_served()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await checkout.Host.AddAccountAsync(store.Id);
        var created = await OpenedAsync(checkout, store);
        var method = ExchangePayAssets.IdOf("USDT");
        var time = new StillClock();
        var callers = new CheckoutRateLimit(time);
        var limits = new CheckoutLimits(true);
        Task<IActionResult> Call(string invoiceId, string network, string caller = "198.51.100.23") =>
            Endpoint(checkout, limits, callers: callers, caller: caller)
                .SelectNetwork(invoiceId, method, new() { Network = network }, CancellationToken.None);
        Assert.Equal(200, Assert.IsType<OkObjectResult>(await Call(created.Id, "tron")).StatusCode);

        // Somebody tries invoice ids, as many as one caller may at once. Each try is answered for what it is.
        for (var i = 1; i < CheckoutRateLimit.Burst; i++)
            Assert.IsType<NotFoundResult>(await Call($"invented-{i}", "tron"));
        limits.Asked.Clear();

        // From then on its calls are answered without a look at any invoice: an invoice that is there and
        // one that is not get the same answer, and the pick that was made before is not even told again.
        var known = await Call(created.Id, "tron");
        var invented = await Call("invented-again", "tron");
        var another = await Call(created.Id, "ethereum");
        foreach (var answer in new[] { known, invented, another })
        {
            Assert.Equal(StatusCodes.Status429TooManyRequests, Assert.IsType<ObjectResult>(answer).StatusCode);
            Assert.Equal("{\"error\":\"Too many requests. Please wait a moment and try again.\"}", Json(answer));
        }
        Assert.Empty(limits.Asked);
        Assert.Equal("tron", (await checkout.DetailsAsync(created.Id)).NetworkId);

        // The payer of that invoice calls from another address and is served, also for another network.
        Assert.Equal(200, Assert.IsType<OkObjectResult>(await Call(created.Id, "tron", "192.0.2.44")).StatusCode);
        Assert.Equal(200, Assert.IsType<OkObjectResult>(await Call(created.Id, "ethereum", "192.0.2.44")).StatusCode);
        Assert.Equal("ethereum", (await checkout.DetailsAsync(created.Id)).NetworkId);
        // The count goes down by five calls a second: a fifth of a second later one call of the first caller is served.
        time.Pass(199);
        Assert.Equal(StatusCodes.Status429TooManyRequests, Assert.IsType<ObjectResult>(await Call(created.Id, "ethereum")).StatusCode);
        time.Pass(1);
        Assert.Equal(200, Assert.IsType<OkObjectResult>(await Call(created.Id, "ethereum")).StatusCode);
        Assert.Equal(StatusCodes.Status429TooManyRequests, Assert.IsType<ObjectResult>(await Call(created.Id, "ethereum")).StatusCode);
    }

    [Fact]
    public async Task The_checkout_has_a_table_of_callers_of_its_own_beside_the_one_of_the_webhooks()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var forCheckout = checkout.Host.Get<CheckoutRateLimit>();
        var forWebhooks = checkout.Host.Get<WebhookRateLimit>();
        Assert.Same(forCheckout, checkout.Host.Get<CheckoutRateLimit>());
        Assert.NotSame((object)forCheckout, forWebhooks);
        Assert.Equal((100, 5, 256), (CheckoutRateLimit.Burst, CheckoutRateLimit.PerSecond, CheckoutRateLimit.MaxCallers));

        // Who used up its calls of the webhook address is still served at the checkout, and the other way round.
        var caller = IPAddress.Parse("198.51.100.99");
        Assert.Equal(100, Enumerable.Range(0, 300).Count(_ => forWebhooks.Admits(caller)));
        Assert.False(forWebhooks.Admits(caller));
        Assert.True(forCheckout.Admits(caller));
        Assert.Equal((1, 1), (forCheckout.Callers, forWebhooks.Callers));

        // The endpoint is made out of the services the plugin registers.
        var http = new DefaultHttpContext { RequestServices = checkout.Host.Services };
        http.Connection.RemoteIpAddress = caller;
        var endpoint = ActivatorUtilities.CreateInstance<ExchangePayCheckoutController>(checkout.Host.Services,
            (IRateLimitService)new CheckoutLimits(true), (IStringLocalizer)new PlainLocalizer());
        endpoint.ControllerContext = new ControllerContext { HttpContext = http };
        Assert.IsType<NotFoundResult>(await endpoint.SelectNetwork("no-such-invoice", ExchangePayAssets.IdOf("USDT"), new() { Network = "tron" }, CancellationToken.None));
        Assert.Equal(1, forCheckout.Callers);
    }

    [Fact]
    public async Task What_the_endpoint_tells_the_payer_is_said_in_the_server_s_language()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await checkout.Host.AddAccountAsync(store.Id);
        var created = await OpenedAsync(checkout, store);
        var method = ExchangePayAssets.IdOf("USDT");
        // The page prints the answer as it comes. A translation is looked up by the sentence with its
        // places still open, the way BTCPay Server's translations keep every text with a changing part.
        var translations = new TranslatedLocalizer(new()
        {
            ["This network is not available for {0} right now. Please pick another network."] = "{0} için bu ağ şu anda kullanılamıyor. Lütfen başka bir ağ seçin.",
            ["Unknown network."] = "Bilinmeyen ağ.",
            ["Too many requests. Please wait a moment and try again."] = "Çok fazla istek. Lütfen biraz bekleyip yeniden deneyin."
        });
        var controller = Endpoint(checkout, new CheckoutLimits(true), translations);

        var unavailable = await controller.SelectNetwork(created.Id, method, new() { Network = "solana" }, CancellationToken.None);
        var unknown = await controller.SelectNetwork(created.Id, method, null, CancellationToken.None);
        var throttled = await Endpoint(checkout, new CheckoutLimits(false), translations)
            .SelectNetwork(created.Id, method, new() { Network = "tron" }, CancellationToken.None);
        // A caller over its own limit is told the same, before anything is looked up.
        var callers = new CheckoutRateLimit(new StillClock());
        for (var i = 0; i < CheckoutRateLimit.Burst; i++)
            await Endpoint(checkout, new CheckoutLimits(true), translations, callers).SelectNetwork("no-such-invoice", method, new() { Network = "tron" }, CancellationToken.None);
        var over = await Endpoint(checkout, new CheckoutLimits(true), translations, callers)
            .SelectNetwork(created.Id, method, new() { Network = "tron" }, CancellationToken.None);

        Assert.Equal("{\"error\":\"USDT için bu ağ şu anda kullanılamıyor. Lütfen başka bir ağ seçin.\"}", Json(unavailable));
        Assert.Equal("{\"error\":\"Bilinmeyen ağ.\"}", Json(unknown));
        Assert.Equal("{\"error\":\"Çok fazla istek. Lütfen biraz bekleyip yeniden deneyin.\"}", Json(throttled));
        Assert.Equal(Json(throttled), Json(over));
        // A sentence the server has no other words for is said in English, with what changes filled in.
        var english = Endpoint(checkout, new CheckoutLimits(true), new TranslatedLocalizer([]));
        Assert.Equal("{\"error\":\"This network is not available for USDT right now. Please pick another network.\"}",
            Json(await english.SelectNetwork(created.Id, method, new() { Network = "solana" }, CancellationToken.None)));
    }

    [Fact]
    public async Task The_configuration_of_an_asset_is_stored_in_one_form_and_a_wrong_one_is_refused()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var handler = checkout.Handler();
        PaymentMethodConfigValidationContext Validate(string json)
        {
            var context = new PaymentMethodConfigValidationContext(null!, new ModelStateDictionary(), JToken.Parse(json), new ClaimsPrincipal(), null,
                new StoreData { Id = "s" });
            handler.ValidatePaymentMethodConfig(context).GetAwaiter().GetResult();
            return context;
        }

        var tidy = Validate("{\"Networks\":[\"TRC20\",\"tron\",\" erc20 \",\"ethereum\"],\"unknown\":true}");
        Assert.True(tidy.ModelState.IsValid);
        Assert.Equal("{\"networks\":[\"tron\",\"ethereum\"]}", tidy.Config.ToString(Formatting.None));
        Assert.Equal("{}", Validate("{}").Config.ToString(Formatting.None));
        Assert.Equal("{}", Validate("{\"networks\":null}").Config.ToString(Formatting.None));
        Assert.Equal("{\"networks\":[]}", Validate("{\"networks\":[]}").Config.ToString(Formatting.None));

        foreach (var wrong in new[] { "[]", "5", "{\"networks\":\"tron\"}", "{\"networks\":[5]}", "{\"networks\":[\"no such network!\"]}" })
        {
            var refused = Validate(wrong);
            Assert.False(refused.ModelState.IsValid);
            Assert.NotEmpty(refused.ModelState[nameof(PaymentMethodConfigValidationContext.Config)]!.Errors.Single().ErrorMessage);
        }
        // What the handler tells BTCPay Server about itself.
        Assert.Equal("USDT-EXCHANGEPAY", handler.PaymentMethodId.ToString());
        Assert.Same(ExchangePayJson.Serializer, handler.Serializer);
        Assert.Equal(["tron"], handler.ParsePaymentMethodConfig(JToken.Parse("{\"networks\":[\"tron\"]}")).Networks);
    }
}
