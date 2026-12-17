using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core.Reservations;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The values exchanges and accounts have of their own, as the store's row keeps them: what a save of
/// them writes and what it leaves alone, what every other save of the row keeps, and what a second
/// server process reads.
/// </summary>
public sealed class SettingOverridesStoreTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-own-values";
    private const string S = ExchangePayConstants.DatabaseSchema;

    private Task<long> RowsAsync() => database.ScalarAsync<long>($"SELECT COUNT(*) FROM \"{S}\".\"StoreSettings\"");

    private Task<string> StoredJsonAsync() =>
        database.ScalarAsync<string>($"SELECT \"Settings\"::text FROM \"{S}\".\"StoreSettings\" WHERE \"StoreId\" = '{Store}'");

    private static Task<IReadOnlyList<string>> SetAsync(TestHost host, SettingLayer layer, string id, string key, string? value) =>
        host.Settings.ChangeOverridesAsync(Store, own => own.Set(layer, id, key, value));

    // ---- What a save writes ---------------------------------------------------------------------

    [Fact]
    public async Task Values_of_an_exchange_and_of_an_account_are_kept_with_the_store_and_read_by_another_process()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx");

        Assert.Empty(await SetAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, "40"));
        Assert.Empty(await SetAsync(host, SettingLayer.Account, account.Id, SettingCatalog.ReleaseGraceMinutes, "3"));

        // This process answers from what it just wrote, another one from the database.
        foreach (var process in new[] { host, host.Fork() })
        {
            var stored = await process.Settings.GetAsync(Store);
            Assert.Equal("40", stored.Overrides.Of(SettingLayer.Exchange, "okx")[SettingCatalog.PollSeconds]);
            Assert.Equal("3", stored.Overrides.Of(SettingLayer.Account, account.Id)[SettingCatalog.ReleaseGraceMinutes]);
            // The store's own values are the ones it had.
            Assert.Equal((15, 10), (stored.PollSeconds, stored.ReleaseGraceMinutes));
            Assert.False(stored.IsEffective);

            var forAccount = await process.Settings.GetForAccountAsync(Store, "okx", account.Id);
            Assert.Equal((40, 3), (forAccount.PollSeconds, forAccount.ReleaseGraceMinutes));
            Assert.True(forAccount.IsEffective);
            var forExchange = await process.Settings.GetForAccountAsync(Store, "okx", null);
            Assert.Equal((40, 10), (forExchange.PollSeconds, forExchange.ReleaseGraceMinutes));
            var elsewhere = await process.Settings.GetForAccountAsync(Store, "binance", "another-account");
            Assert.Equal((15, 10), (elsewhere.PollSeconds, elsewhere.ReleaseGraceMinutes));
        }
    }

    [Fact]
    public async Task What_is_read_for_an_account_is_the_caller_s_own_copy()
    {
        await using var host = await TestHost.CreateAsync(database);
        Assert.Empty(await SetAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, "40"));

        var first = await host.Settings.GetForAccountAsync(Store, "okx", null);
        first.PollSeconds = 99;
        first.Settlement.Convert = true;

        var second = await host.Settings.GetForAccountAsync(Store, "okx", null);
        Assert.Equal(40, second.PollSeconds);
        Assert.False(second.Settlement.Convert);
        Assert.Equal(15, (await host.Settings.GetAsync(Store)).PollSeconds);
    }

    [Fact]
    public async Task A_value_is_brought_to_its_one_spelling_and_an_empty_one_takes_the_value_away()
    {
        await using var host = await TestHost.CreateAsync(database);

        Assert.Empty(await SetAsync(host, SettingLayer.Exchange, " OKX ", " " + SettingCatalog.PollSeconds + " ", " 40 "));
        var stored = await host.Fork().Settings.GetAsync(Store);
        Assert.Equal(["okx"], stored.Overrides.Exchanges.Keys);
        Assert.Equal("40", stored.Overrides.Exchanges["okx"][SettingCatalog.PollSeconds]);

        Assert.Empty(await SetAsync(host, SettingLayer.Exchange, "Okx", SettingCatalog.PollSeconds, "  "));
        stored = await host.Fork().Settings.GetAsync(Store);
        Assert.True(stored.Overrides.IsEmpty);
        Assert.DoesNotContain("okx", await StoredJsonAsync());
    }

    [Fact]
    public async Task A_change_that_changes_nothing_writes_nothing_and_tells_nobody()
    {
        await using var host = await TestHost.CreateAsync(database);
        var told = new List<string>();
        host.Settings.Changed += told.Add;

        // A store that never saved anything gets no row for a change that leaves nothing behind.
        Assert.Empty(await SetAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, null));
        Assert.Empty(await host.Settings.ChangeOverridesAsync(Store, own => own.Clear(SettingLayer.Exchange, "okx")));
        Assert.Equal(0, await RowsAsync());
        Assert.Empty(told);

        Assert.Empty(await SetAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, "40"));
        Assert.Equal([Store], told);
        var written = await StoredJsonAsync();

        // The same value again, in another spelling of the exchange.
        Assert.Empty(await SetAsync(host, SettingLayer.Exchange, "OKX", SettingCatalog.PollSeconds, "40"));
        Assert.Equal([Store], told);
        Assert.Equal(written, await StoredJsonAsync());
    }

    [Fact]
    public async Task What_is_wrong_comes_back_and_nothing_of_the_change_is_written()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx");
        Assert.Empty(await SetAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, "40"));
        var before = await StoredJsonAsync();
        var told = new List<string>();
        host.Settings.Changed += told.Add;

        var errors = await host.Settings.ChangeOverridesAsync(Store, own =>
        {
            // One value that can be used, beside two that can't: none of the three is written.
            own.Set(SettingLayer.Exchange, "okx", SettingCatalog.ReleaseGraceMinutes, "5");
            own.Set(SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, "soon");
            own.Set(SettingLayer.Account, account.Id, SettingCatalog.TargetAsset, "USDC");
        });

        Assert.Equal(
        [
            "Time between two reads of an account while an invoice waits: Enter a whole number from 5 to 600.",
            "Sell for: this can be set for an exchange, not for one account."
        ], errors);
        Assert.Equal(before, await StoredJsonAsync());
        Assert.Empty(told);
        foreach (var process in new[] { host, host.Fork() })
        {
            var stored = await process.Settings.GetAsync(Store);
            Assert.Equal("40", stored.Overrides.Of(SettingLayer.Exchange, "okx")[SettingCatalog.PollSeconds]);
            Assert.Single(stored.Overrides.Of(SettingLayer.Exchange, "okx"));
            Assert.Empty(stored.Overrides.Accounts);
        }
    }

    [Fact]
    public async Task A_page_s_own_check_is_asked_in_place_of_judging_every_stored_value()
    {
        await using var host = await TestHost.CreateAsync(database);
        // A value this version can't use, as an older or a newer one may have left it.
        Assert.Empty(await host.Settings.ChangeOverridesAsync(Store,
            own => own.Set(SettingLayer.Exchange, "kraken", SettingCatalog.PollSeconds, "soon"), _ => []));

        // Judging everything, the old value stands in the way of any save.
        Assert.Equal(["Time between two reads of an account while an invoice waits: Enter a whole number from 5 to 600."],
            await SetAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, "40"));
        Assert.Empty((await host.Fork().Settings.GetAsync(Store)).Overrides.Of(SettingLayer.Exchange, "okx"));

        // A page judges what it changed, so another entry's old value does not keep it from saving.
        Assert.Empty(await host.Settings.ChangeOverridesAsync(Store,
            own => own.Set(SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, "40"),
            own => own.Validate(SettingLayer.Exchange, "okx")));
        var stored = await host.Fork().Settings.GetAsync(Store);
        Assert.Equal("40", stored.Overrides.Of(SettingLayer.Exchange, "okx")[SettingCatalog.PollSeconds]);
        // The value that can't be used is kept as it was and counts for nothing.
        Assert.Equal("soon", stored.Overrides.Of(SettingLayer.Exchange, "kraken")[SettingCatalog.PollSeconds]);
        Assert.Equal(15, stored.EffectiveFor("kraken", null).PollSeconds);
        Assert.Equal(40, stored.EffectiveFor("okx", null).PollSeconds);

        // What the page's check finds is returned as it is, and nothing is written.
        var before = await StoredJsonAsync();
        Assert.Equal(["Not today."], await host.Settings.ChangeOverridesAsync(Store,
            own => own.Set(SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, "50"), _ => ["Not today."]));
        Assert.Equal(before, await StoredJsonAsync());
    }

    // ---- Accounts that are gone -----------------------------------------------------------------

    [Fact]
    public async Task Values_for_an_account_the_store_does_not_have_are_never_kept()
    {
        await using var host = await TestHost.CreateAsync(database);
        var elsewhere = await host.AddAccountAsync("another-store", "okx");

        Assert.Empty(await SetAsync(host, SettingLayer.Account, "no-such-account", SettingCatalog.PollSeconds, "40"));
        // An account of another store is not this store's either.
        Assert.Empty(await SetAsync(host, SettingLayer.Account, elsewhere.Id, SettingCatalog.PollSeconds, "40"));

        Assert.Equal(0, await RowsAsync());
        Assert.True((await host.Fork().Settings.GetAsync(Store)).Overrides.IsEmpty);
    }

    [Fact]
    public async Task The_values_of_an_account_that_was_deleted_go_with_the_next_save_of_any_value()
    {
        await using var host = await TestHost.CreateAsync(database);
        var kept = await host.AddAccountAsync(Store, "okx");
        var gone = await host.AddAccountAsync(Store, "okx");
        Assert.Empty(await SetAsync(host, SettingLayer.Account, kept.Id, SettingCatalog.PollSeconds, "40"));
        Assert.Empty(await SetAsync(host, SettingLayer.Account, gone.Id, SettingCatalog.PollSeconds, "50"));

        Assert.True((await host.Accounts.DeleteAsync(Store, gone.Id)).Ok);
        // The account service does not touch the settings row: the values wait for the next save.
        var waiting = (await host.Fork().Settings.GetAsync(Store)).Overrides.Accounts.Keys;
        Assert.Equal(new[] { kept.Id, gone.Id }.Order(StringComparer.Ordinal), waiting.Order(StringComparer.Ordinal));

        Assert.Empty(await SetAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.ReleaseGraceMinutes, "5"));

        var stored = await host.Fork().Settings.GetAsync(Store);
        Assert.Equal([kept.Id], stored.Overrides.Accounts.Keys);
        Assert.Equal("40", stored.Overrides.Of(SettingLayer.Account, kept.Id)[SettingCatalog.PollSeconds]);
        Assert.DoesNotContain(gone.Id, await StoredJsonAsync());
    }

    [Fact]
    public async Task A_save_that_only_drops_the_values_of_a_deleted_account_is_written()
    {
        await using var host = await TestHost.CreateAsync(database);
        var gone = await host.AddAccountAsync(Store, "okx");
        Assert.Empty(await SetAsync(host, SettingLayer.Account, gone.Id, SettingCatalog.PollSeconds, "50"));
        Assert.True((await host.Accounts.DeleteAsync(Store, gone.Id)).Ok);

        // What the account's page does after the delete: nothing is left to clear but what went with the account.
        Assert.Empty(await host.Settings.ChangeOverridesAsync(Store, own => own.Clear(SettingLayer.Account, gone.Id),
            own => own.Validate(SettingLayer.Account, gone.Id)));

        Assert.True((await host.Fork().Settings.GetAsync(Store)).Overrides.IsEmpty);
        Assert.DoesNotContain(gone.Id, await StoredJsonAsync());
    }

    // ---- What every other save of the row keeps -------------------------------------------------

    [Fact]
    public async Task A_save_of_the_store_s_settings_keeps_the_values_though_it_was_read_before_they_were_set()
    {
        await using var host = await TestHost.CreateAsync(database);
        // The settings page was opened first.
        var opened = await host.Settings.GetAsync(Store);
        Assert.Empty(await SetAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, "40"));

        opened.PollSeconds = 25;
        opened.Mode = MatchMode.ExactAmount;
        Assert.Empty(await host.Settings.SaveAsync(Store, opened));

        foreach (var process in new[] { host, host.Fork() })
        {
            var stored = await process.Settings.GetAsync(Store);
            Assert.Equal((25, MatchMode.ExactAmount), (stored.PollSeconds, stored.Mode));
            Assert.Equal("40", stored.Overrides.Of(SettingLayer.Exchange, "okx")[SettingCatalog.PollSeconds]);
            Assert.Equal(40, stored.EffectiveFor("okx", null).PollSeconds);
            Assert.Equal(25, stored.EffectiveFor("binance", null).PollSeconds);
        }
    }

    [Fact]
    public async Task A_save_of_the_store_s_settings_cannot_bring_values_in_or_take_them_out()
    {
        await using var host = await TestHost.CreateAsync(database);
        Assert.Empty(await SetAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, "40"));

        var changed = await host.Settings.GetAsync(Store);
        changed.Overrides.Clear(SettingLayer.Exchange, "okx");
        changed.Overrides.Set(SettingLayer.Exchange, "kraken", SettingCatalog.PollSeconds, "60");
        Assert.Empty(await host.Settings.SaveAsync(Store, changed));

        var stored = await host.Fork().Settings.GetAsync(Store);
        Assert.Equal(["okx"], stored.Overrides.Exchanges.Keys);
        Assert.Equal("40", stored.Overrides.Exchanges["okx"][SettingCatalog.PollSeconds]);
    }

    [Fact]
    public async Task Saving_names_and_saving_the_settlement_keep_the_values_and_a_save_of_values_keeps_those()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        Assert.Empty(await SetAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, "40"));

        Assert.Empty(await host.Settings.ChangeNamesAsync(Store, names => names.Assets["USDT"] = "Tether dollars"));
        var settlement = (await host.Settings.GetAsync(Store)).Settlement;
        settlement.Enabled = true;
        settlement.Convert = true;
        settlement.TargetAsset = "USDC";
        Assert.Empty(await host.Get<SettlementLedger>().SaveSettingsAsync(Store, settlement, "user-1"));
        await host.SaveSettingsAsync(Store, s => s.ReleaseGraceMinutes = 7);
        Assert.Empty(await SetAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.Convert, "false"));

        foreach (var process in new[] { host, host.Fork() })
        {
            var stored = await process.Settings.GetAsync(Store);
            Assert.Equal("Tether dollars", stored.Names.Assets["USDT"]);
            Assert.Equal((true, true, "USDC"), (stored.Settlement.Enabled, stored.Settlement.Convert, stored.Settlement.TargetAsset));
            Assert.Equal(7, stored.ReleaseGraceMinutes);
            Assert.Equal(2, stored.Overrides.Of(SettingLayer.Exchange, "okx").Count);
            var atOkx = stored.EffectiveFor("okx", null);
            Assert.Equal((40, false), (atOkx.PollSeconds, atOkx.Settlement.Convert));
        }
    }

    // ---- What can't be saved --------------------------------------------------------------------

    [Fact]
    public async Task The_settings_as_they_hold_for_one_account_are_refused_as_the_store_s()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        Assert.Empty(await SetAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, "40"));
        Assert.Empty(await SetAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.MaxSaleValue, "5"));
        var before = await StoredJsonAsync();

        var forAccount = await host.Settings.GetForAccountAsync(Store, "okx", null);
        await Assert.ThrowsAsync<ArgumentException>(() => host.Settings.SaveAsync(Store, forAccount));
        await Assert.ThrowsAsync<ArgumentException>(() => host.Get<SettlementLedger>().SaveSettingsAsync(Store, forAccount.Settlement, "user-1"));

        // Also where the exchange has no value of its own: what was read for an account is never the store's.
        var plain = await host.Settings.GetForAccountAsync(Store, "binance", null);
        await Assert.ThrowsAsync<ArgumentException>(() => host.Settings.SaveAsync(Store, plain));
        await Assert.ThrowsAsync<ArgumentException>(() => host.Get<SettlementLedger>().SaveSettingsAsync(Store, plain.Settlement, "user-1"));

        Assert.Equal(before, await StoredJsonAsync());
        var stored = await host.Fork().Settings.GetAsync(Store);
        Assert.Equal((15, 1000m), (stored.PollSeconds, stored.Settlement.MaxSaleValue));
    }

    // ---- Two saves at the same moment -----------------------------------------------------------

    [Fact]
    public async Task Saves_of_two_processes_at_the_same_moment_do_not_undo_each_other()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        var other = host.Fork();
        // Both processes have the row in memory as it was before either saved.
        await host.Settings.GetAsync(Store);
        await other.Settings.GetAsync(Store);
        var exchanges = new[] { "okx", "kraken", "bybit", "gate", "kucoin", "bitget" };

        var saves = new List<Task<IReadOnlyList<string>>>();
        for (var i = 0; i < exchanges.Length; i++)
        {
            var exchange = exchanges[i];
            var process = i % 2 == 0 ? host : other;
            saves.Add(Task.Run(() => SetAsync(process, SettingLayer.Exchange, exchange, SettingCatalog.PollSeconds, "40")));
        }
        saves.Add(Task.Run(async () =>
        {
            var settings = await other.Settings.GetAsync(Store);
            settings.ReleaseGraceMinutes = 7;
            return await other.Settings.SaveAsync(Store, settings);
        }));
        saves.Add(Task.Run(() => host.Settings.ChangeNamesAsync(Store, names => names.Assets["USDT"] = "Tether dollars")));
        saves.Add(Task.Run(async () =>
        {
            var settlement = new SettlementSettings { Enabled = true, Convert = true, TargetAsset = "USDC" };
            return await host.Get<SettlementLedger>().SaveSettingsAsync(Store, settlement, "user-1");
        }));
        Assert.All(await Task.WhenAll(saves), Assert.Empty);

        var stored = await host.Fork().Settings.GetAsync(Store);
        Assert.Equal(exchanges.Order(StringComparer.Ordinal), stored.Overrides.Exchanges.Keys.Order(StringComparer.Ordinal));
        Assert.All(stored.Overrides.Exchanges.Values, values => Assert.Equal("40", values[SettingCatalog.PollSeconds]));
        Assert.Equal(7, stored.ReleaseGraceMinutes);
        Assert.Equal("Tether dollars", stored.Names.Assets["USDT"]);
        Assert.Equal((true, true, "USDC"), (stored.Settlement.Enabled, stored.Settlement.Convert, stored.Settlement.TargetAsset));
    }

    [Fact]
    public async Task Two_saves_of_the_same_value_at_the_same_moment_leave_the_one_that_came_last()
    {
        await using var host = await TestHost.CreateAsync(database);
        var other = host.Fork();

        var values = Enumerable.Range(20, 12).Select(n => n.ToString()).ToArray();
        await Task.WhenAll(values.Select((value, i) =>
            Task.Run(() => SetAsync(i % 2 == 0 ? host : other, SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, value))));

        // Whichever came last, the row holds one whole document with one of the values.
        var stored = await host.Fork().Settings.GetAsync(Store);
        Assert.Contains(stored.Overrides.Exchanges["okx"][SettingCatalog.PollSeconds], values);
        Assert.Equal(["okx"], stored.Overrides.Exchanges.Keys);
        Assert.Equal(ExchangePayStoreSettings.Parse(await StoredJsonAsync()).ToJson(), stored.ToJson());
    }
}
