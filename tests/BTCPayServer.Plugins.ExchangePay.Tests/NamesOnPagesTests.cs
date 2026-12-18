using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Payments;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Matching;
using ExchangePay.Core.Reservations;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using StoreData = BTCPayServer.Data.StoreData;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The names a store shows (<see cref="StoreNames"/>) on the pages other than the Names page itself: the
/// assets pages, an account's form, the deposits pages, the overview, and what a payer is shown. Each page
/// has tests of its own for everything else; these ask only what it calls an asset and a network, and
/// where it sends a reader who wants to look at a transaction.
/// </summary>
public sealed class NamesOnPagesTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-names-on-pages";
    private const string TxId = "9f3c2b7a1d4e5f60718293a4b5c6d7e8f9a0b1c2d3e4f5061728394a5b6c7d8e";
    private const string LinkText = "Open in the block explorer";
    private const string Link = "a.exchangepay-tx-link";

    // What the plugin's own list calls the two networks of these tests.
    private static readonly string Tron = NetworkCatalog.DisplayName("tron");
    private static readonly string Ethereum = NetworkCatalog.DisplayName("ethereum");

    private static string NewStoreId() => "store-" + Guid.NewGuid().ToString("N")[..16];

    /// <summary>
    /// An account whose exchange has names of its own for USDT and for Tron, and says nothing about
    /// Ethereum but its code.
    /// </summary>
    private static Task<TestAccount> AddNamingAccountAsync(TestHost host, string store = Store, string exchange = "binance",
        Action<FakeExchange>? more = null) =>
        host.AddAccountAsync(store, exchange, configure: e =>
        {
            e.Offer("USDT", "tron", "TRX", chainName: "TRON Network", assetName: "TetherUS", withdrawFee: 1m, withdrawMin: 5m);
            e.Offer("USDT", "ethereum", "ETH", assetName: "TetherUS", withdrawFee: 3m, withdrawMin: 10m);
            more?.Invoke(e);
        });

    /// <summary>The store's owner changes the names, as the Names page does.</summary>
    private static async Task NameAsync(TestHost host, Action<NameSettings> change, string store = Store) =>
        Assert.Empty(await host.Settings.ChangeNamesAsync(store, change));

    // ---- The assets pages ----------------------------------------------------------------------------

    private static UIExchangePayAssetsController AssetsPage(TestHost host, StoreData? store = null)
    {
        store = host.Stores.Put(store ?? new StoreData { Id = Store, StoreName = "Test store" });
        return Pages.Arm(new UIExchangePayAssetsController(host.Assets, host.Accounts, host.Stores, host.Names, new PlainLocalizer()), store.Id, store);
    }

    private static async Task<(AssetsViewModel Model, RenderedView Page)> AssetListAsync(TestHost host, StoreData? store = null)
    {
        var controller = AssetsPage(host, store);
        var result = await controller.Assets();
        return (Pages.Model<AssetsViewModel>(result),
            await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAssetsController.Assets), result));
    }

    private static async Task<(AssetViewModel Model, RenderedView Page)> AssetAsync(TestHost host, string asset, StoreData? store = null)
    {
        var controller = AssetsPage(host, store);
        var result = await controller.EditAsset(asset);
        return (Pages.Model<AssetViewModel>(result),
            await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAssetsController.EditAsset), result));
    }

    [Fact]
    public async Task The_assets_pages_call_an_asset_and_its_networks_what_the_store_calls_them()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddNamingAccountAsync(host);

        // What the account's exchange calls them, and the plugin's name where the exchange has none.
        var (list, listPage) = await AssetListAsync(host);
        var row = list.Assets.Single(a => a.Code == "USDT");
        Assert.Equal("TetherUS", row.Name);
        Assert.Equal(new[] { Ethereum, "TRON Network" }.Order(), row.Networks.Order());
        Assert.Contains("TetherUS", listPage.Text);
        Assert.DoesNotContain("Tether USD", listPage.Text);
        var (asset, assetPage) = await AssetAsync(host, "USDT");
        Assert.Equal("TetherUS", asset.Name);
        Assert.Equal([("ethereum", Ethereum), ("tron", "TRON Network")], asset.Networks.Select(n => (n.Id, n.Name)).Order());
        Assert.Contains("USDT (TetherUS)", assetPage.Text);
        Assert.Equal("TRON Network", assetPage.TextOf("label[for='Network_tron']"));
        Assert.Equal(Ethereum, assetPage.TextOf("label[for='Network_ethereum']"));

        // The owner's names come first, on the next request.
        await NameAsync(host, n =>
        {
            n.Assets["USDT"] = "Dollar Tether";
            n.Networks["tron"] = new NetworkNameSettings { Name = "My Tron" };
            n.Networks["ethereum"] = new NetworkNameSettings { Name = "My Ethereum" };
        });
        (list, listPage) = await AssetListAsync(host);
        row = list.Assets.Single(a => a.Code == "USDT");
        Assert.Equal("Dollar Tether", row.Name);
        Assert.Equal(["My Ethereum", "My Tron"], row.Networks.Order());
        Assert.Contains("Dollar Tether", listPage.Text);
        Assert.DoesNotContain("TetherUS", listPage.Text);
        (asset, assetPage) = await AssetAsync(host, "USDT");
        Assert.Equal("Dollar Tether", asset.Name);
        Assert.Equal("My Tron", assetPage.TextOf("label[for='Network_tron']"));
        Assert.Equal("My Ethereum", assetPage.TextOf("label[for='Network_ethereum']"));

        // Without them, and with the plugin's list put before the exchanges, the pages say the plugin's names.
        await NameAsync(host, n =>
        {
            n.Assets.Clear();
            n.Networks.Clear();
            n.PreferBuiltIn = true;
        });
        (list, _) = await AssetListAsync(host);
        row = list.Assets.Single(a => a.Code == "USDT");
        Assert.Equal("Tether USD", row.Name);
        Assert.Equal(new[] { Ethereum, Tron }.Order(), row.Networks.Order());
        (asset, assetPage) = await AssetAsync(host, "USDT");
        Assert.Equal("Tether USD", asset.Name);
        Assert.Equal(Tron, assetPage.TextOf("label[for='Network_tron']"));
    }

    [Fact]
    public async Task An_asset_the_store_can_ask_an_exchange_about_is_offered_under_the_store_s_name()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddNamingAccountAsync(host);
        // An exchange that is asked about one asset at a time: the page offers the assets not asked about yet.
        await host.AddAccountAsync(Store, "kraken", configure: e => e.Offer("BTC", "bitcoin"));

        var (list, _) = await AssetListAsync(host);
        Assert.Contains(list.OtherAssets, a => a is { Code: "ADA", Name: "Cardano" });

        await NameAsync(host, n => n.Assets["ADA"] = "My Cardano");

        var (named, page) = await AssetListAsync(host);
        Assert.Contains(named.OtherAssets, a => a is { Code: "ADA", Name: "My Cardano" });
        Assert.DoesNotContain(named.OtherAssets, a => a.Name == "Cardano");
        Assert.Contains("ADA (My Cardano)", page.Text);
    }

    [Fact]
    public async Task A_network_the_store_chose_that_no_account_offers_now_keeps_the_store_s_name_and_memo_setting()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddNamingAccountAsync(host);
        var store = new StoreData { Id = Store, StoreName = "Test store" };
        store.SetPaymentMethodConfig(ExchangePayAssets.GetPaymentMethodId("USDT"),
            new ExchangePayAssetConfig { Networks = ["tron", "ton"] }.ToJson());

        // The plugin's list knows the network: its name, and that a deposit on it needs a memo.
        var (asset, _) = await AssetAsync(host, "USDT", store);
        var ton = asset.Networks.Single(n => n.Id == "ton");
        Assert.Equal((NetworkCatalog.DisplayName("ton"), true), (ton.Name, ton.MemoRequired));

        await NameAsync(host, n => n.Networks["ton"] = new NetworkNameSettings { Name = "The Open Network", Memo = false });

        (asset, var page) = await AssetAsync(host, "USDT", store);
        ton = asset.Networks.Single(n => n.Id == "ton");
        Assert.Equal(("The Open Network", false), (ton.Name, ton.MemoRequired));
        Assert.Equal("The Open Network", page.TextOf("label[for='Network_ton']"));
        // A network an account offers is not touched by it.
        Assert.Equal("TRON Network", asset.Networks.Single(n => n.Id == "tron").Name);
    }

    // ---- An account's form ---------------------------------------------------------------------------

    [Fact]
    public async Task The_networks_an_account_can_forward_on_are_called_what_the_store_calls_them()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddNamingAccountAsync(host, exchange: "okx", more: e =>
        {
            e.SupportsWithdrawal = true;
            e.Permissions = new() { CanRead = true, CanTrade = false, CanWithdraw = true, IpRestricted = true };
        });
        UIExchangePayAccountsController Form() =>
            Pages.Arm(new UIExchangePayAccountsController(host.Accounts, host.Settings, host.Assets, host.Names, host.WalletsMenu, new PlainLocalizer()), Store);
        async Task<Dictionary<string, string>> NetworksAsync() =>
            Pages.Model<AccountFormViewModel>(await Form().EditAccount(account.Id)).Forwarding!.Networks.ToDictionary(n => n.Id, n => n.Name);

        var networks = await NetworksAsync();
        Assert.Equal("TRON Network", networks["tron"]);
        Assert.Equal(Ethereum, networks["ethereum"]);

        await NameAsync(host, n => n.Networks["tron"] = new NetworkNameSettings { Name = "My Tron" });
        Pages.Redirect(await Form().EditAccount(account.Id, new AccountFormInput
        {
            Label = account.View.Label, Enabled = true, ForwardingShown = true, MayWithdraw = true, ForwardNetworks = ["tron"]
        }), "EditAccount");

        networks = await NetworksAsync();
        Assert.Equal("My Tron", networks["tron"]);

        // The exchange stops listing the chosen network: it stays a choice, under the store's name for it.
        account.Exchange.ClearNetworks();
        account.Exchange.Offer("USDT", "ethereum", "ETH", withdrawFee: 3m, withdrawMin: 10m);
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));

        networks = await NetworksAsync();
        Assert.Equal("My Tron (the exchange does not list it now)", networks["tron"]);
    }

    // ---- The deposits pages --------------------------------------------------------------------------

    private static UIExchangePayDepositsController DepositsPage(TestHost host) =>
        Pages.Arm(new UIExchangePayDepositsController(host.DepositQueries, host.DepositDecisions, host.Accounts, host.Reader, host.Invoices, host.Assets, host.Time,
            host.Names, new PlainLocalizer()), Store);

    /// <summary>A deposit on the account that no invoice waits for, found by reading the account.</summary>
    private static async Task<DepositData> ArrivedAsync(TestHost host, TestAccount account, DepositRecord deposit)
    {
        account.Exchange.Put(deposit);
        await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"]));
        return await host.DepositAsync(deposit.DepositId);
    }

    private static async Task<DepositRowViewModel> ListedAsync(TestHost host, string depositId) =>
        Pages.Model<DepositsViewModel>(await DepositsPage(host).Deposits()).Deposits.Single(d => d.ExchangeDepositId == depositId);

    private static async Task<(DepositViewModel Model, RenderedView Page)> DepositAsync(TestHost host, DepositData deposit)
    {
        var controller = DepositsPage(host);
        var result = await controller.Deposit(deposit.Id);
        Assert.Equal("/Views/ExchangePay/Deposit.cshtml", Pages.ViewName(result));
        return (Pages.Model<DepositViewModel>(result),
            await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayDepositsController.Deposit), result));
    }

    [Fact]
    public async Task A_deposit_is_shown_on_the_network_as_the_store_calls_it_and_links_to_its_transaction()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddNamingAccountAsync(host);
        var deposit = await ArrivedAsync(host, account, host.Deposit("dep-chain", 25m, txId: TxId));

        Assert.Equal(("TRON Network", "https://tronscan.org/#/transaction/" + TxId),
            ((await ListedAsync(host, "dep-chain")).NetworkName, (await ListedAsync(host, "dep-chain")).TxLink));
        var (model, page) = await DepositAsync(host, deposit);
        Assert.Equal("TRON Network", model.Deposit.NetworkName);
        Assert.Contains("TRON Network", page.Text);
        // The link opens the explorer in another tab and tells that site nothing about this one.
        var link = page.Part(Link);
        Assert.Equal(("https://tronscan.org/#/transaction/" + TxId, "_blank", "noreferrer noopener", LinkText),
            (link.Attribute("href"), link.Attribute("target"), link.Attribute("rel"), link.Text));
        Assert.Equal(1, page.Count(Link));

        // The owner's name for the network, and the explorer the owner would rather open.
        await NameAsync(host, n => n.Networks["tron"] = new NetworkNameSettings { Name = "My Tron", TxUrl = "https://explorer.example/tx/{0}" });

        Assert.Equal(("My Tron", "https://explorer.example/tx/" + TxId),
            ((await ListedAsync(host, "dep-chain")).NetworkName, (await ListedAsync(host, "dep-chain")).TxLink));
        (model, page) = await DepositAsync(host, deposit);
        Assert.Equal("My Tron", model.Deposit.NetworkName);
        Assert.Equal("https://explorer.example/tx/" + TxId, page.Attribute(Link, "href"));
        Assert.DoesNotContain("tronscan", page.Html);
    }

    [Fact]
    public async Task A_deposit_whose_id_is_no_transaction_of_a_network_has_no_link()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddNamingAccountAsync(host);
        // The exchange's own words in place of a transaction id.
        var words = await ArrivedAsync(host, account, host.Deposit("dep-words", 10m, txId: "Internal transfer 123456789012"));
        // A transfer between two accounts of the exchange: on no network, whatever its id looks like.
        var inside = await ArrivedAsync(host, account, host.Deposit("dep-inside", 11m, txId: TxId) with { IsInternal = true });
        // The exchange did not say on which network it came.
        var nowhere = await ArrivedAsync(host, account, host.Deposit("dep-nowhere", 12m, networkId: null, txId: TxId));
        // A network the store has no explorer for.
        var unknown = await ArrivedAsync(host, account, host.Deposit("dep-unknown", 13m, networkId: "x-somechain", txId: TxId));

        foreach (var deposit in new[] { words, inside, nowhere, unknown })
        {
            Assert.Null((await ListedAsync(host, deposit.DepositId)).TxLink);
            var (model, page) = await DepositAsync(host, deposit);
            Assert.Null(model.Deposit.TxLink);
            Assert.False(page.Has(Link), deposit.DepositId);
            // The id itself is still there to be read.
            Assert.Contains(deposit.TxId!, page.Text);
        }

        // Once the owner gives the unknown network an explorer, its transactions have a page.
        await NameAsync(host, n => n.Networks["x-somechain"] = new NetworkNameSettings { Name = "Some Chain", TxUrl = "https://scan.example/t/{0}" });

        var (named, linked) = await DepositAsync(host, unknown);
        Assert.Equal(("Some Chain", "https://scan.example/t/" + TxId), (named.Deposit.NetworkName, named.Deposit.TxLink));
        Assert.Equal("https://scan.example/t/" + TxId, linked.Attribute(Link, "href"));
        // The exchange's own words and the transfer inside the exchange still have none.
        Assert.Null((await ListedAsync(host, "dep-words")).TxLink);
        Assert.Null((await ListedAsync(host, "dep-inside")).TxLink);
    }

    [Fact]
    public async Task The_invoices_a_deposit_could_belong_to_are_listed_with_the_store_s_name_of_their_network()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddNamingAccountAsync(host);
        await host.SaveSettingsAsync(Store, s => s.Mode = MatchMode.ExactAmount);
        host.OpenInvoice(Store, "inv-waits");
        await host.ReserveAsync(Store, "inv-waits", amount: 40m);
        // An amount no invoice asked for: the rules give it to none, a person may.
        var deposit = await ArrivedAsync(host, account, host.Deposit("dep-stray", 17m, txId: TxId));
        Assert.Null(deposit.InvoiceId);

        var (model, _) = await DepositAsync(host, deposit);
        Assert.Equal("TRON Network", Assert.Single(model.Candidates).NetworkName);

        await NameAsync(host, n => n.Networks["tron"] = new NetworkNameSettings { Name = "My Tron" });

        (model, var page) = await DepositAsync(host, deposit);
        Assert.Equal("My Tron", Assert.Single(model.Candidates).NetworkName);
        Assert.Contains("My Tron", page.Text);
        Assert.DoesNotContain("TRON Network", page.Text);
    }

    // ---- The overview --------------------------------------------------------------------------------

    [Fact]
    public async Task The_overview_names_the_network_an_account_is_held_on_as_the_store_does()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.LockScope = LockScope.Network);
        await AddNamingAccountAsync(host);
        var store = new StoreData { Id = Store, StoreName = "Test store" };
        Assert.True(StoreAssets.SetAccepted(store, "USDT", true));
        await host.ReserveAsync(Store, "inv-1");
        async Task<AssetLoad> LoadAsync()
        {
            var controller = Pages.Arm(new UIExchangePayOverviewController(host.Overview, host.Accounts, host.Settings, host.RateCheck,
                host.Assets, ExchangePayDefaultRules.Build(host.Assets.All, []), ExchangePayDefaultRules.Others.None,
                host.Logs.For<UIExchangePayOverviewController>(), host.Names, new PlainLocalizer()), Store, store);
            return Pages.Model<OverviewViewModel>(await controller.Overview()).Load!.Assets.Single(a => a.Asset == "USDT");
        }

        var load = await LoadAsync();
        Assert.Equal(["TRON Network"], load.BusyNetworks);
        Assert.Equal([new HeldClaim("inv-1", "TRON Network", null)], Assert.Single(load.Held).Own);

        await NameAsync(host, n => n.Networks["tron"] = new NetworkNameSettings { Name = "My Tron" });

        load = await LoadAsync();
        Assert.Equal(["My Tron"], load.BusyNetworks);
        Assert.Equal([new HeldClaim("inv-1", "My Tron", null)], Assert.Single(load.Held).Own);
    }

    // ---- What a payer is shown -----------------------------------------------------------------------

    private static JObject CheckoutData(Checkout checkout, string invoiceId, ExchangePayPromptDetails details) =>
        new ExchangePayCheckoutModelExtension(checkout.Handler().Asset).BuildData(invoiceId, details);

    private static async Task<Checkout.Created> OpenedAsync(Checkout checkout, StoreData store, decimal price = 100m)
    {
        var created = await checkout.CreateInvoiceAsync(store, price);
        Assert.True(await checkout.ActivateAsync(created.Id), await checkout.InvoiceLogTextAsync(created.Id));
        return created;
    }

    [Fact]
    public async Task A_payer_is_shown_the_names_the_store_had_when_the_prompt_was_made()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        await AddNamingAccountAsync(host, store.Id);
        var created = await OpenedAsync(checkout, store);

        // Two networks: the payer has not picked one yet, and is offered both under the store's names.
        var details = await checkout.DetailsAsync(created.Id);
        Assert.False(details.HasSelection);
        Assert.Equal("TetherUS", details.AssetName);
        Assert.Equal([("ethereum", Ethereum), ("tron", "TRON Network")], details.Networks.Select(n => (n.Id, n.Name)).Order());
        var data = CheckoutData(checkout, created.Id, details);
        Assert.Equal("TetherUS", data["assetName"]!.Value<string>());
        Assert.Equal(new[] { Ethereum, "TRON Network" }.Order(), data["networks"]!.Select(n => n["name"]!.Value<string>()!).Order());

        // The owner renames both. The invoice that is open keeps the names its payer was shown...
        await NameAsync(host, n =>
        {
            n.Assets["USDT"] = "Dollar Tether";
            n.Networks["tron"] = new NetworkNameSettings { Name = "My Tron" };
        }, store.Id);
        details = await checkout.DetailsAsync(created.Id);
        Assert.Equal("TetherUS", details.AssetName);
        Assert.Contains(details.Networks, n => n is { Id: "tron", Name: "TRON Network" });

        // ...until its payer picks a network: the prompt is made anew then, with what the store says now.
        var picked = await checkout.PickAsync(created.Id, "tron");
        Assert.True(picked.Ok);
        details = await checkout.DetailsAsync(created.Id);
        Assert.Equal(("Dollar Tether", "tron", "My Tron"), (details.AssetName, details.NetworkId, details.NetworkName));
        Assert.Contains(details.Networks, n => n is { Id: "tron", Name: "My Tron" });
        data = CheckoutData(checkout, created.Id, details);
        Assert.Equal("Dollar Tether", data["assetName"]!.Value<string>());
        Assert.Equal("My Tron", data["selected"]!["networkName"]!.Value<string>());

        // A new invoice starts with them.
        var next = await OpenedAsync(checkout, store);
        var fresh = await checkout.DetailsAsync(next.Id);
        Assert.Equal("Dollar Tether", fresh.AssetName);
        Assert.Contains(fresh.Networks, n => n is { Id: "tron", Name: "My Tron" });
    }

    [Fact]
    public async Task With_one_network_the_prompt_is_made_at_once_and_holds_the_store_s_names()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        await host.AddAccountAsync(store.Id, configure: e => e.Offer("USDT", "tron", "TRX", chainName: "TRON Network", assetName: "TetherUS"));
        await NameAsync(host, n => n.Assets["USDT"] = "Dollar Tether", store.Id);

        var created = await OpenedAsync(checkout, store);

        var details = await checkout.DetailsAsync(created.Id);
        Assert.True(details.HasSelection);
        // The owner's name of the asset, and the exchange's name of the network the owner did not name.
        Assert.Equal(("Dollar Tether", "tron", "TRON Network"), (details.AssetName, details.NetworkId, details.NetworkName));
        var data = CheckoutData(checkout, created.Id, details);
        Assert.Equal(("Dollar Tether", "TRON Network"),
            (data["assetName"]!.Value<string>(), data["selected"]!["networkName"]!.Value<string>()));
    }

    [Fact]
    public async Task A_prompt_made_before_names_were_kept_shows_the_asset_s_name_on_the_server_s_list()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await AddNamingAccountAsync(checkout.Host, store.Id);
        var created = await OpenedAsync(checkout, store);
        var details = await checkout.DetailsAsync(created.Id);

        foreach (var missing in new[] { null, "", "   " })
        {
            details.AssetName = missing;
            Assert.Equal("Tether USD", CheckoutData(checkout, created.Id, details)["assetName"]!.Value<string>());
        }
    }

    [Fact]
    public async Task A_claim_renewed_for_the_amount_still_due_keeps_the_names_the_payer_was_shown()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        await host.SaveSettingsAsync(store.Id, s => s.Mode = MatchMode.ExactAmount);
        var account = await AddNamingAccountAsync(host, store.Id);
        var created = await OpenedAsync(checkout, store);
        var first = (await checkout.PickAsync(created.Id, "tron")).Details!;
        Assert.Equal(("TetherUS", "TRON Network", 100m), (first.AssetName, first.NetworkName, first.ExpectedAmount));
        // 40 arrive, which no invoice asked for. The merchant gives the deposit to the invoice: it is partly paid now.
        host.Advance(TimeSpan.FromSeconds(20));
        account.Exchange.Put(host.Deposit("dep-40", 40m));
        Assert.Equal(1, await host.WatchAsync());
        var assigned = await host.DepositDecisions.AssignDepositAsync(store.Id, (await host.DepositAsync("dep-40")).Id, created.Id);
        Assert.True(assigned.Ok, assigned.Error);
        // Meanwhile the owner renames the asset and the network.
        await NameAsync(host, n =>
        {
            n.Assets["USDT"] = "Dollar Tether";
            n.Networks["tron"] = new NetworkNameSettings { Name = "My Tron" };
        }, store.Id);

        await checkout.Prompts.RenewExactAmountClaimsAsync(created.Id);

        var renewed = await checkout.DetailsAsync(created.Id);
        Assert.NotEqual(first.ReservationId, renewed.ReservationId);
        Assert.Equal(60m, renewed.ExpectedAmount);
        // The payer is in the middle of paying: nothing on the page changes its name under their eyes.
        Assert.Equal(("TetherUS", "tron", "TRON Network"), (renewed.AssetName, renewed.NetworkId, renewed.NetworkName));
        Assert.Contains(renewed.Networks, n => n is { Id: "tron", Name: "TRON Network" });
        Assert.Equal(first.Address, renewed.Address);
    }
}
