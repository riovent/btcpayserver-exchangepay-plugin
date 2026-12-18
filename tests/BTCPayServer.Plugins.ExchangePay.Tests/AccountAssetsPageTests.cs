using System.Net;
using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using AccountRole = BTCPayServer.Plugins.ExchangePay.Data.AccountRole;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The page of one account's assets and networks: every line the account's last read stored, with the
/// exchange's own figures, what the store does with each line, and the list's pages, filters and orders.
/// </summary>
public sealed class AccountAssetsPageTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-account-assets";
    private const string Other = "store-account-assets-other";

    private const string Next = "#AccountAssetPages a.page-link:contains('Next')";
    private const string Prev = "#AccountAssetPages a.page-link:contains('Prev')";

    /// <summary>The pager's link to a page size, by the whole of its text: "50" is also a part of "250".</summary>
    private static RenderedView? SizeLink(RenderedView page, int size) =>
        page.Parts("#AccountAssetPages ul.pagination.ms-auto a.page-link").SingleOrDefault(link => link.Text.Trim() == size.ToString());

    private static string PathOf(string accountId) => $"/plugins/{Store}/exchangepay/accounts/{accountId}/assets";

    private static StoreData NewStore(TestHost host) => host.Stores.Put(new StoreData { Id = Store, StoreName = "Test store" });

    private static UIExchangePayAccountsController Controller(TestHost host, StoreData? store = null, string storeId = Store) =>
        Pages.Arm(new UIExchangePayAccountsController(host.Accounts, host.Settings, host.Assets, host.Names, host.WalletsMenu, new PlainLocalizer()), storeId, store);

    /// <summary>Opens the list at an address as a browser would, and renders the page it gets.</summary>
    private static async Task<(AccountAssetsViewModel Model, RenderedView Page)> BrowseAsync(TestHost host, StoreData? store, string accountId,
        string query = "")
    {
        var controller = Controller(host, store);
        controller.Request.Path = PathOf(accountId);
        controller.Request.QueryString = new QueryString(query.Length == 0 ? "" : "?" + query);
        var values = QueryHelpers.ParseQuery(query);
        // Of a value the address holds twice the first one counts, as for MVC.
        string? Text(string name) => values.TryGetValue(name, out var value) ? value[0] : null;
        // A number that is not one leaves the parameter at its default, as model binding does.
        int Number(string name, int otherwise) => int.TryParse(Text(name), out var number) ? number : otherwise;
        var result = await controller.AccountAssets(accountId, Number("skip", 0), Number("count", AccountAssetsViewModel.CountDefault),
            Text("searchText"), Text("asset"), Text("network"), Text("state"), Text("order"));
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.AccountAssets), result);
        Assert.Empty(page.DeadEnds);
        return (Pages.Model<AccountAssetsViewModel>(result), page);
    }

    private static string QueryOf(IReadOnlyDictionary<string, string> query) =>
        string.Join("&", query.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));

    private static Task<(AccountAssetsViewModel Model, RenderedView Page)> BrowseAsync(TestHost host, StoreData? store, string accountId,
        ListAddresses.Address address)
    {
        Assert.Equal(PathOf(accountId), address.Path);
        return BrowseAsync(host, store, accountId, QueryOf(address.Query));
    }

    private static ListAddresses.Address LinkOf(RenderedView page, string selector, string accountId)
    {
        var address = ListAddresses.Of(page.Attribute(selector, "href"));
        Assert.Equal(PathOf(accountId), address.Path);
        return address;
    }

    private static string[] Keys(AccountAssetsViewModel model) => model.Rows.Select(r => r.Key).ToArray();

    private static string[] KeysOf(RenderedView page) =>
        page.Parts("#AccountAssetRows tr").Select(row => row.Attribute("data-key")!).ToArray();

    private static RenderedView Row(RenderedView page, string key) => page.Part($"#AccountAssetRows tr[data-key='{key}']");

    /// <summary>
    /// An account whose list has a line of every kind: two codes for one network, closed deposits, a
    /// network without a code, Lightning, and assets the store treats in every way it can.
    /// </summary>
    private static Task<TestAccount> AddRichAsync(TestHost host, AccountRole role = AccountRole.Receive, bool enabled = true) =>
        host.AddAccountAsync(Store, label: "Front desk", role: role, enabled: enabled, configure: e => e
            .Offer("USDT", "tron", "TRX", minDeposit: 1.5m, confirmations: 20, withdrawFee: 1m, withdrawMin: 10m, withdrawPrecision: 6,
                chainName: "Tron (TRC20)", assetName: "TetherUS", contractAddress: "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", withdrawMax: 250000.5m)
            .Offer("USDT", "tron", "TRC20", assetName: "TetherUS")
            .Offer("USDT", "ethereum", "ETH", depositEnabled: false, withdrawEnabled: false, assetName: "TetherUS")
            .Offer("USDT", "bsc", "BSC", assetName: "TetherUS")
            .Offer("USDT", "ton", "TON", assetName: "TetherUS")
            .Offer("BTC", "bitcoin", "BTC", exchangeAsset: "XBT")
            .Offer("BTC", "lightning", "LIGHTNING")
            .Offer("USDC", "ethereum", "ETH", depositEnabled: false)
            .Offer("USDC", "ethereum", "ERC20")
            .Offer("ETH", "ethereum", "")
            .Offer("DAI", "ethereum", "ETH")
            .Offer("SOL", "solana", "SOL"));

    /// <summary>
    /// The store of <see cref="AddRichAsync"/>: USDT on three networks but not on BNB Smart Chain, USDC
    /// and ETH on every network, DAI with settings nobody can read, SOL switched off, and nothing for BTC.
    /// </summary>
    private static StoreData RichStore(TestHost host)
    {
        var store = NewStore(host);
        StoreAssets.SetAccepted(store, "USDT", true);
        StoreAssets.SetNetworks(store, "USDT", ["tron", "ethereum", "ton"]);
        StoreAssets.SetAccepted(store, "USDC", true);
        StoreAssets.SetAccepted(store, "ETH", true);
        store.SetPaymentMethodConfig(ExchangePayAssets.GetPaymentMethodId("DAI"), new JObject { ["networks"] = "tron" });
        StoreAssets.SetAccepted(store, "SOL", true);
        StoreAssets.SetAccepted(store, "SOL", false);
        return store;
    }

    private static readonly string[] RichInAssetOrder =
    [
        "BTC/BTC", "BTC/LIGHTNING", "DAI/ETH", "ETH/", "SOL/SOL", "USDC/ERC20", "USDC/ETH",
        "USDT/ETH", "USDT/TRC20", "USDT/TRX", "USDT/BSC", "USDT/TON"
    ];

    /// <summary>An account with three lines for every asset of the server, so that its list is longer than a page.</summary>
    private static Task<TestAccount> AddLongAsync(TestHost host) =>
        host.AddAccountAsync(Store, label: "Long", configure: e =>
        {
            foreach (var asset in host.Assets.All)
                e.Offer(asset.Code, "ethereum", "ETH").Offer(asset.Code, "tron", "TRX").Offer(asset.Code, "bsc", "BSC");
        });

    private static async Task RefuseKeyAsync(TestHost host, string accountId, string error)
    {
        await using var db = host.Database.CreateContext();
        await db.Accounts.Where(a => a.Id == accountId).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.AuthFailedAt, host.Now)
            .SetProperty(a => a.LastError, error)
            .SetProperty(a => a.LastErrorAt, host.Now));
    }

    // ---- What the page shows ---------------------------------------------------------------------

    [Fact]
    public async Task The_page_lists_every_line_the_account_stored_and_asks_the_exchange_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddRichAsync(host);
        var store = RichStore(host);
        var calls = account.Exchange.NetworkCalls;

        var (model, page) = await BrowseAsync(host, store, account.Id);

        Assert.Equal(calls, account.Exchange.NetworkCalls);
        Assert.Equal(RichInAssetOrder, Keys(model));
        Assert.Equal(RichInAssetOrder, KeysOf(page));
        Assert.Equal((12, 12, 0, 50, false), (model.All, model.Total, model.Skip, model.Count, model.Filtered));
        Assert.Equal((6, 7, 3), (model.AssetCount, model.NetworkCount, model.PayableCount));
        Assert.Equal("6 assets on 7 networks, 12 lines in all.", page.TextOf("#ListedCounts"));
        Assert.Equal("Payers of this store can pay on 3 of them now.", page.TextOf("#PayableCount"));
        Assert.True(page.Has("#LastReadAt"));
        Assert.Contains("Front desk", page.Title);
        Assert.Equal($"/plugins/{Store}/exchangepay/accounts/{account.Id}", ListAddresses.Of(page.Attribute("#BackToAccount", "href")).Path);
        // A short list has nothing to page through, and nothing narrows it yet.
        Assert.False(page.Has("#ShownOfAll"));
        Assert.False(page.Has("#AccountAssetPages a.page-link"));
        Assert.False(page.Has("#ClearFilters"));
        Assert.False(page.Has("#NoAccountAssetMatches"));
        Assert.False(page.Has("#NothingListed"));
        Assert.False(page.Has("#NeverRead"));
        Assert.False(page.Has("#OneByOneNote"));
        Assert.True(page.Has("#FiguresNote"));
        Assert.True(page.Has("#ServerAssetsNote"));
        // Nothing stands in this account's way, so the page warns about nothing.
        Assert.False(page.Has("#KeyRefusedNote"));
        Assert.False(page.Has("#DisabledNote"));
        Assert.False(page.Has("#MainAccountNote"));
        Assert.False(page.Has("#LastError"));
    }

    [Fact]
    public async Task A_line_shows_the_figures_the_exchange_reported_and_leaves_out_the_ones_it_did_not()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddRichAsync(host);
        var (model, page) = await BrowseAsync(host, RichStore(host), account.Id);

        var full = model.Rows.Single(r => r.Key == "USDT/TRX");
        Assert.Equal(("1.5", 20, "1", "10", 6), (full.MinDeposit, full.Confirmations, full.WithdrawFee, full.WithdrawMin, full.WithdrawPrecision));
        Assert.Equal("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", full.ContractAddress);
        Assert.True(full.DepositEnabled);
        Assert.True(full.WithdrawEnabled);
        var row = Row(page, "USDT/TRX");
        Assert.Equal("USDT", row.TextOf("[data-asset]"));
        Assert.Equal("tron", row.TextOf("[data-network-id]"));
        Assert.Equal("The exchange's code: TRX", row.TextOf("[data-chain]"));
        Assert.Equal("Smallest deposit: 1.5 USDT", row.TextOf("[data-min-deposit]"));
        Assert.Equal("Confirmations before it is credited: 20", row.TextOf("[data-confirmations]"));
        Assert.Equal("Fee: 1 USDT", row.TextOf("[data-withdraw-fee]"));
        Assert.Equal("Smallest withdrawal: 10 USDT", row.TextOf("[data-withdraw-min]"));
        Assert.Equal("250000.5", full.WithdrawMax);
        Assert.Equal("Largest withdrawal: 250000.5 USDT", row.TextOf("[data-withdraw-max]"));
        Assert.Equal("Decimals of an amount: 6", row.TextOf("[data-withdraw-precision]"));
        Assert.Equal("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", row.TextOf("[data-contract]"));
        Assert.True(row.Has("[data-deposits=open]"));
        Assert.True(row.Has("[data-withdrawals=open]"));

        // What the exchange did not report is not made up.
        var bare = Row(page, "USDT/TRC20");
        Assert.False(bare.Has("[data-min-deposit]"));
        Assert.False(bare.Has("[data-confirmations]"));
        Assert.False(bare.Has("[data-withdraw-fee]"));
        Assert.False(bare.Has("[data-withdraw-min]"));
        Assert.False(bare.Has("[data-withdraw-max]"));
        Assert.False(bare.Has("[data-withdraw-precision]"));
        Assert.False(bare.Has("[data-contract]"));

        var closed = Row(page, "USDT/ETH");
        Assert.True(closed.Has("[data-deposits=closed]"));
        Assert.True(closed.Has("[data-withdrawals=closed]"));
    }

    [Theory]
    [InlineData("0.00000001", "0.00000001")]
    [InlineData("10.50", "10.5")]
    [InlineData("1000000", "1000000")]
    [InlineData("0", "0")]
    public async Task An_amount_is_shown_as_plain_digits(string reported, string shown)
    {
        await using var host = await TestHost.CreateAsync(database);
        var amount = decimal.Parse(reported, System.Globalization.CultureInfo.InvariantCulture);
        var account = await host.AddAccountAsync(Store, configure: e => e.Offer("BTC", "bitcoin", "BTC", minDeposit: amount, withdrawFee: amount, withdrawMin: amount));

        var (model, page) = await BrowseAsync(host, null, account.Id);

        var row = Assert.Single(model.Rows);
        Assert.Equal((shown, shown, shown), (row.MinDeposit, row.WithdrawFee, row.WithdrawMin));
        Assert.Equal($"Smallest deposit: {shown} BTC", page.TextOf("[data-min-deposit]"));
    }

    [Fact]
    public async Task A_line_is_called_what_the_store_calls_it_and_says_what_the_exchange_calls_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddRichAsync(host);
        var names = new NameSettings();
        names.Assets["USDT"] = "Dollar token";
        names.Networks["tron"] = new NetworkNameSettings { Name = "My Tron" };
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, names));

        var (model, page) = await BrowseAsync(host, RichStore(host), account.Id);

        var tron = model.Rows.Single(r => r.Key == "USDT/TRX");
        Assert.Equal(("Dollar token", "TetherUS", "My Tron", "Tron (TRC20)"), (tron.AssetName, tron.ExchangeAssetName, tron.NetworkName, tron.ChainName));
        var row = Row(page, "USDT/TRX");
        Assert.Equal("Dollar token", row.TextOf("[data-asset-name]"));
        Assert.Equal("At the exchange: TetherUS", row.TextOf("[data-exchange-asset-name]"));
        Assert.Equal("My Tron", row.TextOf("[data-network-name]"));
        Assert.Equal("At the exchange: Tron (TRC20)", row.TextOf("[data-chain-name]"));
        // The exchange's own code of an asset is said where it is another than the server's.
        Assert.Equal("XBT", model.Rows.Single(r => r.Key == "BTC/BTC").ExchangeAsset);
        Assert.Equal("The exchange's code: XBT", Row(page, "BTC/BTC").TextOf("[data-exchange-asset]"));
        Assert.Null(tron.ExchangeAsset);
        Assert.False(row.Has("[data-exchange-asset]"));
        // The choices of the filter carry the store's names too.
        Assert.Contains("USDT - Dollar token", page.TextsOf("#FilterAsset option"));
        Assert.Contains("My Tron", page.TextsOf("#FilterNetwork option"));
    }

    [Fact]
    public async Task A_name_the_exchange_only_repeats_is_said_once()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, configure: e => e
            .Offer("USDT", "tron", "TRX", chainName: "TRX", assetName: "USDT", exchangeAsset: "usdt")
            .Offer("USDT", "x-oddchain", "ODD", chainName: "Odd Chain Mainnet"));

        var (model, page) = await BrowseAsync(host, null, account.Id);

        var tron = model.Rows.Single(r => r.Key == "USDT/TRX");
        Assert.Null(tron.ChainName);
        Assert.Null(tron.ExchangeAssetName);
        Assert.Null(tron.ExchangeAsset);
        Assert.False(Row(page, "USDT/TRX").Has("[data-chain-name]"));
        // A network the plugin's list does not know is called what the exchange calls it, once.
        var odd = model.Rows.Single(r => r.Key == "USDT/ODD");
        Assert.Equal(("Odd Chain Mainnet", (string?)null), (odd.NetworkName, odd.ChainName));
        Assert.Equal("Odd Chain Mainnet", Row(page, "USDT/ODD").TextOf("[data-network-name]"));
    }

    [Fact]
    public async Task A_memo_is_the_exchange_s_word_and_the_store_s_only_where_the_exchange_is_silent()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, configure: e => e
            .Offer("USDT", "tron", "TRX", memoRequired: true)
            .Offer("USDT", "ton", "TON")
            .Offer("USDC", "ton", "TON", memoRequired: false)
            .Offer("USDT", "ethereum", "ETH")
            .Offer("USDT", "bsc", "BSC"));
        var names = new NameSettings();
        names.Networks["bsc"] = new NetworkNameSettings { Memo = true };
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, names));

        var (model, page) = await BrowseAsync(host, null, account.Id);

        (bool Memo, bool FromExchange) Of(string key)
        {
            var row = model.Rows.Single(r => r.Key == key);
            return (row.MemoRequired, row.MemoFromExchange);
        }
        Assert.Equal((true, true), Of("USDT/TRX"));
        Assert.Equal((true, false), Of("USDT/TON"));
        Assert.Equal((false, true), Of("USDC/TON"));
        Assert.Equal((false, false), Of("USDT/ETH"));
        Assert.Equal((true, false), Of("USDT/BSC"));
        Assert.True(Row(page, "USDT/TRX").Has("[data-memo=exchange]"));
        Assert.True(Row(page, "USDT/TON").Has("[data-memo=store]"));
        Assert.False(Row(page, "USDC/TON").Has("[data-memo]"));
        Assert.False(Row(page, "USDT/ETH").Has("[data-memo]"));
        Assert.True(Row(page, "USDT/BSC").Has("[data-memo=store]"));

        var (memo, _) = await BrowseAsync(host, null, account.Id, "state=memo");
        Assert.Equal(["USDT/TRX", "USDT/BSC", "USDT/TON"], Keys(memo));
    }

    [Fact]
    public async Task What_an_exchange_sent_is_printed_as_text_and_cut_to_what_a_page_can_hold()
    {
        await using var host = await TestHost.CreateAsync(database);
        const string markup = "\"><script>alert(1)</script>";
        var account = await host.AddAccountAsync(Store, configure: e => e
            .Offer("USDT", "x-odd", "<b>ODD</b>", chainName: markup, assetName: markup, exchangeAsset: "US\u200bD\tT<i>",
                contractAddress: "0x" + new string('a', 400) + "\u202e\n<img src=x>"));

        var (model, page) = await BrowseAsync(host, null, account.Id);

        var row = Assert.Single(model.Rows);
        Assert.DoesNotContain("<script>", page.Html);
        Assert.DoesNotContain("<img", page.Html);
        Assert.DoesNotContain("<b>ODD</b>", page.Html);
        Assert.DoesNotContain("<i>", page.Html);
        Assert.Contains("&lt;b&gt;ODD&lt;/b&gt;", page.Html);
        // Invisible characters and line breaks are taken out, and nothing is longer than the page allows.
        Assert.Equal("USDT<i>", row.ExchangeAsset);
        Assert.Equal(AccountAssetRowViewModel.MaxContractLength, row.ContractAddress!.Length);
        Assert.StartsWith("0xaaaa", row.ContractAddress);
        Assert.DoesNotContain('\u202e', row.ContractAddress);
        Assert.True(row.ChainName is null || row.ChainName.Length <= NameBook.MaxNameLength);
    }

    // ---- What the store does with a line ------------------------------------------------------------

    [Fact]
    public async Task Every_line_says_what_the_store_does_with_it_and_why()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddRichAsync(host);
        var (model, page) = await BrowseAsync(host, RichStore(host), account.Id);

        var uses = model.Rows.ToDictionary(r => r.Key, r => r.Use);
        Assert.Equal(new Dictionary<string, AccountAssetUse>
        {
            ["USDT/TRX"] = AccountAssetUse.Payable,
            ["USDT/TRC20"] = AccountAssetUse.OtherCodeUsed,
            ["USDT/ETH"] = AccountAssetUse.DepositsClosed,
            ["USDT/BSC"] = AccountAssetUse.NetworkNotChosen,
            ["USDT/TON"] = AccountAssetUse.Payable,
            ["BTC/BTC"] = AccountAssetUse.AssetNotAccepted,
            ["BTC/LIGHTNING"] = AccountAssetUse.Lightning,
            // Of two codes for one network the first a payer could be given is the one that is used.
            ["USDC/ETH"] = AccountAssetUse.DepositsClosed,
            ["USDC/ERC20"] = AccountAssetUse.Payable,
            ["ETH/"] = AccountAssetUse.NoNetworkCode,
            ["DAI/ETH"] = AccountAssetUse.SettingsUnreadable,
            ["SOL/SOL"] = AccountAssetUse.AssetNotAccepted
        }, uses);

        string Why(string key) => Row(page, key).TextOf("td:last-child");
        Assert.Equal("Payers can pay on it", Why("USDT/TRX"));
        Assert.Contains("under another code as well", Why("USDT/TRC20"));
        Assert.Contains("takes no deposits on it now", Why("USDT/ETH"));
        Assert.Contains("The store accepts USDT on other networks only.", Why("USDT/BSC"));
        Assert.Contains("The store does not accept BTC.", Why("BTC/BTC"));
        Assert.Contains("an invoice that expires", Why("BTC/LIGHTNING"));
        Assert.Contains("gave no code for this network", Why("ETH/"));
        Assert.Contains("The store's settings of DAI cannot be read", Why("DAI/ETH"));
        Assert.Contains("The store does not accept SOL.", Why("SOL/SOL"));
        // What the store can change leads to the page that changes it; what it cannot change leads nowhere.
        foreach (var (key, asset) in new[] { ("USDT/BSC", "USDT"), ("BTC/BTC", "BTC"), ("DAI/ETH", "DAI"), ("SOL/SOL", "SOL") })
            Assert.Equal($"/plugins/{Store}/exchangepay/assets/{asset}", ListAddresses.Of(Row(page, key).Attribute("[data-why] a", "href")).Path);
        foreach (var key in new[] { "USDT/TRC20", "USDT/ETH", "BTC/LIGHTNING", "ETH/" })
            Assert.False(Row(page, key).Has("[data-why] a"));
    }

    [Fact]
    public async Task The_page_calls_payable_exactly_what_the_checkout_would_offer_from_this_account()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddRichAsync(host);
        var store = RichStore(host);
        var (model, _) = await BrowseAsync(host, store, account.Id);
        var view = (await host.Accounts.GetAsync(Store, account.Id))!;
        var book = await host.Names.GetAsync(Store);

        foreach (var asset in StoreAssets.Describe(store, host.Assets.All, [view], book))
        {
            var payable = model.Rows.Where(r => r.Asset == asset.Asset.Code && r.Use == AccountAssetUse.Payable)
                .Select(r => r.NetworkId).Order(StringComparer.Ordinal).ToArray();
            // What the Assets page says payers can pay on, from the same account.
            Assert.Equal(asset.Accepted ? asset.Payable.Select(n => n.Id).Order(StringComparer.Ordinal) : [], payable);
            if (!asset.Accepted)
                continue;
            // And what the checkout builds its list of networks from.
            var config = ExchangePayAssetConfig.Parse(store.GetPaymentMethodConfig(ExchangePayAssets.GetPaymentMethodId(asset.Asset.Code)));
            var offered = NetworkOptions.List([view.Catalogue], asset.Asset.Code, config, book);
            Assert.Equal(offered.Select(n => n.Id).Order(StringComparer.Ordinal), payable);
            foreach (var option in offered)
            {
                // The line a payer would be sent through is the one the page calls payable, under the checkout's name.
                var entry = NetworkOptions.Find(view.Catalogue, asset.Asset.Code, option.Id)!;
                var row = model.Rows.Single(r => r.Asset == asset.Asset.Code && r.Chain == entry.Chain);
                Assert.Equal((AccountAssetUse.Payable, option.Name, option.MemoRequired), (row.Use, row.NetworkName, row.MemoRequired));
            }
        }
        Assert.Equal(["USDC/ERC20", "USDT/TRX", "USDT/TON"], model.Rows.Where(r => r.Use == AccountAssetUse.Payable).Select(r => r.Key));
    }

    [Fact]
    public async Task A_store_that_accepts_nothing_yet_has_no_payable_line_and_says_where_to_accept_one()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);

        var (model, page) = await BrowseAsync(host, null, account.Id);

        Assert.Equal(["USDT/ETH", "USDT/TRX"], Keys(model));
        Assert.All(model.Rows, row => Assert.Equal(AccountAssetUse.AssetNotAccepted, row.Use));
        Assert.Equal("Payers of this store can pay on 0 of them now.", page.TextOf("#PayableCount"));
        Assert.Equal(2, page.Count("#AccountAssetRows [data-why] a"));
    }

    [Theory]
    [InlineData("main")]
    [InlineData("off")]
    [InlineData("refused")]
    public async Task An_account_payers_are_not_sent_to_shows_its_list_without_a_word_about_payers(string why)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddRichAsync(host, why == "main" ? AccountRole.Main : AccountRole.Receive, enabled: why != "off");
        if (why == "refused")
            await RefuseKeyAsync(host, account.Id, CatalogueReader.ErrorPrefix + "Invalid API-key.");

        var (model, page) = await BrowseAsync(host, RichStore(host), account.Id);

        Assert.False(model.Receives);
        Assert.Equal(RichInAssetOrder, Keys(model));
        Assert.All(model.Rows, row => Assert.Equal(AccountAssetUse.AccountDoesNotReceive, row.Use));
        Assert.Equal(0, model.PayableCount);
        Assert.False(page.Has("#PayableCount"));
        Assert.Equal(["Asset", "Network", "Deposits", "Withdrawals", "Contract address"], page.TextsOf("thead th"));
        Assert.False(page.Has("[data-why]"));
        Assert.DoesNotContain("Payers can pay on it", page.TextsOf("#FilterState option"));
        Assert.DoesNotContain("Payers cannot pay on it", page.TextsOf("#FilterState option"));
        Assert.Equal(why == "main", page.Has("#MainAccountNote"));
        Assert.Equal(why == "off", page.Has("#DisabledNote"));
        Assert.Equal(why == "refused", page.Has("#KeyRefusedNote"));
        if (why == "refused")
        {
            Assert.Contains("Invalid API-key.", page.TextOf("#KeyRefusedNote"));
            // Said once: the refusal is the error.
            Assert.False(page.Has("#LastError"));
        }
        // What the exchange does on a line is shown all the same.
        Assert.True(Row(page, "USDT/TRX").Has("[data-deposits=open]"));
        Assert.True(Row(page, "USDT/ETH").Has("[data-withdrawals=closed]"));
    }

    [Fact]
    public async Task A_state_about_payers_an_address_names_for_a_main_account_is_shown_as_what_narrows_the_list()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddRichAsync(host, AccountRole.Main);

        var (model, page) = await BrowseAsync(host, RichStore(host), account.Id, "state=payable");

        Assert.Empty(model.Rows);
        Assert.True(model.Filtered);
        Assert.Equal(AccountAssetStates.Payable, model.State);
        Assert.Equal("Payers can pay on it", page.TextOf("#FilterState option[selected]"));
        Assert.True(page.Has("#NoAccountAssetMatches"));
        var (cleared, _) = await BrowseAsync(host, null, account.Id, LinkOf(page, "#ClearFiltersEmpty", account.Id));
        Assert.Equal(12, cleared.Rows.Count);
    }

    [Fact]
    public async Task The_last_error_of_a_receiving_account_is_shown_above_its_list()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.AccountMarks.MarkErrorAsync(account.Id, "Deposits are <b>suspended</b>.", false);

        var (model, page) = await BrowseAsync(host, null, account.Id);

        Assert.True(model.Receives);
        Assert.Contains("Deposits are <b>suspended</b>.", page.TextOf("#LastError"));
        Assert.DoesNotContain("<b>suspended</b>", page.Html);
        Assert.False(page.Has("#KeyRefusedNote"));
        Assert.Equal(2, model.Rows.Count);
    }

    [Fact]
    public async Task An_account_that_reported_nothing_says_so_and_one_never_read_offers_to_read_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await using (var db = host.Database.CreateContext())
            Assert.True(await AccountCatalogues.WriteAsync(db, account.Id, []));

        var (empty, emptyPage) = await BrowseAsync(host, null, account.Id, "searchText=usdt&state=payable&skip=50");

        Assert.Empty(empty.Rows);
        Assert.Equal((0, 0), (empty.All, empty.Skip));
        Assert.True(emptyPage.Has("#NothingListed"));
        Assert.False(emptyPage.Has("#AccountAssetFilter"));
        Assert.False(emptyPage.Has("#NoAccountAssetMatches"));
        Assert.False(emptyPage.Has("#AccountAssetPages"));
        Assert.True(emptyPage.Has("#RefreshAssetsForm"));

        await using (var db = host.Database.CreateContext())
        {
            await db.Accounts.Where(a => a.Id == account.Id).ExecuteUpdateAsync(s => s
                .SetProperty(a => a.CatalogueAt, (DateTimeOffset?)null));
        }
        var (_, neverPage) = await BrowseAsync(host, null, account.Id);
        Assert.True(neverPage.Has("#NeverRead"));
        Assert.False(neverPage.Has("#NothingListed"));
        Assert.False(neverPage.Has("#ListedCounts"));
        Assert.True(neverPage.Has("#RefreshAssetsForm"));
    }

    [Fact]
    public async Task An_exchange_that_describes_assets_one_at_a_time_says_what_its_list_holds()
    {
        await using var host = await TestHost.CreateAsync(database);
        var kraken = await host.AddAccountAsync(Store, "kraken", label: "One by one");
        var binance = await host.AddAccountAsync(Store, "binance", label: "All at once");

        var (model, page) = await BrowseAsync(host, null, kraken.Id);
        Assert.True(model.AskedOneByOne);
        Assert.Contains("Kraken describes its assets one at a time", page.TextOf("#OneByOneNote"));
        Assert.Equal($"/plugins/{Store}/exchangepay/assets", ListAddresses.Of(page.Attribute("#OneByOneNote a", "href")).Path);

        var (other, otherPage) = await BrowseAsync(host, null, binance.Id);
        Assert.False(other.AskedOneByOne);
        Assert.False(otherPage.Has("#OneByOneNote"));
    }

    // ---- Narrowing and order -------------------------------------------------------------------------

    [Theory]
    [InlineData("usdc", new[] { "USDC/ERC20", "USDC/ETH" })]
    [InlineData("TetherUS", new[] { "USDT/ETH", "USDT/TRC20", "USDT/TRX", "USDT/BSC", "USDT/TON" })]
    [InlineData("  bitcoin ", new[] { "BTC/BTC", "BTC/LIGHTNING" })]
    [InlineData("lightning network", new[] { "BTC/LIGHTNING" })]
    [InlineData("smart chain", new[] { "USDT/BSC" })]
    [InlineData("trc20", new[] { "USDT/TRC20", "USDT/TRX" })]
    [InlineData("xbt", new[] { "BTC/BTC", "BTC/LIGHTNING" })]
    [InlineData("tr7nhqje", new[] { "USDT/TRX" })]
    [InlineData("lightning", new[] { "BTC/LIGHTNING" })]
    [InlineData("no such thing", new string[0])]
    public async Task The_search_looks_at_every_code_name_and_contract_address_of_a_line(string text, string[] found)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Front desk", configure: e => e
            .Offer("USDT", "tron", "TRX", chainName: "Tron (TRC20)", assetName: "TetherUS", contractAddress: "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t")
            .Offer("USDT", "tron", "TRC20", assetName: "TetherUS")
            .Offer("USDT", "ethereum", "ETH", assetName: "TetherUS")
            .Offer("USDT", "bsc", "BSC", assetName: "TetherUS")
            .Offer("USDT", "ton", "TON", assetName: "TetherUS")
            .Offer("BTC", "bitcoin", "BTC", exchangeAsset: "XBT")
            .Offer("BTC", "lightning", "LIGHTNING", exchangeAsset: "XBT")
            .Offer("USDC", "ethereum", "ETH")
            .Offer("USDC", "ethereum", "ERC20"));

        var (model, page) = await BrowseAsync(host, null, account.Id, "searchText=" + Uri.EscapeDataString(text));

        Assert.Equal(found, Keys(model));
        Assert.Equal(text.Trim(), model.SearchText);
        Assert.True(model.Filtered);
        Assert.Equal(text.Trim(), page.Attribute("#FilterSearch", "value"));
        Assert.Equal(found.Length == 0, page.Has("#NoAccountAssetMatches"));
        if (found.Length > 0)
            Assert.Equal($"Shown here: {found.Length} of 9.", page.TextOf("#ShownOfAll"));
        // The counts of the account stay what they are, whatever narrows the list.
        Assert.Equal("3 assets on 6 networks, 9 lines in all.", page.TextOf("#ListedCounts"));
    }

    [Fact]
    public async Task The_list_narrows_to_an_asset_a_network_and_a_state_and_to_all_of_them_together()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddRichAsync(host);
        var store = RichStore(host);

        async Task<string[]> ShownAsync(string query) => Keys((await BrowseAsync(host, store, account.Id, query)).Model);

        Assert.Equal(["USDT/ETH", "USDT/TRC20", "USDT/TRX", "USDT/BSC", "USDT/TON"], await ShownAsync("asset=USDT"));
        Assert.Equal(["DAI/ETH", "ETH/", "USDC/ERC20", "USDC/ETH", "USDT/ETH"], await ShownAsync("network=ethereum"));
        Assert.Equal(["USDC/ERC20", "USDT/TRX", "USDT/TON"], await ShownAsync("state=payable"));
        Assert.Equal(["BTC/BTC", "BTC/LIGHTNING", "DAI/ETH", "ETH/", "SOL/SOL", "USDC/ETH", "USDT/ETH", "USDT/TRC20", "USDT/BSC"],
            await ShownAsync("state=notpayable"));
        Assert.Equal(["USDC/ETH", "USDT/ETH"], await ShownAsync("state=nodeposits"));
        Assert.Equal(10, (await ShownAsync("state=deposits")).Length);
        Assert.Equal(["USDT/ETH"], await ShownAsync("state=nowithdrawals"));
        Assert.Equal(11, (await ShownAsync("state=withdrawals")).Length);
        Assert.Equal(["USDT/TON"], await ShownAsync("state=memo"));
        Assert.Equal(["USDT/TRX"], await ShownAsync("asset=USDT&network=tron&state=payable"));
        Assert.Equal(["USDT/TRC20"], await ShownAsync("asset=USDT&network=tron&state=notpayable&searchText=trc"));
        Assert.Empty(await ShownAsync("asset=BTC&network=tron"));

        // The fields show what narrows the list, in the list's own spelling.
        var (model, page) = await BrowseAsync(host, store, account.Id, "asset=usdt&network=TRON&state=PAYABLE");
        Assert.Equal(("USDT", "tron", AccountAssetStates.Payable), (model.Asset, model.Network, model.State));
        Assert.Equal(["USDT/TRX"], Keys(model));
        Assert.Equal("USDT", page.Attribute("#FilterAsset option[selected]", "value"));
        Assert.Equal("tron", page.Attribute("#FilterNetwork option[selected]", "value"));
        Assert.Equal(AccountAssetStates.Payable, page.Attribute("#FilterState option[selected]", "value"));
        Assert.Equal("Shown here: 1 of 12.", page.TextOf("#ShownOfAll"));
    }

    [Fact]
    public async Task A_value_the_page_does_not_know_narrows_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddRichAsync(host);
        var store = RichStore(host);

        var (model, page) = await BrowseAsync(host, store, account.Id,
            "asset=NOPE&network=nowhere&state=whatever&order=sideways&count=7&skip=-3&searchText=%20%20");

        Assert.Equal(RichInAssetOrder, Keys(model));
        Assert.False(model.Filtered);
        Assert.Equal((null, null, null, AccountAssetOrders.Asset), (model.Asset, model.Network, model.State, model.Order));
        Assert.Equal((0, 50, (string?)null), (model.Skip, model.Count, model.SearchText));
        Assert.False(page.Has("#ClearFilters"));
        Assert.Empty(model.Route());

        // A search longer than a page takes is cut, and a code longer than any code is none.
        var longText = new string('x', 300);
        var (cut, _) = await BrowseAsync(host, store, account.Id, $"searchText={longText}&asset={longText}&network={longText}");
        Assert.Equal(UIExchangePayAccountsController.MaxSearchLength, cut.SearchText!.Length);
        Assert.Equal((null, null), (cut.Asset, cut.Network));
    }

    [Fact]
    public async Task The_list_is_ordered_by_asset_as_the_checkout_lists_networks_or_by_network()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddRichAsync(host);
        var store = RichStore(host);

        var (byAsset, assetPage) = await BrowseAsync(host, store, account.Id, "order=asset");
        Assert.Equal(RichInAssetOrder, Keys(byAsset));
        Assert.Equal(AccountAssetOrders.Asset, assetPage.Attribute("#FilterOrder option[selected]", "value"));
        // The order of the page a person arrives at is not something that narrows it.
        Assert.False(byAsset.Filtered);
        Assert.Empty(byAsset.Route());

        var (byNetwork, networkPage) = await BrowseAsync(host, store, account.Id, "order=NETWORK");
        Assert.Equal(
        [
            "BTC/BTC", "USDT/BSC", "DAI/ETH", "ETH/", "USDC/ERC20", "USDC/ETH", "USDT/ETH", "BTC/LIGHTNING", "SOL/SOL", "USDT/TON",
            "USDT/TRC20", "USDT/TRX"
        ], Keys(byNetwork));
        Assert.Equal(AccountAssetOrders.Network, networkPage.Attribute("#FilterOrder option[selected]", "value"));
        Assert.False(byNetwork.Filtered);
        Assert.Equal(new Dictionary<string, string> { ["order"] = "network" }, byNetwork.Route());

        // Clearing the filters keeps the order a person chose.
        var (narrowed, narrowedPage) = await BrowseAsync(host, store, account.Id, "order=network&asset=USDT");
        Assert.Equal(["USDT/BSC", "USDT/ETH", "USDT/TON", "USDT/TRC20", "USDT/TRX"], Keys(narrowed));
        var clear = LinkOf(narrowedPage, "#ClearFilters", account.Id);
        Assert.Equal(new Dictionary<string, string> { ["order"] = "network" }, clear.Query);
        Assert.Equal(12, (await BrowseAsync(host, store, account.Id, clear)).Model.Rows.Count);
    }

    [Fact]
    public async Task The_form_that_narrows_sends_what_the_page_shows_and_starts_at_the_first_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddRichAsync(host);
        var store = RichStore(host);
        var (_, page) = await BrowseAsync(host, store, account.Id);
        var form = page.Part("#AccountAssetFilter");

        // Sent as it stands, the form changes nothing.
        var plain = ListAddresses.Sent(form);
        Assert.Equal(PathOf(account.Id), plain.Path);
        Assert.Equal(new Dictionary<string, string> { ["searchText"] = "", ["asset"] = "", ["network"] = "", ["state"] = "", ["order"] = "asset" },
            plain.Query);
        Assert.Equal(RichInAssetOrder, Keys((await BrowseAsync(host, store, account.Id, plain)).Model));

        var sent = ListAddresses.Sent(form, ("searchText", "tether"), ("asset", "USDT"), ("network", "tron"), ("state", "notpayable"), ("order", "network"));
        var (narrowed, narrowedPage) = await BrowseAsync(host, store, account.Id, sent);
        Assert.Equal(["USDT/TRC20"], Keys(narrowed));
        // The page that comes back sends the same again.
        var again = ListAddresses.Sent(narrowedPage.Part("#AccountAssetFilter"));
        Assert.Equal(sent.Query, again.Query);

        // A page size a person chose stays through the form.
        var (larger, largerPage) = await BrowseAsync(host, store, account.Id, "count=100&asset=USDT");
        Assert.Equal(100, larger.Count);
        Assert.Equal("100", ListAddresses.Sent(largerPage.Part("#AccountAssetFilter")).Text("count"));
        Assert.False(form.Has("input[name=count]"));
        Assert.False(form.Has("input[name=skip]"));
    }

    // ---- Pages ---------------------------------------------------------------------------------------

    [Fact]
    public async Task A_long_list_is_shown_a_page_at_a_time_and_every_line_is_on_exactly_one_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddLongAsync(host);
        var total = host.Assets.All.Count * 3;
        Assert.True(total > 100, "The server's list of assets became too short for this test.");

        var (first, firstPage) = await BrowseAsync(host, null, account.Id);
        Assert.Equal((50, total, total, 0, 50), (first.Rows.Count, first.All, first.Total, first.Skip, first.Count));
        Assert.Equal($"Shown here: 50 of {total}.", firstPage.TextOf("#ShownOfAll"));
        Assert.Contains($"1 – 50, Total: {total}", firstPage.TextOf("#AccountAssetPages"));
        Assert.False(firstPage.Has(Prev));

        var seen = new List<string>(Keys(first));
        var page = firstPage;
        var pages = 1;
        while (page.Has(Next))
        {
            var next = LinkOf(page, Next, account.Id);
            Assert.Equal(pages * 50, next.Number("skip"));
            var (model, rendered) = await BrowseAsync(host, null, account.Id, next);
            Assert.Equal(pages * 50, model.Skip);
            Assert.Equal(pages * 50 - 50, LinkOf(rendered, Prev, account.Id).Number("skip"));
            seen.AddRange(Keys(model));
            page = rendered;
            pages++;
        }
        Assert.Equal((total + 49) / 50, pages);
        Assert.Equal(total, seen.Count);
        Assert.Equal(total, seen.Distinct(StringComparer.Ordinal).Count());
        // The pages together are the list in its order.
        var (whole, wholePage) = await BrowseAsync(host, null, account.Id, "count=500");
        Assert.Equal(seen, Keys(whole));
        Assert.False(wholePage.Has("#ShownOfAll"));
        Assert.False(wholePage.Has(Next));
    }

    [Fact]
    public async Task The_pager_keeps_what_narrows_the_list_and_its_order_and_offers_the_server_s_page_sizes()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddLongAsync(host);
        var networks = host.Assets.All.Count;

        var (model, page) = await BrowseAsync(host, null, account.Id, "network=tron&order=network&state=deposits&searchText=tr");
        Assert.Equal(networks, model.Total);
        Assert.Equal(Math.Min(50, networks), model.Rows.Count);
        var next = LinkOf(page, Next, account.Id);
        Assert.Equal(("tron", "network", "deposits", "tr", 50), (next.Text("network"), next.Text("order"), next.Text("state"), next.Text("searchText"), next.Number("skip")));
        var (second, _) = await BrowseAsync(host, null, account.Id, next);
        Assert.All(second.Rows, row => Assert.Equal("tron", row.NetworkId));
        Assert.Equal(networks - 50, second.Rows.Count);

        // The pager offers every size the list is long enough for, and a size keeps the list as it is narrowed.
        var (all, allPage) = await BrowseAsync(host, null, account.Id, "order=network&state=deposits");
        var total = networks * 3;
        Assert.Equal(total, all.Total);
        foreach (var size in ListPaging.Sizes)
        {
            if (size > total)
            {
                Assert.Null(SizeLink(allPage, size));
                continue;
            }
            var link = ListAddresses.Of(SizeLink(allPage, size)!.Attribute("href"));
            Assert.Equal(PathOf(account.Id), link.Path);
            Assert.Equal((size.ToString(), "deposits", "network"), (link.Text("count"), link.Text("state"), link.Text("order")));
            var (sized, _) = await BrowseAsync(host, null, account.Id, link);
            Assert.Equal((size, Math.Min(size, total)), (sized.Count, sized.Rows.Count));
        }
    }

    [Fact]
    public async Task A_page_behind_the_end_is_the_last_page_and_a_filter_starts_again_at_the_first()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddLongAsync(host);
        var total = host.Assets.All.Count * 3;
        var lastStart = (total - 1) / 50 * 50;

        var (behind, behindPage) = await BrowseAsync(host, null, account.Id, "skip=100000");
        Assert.Equal(lastStart, behind.Skip);
        Assert.Equal(total - lastStart, behind.Rows.Count);
        Assert.False(behindPage.Has(Next));

        // The form that narrows carries no page: what it finds starts at its first line.
        var sent = ListAddresses.Sent(behindPage.Part("#AccountAssetFilter"), ("network", "bsc"));
        Assert.Null(sent.Text("skip"));
        var (narrowed, _) = await BrowseAsync(host, null, account.Id, sent);
        Assert.Equal((0, host.Assets.All.Count), (narrowed.Skip, narrowed.Total));

        // A filter that leaves fewer lines than the page's start shows its last page too.
        var (fewer, _) = await BrowseAsync(host, null, account.Id, $"skip={lastStart}&asset=USDT");
        Assert.Equal((0, 3), (fewer.Skip, fewer.Rows.Count));
    }

    // ---- Reading again -------------------------------------------------------------------------------

    [Fact]
    public async Task Refresh_reads_the_account_again_and_comes_back_to_the_same_list()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddLongAsync(host);
        var (_, page) = await BrowseAsync(host, null, account.Id, "skip=50&count=100&network=tron&order=network&state=deposits&searchText=tr&asset=usdt");
        var form = page.Part("#RefreshAssetsForm");
        Assert.Equal("post", form.Attribute("method"), ignoreCase: true);
        var action = ListAddresses.Of(form.Attribute("action"));
        Assert.Equal(PathOf(account.Id) + "/refresh", action.Path);
        // The page was the last one of what it found, so that is where the form comes back to.
        Assert.Equal(new Dictionary<string, string>
        {
            ["count"] = "100", ["order"] = "network", ["searchText"] = "tr", ["asset"] = "USDT", ["network"] = "tron", ["state"] = "deposits"
        }, action.Query);
        account.Exchange.Offer("USDT", "tron", "TRON2", depositEnabled: true);
        var calls = account.Exchange.NetworkCalls;

        var controller = Controller(host);
        var redirect = Pages.Redirect(await controller.RefreshAccountAssets(account.Id, action.Number("skip"), action.Number("count"),
            action.Text("searchText"), action.Text("asset"), action.Text("network"), action.Text("state"), action.Text("order")), "AccountAssets");

        Assert.Equal(calls + 1, account.Exchange.NetworkCalls);
        Assert.Contains("The assets and networks of \"Long\" were read again.", Pages.StatusText(controller));
        Assert.Equal(Store, redirect.RouteValues!["storeId"]);
        Assert.Equal(account.Id, redirect.RouteValues["accountId"]);
        var back = redirect.RouteValues.Where(pair => pair.Key is not ("storeId" or "accountId"))
            .ToDictionary(pair => pair.Key, pair => pair.Value!.ToString()!, StringComparer.Ordinal);
        Assert.Equal(action.Query, back);
        var (after, _) = await BrowseAsync(host, null, account.Id, QueryOf(back));
        Assert.Equal(["USDT/TRON2", "USDT/TRX"], Keys(after));
    }

    [Fact]
    public async Task A_read_that_fails_says_what_the_exchange_said_and_leaves_the_list_as_it_was()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Front desk");
        account.Exchange.ClearNetworks().Offer("BTC", "bitcoin", "BTC");
        account.Exchange.NetworksError = new HttpRequestException("raw body with a secret");

        var failing = Controller(host);
        var redirect = Pages.Redirect(await failing.RefreshAccountAssets(account.Id, skip: 50, asset: "btc", order: "nope"), "AccountAssets");

        Assert.Contains("The assets and networks of \"Front desk\" could not be read: The exchange could not be reached.", Pages.StatusText(failing));
        Assert.DoesNotContain("secret", Pages.StatusText(failing));
        // What the address named comes back as it was named: the asset may be on the list after a later read.
        Assert.Equal(("btc", 50), (redirect.RouteValues!["asset"], int.Parse(redirect.RouteValues["skip"]!.ToString()!)));
        Assert.False(redirect.RouteValues.ContainsKey("order"));
        var (model, page) = await BrowseAsync(host, null, account.Id);
        Assert.Equal(["USDT/ETH", "USDT/TRX"], Keys(model));
        Assert.StartsWith(CatalogueReader.ErrorPrefix, model.LastError);
        Assert.Contains("The exchange could not be reached.", page.TextOf("#LastError"));

        // The exchange's own words about a refused key are passed on, and the page says what follows from it.
        account.Exchange.NetworksError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");
        var refused = Controller(host);
        Pages.Redirect(await refused.RefreshAccountAssets(account.Id), "AccountAssets");
        Assert.Contains("Invalid API-key.", Pages.StatusText(refused));
        var (after, afterPage) = await BrowseAsync(host, null, account.Id);
        Assert.True(after.KeyRejected);
        Assert.Contains("Invalid API-key.", afterPage.TextOf("#KeyRefusedNote"));
        Assert.Equal(["USDT/ETH", "USDT/TRX"], Keys(after));
    }

    [Fact]
    public async Task The_list_s_refresh_and_the_accounts_page_s_refresh_say_the_same()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Front desk");

        var fromList = Controller(host);
        Pages.Redirect(await fromList.RefreshAccountAssets(account.Id), "AccountAssets");
        var fromAccounts = Controller(host);
        Pages.Redirect(await fromAccounts.RefreshAccount(account.Id), "Accounts");

        Assert.Equal(Pages.StatusText(fromAccounts), Pages.StatusText(fromList));
        Assert.Contains("were read again", Pages.StatusText(fromList));
    }

    // ---- Whose account ---------------------------------------------------------------------------------

    [Fact]
    public async Task Another_store_s_account_is_not_found_and_not_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var foreign = await host.AddAccountAsync(Other, label: "Foreign");
        var calls = foreign.Exchange.NetworkCalls;
        var before = await host.AccountRowAsync(foreign.Id);

        Assert.IsType<NotFoundResult>(await Controller(host).AccountAssets(foreign.Id));
        Assert.IsType<NotFoundResult>(await Controller(host).RefreshAccountAssets(foreign.Id));
        Assert.IsType<NotFoundResult>(await Controller(host).AccountAssets("no-such-account"));
        Assert.IsType<NotFoundResult>(await Controller(host).RefreshAccountAssets("no-such-account"));

        Assert.Equal(calls, foreign.Exchange.NetworkCalls);
        Assert.Equal(before.CatalogueAt, (await host.AccountRowAsync(foreign.Id)).CatalogueAt);
        // Its own store reaches it.
        Assert.IsType<ViewResult>(await Controller(host, storeId: Other).AccountAssets(foreign.Id));
    }

    // ---- Ways to the page ------------------------------------------------------------------------------

    [Fact]
    public async Task The_account_s_page_and_the_list_of_accounts_lead_to_the_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Front desk");

        var edit = Controller(host);
        var editPage = await ViewRenderer.Default.RenderAsync(edit, nameof(UIExchangePayAccountsController.EditAccount), await edit.EditAccount(account.Id));
        Assert.Empty(editPage.DeadEnds);
        Assert.Equal(PathOf(account.Id), ListAddresses.Of(editPage.Attribute("#AccountAssetsLink", "href")).Path);

        var list = Controller(host);
        list.Request.Path = $"/plugins/{Store}/exchangepay/accounts";
        var listPage = await ViewRenderer.Default.RenderAsync(list, nameof(UIExchangePayAccountsController.Accounts), await list.Accounts());
        Assert.Empty(listPage.DeadEnds);
        Assert.Equal(PathOf(account.Id), ListAddresses.Of(listPage.Attribute("#AccountRows a:contains('Assets')", "href")).Path);
    }
}
