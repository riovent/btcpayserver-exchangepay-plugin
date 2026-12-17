using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Reservations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The names a store shows, as its pages and its checkout ask for them: taken from the store's exchange
/// accounts, from the plugin's list where no account gives one, and from its owner before both. And how the
/// owner's names are saved beside the store's other settings without either undoing the other.
/// </summary>
public sealed class StoreNamesTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-names";
    private const string Other = "store-names-other";
    private const string TxId = "9f3c2b7a1d4e5f60718293a4b5c6d7e8f9a0b1c2d3e4f5061728394a5b6c7d8e";

    private static NameSettings Names(Action<NameSettings> fill)
    {
        var names = new NameSettings();
        fill(names);
        return names;
    }

    /// <summary>An account whose exchange has names of its own for USDT and for Tron.</summary>
    private static Task<TestAccount> AddNamingAccountAsync(TestHost host, string assetName = "TetherUS", string chainName = "TRON Network",
        string store = Store, string exchange = "binance") =>
        host.AddAccountAsync(store, exchange, configure: e => e.Offer("USDT", "tron", "TRX", chainName: chainName, assetName: assetName));

    // ---- Where a name comes from -------------------------------------------------------------------

    [Fact]
    public async Task A_store_without_accounts_and_without_names_of_its_own_shows_the_plugin_s_list()
    {
        await using var host = await TestHost.CreateAsync(database);

        var book = await host.Names.GetAsync(Store);

        Assert.Equal(("Tether USD", NameSource.BuiltIn), (book.AssetName("USDT").Text, book.AssetName("USDT").Source));
        Assert.Equal(("Tron (TRC20)", NameSource.BuiltIn), (book.NetworkName("tron").Text, book.NetworkName("tron").Source));
        Assert.Empty(book.ListedNetworkIds);
        Assert.Empty(book.OwnerAssetCodes);
        Assert.Empty(book.OwnerNetworkIds);
        Assert.False(book.PreferBuiltIn);
    }

    [Fact]
    public async Task What_an_exchange_account_calls_an_asset_and_a_network_is_what_the_store_shows()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddNamingAccountAsync(host);

        var book = await host.Names.GetAsync(Store);

        Assert.Equal(("TetherUS", NameSource.Exchange), (book.AssetName("USDT").Text, book.AssetName("USDT").Source));
        Assert.Equal(("TRON Network", NameSource.Exchange), (book.NetworkName("tron").Text, book.NetworkName("tron").Source));
        Assert.Equal(["tron"], book.ListedNetworkIds);
        // What the account does not name keeps the plugin's name.
        Assert.Equal(("Bitcoin", NameSource.BuiltIn), (book.AssetName("BTC").Text, book.AssetName("BTC").Source));
        Assert.Equal(NameSource.BuiltIn, book.NetworkName("ethereum").Source);
    }

    [Fact]
    public async Task An_account_that_is_switched_off_or_only_takes_sweeps_still_says_what_its_exchange_calls_things()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, enabled: false, configure: e => e.Offer("USDT", "tron", "TRX", assetName: "TetherUS"));
        await host.AddAccountAsync(Store, "okx", role: AccountRole.Main,
            configure: e => e.Offer("BTC", "bitcoin", "BTC", chainName: "Bitcoin Mainnet"));

        var book = await host.Names.GetAsync(Store);

        Assert.Equal("TetherUS", book.Asset("USDT"));
        Assert.Equal("Bitcoin Mainnet", book.Network("bitcoin"));
    }

    [Fact]
    public async Task Of_two_accounts_the_first_in_the_store_s_order_names_and_a_new_order_changes_the_name()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await AddNamingAccountAsync(host, "Tether of the first", "Tron of the first");
        host.Advance(TimeSpan.FromSeconds(1));
        var second = await AddNamingAccountAsync(host, "Tether of the second", "Tron of the second", exchange: "okx");

        var before = await host.Names.GetAsync(Store);
        Assert.Equal(("Tether of the first", "Tron of the first"), (before.Asset("USDT"), before.Network("tron")));

        await host.Accounts.ReorderAsync(Store, [second.Id, first.Id]);

        var after = await host.Names.GetAsync(Store);
        Assert.Equal(("Tether of the second", "Tron of the second"), (after.Asset("USDT"), after.Network("tron")));
    }

    [Fact]
    public async Task An_account_that_names_nothing_leaves_the_naming_to_the_next_one()
    {
        await using var host = await TestHost.CreateAsync(database);
        // The first account's exchange gives codes only, as Kraken and Bitget do for an asset.
        await host.AddAccountAsync(Store, "kraken", configure: e => e.Offer("USDT", "tron", "TRX"));
        host.Advance(TimeSpan.FromSeconds(1));
        await AddNamingAccountAsync(host, exchange: "okx");

        var book = await host.Names.GetAsync(Store);

        Assert.Equal(("TetherUS", "TRON Network"), (book.Asset("USDT"), book.Network("tron")));
    }

    [Fact]
    public async Task The_owner_s_name_comes_before_the_exchange_s_and_the_plugin_s()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddNamingAccountAsync(host);

        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Names(n =>
        {
            n.Assets["USDT"] = "Dollar (Tether)";
            n.Assets["BTC"] = "Our Bitcoin";
            n.Networks["tron"] = new NetworkNameSettings { Name = "Tron, cheap", TxUrl = "https://explorer.example/tx/{0}" };
        })));
        var book = await host.Names.GetAsync(Store);

        Assert.Equal(("Dollar (Tether)", NameSource.Owner), (book.AssetName("USDT").Text, book.AssetName("USDT").Source));
        Assert.Equal(("Our Bitcoin", NameSource.Owner), (book.AssetName("BTC").Text, book.AssetName("BTC").Source));
        Assert.Equal(("Tron, cheap", NameSource.Owner), (book.NetworkName("tron").Text, book.NetworkName("tron").Source));
        Assert.Equal("https://explorer.example/tx/" + TxId, book.TxLink("tron", TxId));
        // What stands behind the owner's name is still there to be shown beside it.
        Assert.Equal(("TetherUS", "Tether USD"), (book.ExchangeAssetName("USDT"), book.BuiltInAssetName("USDT")));
        Assert.Equal(["BTC", "USDT"], book.OwnerAssetCodes.Order());
        Assert.Equal(["tron"], book.OwnerNetworkIds);
    }

    [Fact]
    public async Task The_store_s_switch_puts_the_plugin_s_names_before_the_exchange_s_and_never_before_the_owner_s()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, configure: e => e
            .Offer("USDT", "tron", "TRX", chainName: "TRON Network", assetName: "TetherUS")
            .Offer("BTC", "bitcoin", "BTC", chainName: "Bitcoin Mainnet", assetName: "Bitcoin Core")
            // A network the plugin's list has no name for. (Only assets this server has are kept of an exchange's list.)
            .Offer("USDT", "x-newchain", "NEWCHAIN", chainName: "New Chain Mainnet", assetName: "TetherUS"));

        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Names(n =>
        {
            n.PreferBuiltIn = true;
            n.Assets["BTC"] = "Our Bitcoin";
        })));
        var book = await host.Names.GetAsync(Store);

        Assert.True(book.PreferBuiltIn);
        Assert.Equal(("Tether USD", NameSource.BuiltIn), (book.AssetName("USDT").Text, book.AssetName("USDT").Source));
        Assert.Equal(("Tron (TRC20)", NameSource.BuiltIn), (book.NetworkName("tron").Text, book.NetworkName("tron").Source));
        Assert.Equal(("Our Bitcoin", NameSource.Owner), (book.AssetName("BTC").Text, book.AssetName("BTC").Source));
        // The plugin's list has no word on a network it does not know: there the exchange's name stays.
        Assert.Equal(("New Chain Mainnet", NameSource.Exchange), (book.NetworkName("x-newchain").Text, book.NetworkName("x-newchain").Source));
    }

    [Fact]
    public async Task One_store_s_names_are_not_another_s()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddNamingAccountAsync(host);
        await AddNamingAccountAsync(host, "Tether elsewhere", "Tron elsewhere", Other);
        Assert.Empty(await host.Settings.SaveNamesAsync(Other, Names(n => n.Assets["BTC"] = "Their Bitcoin")));

        var mine = await host.Names.GetAsync(Store);
        var theirs = await host.Names.GetAsync(Other);

        Assert.Equal(("TetherUS", "TRON Network", "Bitcoin"), (mine.Asset("USDT"), mine.Network("tron"), mine.Asset("BTC")));
        Assert.Equal(("Tether elsewhere", "Tron elsewhere", "Their Bitcoin"), (theirs.Asset("USDT"), theirs.Network("tron"), theirs.Asset("BTC")));
    }

    [Fact]
    public async Task An_asset_this_server_was_given_by_its_configuration_has_the_name_it_was_given()
    {
        await using var host = await TestHost.CreateAsync(database, "ARKM:8:2:Arkham");

        var book = await host.Names.GetAsync(Store);
        var fallback = await host.Names.GetOrBuiltInAsync(null);

        Assert.Equal(("Arkham", NameSource.BuiltIn), (book.AssetName("ARKM").Text, book.AssetName("ARKM").Source));
        Assert.Equal("Arkham", fallback.Asset("ARKM"));
    }

    // ---- What is kept in memory ---------------------------------------------------------------------

    [Fact]
    public async Task A_book_is_kept_until_the_store_s_accounts_their_lists_or_its_settings_change()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddNamingAccountAsync(host);

        var first = await host.Names.GetAsync(Store);
        Assert.Same(first, await host.Names.GetAsync(Store));
        // Another store's change leaves it alone.
        await AddNamingAccountAsync(host, store: Other);
        Assert.Same(first, await host.Names.GetAsync(Store));

        // The exchange renames the network, and the account is read again.
        account.Exchange.ClearNetworks().Offer("USDT", "tron", "TRX", chainName: "TRON Mainnet", assetName: "TetherUS");
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        var renamed = await host.Names.GetAsync(Store);
        Assert.NotSame(first, renamed);
        Assert.Equal("TRON Mainnet", renamed.Network("tron"));

        // The owner names something.
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Names(n => n.Assets["USDT"] = "Dollar")));
        var named = await host.Names.GetAsync(Store);
        Assert.Equal("Dollar", named.Asset("USDT"));

        // The account is taken away: its exchange names nothing here any more.
        Assert.True((await host.Accounts.DeleteAsync(Store, account.Id)).Ok);
        var gone = await host.Names.GetAsync(Store);
        Assert.Equal(("Dollar", "Tron (TRC20)"), (gone.Asset("USDT"), gone.Network("tron")));
        Assert.Empty(gone.ListedNetworkIds);
    }

    [Fact]
    public async Task What_another_server_process_changed_is_seen_after_a_minute_at_the_latest()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AddNamingAccountAsync(host);
        var other = host.Fork();
        var first = await host.Names.GetAsync(Store);

        account.Exchange.ClearNetworks().Offer("USDT", "tron", "TRX", chainName: "TRON Mainnet", assetName: "TetherUS");
        Assert.Null(await other.Accounts.RefreshCatalogueAsync(Store, account.Id));
        Assert.Equal("TRON Mainnet", (await other.Names.GetAsync(Store)).Network("tron"));

        // Nobody told this process: it goes on with what it has, for less than a minute.
        host.Advance(StoreNames.Lifetime - TimeSpan.FromSeconds(1));
        Assert.Same(first, await host.Names.GetAsync(Store));
        host.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("TRON Mainnet", (await host.Names.GetAsync(Store)).Network("tron"));
    }

    [Fact]
    public async Task A_book_from_a_time_that_has_not_come_yet_is_not_used()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddNamingAccountAsync(host);
        var first = await host.Names.GetAsync(Store);

        // The server's clock was set back.
        host.Time.Now -= TimeSpan.FromHours(1);

        var again = await host.Names.GetAsync(Store);
        Assert.NotSame(first, again);
        Assert.Equal("TetherUS", again.Asset("USDT"));
    }

    // ---- Pages that must not fail --------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_page_that_knows_no_store_gets_the_plugin_s_names(string? storeId)
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddNamingAccountAsync(host);

        var book = await host.Names.GetOrBuiltInAsync(storeId);

        Assert.Equal(("Tether USD", "Tron (TRC20)"), (book.Asset("USDT"), book.Network("tron")));
        Assert.NotNull(book.TxLink("tron", TxId));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => host.Names.GetAsync(storeId!));
    }

    [Fact]
    public async Task A_page_that_must_not_fail_gets_the_store_s_names_when_they_can_be_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddNamingAccountAsync(host);

        Assert.Same(await host.Names.GetAsync(Store), await host.Names.GetOrBuiltInAsync(Store));
    }

    [Fact]
    public async Task When_the_names_can_not_be_read_such_a_page_gets_the_plugin_s_and_the_log_says_so()
    {
        var factory = new FailingFactory(database.Factory);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.Replace(ServiceDescriptor.Singleton<IDbContextFactory<ExchangePayDbContext>>(factory)));
        await AddNamingAccountAsync(host);
        // Nothing is in memory, as after a minute without a look.
        host.Names.Forget(Store);
        host.Settings.Invalidate(Store);
        factory.Failing = true;

        var book = await host.Names.GetOrBuiltInAsync(Store);

        Assert.Equal(("Tether USD", "Tron (TRC20)"), (book.Asset("USDT"), book.Network("tron")));
        var line = Assert.Single(host.Logs.Of<StoreNames>());
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains(Store, line.Everything);
        Assert.Contains("The database is away.", line.Everything);
        // A page that asks for the store's names themselves is told.
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Names.GetAsync(Store));

        // Nothing wrong was kept: the next look reads the store's names.
        factory.Failing = false;
        Assert.Equal("TetherUS", (await host.Names.GetOrBuiltInAsync(Store)).Asset("USDT"));
    }

    [Fact]
    public async Task A_request_that_was_given_up_is_not_answered_with_other_names()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddNamingAccountAsync(host);
        host.Names.Forget(Store);
        host.Settings.Invalidate(Store);
        using var givenUp = new CancellationTokenSource();
        await givenUp.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Names.GetOrBuiltInAsync(Store, givenUp.Token));
        Assert.Empty(host.Logs.Of<StoreNames>());
    }

    // ---- Saving the names beside the store's other settings -----------------------------------------

    [Fact]
    public async Task Saving_the_store_s_other_settings_keeps_the_names_as_they_are_stored()
    {
        await using var host = await TestHost.CreateAsync(database);
        // A settings page that was opened before the names were saved.
        var opened = await host.Settings.GetAsync(Store);
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Names(n =>
        {
            n.PreferBuiltIn = true;
            n.Assets["USDT"] = "Dollar";
            n.Networks["tron"] = new NetworkNameSettings { Memo = true };
        })));

        opened.PollSeconds = 45;
        opened.Names = Names(n => n.Assets["USDT"] = "An old name");
        Assert.Empty(await host.Settings.SaveAsync(Store, opened));

        foreach (var settings in new[] { await host.Settings.GetAsync(Store), await host.Fork().Settings.GetAsync(Store) })
        {
            Assert.Equal(45, settings.PollSeconds);
            Assert.True(settings.Names.PreferBuiltIn);
            Assert.Equal("Dollar", settings.Names.Assets["USDT"]);
            Assert.True(settings.Names.Networks["tron"].Memo);
        }
    }

    [Fact]
    public async Task Saving_the_names_keeps_the_store_s_other_settings_as_they_are_stored()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s =>
        {
            s.PollSeconds = 45;
            s.Mode = MatchMode.ExactAmount;
        });

        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Names(n => n.Assets["USDT"] = "Dollar")));

        foreach (var settings in new[] { await host.Settings.GetAsync(Store), await host.Fork().Settings.GetAsync(Store) })
        {
            Assert.Equal((45, MatchMode.ExactAmount), (settings.PollSeconds, settings.Mode));
            Assert.Equal("Dollar", settings.Names.Assets["USDT"]);
        }
    }

    [Fact]
    public async Task Names_that_have_something_wrong_with_them_are_refused_and_nothing_is_written()
    {
        await using var host = await TestHost.CreateAsync(database);
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Names(n => n.Assets["USDT"] = "Dollar")));
        var told = new List<string>();
        host.Settings.Changed += told.Add;

        var errors = await host.Settings.SaveNamesAsync(Store, Names(n =>
        {
            n.Assets["USDT"] = new string('n', NameBook.MaxNameLength + 1);
            n.Networks["tron"] = new NetworkNameSettings { TxUrl = "http://explorer.example/{0}" };
        }));
        var changeErrors = await host.Settings.ChangeNamesAsync(Store, names =>
        {
            names.Assets["BTC"] = "Fine";
            names.Networks["tron"] = new NetworkNameSettings { TxUrl = "explorer.example" };
        });

        Assert.Equal(["A name can have at most 60 characters.", "A block explorer address must start with https://."], errors);
        Assert.Equal(["A block explorer address must start with https://."], changeErrors);
        Assert.Empty(told);
        foreach (var settings in new[] { await host.Settings.GetAsync(Store), await host.Fork().Settings.GetAsync(Store) })
        {
            Assert.Equal(new Dictionary<string, string> { ["USDT"] = "Dollar" }, settings.Names.Assets);
            Assert.Empty(settings.Names.Networks);
        }
        Assert.Equal("Dollar", (await host.Names.GetAsync(Store)).Asset("USDT"));
    }

    [Fact]
    public async Task A_change_of_a_part_of_the_names_leaves_the_rest_also_what_another_process_saved_in_between()
    {
        await using var host = await TestHost.CreateAsync(database);
        var other = host.Fork();
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Names(n =>
        {
            n.Assets["USDT"] = "Dollar";
            n.Networks["tron"] = new NetworkNameSettings { Name = "My Tron" };
        })));
        // This process has the settings in memory; the other one writes a name this one does not know of.
        await host.Settings.GetAsync(Store);
        Assert.Empty(await other.Settings.ChangeNamesAsync(Store, names => names.Assets["BTC"] = "Their Bitcoin"));

        Assert.Empty(await host.Settings.ChangeNamesAsync(Store, names =>
        {
            names.PreferBuiltIn = true;
            names.Assets["ETH"] = "Our Ether";
            names.Assets.Remove("USDT");
        }));

        var stored = (await host.Fork().Settings.GetAsync(Store)).Names;
        Assert.True(stored.PreferBuiltIn);
        Assert.Equal(["BTC", "ETH"], stored.Assets.Keys.Order());
        Assert.Equal(("Their Bitcoin", "Our Ether"), (stored.Assets["BTC"], stored.Assets["ETH"]));
        Assert.Equal("My Tron", stored.Networks["tron"].Name);
        // What this process has in memory is what was written.
        var book = await host.Names.GetAsync(Store);
        Assert.Equal(("Their Bitcoin", "Our Ether", "Tether USD", "My Tron"), (book.Asset("BTC"), book.Asset("ETH"), book.Asset("USDT"), book.Network("tron")));
    }

    [Fact]
    public async Task Every_save_tells_who_listens_which_store_changed()
    {
        await using var host = await TestHost.CreateAsync(database);
        var told = new List<string>();
        host.Settings.Changed += told.Add;

        await host.SaveSettingsAsync(Store, s => s.PollSeconds = 45);
        Assert.Empty(await host.Settings.SaveNamesAsync(Other, Names(n => n.Assets["USDT"] = "Dollar")));
        Assert.Empty(await host.Settings.ChangeNamesAsync(Store, names => names.Assets["BTC"] = "Our Bitcoin"));
        host.Settings.Invalidate(Other);

        Assert.Equal([Store, Other, Store, Other], told);
    }

    [Fact]
    public async Task What_the_caller_got_is_its_own_copy_and_changing_it_changes_nothing_that_is_kept()
    {
        await using var host = await TestHost.CreateAsync(database);
        var names = Names(n =>
        {
            n.Assets["USDT"] = "Dollar";
            n.Networks["tron"] = new NetworkNameSettings { Name = "My Tron" };
        });
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, names));

        // What was handed in, and what a read hands out, are changed afterwards.
        names.Assets["USDT"] = "Changed after the save";
        names.Networks["tron"].Name = "Changed after the save";
        var read = await host.Settings.GetAsync(Store);
        read.Names.Assets["USDT"] = "Changed after the read";
        read.Names.Networks["tron"].Name = "Changed after the read";

        var kept = (await host.Settings.GetAsync(Store)).Names;
        Assert.Equal(("Dollar", "My Tron"), (kept.Assets["USDT"], kept.Networks["tron"].Name));
        var book = await host.Names.GetAsync(Store);
        Assert.Equal(("Dollar", "My Tron"), (book.Asset("USDT"), book.Network("tron")));
    }

    /// <summary>The test's database, until the test says that it is away.</summary>
    private sealed class FailingFactory(IDbContextFactory<ExchangePayDbContext> inner) : IDbContextFactory<ExchangePayDbContext>
    {
        public bool Failing { get; set; }

        public ExchangePayDbContext CreateDbContext() =>
            Failing ? throw new InvalidOperationException("The database is away.") : inner.CreateDbContext();

        public Task<ExchangePayDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Failing ? Task.FromException<ExchangePayDbContext>(new InvalidOperationException("The database is away.")) : inner.CreateDbContextAsync(cancellationToken);
    }
}
