using System.Net;
using System.Security.Claims;
using BTCPayServer.Components.MainNav;
using BTCPayServer.Controllers;
using BTCPayServer.Data;
using BTCPayServer.Models.StoreViewModels;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Guide.Scenes;

/// <summary>
/// The pictures of the Overview page, of the pages "Assets" and "Names", and of the places where the plugin
/// shows up in BTCPay Server's own pages: the dashboard and the "Wallets" part of the menu. Each scene is a
/// test: it fills the example store, opens a page of the plugin the way a merchant would, checks that the
/// page shows what the guide says about the picture, and hands the page to <see cref="GuidePictures"/>.
/// </summary>
public sealed class OverviewScenes(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string DashboardBox = "/Views/Shared/ExchangePay/DashboardBox.cshtml";
    private const string WalletsNav = "/Views/Shared/ExchangePay/StoreWalletsNav.cshtml";

    /// <summary>Two invoices of the example store, with ids as BTCPay Server makes them.</summary>
    private const string FirstInvoice = "Hq4vT8nKxZ2mWpL7cRd9sY";
    private const string SecondInvoice = "7kYcN3wRbVf5JtD8sMzE2a";

    private static UIExchangePayOverviewController OverviewOf(TestHost host, StoreData store) =>
        Pages.Arm(new UIExchangePayOverviewController(host.Overview, host.Accounts, host.Settings, host.RateCheck, host.Assets,
            ExchangePayDefaultRules.Build(host.Assets.All, []), ExchangePayDefaultRules.Others.None,
            host.Logs.For<UIExchangePayOverviewController>(), host.Names, new PlainLocalizer()), store.Id, store);

    private static UIExchangePayAssetsController AssetsOf(TestHost host, StoreData store) =>
        Pages.Arm(new UIExchangePayAssetsController(host.Assets, host.Accounts, host.Stores, host.Names, new PlainLocalizer()), store.Id, store);

    private static UIExchangePayDepositsController DepositsOf(TestHost host, StoreData store) =>
        Pages.Arm(new UIExchangePayDepositsController(host.DepositQueries, host.DepositDecisions, host.Accounts, host.Reader, host.Invoices,
            host.Assets, host.Time, host.Names, new PlainLocalizer()), store.Id, store);

    /// <summary>
    /// The store as BTCPay Server keeps it, after its owner ticked the assets on the Assets page and pressed
    /// "Save". The form sends every asset the list shows and the ones that are ticked.
    /// </summary>
    private static async Task<StoreData> AcceptAsync(TestHost host, string storeId, params string[] assets)
    {
        var store = host.Stores.Put(new StoreData { Id = storeId, StoreName = "Example store" });
        var shown = Pages.Model<AssetsViewModel>(await AssetsOf(host, store).Assets()).Assets.Select(a => a.Code).ToArray();
        Assert.All(assets, asset => Assert.Contains(asset, shown));
        Pages.Redirect(await AssetsOf(host, store).Assets(shown, assets), nameof(UIExchangePayAssetsController.Assets));
        return store;
    }

    /// <summary>
    /// The example store a few minutes after its accounts were connected. Its owner accepted USDT and USDC
    /// and pressed "Refresh" on "Second till", whose key Bybit has stopped taking: the account's assets and
    /// networks could not be read, and the last problem is what Bybit answers to such a key.
    /// </summary>
    private static async Task<StoreData> SetUpAsync(GuideStore store)
    {
        var host = store.Host;
        var data = await AcceptAsync(host, GuideStore.StoreId, "USDT", "USDC");
        host.Advance(TimeSpan.FromMinutes(7));
        store.SecondTill.Exchange.NetworksError =
            new ExchangeApiException(ExchangeKind.Bybit, HttpStatusCode.Unauthorized, "10003", "API key is invalid.", false, HttpStatusCode.OK);
        Assert.NotNull(await host.Accounts.RefreshCatalogueAsync(GuideStore.StoreId, store.SecondTill.Id));
        return data;
    }

    /// <summary>
    /// A payment of 40 USDT that reached an account at OKX while no invoice waited on it. The server does not
    /// read an account then, so the owner had it read from the Deposits page ("Read the account"), and the
    /// deposit waits for a decision. The deposit is written the way OKX reports one.
    /// </summary>
    private static async Task StrayDepositAsync(TestHost host, StoreData store, TestAccount account)
    {
        account.Exchange.Put(new DepositRecord
        {
            DepositId = "2618340957",
            Asset = "USDT",
            Chain = "USDT-TRC20",
            NetworkId = "tron",
            Amount = 40m,
            State = DepositState.Settled,
            RawStatus = "2",
            TxId = "c41f7a0be92d5368a1c4f07e6b93d258e0f4a7b61c9d3e52f8a06b7c4d1e93f5",
            Address = "TQ7mZ4vKp2NxW8sLc9RdY3bHf6JtE5uGaD",
            Timestamp = host.Now.AddMinutes(-9)
        });
        Pages.Redirect(await DepositsOf(host, store).Look(account.Id, "USDT", 1), nameof(UIExchangePayDepositsController.Deposits));
    }

    /// <summary>The rates BTCPay Server would answer with for a store that counts in euros.</summary>
    private static void PriceInEuros(TestHost host)
    {
        host.Rates.Currency = "EUR";
        host.Rates.Answers["USDT"] = () => Task.FromResult(host.Rates.Priced("USDT", 0.92m));
        host.Rates.Answers["USDC"] = () => Task.FromResult(host.Rates.Priced("USDC", 0.9203m));
    }

    /// <summary>A request of somebody who is signed in, at a page of the store, as BTCPay Server's routing leaves it.</summary>
    private static DefaultHttpContext At(string storeId, string? accountId = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("pay.example");
        http.Request.RouteValues["storeId"] = storeId;
        if (accountId is not null)
            http.Request.RouteValues["accountId"] = accountId;
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Pages.UserId)], "Test"));
        return http;
    }

    // ---- The Overview page ------------------------------------------------------------------------------------

    [Fact]
    public async Task Overview()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        host.Push.Enabled = true;
        PriceInEuros(host);
        var data = await SetUpAsync(store);
        host.Advance(TimeSpan.FromMinutes(4));
        await StrayDepositAsync(host, data, store.OnlineShop);
        // A customer opened an invoice and picked USDT: it holds the first account of the store's order.
        host.Advance(TimeSpan.FromMinutes(3));
        await host.ReserveAsync(GuideStore.StoreId, FirstInvoice);
        await host.PushHub.SyncAsync();
        host.Advance(TimeSpan.FromSeconds(40));
        await host.WatchAsync();

        var controller = OverviewOf(host, data);
        var result = await controller.CheckRates();
        var model = Pages.Model<OverviewViewModel>(result);
        Assert.NotNull(model.Deposits);
        Assert.Equal(1, model.Deposits.Waiting);
        Assert.NotNull(model.Accounts);
        Assert.Equal(["Shop till", "Online shop", "Second till", "Reserve", "Main account"], model.Accounts.Select(a => a.Label));
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayOverviewController.CheckRates), result);
        await host.PushHub.StopAllAsync();
        Assert.Contains("1 deposit(s) wait for your decision", page.TextOf("#WaitingDeposits"));
        Assert.Contains("1 USDT = 0.92 EUR", page.TextOf("#RateResults"));
        Assert.Contains("Connected", page.TextOf($"#AccountStates tr[data-account-id='{store.ShopTill.Id}']"));
        Assert.Contains("Key refused", page.TextOf($"#AccountStates tr[data-account-id='{store.SecondTill.Id}']"));
        Assert.Contains("Disabled", page.TextOf($"#AccountStates tr[data-account-id='{store.Reserve.Id}']"));
        Assert.Contains("1 of 2 account(s) are held for a USDT invoice", page.TextOf("[data-load-asset='USDT'] > p"));
        Assert.Contains(FirstInvoice, page.TextOf("#Held-USDT"));

        GuidePictures.Save("overview", page, width: 1200);
    }

    [Fact]
    public async Task Overview_rates()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        PriceInEuros(host);
        var data = await SetUpAsync(store);

        var controller = OverviewOf(host, data);
        var result = await controller.CheckRates();
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayOverviewController.CheckRates), result);
        Assert.Equal(["USDT", "USDC"], page.TextsOf("#RateResults tbody tr td:nth-child(1)"));
        Assert.Equal("1 USDT = 0.92 EUR", page.TextOf("#RateResults tr[data-asset='USDT'] td:nth-child(2)"));
        Assert.Equal("Check the rates again", page.TextOf("#CheckRates"));

        // The section has no element of its own: its heading is the second of the page, and its parts follow it.
        GuidePictures.Save("overview-rates", page,
            only: "h3:nth-of-type(2) | h3:nth-of-type(2) + p | .table-responsive-md:has(#RateResults) | #CheckRatesForm");
    }

    [Fact]
    public async Task Overview_accounts_in_use()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        var data = await SetUpAsync(store);
        // Two customers picked USDT one after the other: each invoice holds one of the two accounts that take it.
        host.Advance(TimeSpan.FromMinutes(6));
        await host.ReserveAsync(GuideStore.StoreId, FirstInvoice);
        host.Advance(TimeSpan.FromMinutes(2));
        await host.ReserveAsync(GuideStore.StoreId, SecondInvoice, networkId: "ethereum");

        var controller = OverviewOf(host, data);
        var result = await controller.Overview();
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayOverviewController.Overview), result);
        var usdt = page.TextOf("[data-load-asset='USDT'] > p");
        Assert.Contains("One invoice holds an account at a time", page.TextOf("#ModeLine"));
        Assert.Contains("2 of 2 account(s) are held for a USDT invoice", usdt);
        Assert.Contains("No account is free for one more invoice", usdt);
        Assert.Equal([$"Shop till Binance 1 invoice(s) of this store {FirstInvoice}", $"Online shop OKX 1 invoice(s) of this store {SecondInvoice}"],
            page.TextsOf("#Held-USDT tbody tr"));
        // An invoice holds its account for the asset it is paid with, so the account that takes USDC is still free for one.
        Assert.Equal("None of the 1 account(s) that take USDC is held for an invoice: all are free.", page.TextOf("[data-load-asset='USDC'] > p"));

        // The section has no element of its own: its heading is the fourth of the page, and its parts follow it.
        GuidePictures.Save("overview-accounts-in-use", page,
            only: "h3:nth-of-type(4) | #ModeLine | [data-load-asset='USDT'] | [data-load-asset='USDC']");
    }

    [Fact]
    public async Task Overview_setup_problems()
    {
        // A store that cannot be paid: one of its two accounts is switched off, and the exchange refuses the
        // key of the other.
        await using var host = await TestHost.CreateAsync(database);
        const string storeId = "corner-shop";
        var till = await host.AddAccountAsync(storeId, "okx", label: "Shop till", configure: exchange => exchange
            .Offer("USDT", "tron", "USDT-TRC20", minDeposit: 1m, chainName: "USDT-TRC20", assetName: "Tether")
            .Offer("USDT", "ethereum", "USDT-ERC20", minDeposit: 5m, chainName: "USDT-ERC20", assetName: "Tether"));
        await host.AddAccountAsync(storeId, "kucoin", label: "Reserve", enabled: false, configure: exchange => exchange
            .Offer("USDT", "tron", "TRC20", minDeposit: 1m, chainName: "TRC20", assetName: "Tether"));
        var data = await AcceptAsync(host, storeId, "USDT");
        host.Advance(TimeSpan.FromMinutes(20));
        await StrayDepositAsync(host, data, till);
        till.Exchange.NetworksError =
            new ExchangeApiException(ExchangeKind.Okx, HttpStatusCode.Unauthorized, "50111", "Invalid OK-ACCESS-KEY", false, HttpStatusCode.Unauthorized);
        host.Advance(TimeSpan.FromMinutes(10));
        await host.Refresher.RunOnceAsync();

        var controller = OverviewOf(host, data);
        var result = await controller.Overview();
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayOverviewController.Overview), result);
        Assert.StartsWith("None of this store's accounts can receive right now", page.TextOf("[data-setup='NoReceivingAccount'] > span"));
        Assert.Equal("Look at the accounts", page.TextOf("[data-setup='NoReceivingAccount'] a"));
        Assert.Contains("1 deposit(s) wait for your decision", page.TextOf("#WaitingDeposits"));

        // The top of the page: everything that follows the line about the deposits is left out.
        GuidePictures.Save("overview-setup-problems", page, drop: "#WaitingDeposits ~ *");
    }

    [Fact]
    public async Task Section_menu()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        var data = await SetUpAsync(store);

        var controller = OverviewOf(host, data);
        var result = await controller.Overview();
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayOverviewController.Overview), result);
        Assert.Equal(["Overview", "Accounts", "Assets", "Names", "Deposits", "Gift cards", "Settlement", "Settings"], page.TextsOf("#SectionNav a"));

        GuidePictures.Save("section-menu", page, only: "#SectionNav", width: 840);
    }

    // ---- In BTCPay Server's own pages -------------------------------------------------------------------------

    [Fact]
    public async Task Dashboard_box()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        var data = await SetUpAsync(store);
        host.Advance(TimeSpan.FromMinutes(4));
        await StrayDepositAsync(host, data, store.OnlineShop);

        // The box is a part of BTCPay Server's dashboard: it is rendered with the dashboard's own model.
        using var renderer = new ViewRenderer(services => services.AddSingleton(host.Get<StoreDashboard>()));
        var box = await renderer.RenderOnAsync(At(GuideStore.StoreId), typeof(UIStoresController), nameof(UIStoresController.Dashboard), DashboardBox,
            new StoreDashboardViewModel { StoreId = GuideStore.StoreId, StoreName = data.StoreName, CryptoCode = "BTC" });
        Assert.Equal("5", box.TextOf("#ExchangePayDashboard-Accounts a.h3"));
        Assert.Equal("1 with a key the exchange refuses", box.TextOf("#ExchangePayDashboard-KeysRefused"));
        Assert.Equal("1", box.TextOf("#ExchangePayDashboard-Deposits a.h3"));
        Assert.Equal("0", box.TextOf("#ExchangePayDashboard-Runs a.h3"));
        Assert.Equal("0", box.TextOf("#ExchangePayDashboard-Payouts a.h3"));

        GuidePictures.Save("dashboard-box", box, width: 640, frame: "bare");
    }

    /// <summary>
    /// The plugin's lines of the menu's part "Wallets", rendered the way BTCPay Server's menu asks for them:
    /// as a partial with the menu's own model, on the store's dashboard, or on the page of an account when
    /// one is named. That page asks the menu to mark the account's line.
    /// </summary>
    private static async Task<RenderedView> WalletLinesAsync(TestHost host, StoreData store, string? openAccount = null)
    {
        using var renderer = new ViewRenderer(services => services.AddSingleton(host.WalletsMenu));
        var model = new MainNavViewModel { Store = store };
        return openAccount is null
            ? await renderer.RenderOnAsync(At(store.Id), typeof(UIStoresController), nameof(UIStoresController.Dashboard), WalletsNav, model)
            : await renderer.RenderOnAsync(At(store.Id, openAccount), typeof(UIExchangePayAccountsController),
                nameof(UIExchangePayAccountsController.EditAccount), WalletsNav, model, ExchangePayConstants.AccountNavItemId(openAccount));
    }

    /// <summary>
    /// The part "Wallets" of BTCPay Server's menu around the plugin's lines. The plugin renders its own
    /// lines only. The heading and the lines "Bitcoin" and "Lightning" above them are BTCPay Server's, and
    /// are written here the way its menu writes them (Components/MainNav/Default.cshtml) for a store that
    /// has set up neither wallet, which is all a store needs to be paid through ExchangePay: both lights
    /// are grey. The plugin's lines follow exactly as the plugin rendered them.
    /// </summary>
    private static string WalletsPart(RenderedView lines) => $"""
        <div class="accordion px-3 px-lg-4">
            <div class="accordion-item">
                <header class="accordion-header" id="Nav-Wallets-Header">
                    <div class="accordion-button">Wallets</div>
                </header>
                <div id="Nav-Wallets" class="accordion-collapse" aria-labelledby="Nav-Wallets-Header">
                    <div class="accordion-body">
                        <ul class="navbar-nav">
                            <li class="nav-item" data-testid="Wallet-BTC">
                                <a id="menu-item-Transactions-BTC" class="menu-item nav-link">
                                    <span class="me-2 btcpay-status btcpay-status--pending"></span>
                                    <span>Bitcoin</span>
                                </a>
                            </li>
                            <li class="nav-item">
                                <a data-testid="Lightning-BTC" id="menu-item-LightningSettings-BTC" class="menu-item nav-link">
                                    <span class="me-2 btcpay-status btcpay-status--pending"></span>
                                    <span>Lightning</span>
                                </a>
                            </li>
                            {lines.Html}
                        </ul>
                    </div>
                </div>
            </div>
        </div>
        """;

    /// <summary>The lines of the accounts in the menu, without the lines under them.</summary>
    private const string AccountLines = "li.nav-item:not(.nav-item-sub) > a";
    /// <summary>The lines under the accounts.</summary>
    private const string SubLines = "li.nav-item-sub > a";
    /// <summary>What a line is called, without the light and the words behind it.</summary>
    private const string Label = " > span:not(.btcpay-status):not(.visually-hidden)";

    /// <summary>BTCPay Server's own names for the lights: "enabled" is green, "disabled" red, "pending" grey.</summary>
    private static string?[] LightsOf(RenderedView lines, string rows) =>
        lines.Parts(rows).Select(row => row.Attribute("data-light")).ToArray();

    [Fact]
    public async Task Wallets_menu()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        var data = await SetUpAsync(store);

        var lines = await WalletLinesAsync(host, data);
        Assert.Equal(["Shop till", "Online shop", "Second till", "Reserve", "Main account"], lines.TextsOf(AccountLines + Label));
        // Three green, the refused key red, the account that is switched off grey.
        Assert.Equal(["enabled", "enabled", "disabled", "pending", "enabled"], LightsOf(lines, AccountLines));
        // Under "Online shop", whose light is green: OKX takes no USDC deposits on Solana now.
        Assert.Equal(["USDC · Solana"], lines.TextsOf(SubLines + Label));
        Assert.Equal(["disabled"], LightsOf(lines, SubLines));
        Assert.Equal("The exchange takes no USDC deposits on Solana now.", lines.Attribute(SubLines, "title"));

        GuidePictures.Save("wallets-menu", WalletsPart(lines), width: 280, frame: "menu");
    }

    [Fact]
    public async Task Wallets_menu_open()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        var data = await SetUpAsync(store);

        // The page of "Online shop" is open.
        var lines = await WalletLinesAsync(host, data, store.OnlineShop.Id);
        Assert.Contains("active", lines.Attribute($"#menu-item-{ExchangePayConstants.AccountNavItemId(store.OnlineShop.Id)}", "class"));
        Assert.Equal(["Shop till", "Online shop", "Second till", "Reserve", "Main account"], lines.TextsOf(AccountLines + Label));
        // Every network the store uses at OKX, and the way to the whole list. Only the open account has lines.
        Assert.Equal(["USDC · Solana", "USDT · Ethereum (ERC20)", "USDT · Tron (TRC20)", "Assets and networks"], lines.TextsOf(SubLines + Label));
        Assert.Equal(["disabled", "enabled", "enabled", null], LightsOf(lines, SubLines));

        GuidePictures.Save("wallets-menu-open", WalletsPart(lines), width: 280, frame: "menu");
    }

    // ---- Assets and names -------------------------------------------------------------------------------------

    [Fact]
    public async Task Assets_list()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        var data = await SetUpAsync(store);

        var controller = AssetsOf(host, data);
        var result = await controller.Assets();
        var model = Pages.Model<AssetsViewModel>(result);
        Assert.Equal(["USDT", "USDC"], model.Assets.Where(a => a.Accepted).Select(a => a.Code));
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAssetsController.Assets), result);
        Assert.Equal(["Accept", "Asset", "Networks payers can choose", "Actions"], page.TextsOf("#AssetsForm thead th"));
        Assert.Equal(["USDT", "USDC", "BTC"], page.TextsOf("#AssetRows tr strong"));
        Assert.True(page.Has("#Accept_USDT[checked]") && page.Has("#Accept_USDC[checked]") && !page.Has("#Accept_BTC[checked]"));
        Assert.Equal("Save", page.TextOf("#page-primary"));
        Assert.Equal("Networks", page.TextOf("#Edit_USDT"));

        GuidePictures.Save("assets-list", page);
    }

    [Fact]
    public async Task Asset_page()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        var data = await SetUpAsync(store);

        var controller = AssetsOf(host, data);
        var result = await controller.EditAsset("USDT");
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAssetsController.EditAsset), result);
        Assert.Equal("USDT payments", page.TextOf("h2"));
        Assert.Equal("Accept USDT", page.TextOf("label[for='Accepted'] strong"));
        Assert.Equal("Every network my accounts take it on", page.TextOf("label[for='ScopeEvery'] strong"));
        Assert.Equal("Only the networks ticked below", page.TextOf("label[for='ScopeChosen'] strong"));
        Assert.Equal(["Offer", "Network", "Accounts that take it", "Smallest deposit"], page.TextsOf("#AssetForm thead th"));
        // "Second till" takes USDT too, and is not named while Bybit refuses its key.
        Assert.Equal("Tron (TRC20) Shop till, Online shop 1 USDT", page.TextOf("#NetworkRows tr[data-network='tron']"));
        Assert.Equal("BNB Smart Chain (BEP20) Shop till 0.01 USDT", page.TextOf("#NetworkRows tr[data-network='bsc']"));

        GuidePictures.Save("asset-page", page);
    }

    [Fact]
    public async Task Names()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        var data = await SetUpAsync(store);

        var controller = Pages.Arm(new UIExchangePayNamesController(host.Names, host.Settings, host.Accounts, host.Assets, new PlainLocalizer()), data.Id, data);
        var result = await controller.Names(NameKinds.Networks);
        var model = Pages.Model<NamesViewModel>(result);
        // The networks the store's accounts list come first, and after them the rest of the plugin's list.
        Assert.Equal(["bitcoin", "bsc", "ethereum", "solana", "tron"], model.Rows.Where(row => row.Listed).Select(row => row.Key));
        Assert.Equal(["bitcoin", "bsc", "ethereum", "solana", "tron"], model.Rows.Take(5).Select(row => row.Key));
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayNamesController.Names), result);
        Assert.Equal(["Network", "Shown as", "Your name", "Block explorer address", "Memo or tag"], page.TextsOf("#NamesForm thead th"));
        var tron = page.Part("#NameRows tr[data-key='tron']");
        Assert.Equal("Tron (TRC20)", tron.TextOf("[data-shown-name]"));
        Assert.Equal("From the plugin's list", tron.TextOf("[data-source]"));
        Assert.True(tron.Has("input[name$='.Name']") && tron.Has("input[name$='.TxUrl']") && tron.Has("select[name$='.Memo']"));

        // The list is long: the picture shows its first six rows, the five networks of the store's accounts
        // and one that no account lists, and ends there, without the pager and the notes under the list.
        GuidePictures.Save("names", page, drop: "#NameRows tr:nth-child(n+7) | #NamePages ~ * | #NamePages", width: 1200);
    }
}
