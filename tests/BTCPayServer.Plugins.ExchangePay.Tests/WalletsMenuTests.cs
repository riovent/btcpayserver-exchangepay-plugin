using System.Globalization;
using System.Security.Claims;
using BTCPayServer.Client;
using BTCPayServer.Components.MainNav;
using BTCPayServer.Controllers;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using StoreData = BTCPayServer.Data.StoreData;
using StoreDataExtensions = BTCPayServer.Data.StoreDataExtensions;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The store's exchange accounts in the "Wallets" part of BTCPay Server's menu: what is read for them,
/// how long it is kept, what the lines of the menu show and lead to, and that the pages of an account say
/// what its light says.
/// </summary>
public sealed class WalletsMenuTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-wallets-menu";
    private const string Other = "store-wallets-menu-other";
    private const string S = ExchangePayConstants.DatabaseSchema;
    private const string Nav = "/Views/Shared/ExchangePay/StoreWalletsNav.cshtml";
    private const string Root = "/plugins/" + Store + "/exchangepay";
    /// <summary>The lines of the accounts in the menu, without the lines under them.</summary>
    private const string AccountRows = "li.nav-item:not(.nav-item-sub) > a";
    /// <summary>The lines under the accounts.</summary>
    private const string SubRows = "li.nav-item-sub > a";

    private static StoreData NewStore(TestHost host, string id = Store, params string[] accepted)
    {
        var store = host.Stores.Put(new StoreData { Id = id, StoreName = "Test store" });
        foreach (var asset in accepted)
            StoreAssets.SetAccepted(store, asset, true);
        return store;
    }

    /// <summary>
    /// An account whose list has a line of every kind: two codes for one network, closed deposits, a
    /// network without a code, Lightning, and assets the store treats in every way it can.
    /// </summary>
    private static Task<TestAccount> AddRichAsync(TestHost host, string label = "Front desk", AccountRole role = AccountRole.Receive,
        bool enabled = true) =>
        host.AddAccountAsync(Store, label: label, role: role, enabled: enabled, configure: e => e
            .Offer("USDT", "tron", "TRX", chainName: "Tron (TRC20)", assetName: "TetherUS")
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
        StoreDataExtensions.SetPaymentMethodConfig(store, ExchangePayAssets.GetPaymentMethodId("DAI"), new JObject { ["networks"] = "tron" });
        StoreAssets.SetAccepted(store, "SOL", true);
        StoreAssets.SetAccepted(store, "SOL", false);
        return store;
    }

    /// <summary>The menu's reader with one piece of a test's own.</summary>
    private static WalletsMenu MenuWith(TestHost host, IDbContextFactory<ExchangePayDbContext>? db = null, RemovalState? removal = null) =>
        new(db ?? host.Get<IDbContextFactory<ExchangePayDbContext>>(), host.Get<StoreChanges>(), host.Catalogues, host.Names, host.Assets,
            host.Get<IBackgroundCatalogueReads>(), removal ?? host.Get<RemovalState>(), host.Time, host.Logs.For<WalletsMenu>());

    /// <summary>The menu as it is read now, whatever is kept.</summary>
    private static async Task<WalletsMenuViewModel> FreshAsync(TestHost host, StoreData store)
    {
        host.WalletsMenu.Forget(store.Id);
        var menu = await host.WalletsMenu.ReadAsync(store);
        Assert.NotNull(menu);
        return menu;
    }

    /// <summary>The one account of a store as the menu reads it now.</summary>
    private static async Task<MenuAccount> OneAsync(TestHost host, StoreData store) =>
        Assert.Single((await FreshAsync(host, store)).Accounts);

    /// <summary>A sentence of the menu as an English page shows it.</summary>
    private static string Said(MenuWords words) => string.Format(CultureInfo.InvariantCulture, words.Text, words.Arguments);

    // ---- The lines of an account ------------------------------------------------------------------------------

    [Fact]
    public async Task The_lines_of_an_account_are_the_networks_the_store_uses_as_far_as_the_account_lists_them()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = RichStore(host);
        var account = await AddRichAsync(host);
        var names = await host.Names.GetAsync(Store);

        var shown = await OneAsync(host, store);

        // One line for a network the account lists under two codes, open when one of them is. No line for
        // Lightning, for a network without a code, or for an asset the store does not take: BTC has no
        // settings, DAI's cannot be read, SOL is switched off.
        Assert.Equal(
        [
            ("USDC", "ethereum", MenuLineState.Open),
            ("USDT", "ethereum", MenuLineState.DepositsClosed),
            ("USDT", "tron", MenuLineState.Open),
            ("USDT", "bsc", MenuLineState.NotChosen),
            ("USDT", "ton", MenuLineState.Open)
        ], shown.Lines.Select(line => (line.Asset, line.NetworkId, line.State)));
        // A network is called what the store's pages call it.
        Assert.All(shown.Lines, line => Assert.Equal(names.Network(line.NetworkId), line.NetworkName));
        Assert.Equal("Tron (TRC20)", shown.Lines[2].NetworkName);
        Assert.Equal((account.Id, "Front desk", AccountRole.Receive), (shown.Id, shown.Label, shown.Role));
        Assert.Equal(account.View.ExchangeName, shown.ExchangeName);
        Assert.Equal((AccountState.Fine, MenuLight.Fine, 3, 1, 5), (shown.State, shown.Light, shown.Open, shown.Closed, shown.LinesInAll));
        // A green light does not say that one network is closed, so that network is a line of its own.
        Assert.Equal([("USDT", "ethereum")], shown.ClosedLines.Select(line => (line.Asset, line.NetworkId)));
        Assert.Equal(0, shown.ClosedLeftOut);
        Assert.Equal("No trouble. Networks payers can pay on here: 3. Closed at the exchange now: 1.", Said(MenuTexts.Of(shown)));
    }

    [Theory]
    [InlineData("rich", 3)]
    [InlineData("everything", 7)]
    [InlineData("nothing", 0)]
    public async Task A_line_is_green_exactly_where_the_page_of_the_account_s_assets_says_payers_can_pay(string choice, int open)
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = choice == "rich" ? RichStore(host) : NewStore(host);
        if (choice == "everything")
        {
            foreach (var asset in new[] { "USDT", "USDC", "ETH", "BTC", "DAI", "SOL" })
                StoreAssets.SetAccepted(store, asset, true);
        }
        var working = await AddRichAsync(host, "Working");
        var off = await AddRichAsync(host, "Off", enabled: false);
        var main = await AddRichAsync(host, "Main", AccountRole.Main);
        var refused = await AddRichAsync(host, "Refused");
        await host.AccountMarks.MarkErrorAsync(refused.Id, "The key was refused.", true);
        var names = await host.Names.GetAsync(Store);
        var configured = StoreAssets.Describe(store, host.Assets.All, [], names);

        var menu = await FreshAsync(host, store);

        foreach (var account in new[] { working, off, main, refused })
        {
            var view = await host.Accounts.GetAsync(Store, account.Id);
            Assert.NotNull(view);
            var payable = AccountAssetRowViewModel.Of(view, configured, names)
                .Where(row => row.Use == AccountAssetUse.Payable)
                .Select(row => (row.Asset, row.NetworkId)).Distinct().Order().ToArray();
            var inMenu = Assert.Single(menu.Accounts, a => a.Id == account.Id);
            var green = inMenu.Lines.Where(line => line.Light == MenuLight.Fine).Select(line => (line.Asset, line.NetworkId)).Order().ToArray();
            Assert.Equal(payable, green);
            Assert.Equal(payable.Length, inMenu.Open);
            // Every line of the account is in the menu here: nothing was left out for want of room.
            Assert.Equal(inMenu.LinesInAll, inMenu.Lines.Count);
        }
        // Not a comparison of nothing with nothing.
        Assert.Equal(open, menu.Accounts[0].Open);
        Assert.All(menu.Accounts.Skip(1), account => Assert.Equal(0, account.Open));
        // An account that is off or refused keeps its lines, with the reason; a main account has none.
        Assert.Equal(menu.Accounts[0].LinesInAll, menu.Accounts[1].LinesInAll);
        Assert.All(menu.Accounts[1].Lines, line => Assert.Equal(MenuLineState.AccountOff, line.State));
        Assert.Empty(menu.Accounts[2].Lines);
        Assert.All(menu.Accounts[3].Lines, line => Assert.Contains(line.State, new[] { MenuLineState.KeyRefused, MenuLineState.NotChosen }));
    }

    [Fact]
    public async Task An_account_with_more_networks_than_fit_keeps_the_ones_somebody_has_to_look_at()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: ["USDT", "USDC", "BTC", "ETH"]);
        StoreAssets.SetNetworks(store, "USDC", ["ethereum", "tron", "bsc"]);
        var account = await host.AddAccountAsync(Store, label: "Wide", configure: e => e
            .Offer("BTC", "bitcoin", "BTC")
            .Offer("ETH", "ethereum", "ETH")
            .Offer("USDC", "ethereum", "ERC20")
            .Offer("USDC", "tron", "TRX")
            .Offer("USDC", "bsc", "BSC")
            .Offer("USDC", "solana", "SOL")
            .Offer("USDT", "ethereum", "ETH")
            .Offer("USDT", "tron", "TRX")
            .Offer("USDT", "bsc", "BSC")
            .Offer("USDT", "ton", "TON", depositEnabled: false));

        var shown = await OneAsync(host, store);

        // Ten lines, and room for eight. The closed one stays though it is the last; what goes is the one
        // the store does not use and the last of the open ones. What is counted is counted over all of them.
        Assert.Equal((10, 8, 1), (shown.LinesInAll, shown.Open, shown.Closed));
        Assert.Equal(
        [
            ("BTC", "bitcoin", MenuLineState.Open), ("ETH", "ethereum", MenuLineState.Open),
            ("USDC", "ethereum", MenuLineState.Open), ("USDC", "tron", MenuLineState.Open), ("USDC", "bsc", MenuLineState.Open),
            ("USDT", "ethereum", MenuLineState.Open), ("USDT", "tron", MenuLineState.Open), ("USDT", "ton", MenuLineState.DepositsClosed)
        ], shown.Lines.Select(line => (line.Asset, line.NetworkId, line.State)));
        Assert.Equal(WalletsMenuViewModel.MostLines, shown.Lines.Count);

        // The menu of its page has those eight, and the way to all of them.
        var nav = await ShowAsync(host.WalletsMenu, store, account.Id, ExchangePayConstants.AccountNavItemId(account.Id));
        var under = nav.Parts(SubRows);
        Assert.Equal(WalletsMenuViewModel.MostLines + 1, under.Count);
        Assert.Equal("disabled", under[7].Attribute("data-light"));
        Assert.Equal("Assets and networks", Label(under[8]));
    }

    // ---- The light of an account ------------------------------------------------------------------------------

    [Fact]
    public async Task Each_account_gets_the_light_of_what_the_server_noted_on_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        await host.AddAccountAsync(Store, label: "Fine");
        await host.AddAccountAsync(Store, "okx", label: "Off", enabled: false);
        var refused = await host.AddAccountAsync(Store, "bybit", label: "Refused");
        await host.AccountMarks.MarkErrorAsync(refused.Id, "The key was refused.", true);
        var money = await host.AddAccountAsync(Store, "kucoin", label: "Money key");
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"MoneyKeyRefusedAt\" = now() WHERE \"Id\" = '{money.Id}'");
        var failing = await host.AddAccountAsync(Store, "gate", label: "Failing");
        await host.AccountMarks.MarkErrorAsync(failing.Id, "The exchange did not answer.", false);
        await host.AddAccountAsync(Store, label: "Closed", configure: e => e.Offer("USDT", "tron", "TRX", depositEnabled: false));
        await host.AddAccountAsync(Store, label: "Nothing", configure: e => e.Offer("BTC", "bitcoin", "BTC"));
        var unread = await host.AddAccountAsync(Store, label: "Unread");
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"CatalogueAt\" = NULL WHERE \"Id\" = '{unread.Id}'");
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"AccountCatalogues\" WHERE \"AccountId\" = '{unread.Id}'");
        await host.AddAccountAsync(Store, "okx", label: "Main", role: AccountRole.Main);

        var menu = await FreshAsync(host, store);

        // In the store's order, each with its state.
        Assert.Equal(
        [
            ("Fine", AccountState.Fine, MenuLight.Fine),
            ("Off", AccountState.SwitchedOff, MenuLight.Off),
            ("Refused", AccountState.KeyRefused, MenuLight.Trouble),
            ("Money key", AccountState.MoneyKeyRefused, MenuLight.Trouble),
            ("Failing", AccountState.CallsFail, MenuLight.Trouble),
            ("Closed", AccountState.DepositsClosed, MenuLight.Trouble),
            ("Nothing", AccountState.NothingToPay, MenuLight.Off),
            ("Unread", AccountState.ListNotRead, MenuLight.Off),
            ("Main", AccountState.Fine, MenuLight.Fine)
        ], menu.Accounts.Select(account => (account.Label, account.State, account.Light)));
        Assert.Equal("No trouble. Networks payers can pay on here: 2.", Said(MenuTexts.Of(menu.Accounts[0])));
        Assert.Equal("No trouble. A main account only receives transfers.", Said(MenuTexts.Of(menu.Accounts[8])));
        Assert.Empty(menu.Accounts[8].Lines);
        // Nothing went wrong while it was read, and the turn it took was given back.
        Assert.Empty(host.Logs.Of<WalletsMenu>());
        Assert.Equal(0, host.Get<RemovalState>().AtWork);
    }

    [Fact]
    public async Task An_exchange_that_stays_silent_turns_the_light_red_at_the_second_failed_read_and_one_that_works_turns_it_back()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        var account = await host.AddAccountAsync(Store, label: "Quiet");
        Assert.Equal((AccountState.Fine, 0), ((await OneAsync(host, store)).State, (await OneAsync(host, store)).BackgroundFailures));

        // The server reads the list by itself when it got old, and the exchange does not answer.
        account.Exchange.NetworksError = new HttpRequestException("connection refused");
        host.Advance(CatalogueRefresher.MaxAge);
        Assert.Equal(1, await host.Refresher.RunOnceAsync());
        // Once is a hiccup: nothing is noted on the account, and its light stays as it was.
        var once = await OneAsync(host, store);
        Assert.Equal((AccountState.Fine, 1), (once.State, once.BackgroundFailures));

        host.Advance(CatalogueRefresher.FirstRetry);
        Assert.Equal(1, await host.Refresher.RunOnceAsync());
        var twice = await OneAsync(host, store);
        Assert.Equal((AccountState.ExchangeSilent, MenuLight.Trouble, 2), (twice.State, twice.Light, twice.BackgroundFailures));
        Assert.Equal("Its assets and networks could not be read the last 2 times.", Said(MenuTexts.Of(twice)));
        // The lines are the ones of the last read that worked.
        Assert.Equal(2, twice.Open);

        // A person has the list read, and the exchange answers: that is newer than what the server remembers.
        account.Exchange.NetworksError = null;
        host.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        var again = Assert.Single((await host.WalletsMenu.ReadAsync(store))!.Accounts);
        Assert.Equal((AccountState.Fine, 2), (again.State, again.BackgroundFailures));

        // The server waits twice as long after a second failure. Its own next read works too, and forgets them.
        host.Advance(CatalogueRefresher.MaxAge);
        Assert.Equal(0, await host.Refresher.RunOnceAsync());
        host.Advance(CatalogueRefresher.FirstRetry);
        Assert.Equal(1, await host.Refresher.RunOnceAsync());
        var after = await OneAsync(host, store);
        Assert.Equal((AccountState.Fine, 0), (after.State, after.BackgroundFailures));
    }

    [Fact]
    public async Task An_error_noted_on_an_account_is_red_until_the_exchange_answers_its_key_again()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        var account = await host.AddAccountAsync(Store);
        host.Advance(TimeSpan.FromMinutes(10));

        await host.AccountMarks.MarkErrorAsync(account.Id, "The exchange did not answer.", false);
        Assert.Equal(AccountState.CallsFail, (await OneAsync(host, store)).State);

        // The list is read, and the exchange answers. The note is not about the list, so it stays, as old news.
        host.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        Assert.NotNull((await host.Accounts.GetAsync(Store, account.Id))!.LastError);
        Assert.Equal(AccountState.Fine, (await OneAsync(host, store)).State);

        // The deposits are read: the note goes.
        host.Advance(TimeSpan.FromMinutes(1));
        await host.AccountMarks.MarkReadAsync(account.AccountKey, host.Now);
        Assert.Null((await host.Accounts.GetAsync(Store, account.Id))!.LastError);
        Assert.Equal(AccountState.Fine, (await OneAsync(host, store)).State);

        // One call fails right after one that worked: the light waits before it turns.
        host.Advance(TimeSpan.FromMinutes(1));
        await host.AccountMarks.MarkErrorAsync(account.Id, "The exchange did not answer.", false);
        Assert.Equal(AccountState.Fine, (await OneAsync(host, store)).State);
        // It still fails minutes later.
        host.Advance(AccountHealth.Grace);
        await host.AccountMarks.MarkErrorAsync(account.Id, "The exchange did not answer.", false);
        var failing = await OneAsync(host, store);
        Assert.Equal((AccountState.CallsFail, MenuLight.Trouble), (failing.State, failing.Light));
        Assert.Equal("A call to the exchange failed, and no read of the account has worked since.", Said(MenuTexts.Of(failing)));
        // And a read that works ends it.
        await host.AccountMarks.MarkReadAsync(account.AccountKey, host.Now);
        Assert.Equal(AccountState.Fine, (await OneAsync(host, store)).State);
    }

    // ---- Whose accounts, and how long what was read is used ---------------------------------------------------

    [Fact]
    public async Task A_store_is_shown_its_own_accounts_and_one_without_accounts_none()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        var other = NewStore(host, Other);
        var empty = NewStore(host, "store-wallets-menu-empty");
        var mine = await host.AddAccountAsync(Store, label: "Mine");
        var theirs = await host.AddAccountAsync(Other, "okx", label: "Theirs");

        Assert.Equal([mine.Id], (await FreshAsync(host, store)).Accounts.Select(a => a.Id));
        Assert.Equal([theirs.Id], (await FreshAsync(host, other)).Accounts.Select(a => a.Id));
        var none = await host.WalletsMenu.ReadAsync(empty);
        Assert.NotNull(none);
        Assert.Equal(empty.Id, none.StoreId);
        Assert.Empty(none.Accounts);
        // No store, no menu.
        Assert.Null(await host.WalletsMenu.ReadAsync(null));
        Assert.Null(await host.WalletsMenu.ReadAsync(new StoreData { Id = " " }));

        // One account, for its own page: only an account of the store is found.
        Assert.Equal("Mine", (await host.WalletsMenu.FindAsync(store, mine.Id))?.Label);
        Assert.Null(await host.WalletsMenu.FindAsync(store, theirs.Id));
        Assert.Null(await host.WalletsMenu.FindAsync(store, null));
        Assert.Null(await host.WalletsMenu.FindAsync(store, ""));
        Assert.Null(await host.WalletsMenu.FindAsync(null, mine.Id));
        Assert.Empty(host.Logs.Of<WalletsMenu>());
    }

    [Fact]
    public async Task What_was_read_is_shown_for_fifteen_seconds_without_a_look_at_the_database_and_no_exchange_is_ever_asked()
    {
        var recording = new RecordingDatabase(database);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(recording));
        var store = NewStore(host, accepted: "USDT");
        var empty = NewStore(host, Other);
        var account = await host.AddAccountAsync(Store, label: "Front desk");
        // The store's names are kept by themselves, for longer: their read is not the menu's.
        await host.Names.GetAsync(Store);
        var asked = (account.Exchange.NetworkCalls, host.Exchanges.Created.Count);
        recording.Clear();

        var first = await host.WalletsMenu.ReadAsync(store);

        // A question about the accounts and one about their lists; the key of an account is not read.
        var sent = recording.Sent;
        Assert.InRange(sent.Count, 1, 3);
        Assert.Contains(sent, statement => statement.Text.Contains("\"Accounts\"", StringComparison.Ordinal));
        Assert.All(sent, statement =>
        {
            Assert.DoesNotContain("\"Credentials\"", statement.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("\"WebhookSecret\"", statement.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("\"WebhookToken\"", statement.Text, StringComparison.Ordinal);
        });
        Assert.DoesNotContain("UPDATE", string.Join('\n', sent.Select(statement => statement.Text)), StringComparison.OrdinalIgnoreCase);
        // A store without accounts costs one question.
        recording.Clear();
        Assert.NotNull(await host.WalletsMenu.ReadAsync(empty));
        Assert.Single(recording.Sent);
        recording.Clear();

        // The account changes without this process being told, as another process of the server would change it.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"Label\" = 'Renamed' WHERE \"Id\" = '{account.Id}'");
        host.Advance(WalletsMenu.Lifetime - TimeSpan.FromSeconds(1));
        Assert.Same(first, await host.WalletsMenu.ReadAsync(store));
        Assert.Same(first, await host.WalletsMenu.ReadAsync(store));
        Assert.Empty(recording.Sent);

        host.Advance(TimeSpan.FromSeconds(1));
        var second = await host.WalletsMenu.ReadAsync(store);
        Assert.Equal("Renamed", Assert.Single(second!.Accounts).Label);
        Assert.Same(second, await host.WalletsMenu.ReadAsync(store));

        // A clock that was set back does not keep an old menu for longer than its time.
        host.Advance(-TimeSpan.FromMinutes(5));
        Assert.NotSame(second, await host.WalletsMenu.ReadAsync(store));

        // None of it asked an exchange anything.
        Assert.Equal(asked, (account.Exchange.NetworkCalls, host.Exchanges.Created.Count));
    }

    [Fact]
    public async Task A_change_of_the_store_s_accounts_their_lists_or_its_settings_shows_at_once()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        NewStore(host, Other);
        var account = await host.AddAccountAsync(Store, label: "Front desk");
        var first = await host.WalletsMenu.ReadAsync(store);
        Assert.Same(first, await host.WalletsMenu.ReadAsync(store));

        // Another store's change leaves it alone.
        await host.AddAccountAsync(Other, "okx");
        Assert.Same(first, await host.WalletsMenu.ReadAsync(store));

        // The account is renamed.
        Assert.True((await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Label = "Counter" })).Ok);
        Assert.Equal("Counter", Assert.Single((await host.WalletsMenu.ReadAsync(store))!.Accounts).Label);

        // The exchange closes a network, and the account is read again.
        account.Exchange.ClearNetworks().Offer("USDT", "tron", "TRX").Offer("USDT", "ethereum", "ETH", depositEnabled: false);
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        var closed = Assert.Single((await host.WalletsMenu.ReadAsync(store))!.Accounts);
        Assert.Equal((AccountState.Fine, 1, 1), (closed.State, closed.Open, closed.Closed));

        // The owner names a network.
        var names = new NameSettings();
        names.Networks["tron"] = new NetworkNameSettings { Name = "Tron for us" };
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, names));
        var named = Assert.Single((await host.WalletsMenu.ReadAsync(store))!.Accounts);
        Assert.Equal("Tron for us", Assert.Single(named.Lines, line => line.NetworkId == "tron").NetworkName);

        // The account is switched off.
        Assert.True((await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Enabled = false })).Ok);
        Assert.Equal(AccountState.SwitchedOff, Assert.Single((await host.WalletsMenu.ReadAsync(store))!.Accounts).State);

        // A second account comes, and the order is turned round.
        var second = await host.AddAccountAsync(Store, "okx", label: "Second");
        Assert.Equal([account.Id, second.Id], (await host.WalletsMenu.ReadAsync(store))!.Accounts.Select(a => a.Id));
        await host.Accounts.ReorderAsync(Store, [second.Id, account.Id]);
        Assert.Equal([second.Id, account.Id], (await host.WalletsMenu.ReadAsync(store))!.Accounts.Select(a => a.Id));

        // The first account is taken away.
        Assert.True((await host.Accounts.DeleteAsync(Store, account.Id)).Ok);
        Assert.Equal([second.Id], (await host.WalletsMenu.ReadAsync(store))!.Accounts.Select(a => a.Id));
    }

    [Fact]
    public async Task Another_choice_of_assets_at_the_store_shows_at_once_though_nobody_tells_the_plugin()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        await host.AddAccountAsync(Store);
        var first = await host.WalletsMenu.ReadAsync(store);
        Assert.Equal([MenuLineState.Open, MenuLineState.Open], Assert.Single(first!.Accounts).Lines.Select(line => line.State));

        // BTCPay Server keeps the choice with the store and saves it on pages of its own.
        StoreAssets.SetNetworks(store, "USDT", ["tron"]);
        var limited = await host.WalletsMenu.ReadAsync(store);
        Assert.Equal([("ethereum", MenuLineState.NotChosen), ("tron", MenuLineState.Open)],
            Assert.Single(limited!.Accounts).Lines.Select(line => (line.NetworkId, line.State)));

        StoreAssets.SetAccepted(store, "USDT", false);
        var none = await host.WalletsMenu.ReadAsync(store);
        Assert.Equal(AccountState.NothingToPay, Assert.Single(none!.Accounts).State);

        // The same choice read by another request is the same choice: what is kept is used.
        var sameChoice = new StoreData { Id = Store, StoreName = "Test store", DerivationStrategies = store.DerivationStrategies, StoreBlob = store.StoreBlob };
        Assert.Same(none, await host.WalletsMenu.ReadAsync(sameChoice));
        Assert.Same(none, await host.WalletsMenu.ReadAsync(store));
    }

    [Fact]
    public async Task No_more_than_a_fixed_number_of_stores_is_kept_and_what_ran_out_goes_first()
    {
        await using var host = await TestHost.CreateAsync(database);
        var menu = host.WalletsMenu;
        var made = 0;
        async Task ReadNewAsync(int stores)
        {
            for (var i = 0; i < stores; i++)
                Assert.NotNull(await menu.ReadAsync(new StoreData { Id = $"store-kept-{made++}" }));
        }

        await ReadNewAsync(WalletsMenu.MostKept);
        Assert.Equal(WalletsMenu.MostKept, menu.KeptCount);
        // One more in the same moment: none has run out, so all of them go.
        await ReadNewAsync(1);
        Assert.Equal(1, menu.KeptCount);

        // Some are older than the others when the room runs out: only those go.
        await ReadNewAsync(99);
        host.Advance(TimeSpan.FromSeconds(10));
        await ReadNewAsync(WalletsMenu.MostKept - 100);
        Assert.Equal(WalletsMenu.MostKept, menu.KeptCount);
        host.Advance(WalletsMenu.Lifetime - TimeSpan.FromSeconds(10));
        await ReadNewAsync(1);
        Assert.Equal(WalletsMenu.MostKept - 100 + 1, menu.KeptCount);
    }

    // ---- A menu that cannot be read ---------------------------------------------------------------------------

    /// <summary>A database that must not be opened, and counts how often it was.</summary>
    private sealed class NoDatabase : IDbContextFactory<ExchangePayDbContext>
    {
        public const string Words = "The database was opened.";

        public int Opened { get; private set; }

        public ExchangePayDbContext CreateDbContext()
        {
            Opened++;
            throw new InvalidOperationException(Words);
        }
    }

    /// <summary>The server's database, with a look of a test's own each time it is opened.</summary>
    private sealed class Watched(IDbContextFactory<ExchangePayDbContext> inner, Action opened) : IDbContextFactory<ExchangePayDbContext>
    {
        public ExchangePayDbContext CreateDbContext()
        {
            opened();
            return inner.CreateDbContext();
        }
    }

    /// <summary>A database that gives up with the error of a test.</summary>
    private sealed class GivesUp(Exception error) : IDbContextFactory<ExchangePayDbContext>
    {
        public ExchangePayDbContext CreateDbContext() => throw error;
    }

    private static void Logged(TestHost host, string store, string error, int times = 1)
    {
        var lines = host.Logs.Of<WalletsMenu>();
        Assert.Equal(times, lines.Count);
        Assert.All(lines, line =>
        {
            Assert.Equal(LogLevel.Warning, line.Level);
            Assert.Equal($"Store {store}: its exchange accounts could not be read for the menu ({error})", line.Message);
            // The error itself is not handed to the log: its text and its stack stay out.
            Assert.Null(line.Exception);
        });
    }

    [Fact]
    public async Task A_read_that_fails_gives_no_menu_and_a_line_in_the_log_and_is_not_tried_again_before_its_time_is_over()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        var account = await host.AddAccountAsync(Store);
        var broken = new NoDatabase();
        var menu = MenuWith(host, broken);

        // BTCPay Server takes an exception that leaves a page with a plugin in its stack as the plugin's crash.
        Assert.Null(await menu.ReadAsync(store));

        Logged(host, Store, nameof(InvalidOperationException));
        Assert.DoesNotContain(NoDatabase.Words, host.Logs.Everything, StringComparison.Ordinal);
        Assert.Equal(1, broken.Opened);
        Assert.Equal(0, host.Get<RemovalState>().AtWork);

        // The menu is on every page: a database that is down is not asked by each of them.
        Assert.Null(await menu.ReadAsync(store));
        Assert.Null(await menu.FindAsync(store, account.Id));
        host.Advance(WalletsMenu.Lifetime - TimeSpan.FromSeconds(1));
        Assert.Null(await menu.ReadAsync(store));
        Assert.Equal(1, broken.Opened);
        Logged(host, Store, nameof(InvalidOperationException));

        host.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(await menu.ReadAsync(store));
        Assert.Equal(2, broken.Opened);
        Logged(host, Store, nameof(InvalidOperationException), times: 2);
        // Another store is asked about by itself.
        Assert.Null(await menu.ReadAsync(new StoreData { Id = Other }));
        Assert.Equal(3, broken.Opened);
    }

    [Fact]
    public async Task While_the_plugin_s_data_is_removed_no_menu_is_read_and_none_that_was_kept_is_shown()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        await host.AddAccountAsync(Store);
        var removal = new RemovalState();
        var menu = MenuWith(host, removal: removal);
        Assert.NotNull(await menu.ReadAsync(store));
        var closed = new NoDatabase();
        var unread = MenuWith(host, closed, removal);

        removal.Begin();

        Assert.Null(await menu.ReadAsync(store));
        Assert.Null(await unread.ReadAsync(store));
        Assert.Null(await unread.FindAsync(store, "anything"));
        Assert.Equal(0, closed.Opened);
        Assert.Empty(host.Logs.Of<WalletsMenu>());
    }

    [Fact]
    public async Task A_menu_is_read_in_a_turn_the_removal_waits_for_and_one_read_while_the_store_changed_is_not_kept()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        await host.AddAccountAsync(Store, label: "Front desk");
        var removal = new RemovalState();
        var atWork = new List<int>();
        var changesToCome = 0;
        WalletsMenu? menu = null;
        menu = MenuWith(host, new Watched(host.Get<IDbContextFactory<ExchangePayDbContext>>(), () =>
        {
            atWork.Add(removal.AtWork);
            if (changesToCome-- > 0)
                menu!.Forget(Store);
        }), removal);

        var first = await menu.ReadAsync(store);

        // The database is opened once, inside a turn, and the turn is given back.
        Assert.Equal([1], atWork);
        Assert.Equal(0, removal.AtWork);
        Assert.Equal(1, menu.KeptCount);
        Assert.Same(first, await menu.ReadAsync(store));
        Assert.Equal([1], atWork);

        // The store changes while its menu is read: who asked gets what was read, and nobody after them does.
        menu.Forget(Store);
        changesToCome = 1;
        var during = await menu.ReadAsync(store);
        Assert.NotNull(during);
        Assert.Equal(0, menu.KeptCount);
        var after = await menu.ReadAsync(store);
        Assert.NotSame(during, after);
        Assert.Equal(1, menu.KeptCount);
        Assert.Same(after, await menu.ReadAsync(store));
        Assert.Equal([1, 1, 1], atWork);
        Assert.Empty(host.Logs.Of<WalletsMenu>());
    }

    [Fact]
    public async Task A_visitor_who_left_gets_no_menu_and_nothing_is_logged_or_kept()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        var menu = MenuWith(host, new GivesUp(new OperationCanceledException("The request was given up.")));
        using var left = new CancellationTokenSource();
        await left.CancelAsync();

        Assert.Null(await menu.ReadAsync(store, left.Token));

        Assert.Empty(host.Logs.Of<WalletsMenu>());
        Assert.Equal(0, menu.KeptCount);
        Assert.Equal(0, host.Get<RemovalState>().AtWork);

        // The database gives up by itself while the visitor is still there: a failed read like any other.
        Assert.Null(await menu.ReadAsync(store));
        Logged(host, Store, nameof(OperationCanceledException));
        Assert.Equal(1, menu.KeptCount);
    }

    [Fact]
    public async Task What_keeps_something_about_a_store_is_told_of_every_change_of_its_accounts_lists_and_settings()
    {
        await using var host = await TestHost.CreateAsync(database);
        NewStore(host);
        NewStore(host, Other);
        var changes = new StoreChanges(host.Accounts, host.Get<CatalogueReader>(), host.Settings);
        var told = new List<string>();
        changes.Changed += told.Add;

        var account = await host.AddAccountAsync(Store);
        Assert.Contains(Store, told);
        told.Clear();
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        Assert.Contains(Store, told);
        told.Clear();
        // A list the server reads by itself is stored by the reader, and no account service says a word about it.
        Assert.Null(await host.Get<CatalogueReader>().ReadAsync(account.Id));
        Assert.Equal([Store], told);
        told.Clear();
        await host.SaveSettingsAsync(Store, settings => settings.CatalogueMaxAgeMinutes = 45);
        Assert.Contains(Store, told);
        told.Clear();
        await host.AddAccountAsync(Other, "okx");
        Assert.NotEmpty(told);
        Assert.All(told, store => Assert.Equal(Other, store));
        told.Clear();

        // Taken back, it hears nothing more.
        changes.Dispose();
        await host.SaveSettingsAsync(Store, settings => settings.CatalogueMaxAgeMinutes = 50);
        Assert.Null(await host.Get<CatalogueReader>().ReadAsync(account.Id));
        Assert.True((await host.Accounts.DeleteAsync(Store, account.Id)).Ok);
        Assert.Empty(told);
    }

    // ---- The lines in BTCPay Server's menu --------------------------------------------------------------------

    /// <summary>A request of somebody who is signed in, at a page of a store, as BTCPay Server's routing leaves it.</summary>
    private static DefaultHttpContext At(string store, string? accountId = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("pay.example");
        http.Request.RouteValues["storeId"] = store;
        if (accountId is not null)
            http.Request.RouteValues["accountId"] = accountId;
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-menu")], "Test"));
        return http;
    }

    /// <summary>
    /// Renders the plugin's lines the way BTCPay Server's menu does: as a partial with the menu's own model,
    /// on the store's dashboard, or on the page of an account when one is named.
    /// </summary>
    /// <param name="activePage">The line the page asked to have marked.</param>
    private static async Task<RenderedView> ShowAsync(WalletsMenu menu, StoreData? store, string? openAccount = null, string? activePage = null,
        string[]? refused = null)
    {
        using var renderer = new ViewRenderer(services => services.AddSingleton(menu));
        var http = At(store?.Id ?? Store, openAccount);
        ViewRenderer.Refuse(http, refused ?? []);
        var model = new MainNavViewModel { Store = store! };
        return openAccount is null
            ? await renderer.RenderOnAsync(http, typeof(UIStoresController), nameof(UIStoresController.Dashboard), Nav, model, activePage)
            : await renderer.RenderOnAsync(http, typeof(UIExchangePayAccountsController), nameof(UIExchangePayAccountsController.EditAccount), Nav,
                model, activePage);
    }

    /// <summary>What a line of the menu is called, without the words behind its light.</summary>
    private static string Label(RenderedView row) => row.TextOf("span:not(.btcpay-status):not(.visually-hidden)");

    private static string[] Classes(RenderedView row) => (row.Attribute("class") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public async Task Every_account_is_a_line_with_its_light_its_name_and_the_way_to_its_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        var fine = await host.AddAccountAsync(Store, label: "Front desk");
        var off = await host.AddAccountAsync(Store, "okx", label: "Spare", enabled: false);
        var refused = await host.AddAccountAsync(Store, "bybit", label: "Old key");
        await host.AccountMarks.MarkErrorAsync(refused.Id, "The key was refused.", true);
        var accounts = new[] { fine, off, refused };

        var nav = await ShowAsync(host.WalletsMenu, store);

        var rows = nav.Parts(AccountRows);
        Assert.Equal(["Front desk", "Spare", "Old key"], rows.Select(Label));
        // BTCPay Server's own lights: green, grey, red.
        Assert.Equal(["enabled", "pending", "disabled"], rows.Select(row => row.Attribute("data-light")));
        Assert.Equal(
        [
            "me-2 btcpay-status btcpay-status--enabled", "me-2 btcpay-status btcpay-status--pending", "me-2 btcpay-status btcpay-status--disabled"
        ], rows.Select(row => row.Attribute("span.btcpay-status", "class")));
        Assert.Equal(accounts.Select(account => $"{Root}/accounts/{account.Id}"), rows.Select(row => row.Attribute("href")));
        Assert.Equal(accounts.Select(account => $"menu-item-ExchangePay-Account-{account.Id}"), rows.Select(row => row.Attribute("id")));
        // The words behind a light show when the pointer rests on the line, and are read out to who cannot see it.
        string[] words =
        [
            "No trouble. Networks payers can pay on here: 2.",
            "Switched off.",
            "Its key does not work: the exchange refused it, or the stored key can't be read on this server. Check the key and enter it again on the account's page."
        ];
        Assert.Equal(words, rows.Select(row => row.Attribute("title")));
        Assert.Equal(words, rows.Select(row => row.TextOf("span.visually-hidden")));
        // They look like the lines of BTCPay Server's own wallets, and none is marked: no page of an account is open.
        Assert.All(rows, row => Assert.Contains("nav-link", Classes(row)));
        Assert.All(rows, row => Assert.DoesNotContain("active", Classes(row)));
        Assert.Equal(3, nav.Count("li.nav-item"));
        Assert.Equal(0, nav.Count(SubRows));
        Assert.Empty(nav.DeadEnds);
    }

    [Fact]
    public async Task Under_a_green_account_stand_the_networks_that_are_closed_at_the_exchange()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = RichStore(host);
        var account = await AddRichAsync(host);
        var names = await host.Names.GetAsync(Store);

        var nav = await ShowAsync(host.WalletsMenu, store);

        Assert.Equal("enabled", nav.Attribute(AccountRows, "data-light"));
        var closed = Assert.Single(nav.Parts(SubRows));
        Assert.Equal($"USDT · {names.Network("ethereum")}", Label(closed));
        Assert.Equal("disabled", closed.Attribute("data-light"));
        Assert.Equal("me-2 btcpay-status btcpay-status--disabled", closed.Attribute("span.btcpay-status", "class"));
        var reason = $"The exchange takes no USDT deposits on {names.Network("ethereum")} now.";
        Assert.Equal(reason, closed.Attribute("title"));
        Assert.Equal(reason, closed.TextOf("span.visually-hidden"));
        // It leads to the account's assets and networks, narrowed to that line.
        var address = ListAddresses.Of(closed.Attribute("href"));
        Assert.Equal($"{Root}/accounts/{account.Id}/assets", address.Path);
        Assert.Equal([("asset", "USDT"), ("network", "ethereum")], address.Query.OrderBy(pair => pair.Key).Select(pair => (pair.Key, pair.Value)));
        var controller = Accounts(host, store);
        var page = Pages.Model<AccountAssetsViewModel>(await controller.AccountAssets(account.Id, asset: address.Query["asset"], network: address.Query["network"]));
        Assert.Equal(["USDT/ETH"], page.Rows.Select(row => row.Key));
        Assert.Empty(nav.DeadEnds);
    }

    [Fact]
    public async Task More_closed_networks_than_fit_under_an_account_are_counted_in_a_line_of_their_own()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: ["USDT", "USDC"]);
        var crowded = await host.AddAccountAsync(Store, label: "Crowded", configure: e => e
            .Offer("USDT", "tron", "TRX")
            .Offer("USDT", "ethereum", "ETH", depositEnabled: false)
            .Offer("USDT", "ton", "TON", depositEnabled: false)
            .Offer("USDC", "ethereum", "ERC20", depositEnabled: false)
            .Offer("USDC", "tron", "TRX", depositEnabled: false)
            .Offer("USDC", "bsc", "BSC", depositEnabled: false));
        var nearly = await host.AddAccountAsync(Store, "okx", label: "Nearly", configure: e => e
            .Offer("USDT", "tron", "TRX")
            .Offer("USDT", "ethereum", "ETH", depositEnabled: false)
            .Offer("USDC", "ethereum", "ERC20", depositEnabled: false)
            .Offer("USDC", "tron", "TRX", depositEnabled: false)
            .Offer("USDC", "bsc", "BSC", depositEnabled: false));
        var names = await host.Names.GetAsync(Store);

        var nav = await ShowAsync(host.WalletsMenu, store);

        // Each account, then the first three of its closed networks, then how many more there are.
        string[] firstThree = [$"USDC · {names.Network("ethereum")}", $"USDC · {names.Network("tron")}", $"USDC · {names.Network("bsc")}"];
        Assert.Equal(["Crowded", .. firstThree, "2 more closed", "Nearly", .. firstThree, "1 more closed"], nav.Parts("li > a").Select(Label));
        var more = nav.Parts(SubRows).Where(row => Label(row).EndsWith("more closed", StringComparison.Ordinal)).ToArray();
        Assert.Equal(["disabled", "disabled"], more.Select(row => row.Attribute("data-light")));
        Assert.Equal(
        [
            "The exchange takes no deposits now on 2 more networks the store uses here.",
            "The exchange takes no deposits now on one more network the store uses here."
        ], more.Select(row => row.Attribute("title")));
        // They lead to the account's whole list.
        Assert.Equal(new[] { crowded, nearly }.Select(account => $"{Root}/accounts/{account.Id}/assets"), more.Select(row => row.Attribute("href")));
        Assert.Empty(nav.DeadEnds);
    }

    [Fact]
    public async Task Under_the_account_whose_page_is_open_stand_all_its_networks_and_its_line_is_marked()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = RichStore(host);
        var account = await AddRichAsync(host);
        var second = await host.AddAccountAsync(Store, "okx", label: "Second");
        var foreign = await host.AddAccountAsync(Other, "okx", label: "Somebody else's");
        var names = await host.Names.GetAsync(Store);
        string[] lines =
        [
            $"USDC · {names.Network("ethereum")}", $"USDT · {names.Network("ethereum")}", $"USDT · {names.Network("tron")}",
            $"USDT · {names.Network("bsc")}", $"USDT · {names.Network("ton")}"
        ];

        // The account's own page.
        var nav = await ShowAsync(host.WalletsMenu, store, account.Id, ExchangePayConstants.AccountNavItemId(account.Id));

        Assert.Equal(["Front desk", .. lines, "Assets and networks", "Second"], nav.Parts("li > a").Select(Label));
        var rows = nav.Parts(AccountRows);
        Assert.Contains("active", Classes(rows[0]));
        Assert.DoesNotContain("active", Classes(rows[1]));
        var under = nav.Parts(SubRows);
        Assert.Equal(["enabled", "disabled", "enabled", "pending", "enabled", null], under.Select(row => row.Attribute("data-light")));
        Assert.Equal(
        [
            $"Payers can pay USDC on {names.Network("ethereum")} here.",
            $"The exchange takes no USDT deposits on {names.Network("ethereum")} now.",
            $"Payers can pay USDT on {names.Network("tron")} here.",
            $"The store does not accept USDT on {names.Network("bsc")}.",
            $"Payers can pay USDT on {names.Network("ton")} here."
        ], under.Take(5).Select(row => row.Attribute("title")));
        Assert.Equal(new[] { ("USDC", "ethereum"), ("USDT", "ethereum"), ("USDT", "tron"), ("USDT", "bsc"), ("USDT", "ton") },
            under.Take(5).Select(row => ListAddresses.Of(row.Attribute("href"))).Select(address => (address.Query["asset"], address.Query["network"])));
        var all = under[5];
        Assert.Equal(($"{Root}/accounts/{account.Id}/assets", $"menu-item-ExchangePay-Assets-{account.Id}"), (all.Attribute("href"), all.Attribute("id")));
        Assert.DoesNotContain("active", Classes(all));
        Assert.Empty(nav.DeadEnds);

        // The page of its assets and networks marks that line, not the account's.
        var onAssets = await ShowAsync(host.WalletsMenu, store, account.Id, ExchangePayConstants.AccountAssetsNavItemId(account.Id));
        Assert.Equal(["Front desk", .. lines, "Assets and networks", "Second"], onAssets.Parts("li > a").Select(Label));
        Assert.DoesNotContain("active", Classes(onAssets.Parts(AccountRows)[0]));
        Assert.Contains("active", Classes(onAssets.Parts(SubRows)[5]));

        // The page of the other account: that one is open, and the first shows what its green light does not say.
        var onSecond = await ShowAsync(host.WalletsMenu, store, second.Id, ExchangePayConstants.AccountNavItemId(second.Id));
        Assert.Equal(
        [
            "Front desk", $"USDT · {names.Network("ethereum")}",
            "Second", $"USDT · {names.Network("ethereum")}", $"USDT · {names.Network("tron")}", "Assets and networks"
        ], onSecond.Parts("li > a").Select(Label));
        Assert.Contains("active", Classes(onSecond.Parts(AccountRows)[1]));

        // An address that names another store's account opens none here.
        var elsewhere = await ShowAsync(host.WalletsMenu, store, foreign.Id, ExchangePayConstants.AccountNavItemId(foreign.Id));
        Assert.Equal(["Front desk", $"USDT · {names.Network("ethereum")}", "Second"], elsewhere.Parts("li > a").Select(Label));
        Assert.All(elsewhere.Parts("li > a"), row => Assert.DoesNotContain("active", Classes(row)));
    }

    [Fact]
    public async Task A_store_with_more_accounts_than_fit_gets_a_line_that_leads_to_all_of_them()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        var accounts = new List<TestAccount>();
        for (var i = 1; i <= 10; i++)
            accounts.Add(await host.AddAccountAsync(Store, label: $"Account {i:D2}"));
        await host.AccountMarks.MarkErrorAsync(accounts[9].Id, "The key was refused.", true);

        var nav = await ShowAsync(host.WalletsMenu, store);

        // What somebody has to look at stays in sight: the last account is in trouble, so two others make room.
        Assert.Equal(
        [
            "Account 01", "Account 02", "Account 03", "Account 04", "Account 05", "Account 06", "Account 07", "Account 10",
            "All exchange accounts (10)"
        ], nav.Parts("li > a").Select(Label));
        var all = nav.Part("#menu-item-ExchangePay-Accounts");
        Assert.Equal($"{Root}/accounts", all.Attribute("href"));
        Assert.Equal(("enabled", "No trouble with the accounts that are not shown here."), (all.Attribute("data-light"), all.Attribute("title")));
        Assert.Contains("nav-link", Classes(all));
        Assert.Empty(nav.DeadEnds);

        // The account whose page is open is always among them.
        var onNinth = await ShowAsync(host.WalletsMenu, store, accounts[8].Id, ExchangePayConstants.AccountNavItemId(accounts[8].Id));
        Assert.Equal(
        [
            "Account 01", "Account 02", "Account 03", "Account 04", "Account 05", "Account 06",
            "Account 09", "USDT · Ethereum (ERC20)", "USDT · Tron (TRC20)", "Assets and networks", "Account 10",
            "All exchange accounts (10)"
        ], onNinth.Parts("li > a").Select(Label));

        // An account in trouble that has no room turns the last line red.
        await host.AccountMarks.MarkErrorAsync(accounts[8].Id, "The exchange did not answer.", false);
        for (var i = 0; i < 8; i++)
            await host.AccountMarks.MarkErrorAsync(accounts[i].Id, "The key was refused.", true);
        host.WalletsMenu.Forget(Store);
        var crowded = await ShowAsync(host.WalletsMenu, store);
        Assert.Equal(
        [
            "Account 01", "Account 02", "Account 03", "Account 04", "Account 05", "Account 06", "Account 07", "Account 08",
            "All exchange accounts (10)"
        ], crowded.Parts("li > a").Select(Label));
        var rest = crowded.Part("#menu-item-ExchangePay-Accounts");
        Assert.Equal(("disabled", "An account that is not shown here is in trouble."), (rest.Attribute("data-light"), rest.Attribute("title")));
    }

    [Fact]
    public async Task Somebody_who_may_not_change_the_store_s_settings_sees_no_line_and_nothing_is_read_for_them()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        await host.AddAccountAsync(Store);
        var counted = new NoDatabase();

        var nav = await ShowAsync(MenuWith(host, counted), store, refused: [Policies.CanModifyStoreSettings]);

        Assert.Equal("", nav.Html.Trim());
        Assert.Equal(0, counted.Opened);
        Assert.Empty(host.Logs.Of<WalletsMenu>());
        // Another permission that is refused changes nothing, and the same reader is asked for who may.
        var allowed = await ShowAsync(host.WalletsMenu, store, refused: [Policies.CanModifyServerSettings]);
        Assert.Equal(1, allowed.Count(AccountRows));
        await ShowAsync(MenuWith(host, counted), store);
        Assert.Equal(1, counted.Opened);
    }

    [Fact]
    public async Task A_store_without_an_exchange_account_has_one_grey_line_that_leads_to_where_one_is_added()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        var empty = NewStore(host, Other);
        var account = await host.AddAccountAsync(Store);

        var nav = await ShowAsync(host.WalletsMenu, empty);

        // As BTCPay Server's own wallets have a grey line while they are not set up.
        var row = Assert.Single(nav.Parts("li > a"));
        Assert.Equal("Exchange accounts", Label(row));
        Assert.Equal(("pending", "me-2 btcpay-status btcpay-status--pending"), (row.Attribute("data-light"), row.Attribute("span.btcpay-status", "class")));
        Assert.Equal($"/plugins/{Other}/exchangepay/accounts", row.Attribute("href"));
        Assert.Equal("menu-item-ExchangePay-Accounts", row.Attribute("id"));
        Assert.Equal("The store has no exchange account yet. Add one to be paid into it.", row.Attribute("title"));
        Assert.Equal(row.Attribute("title"), row.TextOf("span.visually-hidden"));
        Assert.Contains("nav-link", Classes(row));
        Assert.Equal(0, nav.Count(SubRows));
        Assert.Empty(nav.DeadEnds);
        // It is for the people the accounts' lines are for.
        Assert.Equal("", (await ShowAsync(host.WalletsMenu, empty, refused: [Policies.CanModifyStoreSettings])).Html.Trim());

        // With its first account the line makes room for the account's, and comes back when the last one goes.
        await host.AddAccountAsync(Other, "okx", label: "First");
        Assert.Equal(["First"], (await ShowAsync(host.WalletsMenu, empty)).Parts("li > a").Select(Label));
        Assert.True((await host.Accounts.DeleteAsync(Store, account.Id)).Ok);
        Assert.Equal(["Exchange accounts"], (await ShowAsync(host.WalletsMenu, store)).Parts("li > a").Select(Label));
    }

    [Fact]
    public async Task Where_nothing_can_be_read_nothing_is_written_and_no_page_fails()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        await host.AddAccountAsync(Store);

        // A page without a store, and a menu without a model.
        Assert.Equal("", (await ShowAsync(host.WalletsMenu, null)).Html.Trim());
        using (var renderer = new ViewRenderer(services => services.AddSingleton(host.WalletsMenu)))
        {
            var nobody = await renderer.RenderOnAsync(At(Store), typeof(UIStoresController), nameof(UIStoresController.Dashboard), Nav, null);
            Assert.Equal("", nobody.Html.Trim());
        }
        Assert.Empty(host.Logs.Of<WalletsMenu>());

        // Accounts that cannot be read: the menu comes without the plugin's lines, and the log says why.
        Assert.Equal("", (await ShowAsync(MenuWith(host, new NoDatabase()), store)).Html.Trim());
        Logged(host, Store, nameof(InvalidOperationException));

        // The plugin's data is being removed.
        var removal = new RemovalState();
        removal.Begin();
        Assert.Equal("", (await ShowAsync(MenuWith(host, removal: removal), store)).Html.Trim());
        Logged(host, Store, nameof(InvalidOperationException));

        // And with all in order the same store has its line.
        Assert.Equal(1, (await ShowAsync(host.WalletsMenu, store)).Count(AccountRows));
    }

    [Fact]
    public async Task A_name_somebody_gave_an_account_is_written_as_text()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        const string label = "<b>Shop</b> & \"Co\" <script>alert(1)</script>";
        await host.AddAccountAsync(Store, label: label);

        var nav = await ShowAsync(host.WalletsMenu, store);

        Assert.Equal(label, Label(nav.Part(AccountRows)));
        Assert.DoesNotContain("<b>", nav.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", nav.Html, StringComparison.OrdinalIgnoreCase);
        Assert.False(nav.Has("script"));
    }

    // ---- The pages of an account ------------------------------------------------------------------------------

    private static UIExchangePayAccountsController Accounts(TestHost host, StoreData store) =>
        Pages.Arm(new UIExchangePayAccountsController(host.Accounts, host.Settings, host.Assets, host.Names, host.WalletsMenu, new PlainLocalizer()),
            store.Id, store);

    private static async Task<RenderedView> AccountPageAsync(TestHost host, StoreData store, string accountId)
    {
        var controller = Accounts(host, store);
        return await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.EditAccount), await controller.EditAccount(accountId));
    }

    [Fact]
    public async Task The_page_of_an_account_says_what_its_light_in_the_menu_says_and_never_something_older()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        var account = await host.AddAccountAsync(Store, label: "Front desk");

        var page = await AccountPageAsync(host, store, account.Id);

        Assert.Equal("enabled", page.Attribute("#AccountLight", "data-light"));
        Assert.Equal("No trouble. Networks payers can pay on here: 2.", page.TextOf("#AccountLight"));
        Assert.True(page.Has("#AccountLight span.btcpay-status.btcpay-status--enabled"));
        var inMenu = await host.WalletsMenu.FindAsync(store, account.Id);
        Assert.Equal(Said(MenuTexts.Of(inMenu!)), page.TextOf("#AccountLight"));

        // A call to the exchange fails, and nobody is told. The page reads the account anew all the same.
        await host.AccountMarks.MarkErrorAsync(account.Id, "The exchange did not answer.", false);
        page = await AccountPageAsync(host, store, account.Id);
        Assert.Equal("disabled", page.Attribute("#AccountLight", "data-light"));
        Assert.Equal("A call to the exchange failed, and no read of the account has worked since.", page.TextOf("#AccountLight"));
        Assert.True(page.Has("#AccountLight span.btcpay-status.btcpay-status--disabled"));
        // The menu that is drawn with the page says the same.
        var nav = await ShowAsync(host.WalletsMenu, store, account.Id, page.ActivePage);
        Assert.Equal("disabled", nav.Attribute(AccountRows, "data-light"));
        Assert.Equal(page.TextOf("#AccountLight"), nav.Attribute(AccountRows, "title"));
        Assert.Contains("active", Classes(nav.Part(AccountRows)));

        // The form for a new account has no light: there is no account yet.
        var controller = Accounts(host, store);
        var blank = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.NewAccount), controller.NewAccount("binance"));
        Assert.False(blank.Has("#AccountLight"));
    }

    [Fact]
    public async Task Each_page_of_an_account_asks_for_its_own_line_of_the_menu_to_be_marked()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        var account = await host.AddAccountAsync(Store, label: "Front desk");
        var controller = Accounts(host, store);
        var own = Pages.Arm(new UIExchangePayOwnSettingsController(host.Settings, host.Accounts, host.Get<SettlementLedger>(), host.Assets,
            new PlainLocalizer()), Store, store);

        var account_ = await AccountPageAsync(host, store, account.Id);
        var assets = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.AccountAssets),
            await controller.AccountAssets(account.Id));
        var ownOfAccount = await ViewRenderer.Default.RenderAsync(own, nameof(UIExchangePayOwnSettingsController.AccountSettings),
            await own.AccountSettings(account.Id));
        var ownOfExchange = await ViewRenderer.Default.RenderAsync(own, nameof(UIExchangePayOwnSettingsController.ExchangeSettings),
            await own.ExchangeSettings("binance"));
        var blank = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.NewAccount), controller.NewAccount("binance"));
        var list = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.Accounts), await controller.Accounts());

        Assert.Equal($"ExchangePay-Account-{account.Id}", account_.ActivePage);
        Assert.Equal($"ExchangePay-Assets-{account.Id}", assets.ActivePage);
        Assert.Equal($"ExchangePay-Account-{account.Id}", ownOfAccount.ActivePage);
        // What belongs to no single account keeps the plugin's line under "Plugins".
        Assert.Equal("ExchangePay", ownOfExchange.ActivePage);
        Assert.Equal("ExchangePay", blank.ActivePage);
        Assert.Equal("ExchangePay", list.ActivePage);
        // The lines the pages ask for are the ones the menu has.
        var nav = await ShowAsync(host.WalletsMenu, store, account.Id);
        Assert.Equal($"menu-item-{account_.ActivePage}", nav.Attribute(AccountRows, "id"));
        Assert.Equal($"menu-item-{assets.ActivePage}", nav.Parts(SubRows)[^1].Attribute("id"));
    }

    [Fact]
    public async Task A_list_that_somebody_has_read_again_and_that_fails_turns_the_light_at_once()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host, accepted: "USDT");
        var account = await host.AddAccountAsync(Store, label: "Front desk");
        var controller = Accounts(host, store);
        Assert.Equal(AccountState.Fine, (await host.WalletsMenu.FindAsync(store, account.Id))?.State);

        account.Exchange.NetworksError = new HttpRequestException("connection refused");
        Pages.Redirect(await controller.RefreshAccountAssets(account.Id), nameof(UIExchangePayAccountsController.AccountAssets));

        // The failed read is noted on the account. The account service says after every read somebody asked for that
        // the account was looked after, and what the menu kept goes with that: the page that comes next shows it.
        Assert.Equal(AccountState.CallsFail, (await host.WalletsMenu.FindAsync(store, account.Id))?.State);

        // From the list of accounts as well, and a read that works turns it back.
        account.Exchange.NetworksError = null;
        host.Advance(TimeSpan.FromMinutes(1));
        Pages.Redirect(await Accounts(host, store).RefreshAccount(account.Id), nameof(UIExchangePayAccountsController.Accounts));
        Assert.Equal(AccountState.Fine, (await host.WalletsMenu.FindAsync(store, account.Id))?.State);
    }
}
