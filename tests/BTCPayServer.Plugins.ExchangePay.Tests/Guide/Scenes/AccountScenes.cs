using System.Net;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using StoreData = BTCPayServer.Data.StoreData;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Guide.Scenes;

/// <summary>
/// The pictures of the guide's part "Accounts". Each scene is a test: it fills the example store, opens a
/// page of the plugin the way a merchant would, checks that the page shows what the guide says about the
/// picture, and hands the page to <see cref="GuidePictures"/>.
/// </summary>
public sealed class AccountScenes(TestDatabase database) : IClassFixture<TestDatabase>
{
    /// <summary>
    /// The width the account's form is drawn at, whole or one section of it. The form takes two thirds of
    /// the page's content, which is 680 pixels at this width: about what a desktop screen gives it beside
    /// BTCPay Server's menu.
    /// </summary>
    private const int AccountPageWidth = 1100;

    private static UIExchangePayAccountsController Controller(TestHost host, StoreData? store = null) =>
        Pages.Arm(new UIExchangePayAccountsController(host.Accounts, host.Settings, host.Assets, host.Names, host.WalletsMenu, new PlainLocalizer()), GuideStore.StoreId, store);

    /// <summary>
    /// The example store as BTCPay Server keeps it, accepting what its accounts take. What a store accepts
    /// is written on BTCPay Server's own store, and the pages of an account read it from there.
    /// </summary>
    private static StoreData Accepting(TestHost host, params string[] assets)
    {
        var store = host.Stores.Put(new StoreData { Id = GuideStore.StoreId, StoreName = "Example store" });
        foreach (var asset in assets)
            StoreAssets.SetAccepted(store, asset, true);
        return store;
    }

    /// <summary>
    /// Lets the pretend exchange behind an example account do what the plugin's own client can do at that
    /// site of the exchange, gives the account's key the rights named, and lets the server read both the
    /// way it does by itself once a day. Without this an account's page would say that its exchange sells
    /// and sends nothing, which is not true of the exchange the account stands for.
    /// </summary>
    private static async Task ReadWhatItMayDoAsync(TestHost host, TestAccount account, bool keyTrades = false, bool keyWithdraws = false)
    {
        var descriptor = ExchangeRegistry.Find(account.View.Exchange);
        Assert.NotNull(descriptor);
        var region = account.View.Region ?? descriptor.Regions[0].Id;
        var site = GuidePages.Sites(descriptor).Single(s => string.Equals(s.Region.Id, region, StringComparison.OrdinalIgnoreCase));
        account.Exchange.SupportsTrading = site.Sells;
        account.Exchange.SupportsWithdrawal = site.SendsOut;
        account.Exchange.HasSeparateTradingWallet = site.TradingWalletApart;
        account.Exchange.Permissions = new KeyPermissionReport { CanRead = true, CanTrade = keyTrades, CanWithdraw = keyWithdraws, IpRestricted = true };
        Assert.Null(await host.Accounts.RefreshCapabilitiesInBackgroundAsync(account.Id));
    }

    /// <summary>What a browser sends when the form of a saved account is saved as the page shows it.</summary>
    private static AccountFormInput Posted(AccountFormViewModel form) => new()
    {
        Id = form.Id,
        Exchange = form.Exchange,
        Region = form.Region,
        Label = form.Label,
        Role = form.Role,
        Enabled = form.Enabled,
        SellingShown = form.Selling is { CanSell: true },
        MayTrade = form.Selling is { MayTrade: true },
        SettlementTarget = form.Selling?.SettlementTarget,
        ForwardingShown = form.Forwarding is { CanWithdraw: true },
        MayWithdraw = form.Forwarding is { MayWithdraw: true },
        ForwardNetworks = [.. form.Forwarding?.Chosen ?? []],
        PayingShown = form.Paying is { CanPay: true },
        PayPayouts = form.Paying is { PayPayouts: true },
        GiftCardsShown = form.GiftCards is { CanTake: true },
        TakeGiftCards = form.GiftCards is { TakeGiftCards: true }
    };

    /// <summary>Opens the page of a saved account, changes its form and saves it, as a merchant does.</summary>
    private static async Task SaveAsync(TestHost host, StoreData store, TestAccount account, Action<AccountFormInput> change)
    {
        var input = Posted(Pages.Model<AccountFormViewModel>(await Controller(host, store).EditAccount(account.Id)));
        change(input);
        var saving = Controller(host, store);
        var result = await saving.EditAccount(account.Id, input);
        Assert.True(saving.ModelState.IsValid, string.Join(" ", saving.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
        Pages.Redirect(result, nameof(UIExchangePayAccountsController.EditAccount));
    }

    private static async Task<RenderedView> PageOfAsync(TestHost host, StoreData store, TestAccount account)
    {
        var controller = Controller(host, store);
        var result = await controller.EditAccount(account.Id);
        return await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.EditAccount), result);
    }

    /// <summary>
    /// What a picture of one section of the account's page leaves out: everything but the section's heading
    /// and the box under it. The section keeps the place and the width it has on the page. The picture
    /// script's "only" is not used here, because it cannot cut out a part that holds form fields yet.
    /// </summary>
    private static string AllBut(string heading, string box) =>
        $".sticky-header | #AccountLight | #KeyTestResult | h3:not({heading}) | .settings-section:not({box})";

    private static string AllBut(string box) => AllBut($"h3:has(+ {box})", box);

    [Fact]
    public async Task Accounts_list()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        // Three invoices wait for their payers. Each holds one of the accounts that take payments, from the
        // top of the list, and an account is read while an invoice waits on it.
        await host.ReserveAsync(GuideStore.StoreId, "Hq4vT8nKxZ2mWpL7cRd9sY");
        await host.ReserveAsync(GuideStore.StoreId, "M7cRd2sYpL9xKq4vWnT8zB");
        await host.ReserveAsync(GuideStore.StoreId, "T3zBn8KxW2mQp7LcVd9sHy");
        host.Advance(TimeSpan.FromMinutes(4));
        // Bybit turns the key of the third account down, in the words and with the code Bybit has for it.
        store.SecondTill.Exchange.DepositsError = new ExchangeApiException(ExchangeKind.Bybit, HttpStatusCode.Unauthorized, "10003",
            "API key is invalid.", outcomeUnknown: false, answeredWith: HttpStatusCode.OK);
        await host.WatchAsync();

        var controller = Controller(host);
        var result = await controller.Accounts();
        var model = Pages.Model<AccountsViewModel>(result);
        Assert.Equal(["Shop till", "Online shop", "Second till", "Reserve", "Main account"], model.Accounts.Select(a => a.Label));
        Assert.Equal([host.Now, host.Now, TestHost.Start, null, null], model.Accounts.Select(a => a.LastReadAt));
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.Accounts), result);
        Assert.Equal(["Enabled", "Enabled", "Key refused", "Disabled", "Enabled"], page.TextsOf("#AccountRows .badge"));
        Assert.Contains("Receives payments", page.Text);
        Assert.Contains("Bybit: API key is invalid. (code 10003)", page.Text);
        Assert.Contains("vT8k***", page.Text);

        GuidePictures.Save("accounts-list", page, width: 1240);
    }

    [Fact]
    public async Task Choose_exchange()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var controller = Controller(store.Host);

        var result = controller.NewAccount((string?)null);

        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.NewAccount), result);
        Assert.Equal("Add an exchange account", page.TextOf("h2"));
        Assert.Equal(ExchangeRegistry.All.Select(exchange => exchange.DisplayName), page.TextsOf(".list-group-item"));
        Assert.Empty(page.DeadEnds);

        GuidePictures.Save("choose-exchange", page);
    }

    [Fact]
    public async Task Account_new()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var controller = Controller(store.Host);

        var result = controller.NewAccount("binance");

        Assert.True(Pages.Model<AccountFormViewModel>(result).IsNew);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.NewAccount), result);
        Assert.Equal("Connect a Binance account", page.TextOf("h2"));
        Assert.True(page.Has("#Label"));
        Assert.True(page.Has("#RoleReceive[checked]"));
        Assert.True(page.Has("#Enabled[checked]"));
        Assert.Contains("Creating the key at the exchange", page.TextOf("#KeyHints"));
        Assert.True(page.Has("#ApiKey"));
        Assert.True(page.Has("#ApiSecret"));
        Assert.Equal("Test key", page.TextOf("#TestKey"));
        // A new account has nothing to say yet about selling, sending, payouts or gift cards.
        Assert.False(page.Has("#Selling"));

        GuidePictures.Save("account-new", page, width: AccountPageWidth);
    }

    [Fact]
    public async Task Key_test()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        // A key as the guide advises one for an account that only takes payments: it reads, it moves
        // nothing, and the exchange takes it from the server's address only.
        const string key = "pR6wN3xJt8ZkV1qYc5LmD9sHf2BgA7eU";
        host.Exchanges.Register(key, new FakeExchange
        {
            Uid = "uid" + Guid.NewGuid().ToString("N")[..10],
            Permissions = new KeyPermissionReport { CanRead = true, CanTrade = false, CanWithdraw = false, IpRestricted = true }
        });
        var controller = Controller(host);
        // "Test key" sends the form in the background, and the page puts the answer above its first section.
        controller.Request.Headers.XRequestedWith = "XMLHttpRequest";

        var result = await controller.TestKey(new AccountFormInput
        {
            Exchange = "binance", Label = "Market stall", Role = AccountRole.Receive, Enabled = true, ApiKey = key, ApiSecret = "secret-" + Guid.NewGuid().ToString("N")
        });

        var test = Pages.Model<KeyTestViewModel>(result);
        Assert.True(test.Ok);
        Assert.False(test.TestedSavedKey);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.TestKey), result);
        Assert.True(page.Has("#KeyTestOutcome.alert-success"));
        Assert.Contains("The key works.", page.Text);
        Assert.Equal(
        [
            "Read the account and its deposits: yes", "Trade: no", "Withdraw: no", "Only usable from fixed IP addresses: yes"
        ], page.TextsOf("#KeyTestOutcome li"));
        // Nothing was saved, and the answer does not carry the key.
        Assert.Equal(5, (await host.Accounts.ListAsync(GuideStore.StoreId)).Count);
        Assert.DoesNotContain(key, page.Html);

        // The answer alone, as wide as the form it stands on.
        GuidePictures.Save("key-test", page, width: 760);
    }

    [Fact]
    public async Task Account_page()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var page = await ShopTillPageAsync(store);

        Assert.Equal("Binance account", page.TextOf("h2"));
        Assert.Equal("enabled", page.Attribute("#AccountLight", "data-light"));
        Assert.Equal("No trouble. Networks payers can pay on here: 4.", page.TextOf("#AccountLight"));
        Assert.Equal(
        [
            "Account", "Selling", "Sending to the main account", "Paying payouts", "Gift cards", "API key", "Settings of its own", "Assets and networks"
        ], page.TextsOf("h3"));
        // Binance sells and sends through its API, so both sections have their switch. How Binance takes
        // the fee of a withdrawal is not known to the plugin, so the section on payouts has one line.
        Assert.True(page.Has("#Selling #MayTrade"));
        Assert.True(page.Has("#Forwarding #MayWithdraw"));
        Assert.Equal("It is not known how Binance takes its withdrawal fee, so it pays no payouts.", page.TextOf("#PayingWhyNot"));
        Assert.True(page.Has("#GiftCards #TakeGiftCards"));
        Assert.Empty(page.DeadEnds);

        // The page is long, and each of its sections has a picture of its own: this one shows its top,
        // down to the end of the section "Selling".
        GuidePictures.Save("account-page", page, drop: "#Selling ~ * | #AccountForm ~ *", width: AccountPageWidth);
    }

    [Fact]
    public async Task Account_assets()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        var controller = Controller(host, Accepting(host, "USDT", "USDC"));

        var result = await controller.AccountAssets(store.OnlineShop.Id);

        var model = Pages.Model<AccountAssetsViewModel>(result);
        Assert.Equal((4, 2), (model.All, model.PayableCount));
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.AccountAssets), result);
        Assert.Equal("Assets and networks of Online shop", page.TextOf("h2"));
        Assert.Contains("What this OKX account lists at the exchange", page.Text);
        Assert.Contains("Closed", page.Text);
        Assert.Contains("Not offered", page.Text);
        Assert.Contains("The exchange takes no deposits on it now.", page.Text);
        Assert.Contains("Payers can pay on it", page.Text);

        GuidePictures.Save("account-assets", page, width: 1240);
    }

    [Fact]
    public async Task Account_selling()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var page = await OnlineShopPageAsync(store);

        Assert.Contains("New: tested against simulated exchanges only.", page.TextOf("#SellingExperimental"));
        Assert.Contains("\"Trade\" permission", page.TextOf("#SellingHints"));
        Assert.True(page.Has("#MayTrade[checked]"));
        Assert.Contains("This account may sell", page.TextOf("#Selling"));
        Assert.Equal("The store's choice (USDT)", page.TextOf("#SettlementTarget option[selected]"));
        Assert.False(page.Has("#SellingKeyErrors"));

        GuidePictures.Save("account-selling", page, drop: AllBut("#Selling"), width: AccountPageWidth);
    }

    [Fact]
    public async Task Account_sending()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var page = await OnlineShopPageAsync(store);

        Assert.Contains("\"Withdraw\" permission", page.TextOf("#ForwardingHints"));
        Assert.True(page.Has("#MayWithdraw[checked]"));
        Assert.Contains("This account may withdraw", page.TextOf("#Forwarding"));
        Assert.Contains("Networks for transfers", page.TextOf("#ForwardNetworks"));
        Assert.Equal(["The network with the lowest fee", "No further choice", "No further choice", "No further choice"],
            page.TextsOf("#ForwardNetworks option[selected]"));
        Assert.False(page.Has("#ForwardingKeyErrors"));

        GuidePictures.Save("account-sending", page, drop: AllBut("#Forwarding"), width: AccountPageWidth);
    }

    [Fact]
    public async Task Account_paying_payouts()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var page = await OnlineShopPageAsync(store);

        Assert.Equal("OKX account", page.TextOf("h2"));
        Assert.Equal("New: tested against simulated exchanges only. Start with small payouts and look at the first ones.", page.TextOf("#PayingExperimental"));
        Assert.True(page.Has("#PayPayouts[checked]"));
        Assert.Contains("This account may pay payouts", page.TextOf("#Paying"));
        Assert.Equal(2, page.Count("#Paying .form-text"));

        GuidePictures.Save("account-paying-payouts", page, drop: AllBut("#Paying"), width: AccountPageWidth);
    }

    [Fact]
    public async Task Account_gift_cards()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var page = await ShopTillPageAsync(store);

        Assert.Contains("New: tested against simulated exchanges only.", page.TextOf("#GiftCardsExperimental"));
        Assert.True(page.Has("#TakeGiftCards[checked]"));
        Assert.Equal("Payers may pay invoices with a Binance Gift Card", page.TextOf("#GiftCardsSwitchLabel"));
        Assert.Equal(3, page.Count("#GiftCards label .form-text"));
        Assert.Equal("Gift cards", page.TextOf("#GiftCardsPageHint a"));
        Assert.Contains("Before you switch this on", page.TextOf("#GiftCardsNotes"));
        Assert.Equal(6, page.Count("#GiftCardsNotes li"));

        GuidePictures.Save("account-gift-cards", page, drop: AllBut("#GiftCards"), width: AccountPageWidth);
    }

    [Fact]
    public async Task Security_saved_key()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var page = await ShopTillPageAsync(store);

        var section = page.Part(".settings-section:has(#TestKey)");
        Assert.Contains("A key is saved:", section.Text);
        // The first four characters of the key and stars, and nothing else of it anywhere on the page.
        Assert.Equal(store.ShopTill.ApiKey[..4] + "***", section.TextOf("#SavedKeyHint"));
        Assert.DoesNotContain(store.ShopTill.ApiKey[..5], page.Html);
        Assert.Contains("Leave the fields below empty to keep it.", section.Text);
        Assert.Null(section.Attribute("#ApiKey", "value"));
        Assert.Null(section.Attribute("#ApiSecret", "value"));
        Assert.Equal("Test key", section.TextOf("#TestKey"));

        GuidePictures.Save("security-saved-key", page, drop: AllBut("h3:has(+ div #TestKey)", ".settings-section:has(#TestKey)"), width: AccountPageWidth);
    }

    /// <summary>
    /// The page of "Shop till", the store's Binance account. Its key only reads, so it sells and sends
    /// nothing, and the merchant lets payers pay with Binance's gift cards there.
    /// </summary>
    private static async Task<RenderedView> ShopTillPageAsync(GuideStore store)
    {
        var host = store.Host;
        var accepting = Accepting(host, "USDT", "USDC");
        await ReadWhatItMayDoAsync(host, store.ShopTill);
        await SaveAsync(host, accepting, store.ShopTill, form => form.TakeGiftCards = true);
        return await PageOfAsync(host, accepting, store.ShopTill);
    }

    /// <summary>
    /// The page of "Online shop", the store's OKX account. Its key may trade and withdraw from the
    /// server's address, and the merchant lets the account sell, send to the main account and pay payouts.
    /// </summary>
    private static async Task<RenderedView> OnlineShopPageAsync(GuideStore store)
    {
        var host = store.Host;
        var accepting = Accepting(host, "USDT", "USDC");
        await ReadWhatItMayDoAsync(host, store.OnlineShop, keyTrades: true, keyWithdraws: true);
        await SaveAsync(host, accepting, store.OnlineShop, form =>
        {
            form.MayTrade = true;
            form.MayWithdraw = true;
            form.PayPayouts = true;
        });
        return await PageOfAsync(host, accepting, store.OnlineShop);
    }
}
