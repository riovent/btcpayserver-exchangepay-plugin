using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The settlement part of a store's settings: off by default, kept in the same document, and never
/// changed by a save of the store's settings page.
/// </summary>
public sealed class SettlementSettingsTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-settlement-settings";

    [Fact]
    public void Everything_is_off_by_default()
    {
        var settings = new ExchangePayStoreSettings().Settlement;

        Assert.False(settings.Enabled);
        Assert.False(settings.Convert);
        Assert.False(settings.Forward);
        Assert.False(settings.ForwardUnconverted);
        Assert.Null(settings.MainAccountId);
        Assert.Null(settings.LedgerStartAt);
        Assert.Equal("USDT", settings.TargetAsset);
        Assert.Equal(SettlementTrigger.OnCredit, settings.Trigger);
        Assert.Equal(60, settings.IntervalMinutes);
        Assert.Equal(0m, settings.MinSaleValue);
        Assert.Equal(1000m, settings.MaxSaleValue);
        Assert.Equal(10000m, settings.MaxSaleValuePerDay);
        Assert.Equal(2m, settings.MaxPriceGapPercent);
        Assert.Equal(0m, settings.ForwardMinAmount);
        Assert.Equal(1m, settings.ForwardMaxFeePercent);
        Assert.Equal(ForwardApproval.Automatic, settings.ForwardApproval);
        // The main account's addresses are used as they were read unless the store asks to confirm them.
        Assert.Equal(AddressConfirmation.Automatic, settings.ForwardAddressConfirmation);
        Assert.False(settings.ConfirmsAddresses);
        Assert.Empty(settings.Validate());
    }

    [Fact]
    public void A_document_of_a_version_without_settlement_reads_as_off()
    {
        var settings = ExchangePayStoreSettings.Parse("""{"Mode":"ExactAmount","PollSeconds":20}""");

        Assert.False(settings.Settlement.Enabled);
        Assert.Null(settings.Settlement.LedgerStartAt);
        Assert.Equal(20, settings.PollSeconds);
    }

    [Fact]
    public void The_settlement_part_is_written_and_read_back_whole_with_what_a_newer_version_added()
    {
        var start = new DateTimeOffset(2026, 12, 14, 11, 30, 15, 123, TimeSpan.Zero).AddTicks(4560);
        var settings = new ExchangePayStoreSettings
        {
            Settlement = new SettlementSettings
            {
                Enabled = true, Convert = true, TargetAsset = "USDC", Forward = true, MainAccountId = "main-1",
                Trigger = SettlementTrigger.Interval, IntervalMinutes = 30, MinSaleValue = 5m, MaxSaleValue = 250.5m,
                MaxSaleValuePerDay = 2000m, MaxPriceGapPercent = 0.5m, ForwardMinAmount = 50m, ForwardMaxFeePercent = 0.25m,
                ForwardApproval = ForwardApproval.Manual, ForwardAddressConfirmation = AddressConfirmation.Manual,
                ForwardUnconverted = true, LedgerStartAt = start
            }
        };
        var json = JObject.Parse(settings.ToJson());
        ((JObject)json["Settlement"]!)["FromANewerVersion"] = "kept";

        var read = ExchangePayStoreSettings.Parse(json.ToString()).Settlement;

        Assert.True(read.Enabled && read.Convert && read.Forward && read.ForwardUnconverted);
        Assert.Equal("USDC", read.TargetAsset);
        Assert.Equal("main-1", read.MainAccountId);
        Assert.Equal(SettlementTrigger.Interval, read.Trigger);
        Assert.Equal(30, read.IntervalMinutes);
        Assert.Equal(5m, read.MinSaleValue);
        Assert.Equal(250.5m, read.MaxSaleValue);
        Assert.Equal(2000m, read.MaxSaleValuePerDay);
        Assert.Equal(0.5m, read.MaxPriceGapPercent);
        Assert.Equal(50m, read.ForwardMinAmount);
        Assert.Equal(0.25m, read.ForwardMaxFeePercent);
        Assert.Equal(ForwardApproval.Manual, read.ForwardApproval);
        Assert.Equal(AddressConfirmation.Manual, read.ForwardAddressConfirmation);
        Assert.True(read.ConfirmsAddresses);
        Assert.Equal("Manual", json["Settlement"]!.Value<string>("ForwardAddressConfirmation"));
        Assert.Null(json["Settlement"]!["ConfirmsAddresses"]);
        Assert.Equal(start, read.LedgerStartAt);
        Assert.Equal("kept", JObject.Parse(ExchangePayStoreSettings.Parse(json.ToString()).ToJson())["Settlement"]!.Value<string>("FromANewerVersion"));
        Assert.Equal("Interval", json["Settlement"]!.Value<string>("Trigger"));
    }

    public static TheoryData<string, Action<SettlementSettings>> Wrong => new()
    {
        { "interval must be between 5 and 1440", s => s.IntervalMinutes = 4 },
        { "interval must be between 5 and 1440", s => s.IntervalMinutes = 1441 },
        { "smallest sale can't be negative", s => s.MinSaleValue = -1m },
        { "largest sale must be more than zero", s => s.MaxSaleValue = 0m },
        { "largest sum of sales a day must be more than zero", s => s.MaxSaleValuePerDay = 0m },
        { "largest sale can't be more than the largest sum", s => s.MaxSaleValue = 10001m },
        { "price gap must be between 0.1 and 20", s => s.MaxPriceGapPercent = 0.09m },
        { "price gap must be between 0.1 and 20", s => s.MaxPriceGapPercent = 20.01m },
        { "smallest transfer can't be negative", s => s.ForwardMinAmount = -0.1m },
        { "largest fee of a transfer can't be negative", s => s.ForwardMaxFeePercent = -1m },
        { "main account to send to", s => s.Forward = true },
        { "asset to sell for", s => s.TargetAsset = " " },
        { "Unknown way of starting", s => s.Trigger = (SettlementTrigger)9 },
        { "Unknown way of approving", s => s.ForwardApproval = (ForwardApproval)9 },
        { "Unknown way of confirming", s => s.ForwardAddressConfirmation = (AddressConfirmation)9 }
    };

    [Theory]
    [MemberData(nameof(Wrong))]
    public void A_value_out_of_its_range_is_named(string expected, Action<SettlementSettings> change)
    {
        var settings = new SettlementSettings();
        change(settings);

        Assert.Contains(expected, Assert.Single(settings.Validate()));
    }

    [Fact]
    public void The_limits_themselves_are_allowed()
    {
        Assert.Empty(new SettlementSettings { IntervalMinutes = 5, MaxPriceGapPercent = 0.1m, MaxSaleValue = 10000m }.Validate());
        Assert.Empty(new SettlementSettings { IntervalMinutes = 1440, MaxPriceGapPercent = 20m, Forward = true, MainAccountId = "m" }.Validate());
    }

    [Fact]
    public void A_damaged_value_from_the_database_becomes_the_one_that_moves_less_money()
    {
        var read = ExchangePayStoreSettings.Parse("""
            {"Settlement":{"Enabled":true,"Forward":true,"MainAccountId":" ","Trigger":"Sometimes","IntervalMinutes":1,
             "MinSaleValue":-3,"MaxSaleValue":5000,"MaxSaleValuePerDay":100,"MaxPriceGapPercent":90,
             "ForwardMinAmount":-1,"ForwardMaxFeePercent":-2,"ForwardApproval":"Never","TargetAsset":" usdc "}}
            """).Settlement;

        // An unknown word for the trigger or the approval can't be read at all, and a document that can't
        // be read is taken as the defaults, as for every other setting: off.
        Assert.False(read.Enabled);

        var odd = new SettlementSettings
        {
            Enabled = true, Forward = true, MainAccountId = " ", Trigger = (SettlementTrigger)7, IntervalMinutes = 1,
            MinSaleValue = -3m, MaxSaleValue = 5000m, MaxSaleValuePerDay = 100m, MaxPriceGapPercent = 90m,
            ForwardMinAmount = -1m, ForwardMaxFeePercent = -2m, ForwardApproval = (ForwardApproval)7,
            ForwardAddressConfirmation = (AddressConfirmation)7, TargetAsset = " usdc "
        }.Normalize();

        Assert.False(odd.Forward);
        Assert.Null(odd.MainAccountId);
        Assert.Equal(SettlementTrigger.Manual, odd.Trigger);
        Assert.Equal(ForwardApproval.Manual, odd.ForwardApproval);
        Assert.Equal(AddressConfirmation.Manual, odd.ForwardAddressConfirmation);
        Assert.Equal(5, odd.IntervalMinutes);
        Assert.Equal(0m, odd.MinSaleValue);
        Assert.Equal(100m, odd.MaxSaleValue);
        Assert.Equal(100m, odd.MaxSaleValuePerDay);
        Assert.Equal(20m, odd.MaxPriceGapPercent);
        Assert.Equal(0m, odd.ForwardMinAmount);
        Assert.Equal(0m, odd.ForwardMaxFeePercent);
        Assert.Equal("USDC", odd.TargetAsset);
        Assert.Empty(odd.Validate());
    }

    [Fact]
    public void Settings_stored_before_the_choice_existed_use_the_main_accounts_addresses_as_read()
    {
        var read = ExchangePayStoreSettings.Parse("""
            {"Settlement":{"Enabled":true,"Forward":true,"MainAccountId":"main-1","ForwardApproval":"Automatic"}}
            """).Settlement;

        Assert.True(read.Enabled && read.Forward);
        Assert.Equal(AddressConfirmation.Automatic, read.ForwardAddressConfirmation);
        Assert.False(read.ConfirmsAddresses);
        Assert.Empty(read.Validate());
    }

    [Fact]
    public async Task A_save_of_the_store_settings_keeps_the_settlement_part_as_it_is_stored()
    {
        await using var host = await TestHost.CreateAsync(database);
        // Read before the settlement part was written, as a page opened a while ago would have it.
        var stale = await host.Settings.GetAsync(Store);
        var start = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        await WriteSettlementAsync(host, new SettlementSettings { Enabled = true, Convert = true, LedgerStartAt = start });

        stale.PollSeconds = 30;
        stale.Settlement.Enabled = false;
        stale.Settlement.LedgerStartAt = null;
        Assert.Empty(await host.Settings.SaveAsync(Store, stale));

        var stored = await StoredAsync(host);
        Assert.Equal(30, stored.PollSeconds);
        Assert.True(stored.Settlement.Enabled);
        Assert.True(stored.Settlement.Convert);
        Assert.Equal(start, stored.Settlement.LedgerStartAt);
        // What the process keeps in memory is what was written.
        Assert.True((await host.Settings.GetAsync(Store)).Settlement.Enabled);
    }

    [Fact]
    public async Task A_save_from_another_server_process_keeps_the_settlement_part_too()
    {
        await using var host = await TestHost.CreateAsync(database);
        var other = host.Fork();
        Assert.False((await other.Settings.GetAsync(Store)).Settlement.Enabled);
        await WriteSettlementAsync(host, new SettlementSettings { Enabled = true, LedgerStartAt = host.Now });

        await other.SaveSettingsAsync(Store, s => s.ReleaseGraceMinutes = 20);

        var stored = await StoredAsync(host);
        Assert.Equal(20, stored.ReleaseGraceMinutes);
        Assert.True(stored.Settlement.Enabled);
    }

    [Fact]
    public async Task A_store_that_never_saved_gets_its_row_on_the_first_save()
    {
        await using var host = await TestHost.CreateAsync(database);

        await host.SaveSettingsAsync(Store, s => s.PollSeconds = 25);

        Assert.Equal(25, (await StoredAsync(host)).PollSeconds);
        Assert.False((await StoredAsync(host)).Settlement.Enabled);
    }

    private static async Task WriteSettlementAsync(TestHost host, SettlementSettings settlement)
    {
        await using var db = host.Database.CreateContext();
        var row = await db.StoreSettings.FirstOrDefaultAsync(s => s.StoreId == Store);
        var settings = ExchangePayStoreSettings.Parse(row?.Settings);
        settings.Settlement = settlement;
        if (row is null)
            db.StoreSettings.Add(new StoreSettingsData { StoreId = Store, Settings = settings.ToJson() });
        else
            row.Settings = settings.ToJson();
        await db.SaveChangesAsync();
    }

    private static async Task<ExchangePayStoreSettings> StoredAsync(TestHost host)
    {
        await using var db = host.Database.CreateContext();
        return ExchangePayStoreSettings.Parse(await db.StoreSettings.AsNoTracking().Where(s => s.StoreId == Store)
            .Select(s => s.Settings).SingleAsync());
    }
}
