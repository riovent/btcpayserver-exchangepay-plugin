using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Reservations;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What the values an exchange or an account has of its own change where payments are taken and accounts
/// are read: what an invoice holds, how many invoices an account takes, how long an account is kept,
/// how often it is read, and how old its assets, networks and addresses may get. The value of the account
/// comes before the one of its exchange, and that before the store's.
/// </summary>
public sealed class OwnSettingsBehaviourTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-own";
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static async Task ExchangeHasAsync(TestHost host, string exchange, string key, string value, string store = Store) =>
        Assert.Empty(await host.Settings.ChangeOverridesAsync(store, own => own.Set(SettingLayer.Exchange, exchange, key, value)));

    private static async Task AccountHasAsync(TestHost host, TestAccount account, string key, string value, string store = Store) =>
        Assert.Empty(await host.Settings.ChangeOverridesAsync(store, own => own.Set(SettingLayer.Account, account.Id, key, value)));

    private static int Reads(TestAccount account) => account.Exchange.DepositQueries.Count;

    private static async Task<TimeSpan> IntervalAsync(TestHost host) => Assert.Single(await host.Watcher.LoadTargetsAsync()).Interval;

    // ---- What one invoice holds -----------------------------------------------------------------

    [Fact]
    public async Task An_exchange_s_own_lock_holds_for_its_accounts_and_for_no_other()
    {
        await using var host = await TestHost.CreateAsync(database);
        var okx = await host.AddAccountAsync(Store, "okx", uid: "300");
        var binance = await host.AddAccountAsync(Store, uid: "301");
        await ExchangeHasAsync(host, "binance", SettingCatalog.LockScope, nameof(LockScope.Network));

        var first = await host.ReserveAsync(Store, "inv-1", networkId: "tron");
        var second = await host.ReserveAsync(Store, "inv-2", networkId: "tron");
        var third = await host.ReserveAsync(Store, "inv-3", networkId: "ethereum");
        var fourth = await host.Reservations.ReserveAsync(host.Request(Store, "inv-4", networkId: "ethereum"));

        // The store's lock on the account of the exchange without a value: one invoice takes the whole asset.
        Assert.Equal((okx.Id, LockScope.Asset, "okx:300|USDT|*|*"), (first.AccountId, first.Scope, first.LockKey));
        // The other exchange's accounts take one invoice for each network.
        Assert.Equal((binance.Id, LockScope.Network, "binance:301|USDT|tron|*"), (second.AccountId, second.Scope, second.LockKey));
        Assert.Equal((binance.Id, LockScope.Network, "binance:301|USDT|ethereum|*"), (third.AccountId, third.Scope, third.LockKey));
        Assert.Equal(ReserveOutcome.Busy, fourth.Outcome);
    }

    [Fact]
    public async Task An_account_s_own_lock_comes_before_the_one_of_its_exchange()
    {
        await using var host = await TestHost.CreateAsync(database);
        var whole = await host.AddAccountAsync(Store, uid: "310");
        var perNetwork = await host.AddAccountAsync(Store, uid: "311");
        await ExchangeHasAsync(host, "binance", SettingCatalog.LockScope, nameof(LockScope.Network));
        await AccountHasAsync(host, whole, SettingCatalog.LockScope, nameof(LockScope.Asset));

        var first = await host.ReserveAsync(Store, "inv-1", networkId: "tron");
        var second = await host.ReserveAsync(Store, "inv-2", networkId: "tron");
        var third = await host.ReserveAsync(Store, "inv-3", networkId: "ethereum");
        var fourth = await host.Reservations.ReserveAsync(host.Request(Store, "inv-4", networkId: "ethereum"));

        Assert.Equal((whole.Id, LockScope.Asset, "binance:310|USDT|*|*"), (first.AccountId, first.Scope, first.LockKey));
        Assert.Equal((perNetwork.Id, LockScope.Network, "binance:311|USDT|tron|*"), (second.AccountId, second.Scope, second.LockKey));
        Assert.Equal((perNetwork.Id, LockScope.Network, "binance:311|USDT|ethereum|*"), (third.AccountId, third.Scope, third.LockKey));
        Assert.Equal(ReserveOutcome.Busy, fourth.Outcome);
    }

    [Fact]
    public async Task An_account_can_take_the_whole_asset_in_a_store_that_locks_by_network()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, uid: "320");
        await host.SaveSettingsAsync(Store, s => s.LockScope = LockScope.Network);
        await AccountHasAsync(host, account, SettingCatalog.LockScope, nameof(LockScope.Asset));

        var tron = await host.ReserveAsync(Store, "inv-1", networkId: "tron");
        var ethereum = await host.Reservations.ReserveAsync(host.Request(Store, "inv-2", networkId: "ethereum"));

        Assert.Equal((LockScope.Asset, "binance:320|USDT|*|*"), (tron.Scope, tron.LockKey));
        Assert.Equal(ReserveOutcome.Busy, ethereum.Outcome);
    }

    [Fact]
    public async Task Where_the_exchange_does_not_name_the_network_of_every_deposit_no_value_makes_the_lock_narrower()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "kraken", uid: "400");
        await ExchangeHasAsync(host, "kraken", SettingCatalog.LockScope, nameof(LockScope.Network));
        await AccountHasAsync(host, account, SettingCatalog.LockScope, nameof(LockScope.Network));

        var tron = await host.ReserveAsync(Store, "inv-1", networkId: "tron");
        var ethereum = await host.Reservations.ReserveAsync(host.Request(Store, "inv-2", networkId: "ethereum"));

        Assert.Equal((LockScope.Asset, "kraken:400|USDT|*|*"), (tron.Scope, tron.LockKey));
        Assert.Null(tron.ClaimNetworkId);
        Assert.Equal(ReserveOutcome.Busy, ethereum.Outcome);
    }

    // ---- How many invoices an account takes -----------------------------------------------------

    [Fact]
    public async Task An_account_s_own_number_of_invoices_is_the_one_that_fills_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.Mode = MatchMode.ExactAmount);
        var few = await host.AddAccountAsync(Store);
        var many = await host.AddAccountAsync(Store);
        await AccountHasAsync(host, few, SettingCatalog.MaxAmountSlots, "1");

        var rows = new List<Data.ReservationData>();
        for (var i = 1; i <= 4; i++)
            rows.Add(await host.ReserveAsync(Store, "inv-" + i, amount: 10m));

        // The plain amount on both accounts, then only the account that may take more.
        Assert.Equal([few.Id, many.Id, many.Id, many.Id], rows.Select(r => r.AccountId).ToArray());
        Assert.Equal([0, 0, 1, 2], rows.Select(r => r.AmountSlot).ToArray());
        Assert.Equal([10m, 10m, 10.01m, 10.02m], rows.Select(r => r.ExpectedAmount!.Value).ToArray());
        // Another amount is another invoice the first account can tell apart.
        Assert.Equal(few.Id, (await host.ReserveAsync(Store, "inv-5", amount: 25.5m)).AccountId);
    }

    [Fact]
    public async Task The_number_of_an_exchange_holds_for_its_accounts_but_for_the_one_with_its_own()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s =>
        {
            s.Mode = MatchMode.ExactAmount;
            s.MaxAmountSlots = 1;
        });
        var plain = await host.AddAccountAsync(Store, "okx");
        var own = await host.AddAccountAsync(Store, "okx");
        var elsewhere = await host.AddAccountAsync(Store, "bybit");
        await ExchangeHasAsync(host, "okx", SettingCatalog.MaxAmountSlots, "2");
        await AccountHasAsync(host, own, SettingCatalog.MaxAmountSlots, "3");

        var rows = new List<Data.ReservationData>();
        for (var i = 1; i <= 6; i++)
            rows.Add(await host.ReserveAsync(Store, "inv-" + i, amount: 10m));
        var seventh = await host.Reservations.ReserveAsync(host.Request(Store, "inv-7", amount: 10m));

        // One on the store's value, two on the exchange's, three on the account's own.
        Assert.Equal(1, rows.Count(r => r.AccountId == elsewhere.Id));
        Assert.Equal(2, rows.Count(r => r.AccountId == plain.Id));
        Assert.Equal(3, rows.Count(r => r.AccountId == own.Id));
        Assert.Equal([0, 0, 0, 1, 1, 2], rows.Select(r => r.AmountSlot).ToArray());
        Assert.Equal(ReserveOutcome.Busy, seventh.Outcome);
    }

    [Fact]
    public async Task The_number_changes_nothing_while_the_store_takes_one_invoice_per_account()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await AccountHasAsync(host, account, SettingCatalog.MaxAmountSlots, "5");

        var first = await host.ReserveAsync(Store, "inv-1", amount: 10m);
        var second = await host.Reservations.ReserveAsync(host.Request(Store, "inv-2", amount: 10m));

        Assert.Equal(MatchMode.ReservedAddress, first.Mode);
        Assert.Equal(ReserveOutcome.Busy, second.Outcome);
    }

    // ---- How long an account is kept ------------------------------------------------------------

    [Fact]
    public async Task An_account_is_kept_after_expiry_for_the_time_that_holds_for_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.ReleaseGraceMinutes = 20);
        await ExchangeHasAsync(host, "okx", SettingCatalog.ReleaseGraceMinutes, "5");
        // One account after the other, so that each invoice finds the newest account free and no other.
        var store = await host.AddAccountAsync(Store);
        var first = host.OpenInvoice(Store, "inv-1");
        var onStore = await host.ReserveAsync(Store, "inv-1");
        var exchange = await host.AddAccountAsync(Store, "okx");
        var onExchange = await host.ReserveAsync(Store, "inv-2");
        var account = await host.AddAccountAsync(Store, "okx");
        await AccountHasAsync(host, account, SettingCatalog.ReleaseGraceMinutes, "0");
        var onAccount = await host.ReserveAsync(Store, "inv-3");
        var expires = first.ExpiresAt;

        Assert.Equal((store.Id, expires.AddMinutes(20)), (onStore.AccountId, onStore.ReleaseAt));
        Assert.Equal((exchange.Id, expires.AddMinutes(5)), (onExchange.AccountId, onExchange.ReleaseAt));
        Assert.Equal((account.Id, expires), (onAccount.AccountId, onAccount.ReleaseAt));

        // Each is given back at its own time.
        async Task<bool[]> HeldAsync()
        {
            await host.Releaser.RunAsync();
            var held = new List<bool>();
            foreach (var claim in new[] { onStore, onExchange, onAccount })
                held.Add((await host.Reservations.GetAsync(claim.Id))!.Active);
            return held.ToArray();
        }

        foreach (var invoice in new[] { "inv-1", "inv-2", "inv-3" })
            host.SetStage(invoice, InvoiceStage.Expired);
        host.Time.Now = expires - Second;
        Assert.Equal(new[] { true, true, true }, await HeldAsync());
        host.Time.Now = expires;
        Assert.Equal(new[] { true, true, false }, await HeldAsync());
        host.Time.Now = expires.AddMinutes(5) - Second;
        Assert.Equal(new[] { true, true, false }, await HeldAsync());
        host.Time.Now = expires.AddMinutes(5);
        Assert.Equal(new[] { true, false, false }, await HeldAsync());
        host.Time.Now = expires.AddMinutes(20) - Second;
        Assert.Equal(new[] { true, false, false }, await HeldAsync());
        host.Time.Now = expires.AddMinutes(20);
        Assert.Equal(new[] { false, false, false }, await HeldAsync());
    }

    public static TheoryData<int?, int?, int?, int> Layers() => new()
    {
        { null, null, null, 10 },
        { 25, null, null, 25 },
        { null, 6, null, 6 },
        { 25, 6, null, 6 },
        { null, null, 3, 3 },
        { 25, null, 3, 3 },
        { null, 6, 3, 3 },
        { 25, 6, 3, 3 },
        // A value of its own can also be longer than the one above it, or the same.
        { 2, 6, 30, 30 },
        { 25, 25, 25, 25 },
        { 25, 0, null, 0 }
    };

    [Theory]
    [MemberData(nameof(Layers))]
    public async Task The_time_an_account_is_kept_is_its_own_then_its_exchange_s_then_the_store_s(int? store, int? exchange, int? account, int expected)
    {
        await using var host = await TestHost.CreateAsync(database);
        var row = await host.AddAccountAsync(Store, "gate");
        if (store is { } forStore)
            await host.SaveSettingsAsync(Store, s => s.ReleaseGraceMinutes = forStore);
        if (exchange is { } forExchange)
            await ExchangeHasAsync(host, "gate", SettingCatalog.ReleaseGraceMinutes, forExchange.ToString());
        if (account is { } forAccount)
            await AccountHasAsync(host, row, SettingCatalog.ReleaseGraceMinutes, forAccount.ToString());
        // Values of another exchange and of another store's account count for nothing here.
        await ExchangeHasAsync(host, "okx", SettingCatalog.ReleaseGraceMinutes, "77");
        var elsewhere = await host.AddAccountAsync("another-store", "gate");
        await AccountHasAsync(host, elsewhere, SettingCatalog.ReleaseGraceMinutes, "88", "another-store");

        var invoice = host.OpenInvoice(Store, "inv-1");
        var claim = await host.ReserveAsync(Store, "inv-1");
        Assert.Equal(invoice.ExpiresAt.AddMinutes(expected), claim.ReleaseAt);

        // An invoice that is ended early waits the same time from that moment.
        host.Advance(TimeSpan.FromMinutes(1));
        var endedAt = host.Now;
        host.SetStage("inv-1", InvoiceStage.Invalid);
        Assert.Equal(1, await host.Reservations.OnInvoiceEndedAsync("inv-1"));
        Assert.Equal(endedAt.AddMinutes(expected), (await host.Reservations.GetAsync(claim.Id))!.ReleaseAt);
    }

    [Fact]
    public async Task An_invoice_marked_invalid_early_gives_each_account_back_after_its_own_time()
    {
        await using var host = await TestHost.CreateAsync(database);
        void Both(FakeExchange e) => e.Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX");
        var first = await host.AddAccountAsync(Store, configure: Both);
        host.OpenInvoice(Store, "inv-1", "USDT", "USDC");
        var onFirst = await host.ReserveAsync(Store, "inv-1", "USDT");
        var second = await host.AddAccountAsync(Store, "okx", configure: Both);
        await host.Reservations.ReserveAsync(host.Request(Store, "other", "USDC"));
        var onSecond = await host.ReserveAsync(Store, "inv-1", "USDC");
        Assert.Equal((first.Id, second.Id), (onFirst.AccountId, onSecond.AccountId));
        await AccountHasAsync(host, first, SettingCatalog.ReleaseGraceMinutes, "4");
        await ExchangeHasAsync(host, "okx", SettingCatalog.ReleaseGraceMinutes, "1");

        host.Advance(TimeSpan.FromMinutes(1));
        var endedAt = host.Now;
        host.SetStage("inv-1", InvoiceStage.Invalid);
        Assert.Equal(2, await host.Reservations.OnInvoiceEndedAsync("inv-1"));

        Assert.Equal(endedAt.AddMinutes(4), (await host.Reservations.GetAsync(onFirst.Id))!.ReleaseAt);
        Assert.Equal(endedAt.AddMinutes(1), (await host.Reservations.GetAsync(onSecond.Id))!.ReleaseAt);
        host.Advance(TimeSpan.FromMinutes(1));
        await host.Releaser.RunAsync();
        Assert.True((await host.Reservations.GetAsync(onFirst.Id))!.Active);
        Assert.False((await host.Reservations.GetAsync(onSecond.Id))!.Active);
        host.Advance(TimeSpan.FromMinutes(3));
        await host.Releaser.RunAsync();
        Assert.False((await host.Reservations.GetAsync(onFirst.Id))!.Active);
    }

    [Fact]
    public async Task A_paid_invoice_gives_its_account_back_after_the_cooldown_that_holds_for_the_account()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountAsync(Store);
        var onStore = await host.ReserveAsync(Store, "inv-1");
        var second = await host.AddAccountAsync(Store, "okx");
        var onExchange = await host.ReserveAsync(Store, "inv-2");
        var third = await host.AddAccountAsync(Store, "okx");
        var onAccount = await host.ReserveAsync(Store, "inv-3");
        Assert.Equal((first.Id, second.Id, third.Id), (onStore.AccountId, onExchange.AccountId, onAccount.AccountId));
        // Set after the invoices were opened: the cooldown is the one that holds when the payment comes.
        await ExchangeHasAsync(host, "okx", SettingCatalog.PaidCooldownMinutes, "7");
        await AccountHasAsync(host, third, SettingCatalog.PaidCooldownMinutes, "0");

        host.Advance(TimeSpan.FromMinutes(1));
        var paidAt = host.Now;
        foreach (var invoice in new[] { "inv-1", "inv-2", "inv-3" })
        {
            host.SetStage(invoice, InvoiceStage.Paid);
            Assert.Equal(1, await host.Reservations.OnInvoicePaidAsync(invoice));
        }

        Assert.Equal(paidAt.AddMinutes(2), (await host.Reservations.GetAsync(onStore.Id))!.ReleaseAt);
        Assert.Equal(paidAt.AddMinutes(7), (await host.Reservations.GetAsync(onExchange.Id))!.ReleaseAt);
        Assert.Equal(paidAt, (await host.Reservations.GetAsync(onAccount.Id))!.ReleaseAt);
        // The account without a cooldown is free at once, the others when theirs is over.
        Assert.Equal(1, await host.Releaser.RunAsync());
        Assert.False((await host.Reservations.GetAsync(onAccount.Id))!.Active);
        host.Advance(TimeSpan.FromMinutes(2) - Second);
        Assert.Equal(0, await host.Releaser.RunAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.Releaser.RunAsync());
        Assert.False((await host.Reservations.GetAsync(onStore.Id))!.Active);
        host.Advance(TimeSpan.FromMinutes(5) - Second);
        Assert.Equal(0, await host.Releaser.RunAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.Releaser.RunAsync());
        Assert.False((await host.Reservations.GetAsync(onExchange.Id))!.Active);
    }

    [Fact]
    public async Task An_open_invoice_whose_expiry_was_moved_is_kept_for_the_account_s_own_time_after_the_new_expiry()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await AccountHasAsync(host, account, SettingCatalog.ReleaseGraceMinutes, "3");
        var invoice = host.OpenInvoice(Store, "inv-1");
        var reservation = await host.ReserveAsync(Store, "inv-1");
        Assert.Equal(invoice.ExpiresAt.AddMinutes(3), reservation.ReleaseAt);
        var movedTo = invoice.ExpiresAt.AddMinutes(45);
        host.Invoices.Set(invoice with { ExpiresAt = movedTo });

        host.Time.Now = reservation.ReleaseAt.AddSeconds(5);
        Assert.Equal(0, await host.Releaser.RunAsync());
        var row = (await host.Reservations.GetAsync(reservation.Id))!;
        Assert.Equal((true, movedTo.AddMinutes(3)), (row.Active, row.ReleaseAt));

        host.Time.Now = movedTo.AddMinutes(3) - Second;
        Assert.Equal(0, await host.Releaser.RunAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.Releaser.RunAsync());
    }

    [Fact]
    public async Task A_value_saved_while_an_invoice_is_open_leaves_what_the_invoice_was_given()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, uid: "330");
        var invoice = host.OpenInvoice(Store, "inv-1");
        var before = await host.ReserveAsync(Store, "inv-1");

        await AccountHasAsync(host, account, SettingCatalog.ReleaseGraceMinutes, "1");
        await AccountHasAsync(host, account, SettingCatalog.LockScope, nameof(LockScope.Network));

        var kept = (await host.Reservations.GetAsync(before.Id))!;
        Assert.Equal((invoice.ExpiresAt.AddMinutes(10), LockScope.Asset, "binance:330|USDT|*|*"), (kept.ReleaseAt, kept.Scope, kept.LockKey));
        // The claim that is there still takes the whole asset, so no second invoice gets in beside it.
        Assert.Equal(ReserveOutcome.Busy, (await host.Reservations.ReserveAsync(host.Request(Store, "inv-2", networkId: "ethereum"))).Outcome);

        // The next invoice is given the new values.
        await host.Reservations.ReleaseAsync(before.Id);
        var next = host.OpenInvoice(Store, "inv-3");
        var after = await host.ReserveAsync(Store, "inv-3");
        Assert.Equal((next.ExpiresAt.AddMinutes(1), LockScope.Network, "binance:330|USDT|tron|*"), (after.ReleaseAt, after.Scope, after.LockKey));
    }

    // ---- How often an account is read -----------------------------------------------------------

    public static TheoryData<int?, int?, int?, int> ReadLayers() => new()
    {
        { null, null, null, 15 },
        { 50, null, null, 50 },
        { null, 40, null, 40 },
        { 50, 40, null, 40 },
        { null, null, 30, 30 },
        { 50, null, 30, 30 },
        { null, 40, 30, 30 },
        { 50, 40, 30, 30 },
        // Slower than what is above it is a value like any other.
        { 20, 40, 300, 300 },
        { 20, 600, null, 600 }
    };

    [Theory]
    [MemberData(nameof(ReadLayers))]
    public async Task While_an_invoice_waits_the_account_is_read_at_its_own_time_then_its_exchange_s_then_the_store_s(
        int? store, int? exchange, int? account, int expected)
    {
        await using var host = await TestHost.CreateAsync(database);
        var row = await host.AddAccountAsync(Store, "okx");
        if (store is { } forStore)
            await host.SaveSettingsAsync(Store, s => s.PollSeconds = forStore);
        if (exchange is { } forExchange)
            await ExchangeHasAsync(host, "okx", SettingCatalog.PollSeconds, forExchange.ToString());
        if (account is { } forAccount)
            await AccountHasAsync(host, row, SettingCatalog.PollSeconds, forAccount.ToString());
        await ExchangeHasAsync(host, "bybit", SettingCatalog.PollSeconds, "7");
        await host.ReserveAsync(Store, "inv-1");

        Assert.Equal(TimeSpan.FromSeconds(expected), await IntervalAsync(host));

        host.Advance(TimeSpan.FromSeconds(expected) - Second);
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(2, Reads(row));
    }

    [Fact]
    public async Task Two_accounts_of_one_store_are_each_read_at_their_own_time()
    {
        await using var host = await TestHost.CreateAsync(database);
        var slow = await host.AddAccountAsync(Store, "okx");
        await AccountHasAsync(host, slow, SettingCatalog.PollSeconds, "120");
        await host.ReserveAsync(Store, "inv-1");
        var fast = await host.AddAccountAsync(Store, "okx");
        await AccountHasAsync(host, fast, SettingCatalog.PollSeconds, "20");
        await host.ReserveAsync(Store, "inv-2");

        var targets = (await host.Watcher.LoadTargetsAsync()).ToDictionary(t => t.AccountKey, t => t.Interval);
        Assert.Equal(TimeSpan.FromSeconds(120), targets[slow.AccountKey]);
        Assert.Equal(TimeSpan.FromSeconds(20), targets[fast.AccountKey]);

        host.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal((1, 2), (Reads(slow), Reads(fast)));
        host.Advance(TimeSpan.FromSeconds(100));
        Assert.Equal(2, await host.WatchAsync());
        Assert.Equal((2, 3), (Reads(slow), Reads(fast)));
    }

    [Theory]
    [InlineData("coinbase", 15)]
    [InlineData("kraken", 10)]
    [InlineData("kucoin", 10)]
    [InlineData("bitstamp", 10)]
    [InlineData("binance", 5)]
    public async Task No_value_of_its_own_has_an_exchange_read_more_often_than_it_allows(string exchange, int floor)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, exchange);
        await ExchangeHasAsync(host, exchange, SettingCatalog.PollSeconds, "6");
        await AccountHasAsync(host, account, SettingCatalog.PollSeconds, "5");
        await host.ReserveAsync(Store, "inv-1");

        Assert.Equal(ExchangeRegistry.Find(exchange)!.MinPollInterval, TimeSpan.FromSeconds(floor));
        Assert.Equal(TimeSpan.FromSeconds(floor), await IntervalAsync(host));
    }

    [Fact]
    public async Task An_exchange_account_two_stores_share_is_read_at_the_shortest_time_that_holds_for_either()
    {
        await using var host = await TestHost.CreateAsync(database);
        void Both(FakeExchange e) => e.Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX");
        var a = await host.AddAccountAsync("store-a", "okx", uid: "777", configure: Both);
        var b = await host.AddAccountAsync("store-b", "okx", uid: "777", configure: Both);
        await host.SaveSettingsAsync("store-a", s => s.PollSeconds = 90);
        await host.SaveSettingsAsync("store-b", s => s.PollSeconds = 80);
        await AccountHasAsync(host, a, SettingCatalog.PollSeconds, "40", "store-a");
        await host.ReserveAsync("store-a", "inv-a", "USDT");
        Assert.Equal(TimeSpan.FromSeconds(40), await IntervalAsync(host));

        await host.ReserveAsync("store-b", "inv-b", "USDC");
        Assert.Equal(TimeSpan.FromSeconds(40), await IntervalAsync(host));

        // The other store's exchange value is shorter than the first store's account value.
        await ExchangeHasAsync(host, "okx", SettingCatalog.PollSeconds, "25", "store-b");
        Assert.Equal(TimeSpan.FromSeconds(25), await IntervalAsync(host));

        // One store's values are that store's: its exchange value is not the other store's.
        await AccountHasAsync(host, b, SettingCatalog.PollSeconds, "70", "store-b");
        Assert.Equal(TimeSpan.FromSeconds(40), await IntervalAsync(host));
    }

    [Fact]
    public async Task While_the_exchange_reports_deposits_by_itself_the_time_for_that_is_the_one_that_counts()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Push.Enabled = true;
        var account = await host.AddAccountAsync(Store);
        await host.SaveSettingsAsync(Store, s =>
        {
            s.PollSeconds = 20;
            s.PushedPollSeconds = 240;
        });
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var client = Assert.Single(host.Push.Created);

        Assert.Equal(TimeSpan.FromSeconds(240), await IntervalAsync(host));
        await ExchangeHasAsync(host, "binance", SettingCatalog.PushedPollSeconds, "120");
        Assert.Equal(TimeSpan.FromSeconds(120), await IntervalAsync(host));
        await AccountHasAsync(host, account, SettingCatalog.PushedPollSeconds, "30");
        Assert.Equal(TimeSpan.FromSeconds(30), await IntervalAsync(host));
        // The time for reads without such reports is not asked while they come.
        await AccountHasAsync(host, account, SettingCatalog.PollSeconds, "10");
        Assert.Equal(TimeSpan.FromSeconds(30), await IntervalAsync(host));

        host.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());

        // The connection dropped: the account is read at its time for reads without reports.
        client.IsConnected = false;
        Assert.Equal(TimeSpan.FromSeconds(10), await IntervalAsync(host));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task For_late_payments_the_account_is_read_at_the_time_for_those()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx");
        await host.SaveSettingsAsync(Store, s => s.LatePollSeconds = 600);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        await host.Reservations.ReleaseAsync(reservation.Id);

        Assert.Equal(TimeSpan.FromSeconds(600), await IntervalAsync(host));
        await ExchangeHasAsync(host, "okx", SettingCatalog.LatePollSeconds, "300");
        Assert.Equal(TimeSpan.FromSeconds(300), await IntervalAsync(host));
        await AccountHasAsync(host, account, SettingCatalog.LatePollSeconds, "45");
        Assert.Equal(TimeSpan.FromSeconds(45), await IntervalAsync(host));
        // The time for a waiting invoice is not asked when none waits.
        await AccountHasAsync(host, account, SettingCatalog.PollSeconds, "5");
        var target = Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.Equal((false, TimeSpan.FromSeconds(45)), (target.Waiting, target.Interval));

        host.Advance(TimeSpan.FromSeconds(44));
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(2, Reads(account));
    }

    [Fact]
    public async Task While_one_store_s_invoice_waits_the_other_store_s_time_for_late_payments_does_not_count()
    {
        await using var host = await TestHost.CreateAsync(database);
        void Both(FakeExchange e) => e.Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX");
        var waiting = await host.AddAccountAsync("store-a", "okx", uid: "888", configure: Both);
        var late = await host.AddAccountAsync("store-b", "okx", uid: "888", configure: Both);
        await AccountHasAsync(host, waiting, SettingCatalog.PollSeconds, "50", "store-a");
        await AccountHasAsync(host, late, SettingCatalog.LatePollSeconds, "30", "store-b");
        await AccountHasAsync(host, late, SettingCatalog.PollSeconds, "5", "store-b");
        var released = await host.ReserveAsync("store-b", "inv-b", "USDC");
        await host.Reservations.ReleaseAsync(released.Id);
        Assert.Equal(TimeSpan.FromSeconds(30), await IntervalAsync(host));

        await host.ReserveAsync("store-a", "inv-a", "USDT");

        var target = Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.Equal((true, TimeSpan.FromSeconds(50)), (target.Waiting, target.Interval));
        Assert.Equal(["USDC", "USDT"], target.Assets.ToArray());
    }

    // ---- How old the assets and networks may get ------------------------------------------------

    [Fact]
    public async Task Assets_and_networks_are_read_again_after_the_time_that_holds_for_each_account()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Stores.Put(new StoreData { Id = Store, StoreName = "Test store" });
        await host.SaveSettingsAsync(Store, s => s.CatalogueMaxAgeMinutes = 60);
        await ExchangeHasAsync(host, "okx", SettingCatalog.CatalogueMaxAgeMinutes, "20");
        var onStore = await host.AddAccountAsync(Store);
        var onExchange = await host.AddAccountAsync(Store, "okx");
        var onOwn = await host.AddAccountAsync(Store, "okx");
        await AccountHasAsync(host, onOwn, SettingCatalog.CatalogueMaxAgeMinutes, "5");
        int[] Calls() => [onStore.Exchange.NetworkCalls, onExchange.Exchange.NetworkCalls, onOwn.Exchange.NetworkCalls];
        Assert.Equal([1, 1, 1], Calls());

        host.Advance(TimeSpan.FromMinutes(5) - Second);
        Assert.Equal(0, await host.Refresher.RunOnceAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.Refresher.RunOnceAsync());
        Assert.Equal([1, 1, 2], Calls());

        // 20 minutes after the start: the exchange's time is over for the account without its own.
        host.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(2, await host.Refresher.RunOnceAsync());
        Assert.Equal([1, 2, 3], Calls());

        // An hour after the start: the store's time.
        host.Advance(TimeSpan.FromMinutes(40));
        Assert.Equal(3, await host.Refresher.RunOnceAsync());
        Assert.Equal([2, 3, 4], Calls());
    }

    [Fact]
    public async Task A_main_account_s_assets_and_networks_are_read_again_after_its_own_time()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Stores.Put(new StoreData { Id = Store, StoreName = "Test store" });
        var main = await host.AddAccountAsync(Store, role: Data.AccountRole.Main);
        var receiving = await host.AddAccountAsync(Store, "okx");
        await AccountHasAsync(host, main, SettingCatalog.CatalogueMaxAgeMinutes, "1440");
        var before = (main.Exchange.NetworkCalls, receiving.Exchange.NetworkCalls);
        Assert.Equal(host.Now, (await host.AccountRowAsync(main.Id)).CatalogueAt);

        host.Advance(CatalogueRefresher.MaxAge);
        Assert.Equal(1, await host.Refresher.RunOnceAsync());
        Assert.Equal((before.Item1, before.Item2 + 1), (main.Exchange.NetworkCalls, receiving.Exchange.NetworkCalls));

        host.Time.Now = TestHost.Start.AddMinutes(1440) - Second;
        await host.Refresher.RunOnceAsync();
        Assert.Equal(before.Item1, main.Exchange.NetworkCalls);
        host.Advance(Second);
        await host.Refresher.RunOnceAsync();
        Assert.Equal(before.Item1 + 1, main.Exchange.NetworkCalls);
    }

    // ---- How old a deposit address may get ------------------------------------------------------

    [Fact]
    public async Task A_deposit_address_is_asked_for_again_after_the_time_that_holds_for_the_account()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.AddressMaxAgeMinutes = 120);
        await ExchangeHasAsync(host, "okx", SettingCatalog.AddressMaxAgeMinutes, "30");
        var onStore = await host.AddAccountAsync(Store);
        var onExchange = await host.AddAccountAsync(Store, "okx");
        var onOwn = await host.AddAccountAsync(Store, "okx");
        await AccountHasAsync(host, onOwn, SettingCatalog.AddressMaxAgeMinutes, "10");
        var accounts = new[] { onStore, onExchange, onOwn };
        async Task<int[]> AskedAsync()
        {
            foreach (var account in accounts)
                await host.Addresses.GetAsync(await host.AccountRowAsync(account.Id), "USDT", "TRX", "tron");
            return accounts.Select(a => a.Exchange.AddressRequests.Count).ToArray();
        }

        Assert.Equal(new[] { 1, 1, 1 }, await AskedAsync());
        host.Advance(TimeSpan.FromMinutes(10) - Second);
        Assert.Equal(new[] { 1, 1, 1 }, await AskedAsync());
        host.Advance(Second);
        Assert.Equal(new[] { 1, 1, 2 }, await AskedAsync());
        // Half an hour after the first address.
        host.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(new[] { 1, 2, 3 }, await AskedAsync());
        // Two hours after it.
        host.Advance(TimeSpan.FromMinutes(90));
        Assert.Equal(new[] { 2, 3, 4 }, await AskedAsync());
    }

    [Fact]
    public async Task With_no_time_at_all_the_exchange_is_asked_for_the_address_of_every_invoice()
    {
        await using var host = await TestHost.CreateAsync(database);
        var always = await host.AddAccountAsync(Store, "okx");
        var kept = await host.AddAccountAsync(Store, "bybit");
        await ExchangeHasAsync(host, "okx", SettingCatalog.AddressMaxAgeMinutes, "0");

        for (var i = 1; i <= 3; i++)
        {
            foreach (var account in new[] { always, kept })
                await host.Addresses.GetAsync(await host.AccountRowAsync(account.Id), "USDT", "TRX", "tron");
        }

        Assert.Equal((3, 1), (always.Exchange.AddressRequests.Count, kept.Exchange.AddressRequests.Count));

        // An account of that exchange can keep its address all the same.
        await AccountHasAsync(host, always, SettingCatalog.AddressMaxAgeMinutes, "60");
        await host.Addresses.GetAsync(await host.AccountRowAsync(always.Id), "USDT", "TRX", "tron");
        await host.Addresses.GetAsync(await host.AccountRowAsync(always.Id), "USDT", "TRX", "tron");
        Assert.Equal(3, always.Exchange.AddressRequests.Count);
    }

    // ---- Taking a value away --------------------------------------------------------------------

    [Fact]
    public async Task Taking_a_value_away_puts_the_one_above_it_back_at_once()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx");
        await host.SaveSettingsAsync(Store, s => s.PollSeconds = 50);
        await ExchangeHasAsync(host, "okx", SettingCatalog.PollSeconds, "40");
        await AccountHasAsync(host, account, SettingCatalog.PollSeconds, "30");
        await host.ReserveAsync(Store, "inv-1");
        Assert.Equal(TimeSpan.FromSeconds(30), await IntervalAsync(host));

        Assert.Empty(await host.Settings.ChangeOverridesAsync(Store, own => own.Clear(SettingLayer.Account, account.Id)));
        Assert.Equal(TimeSpan.FromSeconds(40), await IntervalAsync(host));

        Assert.Empty(await host.Settings.ChangeOverridesAsync(Store, own => own.Set(SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, null)));
        Assert.Equal(TimeSpan.FromSeconds(50), await IntervalAsync(host));

        // A store's change reaches the account that has nothing of its own.
        await host.SaveSettingsAsync(Store, s => s.PollSeconds = 45);
        Assert.Equal(TimeSpan.FromSeconds(45), await IntervalAsync(host));
    }

    [Fact]
    public async Task A_deleted_account_s_values_do_not_come_back_for_an_account_added_later()
    {
        await using var host = await TestHost.CreateAsync(database);
        var gone = await host.AddAccountAsync(Store, "okx", uid: "900");
        await AccountHasAsync(host, gone, SettingCatalog.PollSeconds, "30");
        Assert.True((await host.Accounts.DeleteAsync(Store, gone.Id)).Ok);

        // The same exchange account, connected again.
        var again = await host.AddAccountAsync(Store, "okx", uid: "900");
        Assert.NotEqual(gone.Id, again.Id);
        await host.ReserveAsync(Store, "inv-1");

        Assert.Equal(TimeSpan.FromSeconds(15), await IntervalAsync(host));
    }
}
